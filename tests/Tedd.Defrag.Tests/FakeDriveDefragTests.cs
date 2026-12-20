using Tedd.Defrag.Core;
using Tedd.Defrag.Tests.FakeDrive;
using Xunit;

namespace Tedd.Defrag.Tests;

/// <summary>
/// End-to-end tests plugging <see cref="FakeDrive.FakeDrive"/> into <see cref="Tedd.Defrag.Engine.JobExecutor"/>
/// to verify that every defragmentation operation starts, executes to completion without giving up early,
/// achieves the expected on-disk layout, and preserves 100% cluster-level data integrity.
/// </summary>
public sealed class FakeDriveDefragTests
{
    [Theory]
    [InlineData(Operation.MinimumWrite, 1, true)]
    [InlineData(Operation.MinimumWrite, 16, true)]
    [InlineData(Operation.MinimumWrite, 32, false)]
    [InlineData(Operation.FilesOnly, 1, true)]
    [InlineData(Operation.FilesOnly, 16, true)]
    [InlineData(Operation.Pack, 1, true)]
    [InlineData(Operation.Pack, 16, true)]
    [InlineData(Operation.Pack, 32, false)]
    [InlineData(Operation.PackAndDefrag, 1, true)]
    [InlineData(Operation.PackAndDefrag, 16, true)]
    [InlineData(Operation.PackAndDefrag, 32, false)]
    [InlineData(Operation.Alphabetical, 1, true)]
    [InlineData(Operation.Alphabetical, 16, true)]
    [InlineData(Operation.Size, 16, true)]
    [InlineData(Operation.Created, 16, true)]
    [InlineData(Operation.Modified, 16, true)]
    [InlineData(Operation.Extension, 16, true)]
    [InlineData(Operation.DirectoryLocality, 1, true)]
    [InlineData(Operation.PrepareShrink, 1, true)]
    [InlineData(Operation.PrepareShrink, 16, true)]
    public void EveryOperationStartsCompletesAndAchievesTargetLayout(Operation operation, int queueDepth, bool verifyMoves)
    {
        const long totalClusters = 20_000;
        const long shrinkBoundary = 3_000;
        var drive = new FakeDriveBuilder(totalClusters, mftZone: new ClusterRange(500, 100))
            .WithMft([new Extent(0, 500, 20)])
            .PopulateFragmentedFiles(
                fileCount: 160,
                seed: 101,
                minClusters: 3,
                maxClusters: 24,
                minFragments: 2,
                maxFragments: 6,
                fragmentedFraction: 0.85,
                startLcn: 1_000,
                gapMin: 2,
                gapMax: 15)
            .Build();

        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth, verifyMoves: verifyMoves);
        if (operation == Operation.PrepareShrink)
        {
            Assert.True(drive.CountMovableClustersAbove(shrinkBoundary) > 0, "Fixture must have movable clusters above shrink boundary.");
            request = request with { ShrinkBoundaryBytes = shrinkBoundary * drive.BytesPerCluster };
        }

        var result = FakeDriveRunner.Run(drive, request);

        // Must start, complete cleanly, never refresh bitmap or collide, and perform exactly 2 scans (initial + reconcile).
        Assert.Equal(JobState.Completed, result.Report.State);
        Assert.True(result.Telemetry.MoveAttempts > 0, $"{operation} did not start moving files.");
        Assert.Equal(result.Telemetry.MoveAttempts, result.Telemetry.MoveSuccesses);
        Assert.Equal(0, result.Report.FailedMoves);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(0, result.Telemetry.MftZoneViolations);
        Assert.Equal(1.0, result.Report.TotalProgress);
        Assert.Equal(result.Before.AllocatedClusters, result.After.AllocatedClusters);

