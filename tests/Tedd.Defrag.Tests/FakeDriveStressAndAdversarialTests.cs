using Tedd.Defrag.Core;
using Tedd.Defrag.Tests.FakeDrive;
using Xunit;
using Xunit.Abstractions;

namespace Tedd.Defrag.Tests;

/// <summary>
/// Randomized multi-seed soak tests and adversarial edge-case tests against <see cref="FakeDrive.FakeDrive"/>.
/// Exercises idempotency, multi-stage pipelines, NTFS alternate data streams, Swiss-cheese + barriers + locked blockers,
/// tight concurrent failure races, and strict work-to-restart ratios.
/// </summary>
public sealed class FakeDriveStressAndAdversarialTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.FilesOnly)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void SecondRunAfterCompletedDefragPerformsZeroRedundantMoves(Operation operation)
    {
        var drive = new FakeDriveBuilder(10_000)
            .PopulateFragmentedFiles(100, seed: 2101, minClusters: 3, maxClusters: 14, minFragments: 2, maxFragments: 5, fragmentedFraction: 0.9, startLcn: 2_000)
            .Build();

        var first = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));
        Assert.Equal(JobState.Completed, first.Report.State);
        Assert.True(first.Telemetry.MoveSuccesses > 0);

        int attemptsAfterFirst = first.Telemetry.MoveAttempts;
        var second = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));

        Assert.Equal(JobState.Completed, second.Report.State);
        Assert.Equal(attemptsAfterFirst, second.Telemetry.MoveAttempts);
        Assert.Equal(0, second.Report.BytesMoved);
        Assert.Equal(0, second.Report.PlannedMoves);
    }

    [Fact]
    public void FullMultiStageMaintenancePipelinePreservesIntegrityAcrossOperations()
    {
        var drive = new FakeDriveBuilder(16_000, mftZone: new ClusterRange(200, 80))
            .WithMft([new Extent(0, 200, 12), new Extent(12, 600, 6), new Extent(18, 900, 6)])
            .WithDirectoryIndex(@"V:\Projects", [new Extent(0, 700, 4), new Extent(4, 1_100, 4)])
            .PopulateFragmentedFiles(120, seed: 2201, minClusters: 3, maxClusters: 16, minFragments: 2, maxFragments: 5, fragmentedFraction: 0.9, startLcn: 1_500)
            .Build();

        // 1. Analyze
        var analyze = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.Analyze));
        Assert.Equal(JobState.Completed, analyze.Report.State);
        Assert.Equal(0, analyze.Telemetry.MoveAttempts);
        Assert.Equal(3, analyze.Report.MftExtents);
        Assert.Equal(1, analyze.Report.FragmentedDirectoryIndexes);

        // 2. OptimizeMft
        var mft = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.OptimizeMft));
        Assert.Equal(JobState.Completed, mft.Report.State);
        Assert.Equal(1, mft.After.FragmentedMftExtents);

        // 3. DirectoryIndexes
        var dirs = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.DirectoryIndexes));
        Assert.Equal(JobState.Completed, dirs.Report.State);
        Assert.Equal(0, dirs.After.FragmentedDirectoryIndexes);

        // 4. MinimumWrite
        var minWrite = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 16));
        Assert.Equal(JobState.Completed, minWrite.Report.State);
        Assert.Equal(0, minWrite.After.FragmentedMovableDataFiles);

        // 5. PackAndDefrag
        var packDefrag = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.PackAndDefrag, queueDepth: 16));
        Assert.Equal(JobState.Completed, packDefrag.Report.State);
        Assert.Equal(0, packDefrag.After.FragmentedMovableDataFiles);

        // 6. Alphabetical
        var alpha = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.Alphabetical, queueDepth: 16));
        Assert.Equal(JobState.Completed, alpha.Report.State);
        Assert.Equal(0, alpha.After.FragmentedMovableDataFiles);
        Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path)));

        // 7. PrepareShrink
        long shrinkBoundary = Math.Max(400, alpha.After.HighestMovableDataEndCluster - 500);
        // Move a fresh fragmented file above the shrink boundary so shrink has real work.
        drive.AddFile(999_001, @"V:\Shrink\tail.bin", [new Extent(0, 12_000, 10), new Extent(10, 14_000, 10)]);
        var shrink = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.PrepareShrink, queueDepth: 16) with
        {
            ShrinkBoundaryBytes = 10_000L * drive.BytesPerCluster
        });
        Assert.Equal(JobState.Completed, shrink.Report.State);
        Assert.Equal(0, drive.CountMovableClustersAbove(10_000));
    }

    [Fact]
    public void NtfsAlternateDataStreamsDefragmentAndPropagateFileIdBlockingCleanly()
    {
        var drive = new FakeDriveBuilder(4_000)
            // Healthy file with fragmented default stream AND fragmented named ADS
            .WithFile(@"Docs\healthy.bin", [new Extent(0, 500, 3), new Extent(3, 520, 3)], explicitFileId: 100)
            .WithFile(@"Docs\healthy.bin", [new Extent(0, 600, 2), new Extent(2, 620, 2)], streamName: ":extra:$DATA", explicitFileId: 100)
            // Locked file with default stream AND named ADS (both share FileId 101)
            .WithFile(@"Docs\locked.bin", [new Extent(0, 700, 3), new Extent(3, 720, 3)], failurePolicy: FakeFileFailurePolicy.AccessDenied, explicitFileId: 101)
            .WithFile(@"Docs\locked.bin", [new Extent(0, 800, 2), new Extent(2, 820, 2)], streamName: ":extra:$DATA", failurePolicy: FakeFileFailurePolicy.AccessDenied, explicitFileId: 101)
            .PopulateFragmentedFiles(30, seed: 2301, minClusters: 2, maxClusters: 8, fragmentedFraction: 1.0, startLcn: 1_000)
            .Build();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 16));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        // Both streams of FileId 100 must be defragmented to 1 extent each!
        foreach (var healthyStream in drive.Files.Where(f => f.FileId == 100))
            Assert.Single(healthyStream.Extents);
        // FileId 101 must fail at most once per FileId (blocking stops all streams of that FileId).
        Assert.Equal(1, result.Report.FailedMoves);
        // All other healthy files must be defragmented.
        Assert.Equal(0, drive.Files.Count(f => f.IsOrdinaryMovableData && f.FileId != 101 && f.Extents.Count > 1));
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.FilesOnly, 16)]
    public void SwissCheeseWithBarriersAndLockedBlockersStillDefragmentsHealthyFiles(Operation operation, int queueDepth)
    {
        // Stress-tests RelocationPlanningState neighbor gap-coalescing with both unowned barriers AND locked blockers!
        var drive = new FakeDriveBuilder(5_000)
            .WithBarrier(500, 2)
            .WithBarrier(1_200, 3)
            .WithBarrier(2_400, 2)
            .WithBarrier(3_500, 4)
            .PopulateSwissCheeseVolume(
                fragmentedFileCount: 14,
                fragmentedFileClusters: 20,
                fragmentedFilePieces: 5,
                contiguousBlockerClusters: 12,
                freeGapClusters: 3,
                seed: 2401)
            .ApplyFailurePolicyToFiles(6, FakeFileFailurePolicy.AccessDenied, seed: 2402)
            .Build();

        Assert.True(drive.GetMetrics().LargestContiguousFreeRun < 20);
        var lockedIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth));
        output.WriteLine($"SwissCheese+Barriers+Locked {operation} (depth={queueDepth}): frag {result.Before.FragmentedMovableDataFiles} -> {result.After.FragmentedMovableDataFiles}, " +
            $"moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}, refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.True(result.Report.State is JobState.Completed or JobState.Partial);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.MoveSuccesses > 0, "Should defragment healthy files despite barriers and locked blockers.");
        Assert.True(result.Telemetry.BitmapRefreshCount <= 3);
        Assert.True(result.ReplanCount <= 3);

        int healthyFragAfter = drive.Files.Count(f => f.IsOrdinaryMovableData && !lockedIds.Contains(f.FileId) && f.Extents.Count > 1);
        Assert.Equal(0, healthyFragAfter);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void WorkToRestartRatioRemainsHighUnderHeavyMixedFailures(Operation operation)
    {
        // 500 fragmented files: 30 AccessDenied + 12 AllocationInvalidParameter (crosses 8-error refresh threshold once).
        // Must complete all 458 healthy files while restarting <= 3 times (ratio >= 150 successes per restart!).
        var drive = new FakeDriveBuilder(45_000)
            .PopulateFragmentedFiles(500, seed: 2501, minClusters: 3, maxClusters: 14, minFragments: 2, maxFragments: 5, fragmentedFraction: 1.0, startLcn: 18_000)
            .ApplyFailurePolicyToFiles(30, FakeFileFailurePolicy.AccessDenied, seed: 2502)
            .ApplyFailurePolicyToFiles(12, FakeFileFailurePolicy.AllocationInvalidParameter, seed: 2503)
            .Build();

        var failingIds = drive.Files.Where(f => f.FailurePolicy != FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));

        int restarts = Math.Max(result.Telemetry.BitmapRefreshCount, result.ReplanCount);
        double ratio = (double)result.Telemetry.MoveSuccesses / Math.Max(1, restarts);
        output.WriteLine($"{operation}: successes={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}, " +
            $"refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}, work/restart={ratio:F1}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(42, result.Report.FailedMoves);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 3, $"Too many bitmap refreshes: {result.Telemetry.BitmapRefreshCount}");
        Assert.True(result.ReplanCount <= 3, $"Too many replans: {result.ReplanCount}");
        Assert.True(ratio >= 150, $"Restarting too frequently relative to work done: {result.Telemetry.MoveSuccesses} moves vs {restarts} restarts.");

        if (operation != Operation.Pack)
        {
            int healthyFrag = drive.Files.Count(f => f.IsOrdinaryMovableData && !failingIds.Contains(f.FileId) && f.Extents.Count > 1);
            Assert.Equal(0, healthyFrag);
        }
    }

    [Theory]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void HeavyConcurrentFailuresOnTightDriveWithLatencyConvergeWithoutCorruption(Operation operation)
    {
        // Tight drive (90% full) + 25% failing files + real jittered latency + queue depth 16:
        // Directly exercises MoveAborted, Gap(from, to), retired goals, and concurrent in-flight completions.
        var drive = new FakeDriveBuilder(1_800)
            .PopulateNearlyFullDrive(fillRatio: 0.90, barrierDensity: 0.03, minFileClusters: 2, maxFileClusters: 8, seed: 2601)
            .ApplyFailurePolicyToFiles(20, FakeFileFailurePolicy.AccessDenied, seed: 2602)
            .ApplyFailurePolicyToFiles(20, FakeFileFailurePolicy.PreflightLocked, seed: 2603)
            .ApplyFailurePolicyToFiles(8, FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow, seed: 2604)
            .Build();

        drive.SimulatedMoveLatencyMs = 1;
        drive.SimulatedLatencyJitterMs = 4;

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16), timeout: TimeSpan.FromSeconds(25));
        output.WriteLine($"Tight concurrent chaos {operation}: peakConcurrent={result.Telemetry.PeakConcurrentMoves}, " +
            $"moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}, refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(0, result.Telemetry.ConcurrentSameFileViolations);
        Assert.Equal(0, result.Telemetry.ConcurrentDestinationOverlapViolations);
        Assert.True(result.Telemetry.MoveSuccesses > 100);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 4);
        Assert.True(result.ReplanCount <= 5);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void RandomizedPropertySoakAcrossOperationsDepthsFileSystemsAndChaos(int seed)
    {
        var rng = new Random(seed * 7919);
        Operation[] ops = [Operation.MinimumWrite, Operation.FilesOnly, Operation.Pack, Operation.PackAndDefrag, Operation.Alphabetical, Operation.Size, Operation.PrepareShrink];
        int[] depths = [1, 4, 16, 32];
        string[] fileSystems = ["NTFS", "NTFS", "FAT32", "ReFS"];

        Operation op = ops[seed % ops.Length];
        int depth = depths[rng.Next(depths.Length)];
        string fs = fileSystems[rng.Next(fileSystems.Length)];
        bool verify = rng.Next(2) == 0;
        long totalClusters = 4_000 + rng.Next(0, 4_000);
        var mftZone = fs == "NTFS" ? new ClusterRange(200, 60) : default;

        var builder = new FakeDriveBuilder(totalClusters, fileSystem: fs, mftZone: mftZone)
            .WithRandomBarriers(seed + 100, density: rng.NextDouble() * 0.02, minLcn: 300)
            .PopulateFragmentedFiles(
                fileCount: 70 + rng.Next(0, 60),
                seed: seed + 200,
                minClusters: 2,
                maxClusters: 14,
                minFragments: 2,
                maxFragments: 5,
                fragmentedFraction: 0.85,
                startLcn: 300,
                gapMin: 1,
                gapMax: 6);

        int accessFails = rng.Next(0, 12);
        int preflightFails = rng.Next(0, 12);
        int ambiguousFails = rng.Next(0, 4);
        builder
            .ApplyFailurePolicyToFiles(accessFails, FakeFileFailurePolicy.AccessDenied, seed + 300, fragmentedOnly: op is Operation.MinimumWrite or Operation.FilesOnly)
            .ApplyFailurePolicyToFiles(preflightFails, FakeFileFailurePolicy.PreflightLocked, seed + 400, fragmentedOnly: op is Operation.MinimumWrite or Operation.FilesOnly)
            .ApplyFailurePolicyToFiles(ambiguousFails, FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow, seed + 500, fragmentedOnly: op is Operation.MinimumWrite or Operation.FilesOnly);

        var drive = builder.Build();
        if (fs != "NTFS") drive.RescanFileIdOffset = (ulong)(seed * 10_000);

        var request = FakeDriveRunner.CreateRequest(op, queueDepth: depth, verifyMoves: verify);
        if (op == Operation.PrepareShrink)
            request = request with { ShrinkBoundaryBytes = (totalClusters / 2) * drive.BytesPerCluster };

        var result = FakeDriveRunner.Run(drive, request, timeout: TimeSpan.FromSeconds(20));

        output.WriteLine($"Soak seed={seed} ({fs}, {op}, depth={depth}, verify={verify}): " +
            $"frag {result.Before.FragmentedMovableDataFiles}->{result.After.FragmentedMovableDataFiles}, " +
            $"moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}, refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.True(result.Report.State is JobState.Completed or JobState.Partial);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(0, result.Telemetry.MftZoneViolations);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 3, $"Seed {seed}: excessive bitmap refreshes ({result.Telemetry.BitmapRefreshCount})");
        Assert.True(result.ReplanCount <= 3, $"Seed {seed}: excessive replans ({result.ReplanCount})");

        // Verify measurable progress whenever eligible work existed
        var healthyIds = drive.Files.Where(f => f.IsOrdinaryMovableData && f.FailurePolicy == FakeFileFailurePolicy.None).Select(f => f.FileId).ToHashSet();
        if (op is Operation.MinimumWrite or Operation.FilesOnly or Operation.PackAndDefrag or Operation.Alphabetical or Operation.Size)
        {
            int healthyFragAfter = drive.Files.Count(f => healthyIds.Contains(f.FileId) && f.Extents.Count > 1);
            Assert.True(healthyFragAfter <= 2, $"Seed {seed} ({op}): {healthyFragAfter} healthy files still fragmented.");
        }
        else if (op == Operation.PrepareShrink)
        {
            long remaining = drive.CountMovableClustersAbove(totalClusters / 2, f => healthyIds.Contains(f.FileId));
            Assert.Equal(0, remaining);
        }
    }
}
