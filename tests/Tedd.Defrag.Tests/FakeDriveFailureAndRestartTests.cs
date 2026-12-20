using Tedd.Defrag.Core;
using Tedd.Defrag.Tests.FakeDrive;
using Xunit;
using Xunit.Abstractions;

namespace Tedd.Defrag.Tests;

/// <summary>
/// Regression tests targeting the historic failure modes:
/// 1. "Giving up early" when locked, access-denied, or rejected files are encountered.
/// 2. "Restarting more than it does actual work" (excessive bitmap refreshes, queue drains, and replans).
/// </summary>
public sealed class FakeDriveFailureAndRestartTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.FilesOnly, 1)]
    [InlineData(Operation.FilesOnly, 16)]
    [InlineData(Operation.Pack, 1)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 1)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 1)]
    [InlineData(Operation.Alphabetical, 16)]
    [InlineData(Operation.PrepareShrink, 1)]
    [InlineData(Operation.PrepareShrink, 16)]
    public void ManyAccessDeniedAndSharingViolationFilesDoNotCauseExcessiveRestartsOrEarlyGiveUp(Operation operation, int queueDepth)
    {
        // Realistic live-volume scenario: 300 fragmented files, of which 40 fail with Windows
        // access/sharing/lock errors (Win32 5, 32, 33). The defragger MUST:
        //   - finish ALL 260 healthy files (not give up early)
        //   - NOT refresh the bitmap or replan 40 times (must refresh <= 2 times and replan <= 2 times!)
        //   - attempt each locked file at most once
        const long totalClusters = 24_000;
        const long shrinkBoundary = 10_000;
        var builder = new FakeDriveBuilder(totalClusters)
            .PopulateFragmentedFiles(
                fileCount: 300,
                seed: 404,
                minClusters: 3,
                maxClusters: 14,
                minFragments: 2,
                maxFragments: 5,
                fragmentedFraction: 1.0,
                startLcn: 10_500,
                gapMin: 2,
                gapMax: 8);

        builder
            .ApplyFailurePolicyToFiles(15, FakeFileFailurePolicy.AccessDenied, seed: 501)
            .ApplyFailurePolicyToFiles(15, FakeFileFailurePolicy.SharingViolation, seed: 502)
            .ApplyFailurePolicyToFiles(10, FakeFileFailurePolicy.LockViolation, seed: 503);

        var drive = builder.Build();
        var failingIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();
        Assert.Equal(40, failingIds.Count);

        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth);
        if (operation == Operation.PrepareShrink)
            request = request with { ShrinkBoundaryBytes = shrinkBoundary * drive.BytesPerCluster };

        var result = FakeDriveRunner.Run(drive, request);
        output.WriteLine($"{operation} (depth={queueDepth}): state={result.Report.State}, successes={result.Telemetry.MoveSuccesses}, " +
            $"failures={result.Report.FailedMoves}, bitmapRefreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}, msg={result.Report.Message}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(failingIds.Count, result.Report.FailedMoves);
        Assert.Equal(failingIds.Count, result.Telemetry.AccessFailures);

        // CRITICAL: Must NOT restart/refresh per locked file!
        Assert.True(result.Telemetry.BitmapRefreshCount <= 2,
            $"{operation} (depth={queueDepth}) refreshed bitmap {result.Telemetry.BitmapRefreshCount} times for {failingIds.Count} access-denied files (restarting more than working!).");
        Assert.True(result.ReplanCount <= 2,
            $"{operation} (depth={queueDepth}) replanned {result.ReplanCount} times for {failingIds.Count} access-denied files.");

        // Each failing file must only be attempted once (never retried after blocking).
        var attemptsByFailingFile = drive.MoveHistory
            .Where(r => failingIds.Contains(r.Move.FileId))
            .GroupBy(r => r.Move.FileId)
            .ToDictionary(g => g.Key, g => g.Count());
        Assert.All(attemptsByFailingFile, kv => Assert.Equal(1, kv.Value));

        // CRITICAL: Must NOT give up early — ALL 260 healthy files must be completed!
        Assert.True(result.Telemetry.MoveSuccesses >= 260,
            $"{operation} (depth={queueDepth}) only completed {result.Telemetry.MoveSuccesses} moves (gave up early!).");

        if (operation == Operation.PrepareShrink)
        {
            long remainingHealthyAbove = drive.CountMovableClustersAbove(shrinkBoundary, f => !failingIds.Contains(f.FileId));
            Assert.Equal(0, remainingHealthyAbove);
        }
        else if (operation == Operation.Pack)
        {
            // All healthy movable clusters must be packed tightly into the lower prefix [0..healthyClusters).
            long healthyClusters = drive.Files.Where(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId)).Sum(f => f.AllocatedClusters);
            long highestHealthyEnd = drive.Files.Where(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId))
                .SelectMany(f => f.Extents).Max(e => e.End);
            Assert.True(highestHealthyEnd <= healthyClusters + 64,
                $"Pack left healthy files scattered up to LCN {highestHealthyEnd} (healthy total = {healthyClusters}).");
        }
        else
        {
            int healthyFragmented = drive.Files.Count(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId) && f.Extents.Count > 1);
            Assert.Equal(0, healthyFragmented);
        }
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.FilesOnly, 1)]
    [InlineData(Operation.FilesOnly, 16)]
    [InlineData(Operation.Pack, 1)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 1)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 1)]
    [InlineData(Operation.Alphabetical, 16)]
    [InlineData(Operation.PrepareShrink, 1)]
    [InlineData(Operation.PrepareShrink, 16)]
    public void ManyPreflightRejectionsNeverRefreshBitmapOrRestartExcessively(Operation operation, int queueDepth)
    {
        const long totalClusters = 24_000;
        const long shrinkBoundary = 10_000;
        var builder = new FakeDriveBuilder(totalClusters)
            .PopulateFragmentedFiles(
                fileCount: 300,
                seed: 606,
                minClusters: 3,
                maxClusters: 14,
                minFragments: 2,
                maxFragments: 5,
                fragmentedFraction: 1.0,
                startLcn: 10_500,
                gapMin: 2,
                gapMax: 8)
            .ApplyFailurePolicyToFiles(45, FakeFileFailurePolicy.PreflightLocked, seed: 607);

        var drive = builder.Build();
        var rejectedIds = drive.Files.Where(f => f.FailurePolicy == FakeFileFailurePolicy.PreflightLocked).Select(f => f.FileId).ToHashSet();

        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth);
        if (operation == Operation.PrepareShrink)
            request = request with { ShrinkBoundaryBytes = shrinkBoundary * drive.BytesPerCluster };

        var result = FakeDriveRunner.Run(drive, request);
        output.WriteLine($"{operation} (depth={queueDepth}): successes={result.Telemetry.MoveSuccesses}, " +
            $"preflightFailures={result.Telemetry.PreflightFailures}, bitmapRefreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(rejectedIds.Count, result.Report.FailedMoves);
        Assert.Equal(rejectedIds.Count, result.Telemetry.PreflightFailures);
        Assert.True(result.ReplanCount <= 2,
            $"{operation} (depth={queueDepth}) replanned {result.ReplanCount} times on preflight rejections.");

        if (operation == Operation.PrepareShrink)
        {
            Assert.Equal(0, drive.CountMovableClustersAbove(shrinkBoundary, f => !rejectedIds.Contains(f.FileId)));
        }
        else if (operation == Operation.Pack)
        {
            long healthyClusters = drive.Files.Where(f => f.IsOrdinaryMovableData && !rejectedIds.Contains(f.FileId)).Sum(f => f.AllocatedClusters);
            long highestHealthyEnd = drive.Files.Where(f => f.IsOrdinaryMovableData && !rejectedIds.Contains(f.FileId))
                .SelectMany(f => f.Extents).Max(e => e.End);
            Assert.True(highestHealthyEnd <= healthyClusters + 64,
                $"Pack gave up early after preflight rejections: highest healthy end {highestHealthyEnd} vs total {healthyClusters}.");
        }
        else
        {
            int healthyFragmented = drive.Files.Count(f => f.IsOrdinaryMovableData && !rejectedIds.Contains(f.FileId) && f.Extents.Count > 1);
            Assert.Equal(0, healthyFragmented);
        }
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void MixedChaosFailuresFinishAllHealthyFilesWithBoundedRefreshes(Operation operation)
    {
        // Mix of every real-world failure mode simultaneously on 400 fragmented files:
        // 20 AccessDenied + 15 SharingViolation + 20 PreflightLocked + 6 AmbiguousApplied + 4 AmbiguousNotApplied = 65 failing files.
        var builder = new FakeDriveBuilder(36_000)
            .PopulateFragmentedFiles(
                fileCount: 400,
                seed: 707,
                minClusters: 3,
                maxClusters: 16,
                minFragments: 2,
                maxFragments: 5,
                fragmentedFraction: 1.0,
                startLcn: 14_000,
                gapMin: 2,
                gapMax: 10)
            .ApplyFailurePolicyToFiles(20, FakeFileFailurePolicy.AccessDenied, seed: 711)
            .ApplyFailurePolicyToFiles(15, FakeFileFailurePolicy.SharingViolation, seed: 712)
            .ApplyFailurePolicyToFiles(20, FakeFileFailurePolicy.PreflightLocked, seed: 713)
            .ApplyFailurePolicyToFiles(6, FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow, seed: 714)
            .ApplyFailurePolicyToFiles(4, FakeFileFailurePolicy.AmbiguousMoveNotAppliedThenThrow, seed: 715);

        var drive = builder.Build();
        var failingIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));
        output.WriteLine($"{operation}: successes={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}, " +
            $"refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}, msg={result.Report.Message}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(failingIds.Count, result.Report.FailedMoves);
        // 10 non-access ambiguous errors -> at most 2-3 refreshes (threshold is 8), never 65!
        Assert.InRange(result.Telemetry.BitmapRefreshCount, 1, 4);
        Assert.True(result.ReplanCount <= 4, $"{operation} replanned {result.ReplanCount} times.");
        Assert.True(result.Telemetry.MoveSuccesses >= 335);

        if (operation != Operation.Pack)
        {
            int healthyFrag = drive.Files.Count(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId) && f.Extents.Count > 1);
            Assert.Equal(0, healthyFrag);
        }
    }

    [Theory]
    [InlineData(FakeFileFailurePolicy.PreflightLocked)]
    [InlineData(FakeFileFailurePolicy.AccessDenied)]
    [InlineData(FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow)]
    public void MidFileFailureAfterPartialProgressDoesNotCorruptOrStopOtherFiles(FakeFileFailurePolicy policy)
    {
        var builder = new FakeDriveBuilder(10_000)
            .PopulateFragmentedFiles(80, seed: 808, minClusters: 6, maxClusters: 16, minFragments: 4, maxFragments: 6, fragmentedFraction: 1.0, startLcn: 3_000)
            // 10 multi-extent files succeed on their first 2 moves, then fail on move #3!
            .ApplyFailurePolicyToFiles(10, policy, seed: 809, succeedMovesBeforeFailure: 2);

        var drive = builder.Build();
        var failingIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.PackAndDefrag, queueDepth: 16));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(failingIds.Count, result.Report.FailedMoves);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 3);
        int healthyFrag = drive.Files.Count(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId) && f.Extents.Count > 1);
        Assert.Equal(0, healthyFrag);
    }

    [Theory]
    [InlineData(Operation.PackAndDefrag, 1)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 1)]
    [InlineData(Operation.Alphabetical, 16)]
    public void NearlyFullDriveWithBarriersAndLockedFilesConvergesWithoutExcessiveRestarts(Operation operation, int queueDepth)
    {
        // 94% full drive with random single-cluster barriers and 10 locked files!
        var drive = new FakeDriveBuilder(2_500)
            .PopulateNearlyFullDrive(fillRatio: 0.94, barrierDensity: 0.04, minFileClusters: 2, maxFileClusters: 10, seed: 909)
            .ApplyFailurePolicyToFiles(5, FakeFileFailurePolicy.AccessDenied, seed: 910)
            .ApplyFailurePolicyToFiles(5, FakeFileFailurePolicy.PreflightLocked, seed: 911)
            .Build();

        var lockedIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth));

        output.WriteLine($"{operation} (depth={queueDepth}, 94% full): frag {result.Before.FragmentedMovableDataFiles} -> {result.After.FragmentedMovableDataFiles}, " +
            $"moves={result.Telemetry.MoveSuccesses}, refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 3, $"Too many bitmap refreshes: {result.Telemetry.BitmapRefreshCount}");
        Assert.True(result.ReplanCount <= 3, $"Too many replans: {result.ReplanCount}");
        Assert.True(result.Telemetry.MoveSuccesses > 50, "Nearly-full drive should make substantial progress.");
        // Fragmentation among non-locked files must drop drastically (at least 75% reduction even with dense barriers).
        int healthyFragAfter = drive.Files.Count(f => f.IsOrdinaryMovableData && !lockedIds.Contains(f.FileId) && f.Extents.Count > 1);
        Assert.True(healthyFragAfter <= result.Before.FragmentedMovableDataFiles / 4,
            $"Too many healthy files remained fragmented: {healthyFragAfter} of {result.Before.FragmentedMovableDataFiles}.");
    }

    [Theory]
    [InlineData(FakeFileFailurePolicy.PreflightLocked)]
    [InlineData(FakeFileFailurePolicy.AccessDenied)]
    public void PackWithLargeMultiChunkTailFailuresDoesNotGiveUpEarlyOrThrash(FakeFileFailurePolicy failurePolicy)
    {
        const long totalClusters = 130_000;
        const long chunk = 4_096;
        var builder = new FakeDriveBuilder(totalClusters);

        // 80 movable files scattered in middle
        for (int i = 0; i < 80; i++)
            builder.WithFile($"Data\\mid-{i:000}.bin", [new Extent(0, 25_000 + i * 300, 150)]);

        // 6 huge multi-chunk files near the tail that all fail!
        for (int i = 0; i < 6; i++)
            builder.WithFile($"Locked\\huge-{i:000}.vhdx", [new Extent(0, 55_000 + i * (chunk * 2 + 100), chunk * 2)], failurePolicy: failurePolicy);

        // 25 more movable files past the locked tail files
        for (int i = 0; i < 25; i++)
            builder.WithFile($"Data\\tail-{i:000}.bin", [new Extent(0, 112_000 + i * 250, 100)]);

        var drive = builder.Build();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.Pack, queueDepth: 16));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(6, result.Report.FailedMoves);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.BitmapRefreshCount <= (failurePolicy == FakeFileFailurePolicy.PreflightLocked ? 0 : 1),
            $"Expected <= 1 bitmap refresh, got {result.Telemetry.BitmapRefreshCount}.");
        Assert.True(result.ReplanCount <= 1, $"Expected <= 1 replan, got {result.ReplanCount}.");

        // All movable clusters (80*150 + 25*100 = 14,500) must be packed densely near the start!
        long healthyClusters = 80 * 150 + 25 * 100;
        long highestHealthyEnd = drive.Files
            .Where(f => f.IsOrdinaryMovableData && f.FailurePolicy == FakeFileFailurePolicy.None)
            .SelectMany(f => f.Extents)
            .Max(e => e.End);
        Assert.True(highestHealthyEnd <= healthyClusters + (failurePolicy == FakeFileFailurePolicy.PreflightLocked ? 0 : chunk * 6),
            $"Pack gave up early! Highest healthy end = {highestHealthyEnd}, healthy clusters = {healthyClusters}.");
    }
}
