using Tedd.Defrag.Core;
using Tedd.Defrag.Tests.FakeDrive;
using Xunit;
using Xunit.Abstractions;

namespace Tedd.Defrag.Tests;

/// <summary>
/// Concurrency, liveness ("getting stuck" / hangs / livelocks), and live-OS-chaos tests
/// against <see cref="FakeDrive.FakeDrive"/>.
/// </summary>
public sealed class FakeDriveConcurrencyAndChaosTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 16)]
    [InlineData(Operation.PrepareShrink, 16)]
    [InlineData(Operation.MinimumWrite, 32)]
    public void JitteredConcurrentIoExecutesInParallelWithoutRacesOrStalls(Operation operation, int queueDepth)
    {
        var drive = new FakeDriveBuilder(16_000)
            .PopulateFragmentedFiles(120, seed: 1201, minClusters: 2, maxClusters: 12, minFragments: 2, maxFragments: 5, startLcn: 6_000)
            .ApplyFailurePolicyToFiles(8, FakeFileFailurePolicy.AccessDenied, seed: 1202)
            .ApplyFailurePolicyToFiles(6, FakeFileFailurePolicy.PreflightLocked, seed: 1203)
            .Build();

        // Real jittered latency so concurrent worker threads genuinely overlap and complete out-of-order!
        drive.SimulatedMoveLatencyMs = 2;
        drive.SimulatedLatencyJitterMs = 6;

        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth);
        if (operation == Operation.PrepareShrink)
            request = request with { ShrinkBoundaryBytes = 5_500L * drive.BytesPerCluster };

        var result = FakeDriveRunner.Run(drive, request, timeout: TimeSpan.FromSeconds(20));
        output.WriteLine($"{operation} (depth={queueDepth}): peakConcurrent={result.Telemetry.PeakConcurrentMoves}, " +
            $"moves={result.Telemetry.MoveSuccesses}, refreshes={result.Telemetry.BitmapRefreshCount}, elapsed={result.Elapsed.TotalMilliseconds:F0}ms");

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.True(result.Telemetry.PeakConcurrentMoves > 1, "Streaming queue depth > 1 must achieve actual concurrent I/O.");
        Assert.Equal(0, result.Telemetry.ConcurrentSameFileViolations);
        Assert.Equal(0, result.Telemetry.ConcurrentDestinationOverlapViolations);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 2);

        if (operation == Operation.PrepareShrink)
        {
            Assert.Equal(0, drive.CountMovableClustersAbove(5_500, f => f.FailurePolicy == FakeFileFailurePolicy.None));
        }
        else if (operation != Operation.Pack)
        {
            Assert.Equal(0, drive.Files.Count(f => f.IsOrdinaryMovableData && f.FailurePolicy == FakeFileFailurePolicy.None && f.Extents.Count > 1));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void TightCyclicPermutationWithSingleFreeClusterNeverGetsStuck(int queueDepth)
    {
        // 60 files occupying [0..60) in reversed/shuffled order with ONLY 1 free cluster at LCN 60!
        const int count = 60;
        var random = new Random(1337);
        int[] positions = Enumerable.Range(0, count).OrderBy(_ => random.Next()).ToArray();

        var builder = new FakeDriveBuilder(count + 1);
        for (int i = 0; i < count; i++)
            builder.WithFile($"Cycle\\file-{i:000}.bin", [new Extent(0, positions[i], 1)]);

        var drive = builder.Build();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.Alphabetical, queueDepth: queueDepth), timeout: TimeSpan.FromSeconds(15));

        Assert.Equal(JobState.Completed, result.Report.State);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path)));
        Assert.True(result.Telemetry.MoveSuccesses <= count * 3, $"Too many moves for {count}-file cycle: {result.Telemetry.MoveSuccesses}");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 8)]
    [InlineData(false, 1)]
    [InlineData(false, 8)]
    public void SelfOverlappingFileShiftDownAndShiftUpConvergeWithoutStalling(bool shiftDown, int queueDepth)
    {
        var builder = new FakeDriveBuilder(300);
        if (shiftDown)
        {
            // Single large file at [1..251) shifting down to [0..250) with only 1 free cluster at 0!
            builder.WithFile("Shift\\a.bin", [new Extent(0, 1, 250)]);
            builder.WithBarrier(251, 49);
        }
        else
        {
            // File A wants [0..20) (currently at [270..290)); File B at [10..260) shifts UP to [20..270) with tight free space!
            builder.WithFile("Shift\\a.bin", [new Extent(0, 270, 20)]);
            builder.WithFile("Shift\\b.bin", [new Extent(0, 10, 250)]);
        }

        var drive = builder.Build();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.Alphabetical, queueDepth: queueDepth), timeout: TimeSpan.FromSeconds(15));

        Assert.Equal(JobState.Completed, result.Report.State);
        Assert.Equal(0, result.After.FragmentedMovableDataFiles);
        Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path)));
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, FakeFileFailurePolicy.AccessDenied)]
    [InlineData(Operation.Pack, FakeFileFailurePolicy.AccessDenied)]
    [InlineData(Operation.PackAndDefrag, FakeFileFailurePolicy.AccessDenied)]
    [InlineData(Operation.Alphabetical, FakeFileFailurePolicy.PreflightLocked)]
    [InlineData(Operation.PackAndDefrag, FakeFileFailurePolicy.AllocationInvalidParameter)]
    public void AllFilesLockedTerminatesCleanlyWithoutInfiniteRetries(Operation operation, FakeFileFailurePolicy policy)
    {
        var drive = new FakeDriveBuilder(4_000)
            .PopulateFragmentedFiles(40, seed: 1401, minClusters: 2, maxClusters: 8, minFragments: 2, maxFragments: 4, fragmentedFraction: 1.0, startLcn: 1_000)
            .ApplyFailurePolicyToFiles(40, policy, seed: 1402)
            .Build();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16), timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(0, result.Telemetry.MoveSuccesses);
        Assert.Equal(40, result.Report.FailedMoves);
        Assert.Equal(40, result.Telemetry.MoveAttempts);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 8);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void CompletelyFullDriveWithZeroFreeClustersTerminatesImmediately(Operation operation)
    {
        var builder = new FakeDriveBuilder(100);
        // Fill all 100 clusters with interleaved fragments, 0 free clusters!
        for (int i = 0; i < 20; i++)
            builder.WithFile($"Full\\file-{19 - i:00}.bin", [new Extent(0, i * 2, 2), new Extent(2, 40 + i * 3, 3)]);

        var drive = builder.Build();
        Assert.Equal(0, drive.GetMetrics().FreeClusters);

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16), timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.Telemetry.MoveAttempts);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.True(result.Report.State is JobState.Partial or JobState.Completed);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void LiveExternalOsAllocationsMidDefragRecoverWithoutCorruptionOrInfiniteLoop(Operation operation)
    {
        var drive = new FakeDriveBuilder(16_000)
            .PopulateFragmentedFiles(120, seed: 1501, minClusters: 3, maxClusters: 12, minFragments: 2, maxFragments: 4, startLcn: 5_000)
            .Build();

        int externalWaves = 0;
        drive.OnAfterMoveAttempt = (d, attempt) =>
        {
            // Simulate another OS process stealing 60 free clusters at low LCNs on attempts 15 and 45!
            if (attempt == 15 && Interlocked.CompareExchange(ref externalWaves, 1, 0) == 0)
                d.AllocateNextFreeExternalClusters(60, fromLcn: 0);
            else if (attempt == 45 && Interlocked.CompareExchange(ref externalWaves, 2, 1) == 1)
                d.AllocateNextFreeExternalClusters(60, fromLcn: 100);
        };

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16), timeout: TimeSpan.FromSeconds(20));
        output.WriteLine($"{operation} under live OS allocations: successes={result.Telemetry.MoveSuccesses}, " +
            $"liveCollisions={result.Telemetry.LiveDestinationCollisions}, refreshes={result.Telemetry.BitmapRefreshCount}, replans={result.ReplanCount}");

        Assert.True(result.Report.State is JobState.Completed or JobState.Partial);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.MoveSuccesses >= 80, $"Expected most files to succeed despite live OS writes, got {result.Telemetry.MoveSuccesses}.");
        Assert.True(result.Telemetry.BitmapRefreshCount <= 6, $"Excessive bitmap refreshes under live OS writes: {result.Telemetry.BitmapRefreshCount}.");
    }

    [Fact]
    public void LiveExternalDeletesAndExtentMutationsMidDefragDoNotBreakRemainingWork()
    {
        var drive = new FakeDriveBuilder(12_000)
            .PopulateFragmentedFiles(100, seed: 1601, minClusters: 3, maxClusters: 10, minFragments: 2, maxFragments: 4, startLcn: 4_000)
            .Build();

        var toDelete = drive.Files.Where(f => f.IsOrdinaryMovableData).Skip(50).Take(5).Select(f => f.FileId).ToArray();
        var toMutate = drive.Files.Where(f => f.IsOrdinaryMovableData).Skip(60).Take(5).Select(f => f.FileId).ToArray();
        var affected = toDelete.Concat(toMutate).ToHashSet();

        int triggered = 0;
        drive.OnAfterMoveAttempt = (d, attempt) =>
        {
            if (attempt >= 10 && Interlocked.CompareExchange(ref triggered, 1, 0) == 0)
            {
                foreach (ulong id in toDelete) d.DeleteExternalFile(id);
                foreach (ulong id in toMutate) d.RelocateFileExternally(id);
            }
        };

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 8), timeout: TimeSpan.FromSeconds(15));

        Assert.True(result.Report.State is JobState.Completed or JobState.Partial);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.BitmapRefreshCount <= 2, $"Excessive bitmap refreshes: {result.Telemetry.BitmapRefreshCount}");

        int untouchedStillFrag = drive.Files.Count(f => !f.Deleted && f.IsOrdinaryMovableData && !affected.Contains(f.FileId) && f.Extents.Count > 1);
        Assert.True(untouchedStillFrag <= result.Telemetry.LiveDestinationCollisions,
            $"Unexpected untouched fragmented files: {untouchedStillFrag} > live collisions {result.Telemetry.LiveDestinationCollisions}.");
    }

    [Fact]
    public void PauseAndResumeCompletesFullDefragWithIntegrity()
    {
        var drive = new FakeDriveBuilder(8_000)
            .PopulateFragmentedFiles(60, seed: 1701, minClusters: 3, maxClusters: 10, minFragments: 2, maxFragments: 4, startLcn: 2_000)
            .Build();
        drive.SimulatedMoveLatencyMs = 2;

        bool sawPaused = false;
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 4),
            timeout: TimeSpan.FromSeconds(20),
            configureStore: (store, request) =>
            {
                int pausedOnce = 0;
                drive.OnAfterMoveAttempt = (d, attempt) =>
                {
                    if (attempt >= 10 && Interlocked.CompareExchange(ref pausedOnce, 1, 0) == 0)
                    {
                        store.Control(request.Id, "pause");
                        _ = Task.Run(async () =>
                        {
                            for (int i = 0; i < 40; i++)
                            {
                                await Task.Delay(50);
                                if (store.ReadSnapshot(request.Id)?.State == JobState.Paused)
                                {
                                    sawPaused = true;
                                    break;
                                }
                            }
                            store.Control(request.Id, "resume");
                        });
                    }
                };
            });

        Assert.True(sawPaused, "Job should have entered JobState.Paused before resuming.");
        Assert.Equal(JobState.Completed, result.Report.State);
        Assert.Equal(0, result.After.FragmentedMovableDataFiles);
    }

    [Fact]
    public void CancellationDuringStreamingDefragStopsPromptlyAndPreservesIntegrity()
    {
        var drive = new FakeDriveBuilder(12_000)
            .PopulateFragmentedFiles(150, seed: 1801, minClusters: 3, maxClusters: 10, minFragments: 2, maxFragments: 4, startLcn: 4_000)
            .Build();
        drive.SimulatedMoveLatencyMs = 2;

        using var cts = new CancellationTokenSource();
        drive.OnAfterMoveAttempt = (_, attempt) =>
        {
            if (attempt >= 25) cts.Cancel();
        };

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.PackAndDefrag, queueDepth: 16),
            timeout: TimeSpan.FromSeconds(15), externalToken: cts.Token);

        Assert.Equal(JobState.Cancelled, result.Report.State);
        Assert.True(result.Telemetry.MoveSuccesses > 0);
        Assert.True(result.Telemetry.MoveAttempts < 120, $"Cancellation did not stop promptly (attempted {result.Telemetry.MoveAttempts} moves).");
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 16)]
    public void MaxMoveBytesBudgetIsStrictlyHonoredAcrossOperations(Operation operation, int queueDepth)
    {
        var drive = new FakeDriveBuilder(12_000)
            .PopulateFragmentedFiles(120, seed: 1901, minClusters: 4, maxClusters: 12, minFragments: 2, maxFragments: 4, startLcn: 4_000)
            .Build();

        long budgetBytes = 100L * drive.BytesPerCluster;
        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth) with { MaxMoveBytes = budgetBytes };

        var result = FakeDriveRunner.Run(drive, request);

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.True(result.Report.BytesMoved > 0, $"{operation} did not make progress within budget.");
        Assert.True(result.Report.BytesMoved <= budgetBytes,
            $"{operation} exceeded MaxMoveBytes budget: moved {result.Report.BytesMoved} > {budgetBytes}.");
        Assert.Equal(result.Telemetry.ClustersMoved * drive.BytesPerCluster, result.Report.BytesMoved);
    }
}