        switch (operation)
        {
            case Operation.MinimumWrite:
            case Operation.FilesOnly:
                Assert.True(result.Before.FragmentedMovableDataFiles > 50);
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                break;

            case Operation.Pack:
                Assert.True(result.After.HighestMovableDataEndCluster < result.Before.HighestMovableDataEndCluster,
                    $"Pack did not compact tail: before={result.Before.HighestMovableDataEndCluster}, after={result.After.HighestMovableDataEndCluster}");
                Assert.True(result.After.FreeClustersBelowHighestMovableData <= 100,
                    $"Pack left {result.After.FreeClustersBelowHighestMovableData} free clusters below packed end (only MFT zone 100 should remain).");
                break;

            case Operation.PackAndDefrag:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.True(result.After.HighestMovableDataEndCluster < result.Before.HighestMovableDataEndCluster);
                Assert.True(result.After.FreeClustersBelowHighestMovableData <= 150,
                    $"PackAndDefrag left {result.After.FreeClustersBelowHighestMovableData} free clusters below packed end.");
                break;

            case Operation.Alphabetical:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path)));
                break;

            case Operation.Size:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => a.Size.CompareTo(b.Size)));
                break;

            case Operation.Created:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => a.CreatedUtcTicks.CompareTo(b.CreatedUtcTicks)));
                break;

            case Operation.Modified:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => a.ModifiedUtcTicks.CompareTo(b.ModifiedUtcTicks)));
                break;

            case Operation.Extension:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) =>
                {
                    int c = StringComparer.OrdinalIgnoreCase.Compare(Path.GetExtension(a.Path), Path.GetExtension(b.Path));
                    return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                }));
                break;

            case Operation.DirectoryLocality:
                Assert.Equal(0, result.After.FragmentedMovableDataFiles);
                Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) =>
                {
                    int c = StringComparer.OrdinalIgnoreCase.Compare(Path.GetDirectoryName(a.Path) ?? "", Path.GetDirectoryName(b.Path) ?? "");
                    return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                }));
                break;

            case Operation.PrepareShrink:
                Assert.True(drive.CountMovableClustersAbove(shrinkBoundary) == 0,
                    $"PrepareShrink left {drive.CountMovableClustersAbove(shrinkBoundary)} movable clusters above boundary {shrinkBoundary}.");
                break;
        }
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void MixedImmovableFilesStayUntouchedWhileAllMovableFilesFinish(Operation operation)
    {
        var drive = new FakeDriveBuilder(12_000, mftZone: new ClusterRange(500, 100))
            .WithMft([new Extent(0, 500, 20)])
            .AddMixedImmovableFiles(seed: 11)
            .PopulateFragmentedFiles(80, seed: 109, minClusters: 3, maxClusters: 16, minFragments: 2, maxFragments: 5, fragmentedFraction: 1.0, startLcn: 1_000)
            .Build();

        var immovableBefore = drive.Files
            .Where(f => !f.IsOrdinaryMovableData)
            .ToDictionary(f => f.EntryKey, f => f.Extents.ToArray());

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.True(result.Report.FilesBlocked > 0);
        Assert.Equal(0, result.Report.FailedMoves);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.Equal(0, result.Telemetry.MftZoneViolations);

        // Every immovable file must remain at its exact original extents.
        foreach (var file in drive.Files.Where(f => immovableBefore.ContainsKey(f.EntryKey)))
            Assert.Equal(immovableBefore[file.EntryKey], file.Extents.ToArray());

        if (operation != Operation.Pack)
            Assert.Equal(0, result.After.FragmentedMovableDataFiles);
    }

    [Fact]
    public void OptimizeMftAndDirectoryIndexesDefragmentMetadataAndClearBlockers()
    {
        var drive = new FakeDriveBuilder(2_000)
            .WithMft([new Extent(0, 100, 8), new Extent(8, 300, 4), new Extent(12, 600, 4)])
            .WithDirectoryIndex(@"V:\Projects", [new Extent(0, 400, 3), new Extent(3, 700, 3)])
            .WithDirectoryIndex(@"V:\Media", [new Extent(0, 500, 2), new Extent(2, 800, 2)])
            // Place ordinary blocker right after MFT's first extent to verify metadata blocker relocation.
            .WithFile("Data\\blocker.bin", [new Extent(0, 108, 12)])
            .WithFile("Data\\ordinary-frag.bin", [new Extent(0, 900, 3), new Extent(3, 950, 3)])
            .Build();

        var mftResult = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.OptimizeMft, queueDepth: 16));
        Assert.Equal(JobState.Completed, mftResult.Report.State);
        Assert.Equal(1, mftResult.After.FragmentedMftExtents);
        // Unrelated fragmented data file stays untouched.
        Assert.Equal(1, mftResult.After.FragmentedMovableDataFiles);

        var dirResult = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.DirectoryIndexes, queueDepth: 16));
        Assert.Equal(JobState.Completed, dirResult.Report.State);
        Assert.Equal(0, dirResult.After.FragmentedDirectoryIndexes);
        Assert.Equal(1, dirResult.After.FragmentedMovableDataFiles);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.FilesOnly, 1)]
    [InlineData(Operation.FilesOnly, 16)]
    public void SwissCheeseFreeSpaceTriggersBlockerRelocationAndEliminatesAllFragmentation(Operation operation, int queueDepth)
    {
        // Free gaps are 4 clusters wide, while fragmented files are 24 clusters (6 pieces of 4).
        // Zero whole-file free ranges exist anywhere, forcing RelocationPlanningState fallback!
        var drive = new FakeDriveBuilder(4_000)
            .PopulateSwissCheeseVolume(
                fragmentedFileCount: 15,
                fragmentedFileClusters: 24,
                fragmentedFilePieces: 6,
                contiguousBlockerClusters: 16,
                freeGapClusters: 4,
                seed: 77)
            .Build();

        Assert.True(drive.GetMetrics().LargestContiguousFreeRun < 24,
            "Fixture must not contain a contiguous free run large enough for a fragmented file.");

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth));

        Assert.True(result.Report.State == JobState.Completed,
            $"SwissCheese {operation} (depth={queueDepth}) returned {result.Report.State}: msg='{result.Report.Message}', " +
            $"fragBefore={result.Before.FragmentedMovableDataFiles}, fragAfter={result.After.FragmentedMovableDataFiles}, " +
            $"filesBlocked={result.Report.FilesBlocked}, moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}");
        Assert.Equal(0, result.After.FragmentedMovableDataFiles);
        Assert.Equal(0, result.Report.FailedMoves);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        Assert.True(result.Telemetry.MoveSuccesses > 0);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.FilesOnly, 16)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 16)]
    [InlineData(Operation.MinimumWrite, 1)]
    public void LargeMultiChunkAndHighFragmentCountFilesStartAndComplete(Operation operation, int queueDepth)
    {
        // Chunk size is 16 MiB = 4096 clusters at 4 KiB/cluster.
        // Build a 10,000-cluster (> 2 chunks) fragmented file AND a 420-extent file (> streamingSlice 256).
        const long totalClusters = 40_000;
        var builder = new FakeDriveBuilder(totalClusters);

        // File 1: 420 single-cluster extents scattered with 1-cluster gaps (exceeds streaming slice of 256!)
        var manyExtents = Enumerable.Range(0, 420).Select(i => new Extent(i, 10_000 + i * 2, 1)).ToArray();
        builder.WithFile("Huge\\many-fragments.bin", manyExtents);

        // File 2: 3 huge chunks (3,500 + 3,500 + 3,000 = 10,000 clusters) scattered in upper half
        builder.WithFile("Huge\\multi-chunk.iso", [
            new Extent(0, 12_000, 3_500),
            new Extent(3_500, 16_000, 3_500),
            new Extent(7_000, 20_000, 3_000)
        ]);

        // Plus 40 regular fragmented files
        builder.PopulateFragmentedFiles(40, seed: 55, minClusters: 4, maxClusters: 20, minFragments: 2, maxFragments: 5, startLcn: 25_000);

        var drive = builder.Build();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth));

        Assert.True(result.Report.State == JobState.Completed,
            $"SwissCheese {operation} (depth={queueDepth}) returned {result.Report.State}: msg='{result.Report.Message}', " +
            $"fragBefore={result.Before.FragmentedMovableDataFiles}, fragAfter={result.After.FragmentedMovableDataFiles}, " +
            $"filesBlocked={result.Report.FilesBlocked}, moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}");
        Assert.Equal(0, result.Report.FailedMoves);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);
        if (operation != Operation.Pack)
            Assert.Equal(0, result.After.FragmentedMovableDataFiles);
        else
            Assert.True(result.After.FreeClustersBelowHighestMovableData == 0);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite, 1)]
    [InlineData(Operation.MinimumWrite, 16)]
    [InlineData(Operation.Pack, 1)]
    [InlineData(Operation.Pack, 16)]
    [InlineData(Operation.PackAndDefrag, 1)]
    [InlineData(Operation.PackAndDefrag, 16)]
    [InlineData(Operation.Alphabetical, 1)]
    [InlineData(Operation.Alphabetical, 16)]
    public void MultiBatchDriveWithThousandsOfFilesDoesNotStopAfterFirstWindow(Operation operation, int queueDepth)
    {
        // 2,400 fragmented files (>= 4,800 extents) ensures multiple 1024-move windows and multiple streaming refills.
        const int fileCount = 2_400;
        var builder = new FakeDriveBuilder(30_000);
        for (int i = 0; i < fileCount; i++)
        {
            long baseLcn = 12_000 + i * 6L;
            builder.WithFile($"Batch\\file-{fileCount - i:00000}.dat",
                [new Extent(0, baseLcn, 1), new Extent(1, baseLcn + 2, 1)]);
        }

        var drive = builder.Build();
        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: queueDepth));

        Assert.True(result.Report.State == JobState.Completed,
            $"SwissCheese {operation} (depth={queueDepth}) returned {result.Report.State}: msg='{result.Report.Message}', " +
            $"fragBefore={result.Before.FragmentedMovableDataFiles}, fragAfter={result.After.FragmentedMovableDataFiles}, " +
            $"filesBlocked={result.Report.FilesBlocked}, moves={result.Telemetry.MoveSuccesses}, failed={result.Report.FailedMoves}");
        Assert.Equal(0, result.Report.FailedMoves);
        Assert.Equal(0, result.Telemetry.BitmapRefreshCount);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.True(result.Telemetry.MoveSuccesses >= fileCount, $"Expected at least {fileCount} moves, got {result.Telemetry.MoveSuccesses}.");

        if (operation == Operation.Pack)
            Assert.Equal(0, result.After.FreeClustersBelowHighestMovableData);
        else
            Assert.Equal(0, result.After.FragmentedMovableDataFiles);

        if (operation == Operation.Alphabetical)
            Assert.Equal(0, drive.CountOutOfOrderMovableFiles((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path)));
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void LiveScanAnomaliesDoNotPreventStartingOrCompletingHealthyFiles(Operation operation)
    {
        var builder = new FakeDriveBuilder(4_000)
            .AddMixedImmovableFiles(seed: 3)
            .PopulateFragmentedFiles(60, seed: 303, minClusters: 2, maxClusters: 12, startLcn: 500);
        var drive = builder.Build();

        // Inject live-scan anomalies:
        // 1. A newly allocated file whose clusters appeared free (0) in the initial scan bitmap.
        var lateFile = drive.AddFile(900_001, @"V:\Live\created-during-scan.bin", [new Extent(0, 3_600, 4), new Extent(4, 3_620, 4)]);
        drive.MarkScanBitmapFreeAnomaly(3_600, 4);
        drive.MarkScanBitmapFreeAnomaly(3_620, 4);

        // 2. A stale ghost file overlapping an existing live file's extents from an earlier MFT record read.
        var existing = drive.Files.First(f => f.IsOrdinaryMovableData);
        drive.AddScanOnlyAnomalyFile(new FileLayout(900_002, @"V:\Live\stale-overlap.bin", "", StreamFlags.None,
            existing.Extents[0].Length * drive.BytesPerCluster, 0, 0, [existing.Extents[0]]));

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(operation, queueDepth: 16));

        Assert.True(result.Report.State is JobState.Completed or JobState.Partial);
        Assert.True(result.Telemetry.MoveSuccesses >= 40, $"Expected healthy files to move, only got {result.Telemetry.MoveSuccesses}.");
        Assert.Equal(0, result.Telemetry.PlannerDestinationCollisions);

        if (operation != Operation.Pack)
        {
            int healthyStillFragmented = drive.Files.Count(f =>
                f.IsOrdinaryMovableData && f.FileId != lateFile.FileId && f.FileId != existing.FileId && f.Extents.Count > 1);
            Assert.Equal(0, healthyStillFragmented);
        }
    }

    [Fact]
    public void SelectionExclusionSizeAndFragmentFiltersAreStrictlyRespected()
    {
        var drive = new FakeDriveBuilder(4_000)
            .WithFile(@"Included\match-1.bin", [new Extent(0, 500, 4), new Extent(4, 600, 4), new Extent(8, 700, 4)])
            .WithFile(@"Included\too-few-frags.bin", [new Extent(0, 800, 4), new Extent(4, 900, 4)])
            .WithFile(@"Included\too-small.bin", [new Extent(0, 1000, 1), new Extent(1, 1010, 1), new Extent(2, 1020, 1)])
            .WithFile(@"Included\excluded.tmp", [new Extent(0, 1100, 4), new Extent(4, 1200, 4), new Extent(8, 1300, 4)])
            .WithFile(@"Outside\other.bin", [new Extent(0, 1400, 4), new Extent(4, 1500, 4), new Extent(8, 1600, 4)])
            .Build();

        var request = FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 8, minimumFragments: 3) with
        {
            SelectedPaths = [new PathRule(@"V:\Included")],
            Exclusions = [new PathRule(@"*.tmp", PathRuleKind.Wildcard)],
            MinimumFileBytes = 8 * 4096
        };

        var result = FakeDriveRunner.Run(drive, request);

        // excluded.tmp is inside SelectedPaths and excluded by *.tmp, so FilesBlocked == 1 => Partial.
        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(1, result.Report.FilesBlocked);
        var matchFile = drive.Files.Single(f => f.Path.EndsWith("match-1.bin"));
        Assert.Single(matchFile.Extents);

        // Every non-matching file must remain completely untouched at its original LCNs.
        foreach (var untouched in drive.Files.Where(f => !f.Path.EndsWith("match-1.bin")))
            Assert.True(untouched.Extents.Count >= 2, $"Filtered-out file '{untouched.Path}' should not have been moved.");
    }

    [Theory]
    [InlineData("FAT32", Operation.MinimumWrite)]
    [InlineData("FAT32", Operation.Pack)]
    [InlineData("FAT32", Operation.PackAndDefrag)]
    [InlineData("FAT32", Operation.Alphabetical)]
    [InlineData("ReFS", Operation.MinimumWrite)]
    [InlineData("ReFS", Operation.Pack)]
    [InlineData("ReFS", Operation.PackAndDefrag)]
    [InlineData("ReFS", Operation.Alphabetical)]
    public void Fat32AndRefsDrivesDefragmentVerifyAndReconcileWithChangedRescanIds(string fileSystem, Operation operation)
    {
        var drive = new FakeDriveBuilder(8_000, fileSystem: fileSystem)
            .AddMixedImmovableFiles(seed: 19)
            .PopulateFragmentedFiles(80, seed: 202, minClusters: 2, maxClusters: 16, minFragments: 2, maxFragments: 5, startLcn: 400)
            .Build();
        drive.RescanFileIdOffset = 50_000; // Directory-scan filesystems assign new snapshot IDs on rescan.

        // Even with VerifyMoves = false, FAT32 and ReFS MUST force verification.
        var request = FakeDriveRunner.CreateRequest(operation, queueDepth: 16, verifyMoves: false);
        var result = FakeDriveRunner.Run(drive, request);

        // FAT32 & ReFS report Partial due to partial directory-scan coverage, NOT due to failed/unmet placements.
        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(2, result.Telemetry.ScanCount);
        Assert.True(result.Telemetry.MoveSuccesses > 0);
        Assert.All(drive.MoveHistory, record => Assert.True(record.VerifyRequested));
        Assert.DoesNotContain("not confirmed", result.Report.Message, StringComparison.OrdinalIgnoreCase);

        if (operation != Operation.Pack)
        {
            int remainingFrag = drive.Files.Count(f => f.IsOrdinaryMovableData && !f.SharedExtents && f.Extents.Count > 1);
            Assert.Equal(0, remainingFrag);
        }
    }

    [Fact]
    public void Fat32SilentNoOpIsCaughtByMandatoryVerificationWithoutCorruptingOtherFiles()
    {
        var drive = new FakeDriveBuilder(4_000, fileSystem: "FAT32")
            .PopulateFragmentedFiles(40, seed: 91, minClusters: 2, maxClusters: 10, fragmentedFraction: 1.0, startLcn: 300)
            .ApplyFailurePolicyToFiles(3, FakeFileFailurePolicy.SilentNoOp, seed: 92, fragmentedOnly: true)
            .Build();

        var result = FakeDriveRunner.Run(drive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite, queueDepth: 8, verifyMoves: false));

        Assert.Equal(JobState.Partial, result.Report.State);
        Assert.Equal(3, result.Telemetry.SilentNoOpCount);
        Assert.Equal(3, result.Telemetry.VerificationFailures);
        Assert.Equal(3, result.Report.FailedMoves);
        // All 37 healthy files must still be completely defragmented!
        int healthyFrag = drive.Files.Count(f => f.IsOrdinaryMovableData && f.FailurePolicy == FakeFileFailurePolicy.None && f.Extents.Count > 1);
        Assert.Equal(0, healthyFrag);
    }

    [Fact]
    public void DirtyVolumeAndUnoptedSsdRefuseToStartBeforeScanning()
    {
        var dirtyDrive = new FakeDriveBuilder(256)
            .PopulateFragmentedFiles(5, seed: 1)
            .Build();
        dirtyDrive.Dirty = true;

        var dirtyResult = FakeDriveRunner.Run(dirtyDrive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite));
        Assert.Equal(JobState.Failed, dirtyResult.Report.State);
        Assert.Contains("dirty", dirtyResult.Report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, dirtyResult.Telemetry.ScanCount);

        var ssdDrive = new FakeDriveBuilder(256, seekPenalty: false)
            .PopulateFragmentedFiles(5, seed: 2)
            .Build();
        var ssdBlocked = FakeDriveRunner.Run(ssdDrive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite));
        Assert.Equal(JobState.Failed, ssdBlocked.Report.State);
        Assert.Contains("explicit opt-in", ssdBlocked.Report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, ssdBlocked.Telemetry.ScanCount);

        var ssdAllowed = FakeDriveRunner.Run(ssdDrive, FakeDriveRunner.CreateRequest(Operation.MinimumWrite) with { AllowSsdRelocation = true });
        Assert.Equal(JobState.Completed, ssdAllowed.Report.State);
        Assert.Equal(0, ssdAllowed.After.FragmentedMovableDataFiles);
    }
}
