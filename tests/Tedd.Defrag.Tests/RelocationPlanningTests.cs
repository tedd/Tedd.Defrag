using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Planning;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class RelocationPlanningTests
{
    [Fact]
    public void OrderedSwapUsesOneScratchClusterAndThreeMoves()
    {
        var layout = Layout(3, File(32, new Extent(0, 1, 1)), File(33, new Extent(0, 0, 1)));
        var moves = Execute(layout, Operation.Alphabetical);
        Assert.Equal(3, moves.Count);
        Assert.Equal(3, moves.Sum(move => move.Clusters));
        Assert.Equal(0, layout.Table.GetExtents(0)[0].Lcn);
        Assert.Equal(1, layout.Table.GetExtents(1)[0].Lcn);
    }

    [Fact]
    public void DirectDependenciesNeedNoStagingAndExistingPlacementsNeedNoWrites()
    {
        var layout = Layout(5, File(32, new Extent(0, 0, 1)), File(33, new Extent(0, 2, 1)), File(34, new Extent(0, 3, 1)));
        var moves = Execute(layout, Operation.Alphabetical);
        Assert.Equal(2, moves.Count);
        Assert.DoesNotContain(moves, move => move.FileIndex == 0);
        Assert.Empty(Execute(layout, Operation.Alphabetical));
    }

    [Fact]
    public void LargeOverlappingFileContinuesThroughBoundedWindows()
    {
        var layout = Layout(2000, File(32, new Extent(0, 1, 1500)));
        var moves = Execute(layout, Operation.Alphabetical);
        Assert.Equal(1500, moves.Sum(move => move.Clusters));
        Assert.Equal(new Extent(0, 0, 1500), Assert.Single(layout.Table.GetExtents(0).ToArray()));
    }

    [Fact]
    public void DensePermutationsConvergeWithoutOverwritingAllocatedClusters()
    {
        for (int seed = 0; seed < 100; seed++)
        {
            var random = new Random(seed);
            const int count = 30;
            int[] permutation = Enumerable.Range(0, count).OrderBy(_ => random.Next()).ToArray();
            var layout = Layout(count + 1, permutation.Select((source, index) => File((ulong)index + 32, new Extent(0, source, 1))).ToArray());
            var moves = Execute(layout, Operation.Alphabetical);
            Assert.True(moves.Count <= count * 2);
            for (int index = 0; index < count; index++) Assert.Equal(index, layout.Table.GetExtents(index)[0].Lcn);
        }
    }

    [Fact]
    public void FragmentedVariableSizeFilesConvergeWithOnlyOneFreeCluster()
    {
        for (int seed = 0; seed < 30; seed++)
        {
            var random = new Random(seed);
            int[] positions = Enumerable.Range(0, 60).OrderBy(_ => random.Next()).ToArray();
            int offset = 0;
            var files = Enumerable.Range(0, 20).Select(index =>
            {
                int size = 1 + index % 5;
                return File((ulong)index + 32, Enumerable.Range(0, size).Select(vcn => new Extent(vcn, positions[offset++], 1)).ToArray());
            }).ToArray();
            var layout = Layout(61, files);
            Execute(layout, Operation.Alphabetical);
            long target = 0;
            for (int i = 0; i < layout.Table.Count; i++)
            {
                ref readonly var file = ref layout.Table[i];
                Assert.Equal(new Extent(0, target, file.Size / 4096), Assert.Single(layout.Table.GetExtents(i).ToArray()));
                target += file.Size / 4096;
            }
        }
    }

    [Fact]
    public void UnknownExcludedAndCompressionAllocationRemainBarriers()
    {
        var excluded = File(34, new Extent(0, 2, 1)) with { Flags = StreamFlags.Excluded };
        var compressed = File(35, new Extent(0, 4, 1)) with { Flags = StreamFlags.Compressed };
        var layout = Layout(8, File(32, new Extent(0, 6, 1)), File(33, new Extent(0, 7, 1)), excluded, compressed);
        BitmapOperations.SetRange(layout.Bitmap, 0, 1, true);
        var moves = Execute(layout, Operation.Alphabetical);
        Assert.All(moves, move => Assert.DoesNotContain(move.DestinationLcn, new long[] { 0, 2, 4 }));
        Assert.Equal(excluded.Flags, layout.Table[2].Flags); Assert.Equal(excluded.Extents, layout.Table.GetExtents(2).ToArray());
        Assert.Equal(compressed.Flags, layout.Table[3].Flags); Assert.Equal(compressed.Extents, layout.Table.GetExtents(3).ToArray());
        Assert.Equal(1, layout.Table.GetExtents(0)[0].Lcn);
        Assert.Equal(3, layout.Table.GetExtents(1)[0].Lcn);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.FilesOnly)]
    [InlineData(Operation.PackAndDefrag)]
    public void DefragClearsBlockersWhenNoWholeFileFreeRangeExists(Operation operation)
    {
        var layout = Layout(10, File(32, new Extent(0, 0, 4), new Extent(4, 8, 1)), File(33, new Extent(0, 4, 4)));
        var moves = Execute(layout, operation);
        Assert.Contains(moves, move => move.FileIndex == 1);
        Assert.DoesNotContain(moves, move => move.FileIndex == 0 && move.Vcn < 4);
        Assert.Equal(new Extent(0, 0, 5), Assert.Single(layout.Table.GetExtents(0).ToArray()));
        Assert.Equal(new Extent(0, 5, 4), Assert.Single(layout.Table.GetExtents(1).ToArray()));
        Assert.Equal(6, moves.Sum(move => move.Clusters));
    }

    [Fact]
    public void PackAndDefragPacksAroundBarriersAndFillsSkippedHoles()
    {
        // Physical order A, B, D, C. A one-cluster hole before the barrier at 3 is too
        // small for B but is filled by D, which comes later in physical order.
        var layout = Layout(20, File(32, new Extent(0, 5, 2)), File(33, new Extent(0, 10, 1), new Extent(1, 15, 1)),
            File(34, new Extent(0, 18, 2)), File(35, new Extent(0, 12, 1)));
        BitmapOperations.SetRange(layout.Bitmap, 3, 1, true);
        Execute(layout, Operation.PackAndDefrag);
        Assert.Equal(new Extent(0, 0, 2), Assert.Single(layout.Table.GetExtents(0).ToArray()));
        Assert.Equal(new Extent(0, 4, 2), Assert.Single(layout.Table.GetExtents(1).ToArray()));
        Assert.Equal(new Extent(0, 6, 2), Assert.Single(layout.Table.GetExtents(2).ToArray()));
        Assert.Equal(new Extent(0, 2, 1), Assert.Single(layout.Table.GetExtents(3).ToArray()));
        Assert.Empty(Execute(layout, Operation.PackAndDefrag));
    }

    [Fact]
    public void PackAndDefragMovesAContiguousStreamDownInsteadOfKeepingItsAnchor()
    {
        var layout = Layout(24, File(32, new Extent(0, 20, 1), new Extent(1, 5, 4)));
        Execute(layout, Operation.PackAndDefrag);
        Assert.Equal(new Extent(0, 0, 5), Assert.Single(layout.Table.GetExtents(0).ToArray()));
    }

    [Fact]
    public void PackAndDefragConvergesWithoutRaisingTheHighestClusterOrFragmentation()
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            const int clusters = 800;
            var barriers = Enumerable.Range(0, clusters).Where(_ => random.Next(15) == 0).ToHashSet();
            var open = Enumerable.Range(0, clusters).Where(lcn => !barriers.Contains(lcn)).OrderBy(_ => random.Next()).ToList();
            var files = new List<FileLayout>();
            int next = 0;
            while (open.Count - next > open.Count / 3)
            {
                int size = 1 + random.Next(6);
                var extents = new List<Extent>();
                for (int vcn = 0; vcn < size; vcn++) extents.Add(new(vcn, open[next++], 1));
                files.Add(File((ulong)files.Count + 32, extents.ToArray()));
            }
            var layout = Layout(clusters, files.ToArray());
            foreach (int barrier in barriers) BitmapOperations.SetRange(layout.Bitmap, barrier, 1, true);
            long highestBefore = 0; int fragmentedBefore = 0;
            for (int i = 0; i < layout.Table.Count; i++)
            {
                if (layout.Table[i].Extents.Count > 1) fragmentedBefore++;
                foreach (var e in layout.Table.GetExtents(i)) highestBefore = Math.Max(highestBefore, e.End);
            }
            Execute(layout, Operation.PackAndDefrag);
            long highestAfter = 0, data = 0; int fragmentedAfter = 0;
            for (int i = 0; i < layout.Table.Count; i++)
            {
                if (layout.Table[i].Extents.Count > 1) fragmentedAfter++;
                foreach (var e in layout.Table.GetExtents(i)) { highestAfter = Math.Max(highestAfter, e.End); data += e.Length; }
            }
            Assert.True(highestAfter < highestBefore, $"seed {seed}: highest cluster {highestAfter} of {highestBefore}");
            Assert.True(fragmentedAfter <= fragmentedBefore / 4, $"seed {seed}: fragmentation");
            // Data plus barriers below the packed end leaves little free space behind.
            long barriersBelow = barriers.Count(lcn => lcn < highestAfter);
            Assert.True(highestAfter - data - barriersBelow <= highestAfter / 10, $"seed {seed}: {highestAfter - data - barriersBelow} free clusters below {highestAfter}");
        }
    }

    [Fact]
    public void FullyAllocatedOrderingTerminatesWithAnExplicitConstraint()
    {
        var layout = Layout(2, File(32, new Extent(0, 1, 1)), File(33, new Extent(0, 0, 1)));
        using var session = new PlanningSession();
        var plan = new LayoutPlanner().Plan(layout, Request(Operation.Alphabetical), session: session);
        Assert.Empty(plan.Moves);
        Assert.Equal(2, plan.FilesBlocked);
    }

    [Theory]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.FilesOnly)]
    [InlineData(Operation.OptimizeMft)]
    [InlineData(Operation.DirectoryIndexes)]
    public void DefragPreservesALargerLaterAnchorInsteadOfRewritingIt(Operation operation)
    {
        var file = File(operation == Operation.OptimizeMft ? 0UL : 32UL, new Extent(0, 20, 1), new Extent(1, 5, 4));
        if (operation == Operation.OptimizeMft) file = file with { Flags = StreamFlags.Metadata };
        if (operation == Operation.DirectoryIndexes) file = file with { Flags = StreamFlags.Directory };
        var layout = Layout(24, file);
        var moves = Execute(layout, operation);
        var move = Assert.Single(moves);
        Assert.Equal(1, move.Clusters); Assert.Equal(4, move.DestinationLcn);
        Assert.Equal(new Extent(0, 4, 5), Assert.Single(layout.Table.GetExtents(0).ToArray()));
    }

    [Theory]
    [InlineData(Operation.OptimizeMft)]
    [InlineData(Operation.DirectoryIndexes)]
    public void MetadataDefragCanRelocateOrdinaryBlockers(Operation operation)
    {
        var file = File(operation == Operation.OptimizeMft ? 0UL : 32UL, new Extent(0, 0, 4), new Extent(4, 8, 1)) with
        { Flags = operation == Operation.OptimizeMft ? StreamFlags.Metadata : StreamFlags.Directory };
        var layout = Layout(10, file, File(33, new Extent(0, 4, 4)));
        var moves = Execute(layout, operation);
        Assert.Contains(moves, move => move.FileIndex == 1);
        Assert.Equal(6, moves.Sum(move => move.Clusters));
        for (int i = 0; i < layout.Table.Count; i++) Assert.Equal(1, layout.Table.GetExtents(i).Length);
    }

    [Fact]
    public void SingleFileScopeDoesNotRelocateAnUnselectedBlocker()
    {
        var layout = Layout(10, File(32, new Extent(0, 0, 4), new Extent(4, 8, 1)), File(33, new Extent(0, 4, 4)));
        var request = Request(Operation.MinimumWrite) with { SelectedPaths = [new(layout.Table.FormatPath(0))] };
        using var session = new PlanningSession();
        var plan = new LayoutPlanner().Plan(layout, request, session: session);
        Assert.Empty(plan.Moves);
        Assert.Equal(1, plan.FilesBlocked);
    }

    [Fact]
    public void ActiveFallbackRetainsItsPlanWithoutSortingOrReindexing()
    {
        var layout = Layout(10, File(32, new Extent(0, 0, 4), new Extent(4, 8, 1)), File(33, new Extent(0, 4, 4)));
        var planner = new LayoutPlanner(); using var session = new PlanningSession();
        var first = planner.Plan(layout, Request(Operation.PackAndDefrag), session: session);
        foreach (var move in first.Moves) { LayoutMutation.Apply(layout, move); session.MoveVerified(move); }
        var phases = new List<string>();
        var next = planner.Plan(layout, Request(Operation.PackAndDefrag), session: session, progress: item => phases.Add(item.Phase));
        Assert.NotEmpty(next.Moves);
        Assert.Contains("Continuing relocation plan", phases);
        Assert.DoesNotContain("Sorting candidates", phases);
        Assert.DoesNotContain("Indexing candidates", phases);
        Assert.DoesNotContain("Indexing free space", phases);
    }

    [Fact]
    public void VacatedMftReservationNeverBecomesScratchSpace()
    {
        var layout = Layout(5, File(32, new Extent(0, 0, 1)), File(33, new Extent(0, 3, 1)), File(34, new Extent(0, 2, 1))) with
        { MftZone = new(0, 1) };
        var moves = Execute(layout, Operation.Alphabetical);
        Assert.All(moves, move => Assert.NotEqual(0, move.DestinationLcn));
    }

    [Theory]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    public void LiveScanOverlappingFileExtentsDoNotCrashRelocationPlanner(Operation operation)
    {
        // On a live NTFS volume, a raw MFT scan takes tens of seconds; a file scanned early can be
        // deleted and its clusters reallocated to a file scanned later, producing overlapping LCNs.
        var layout = Layout(64,
            File(32, new Extent(0, 20, 4)),                  // Stale file scanned early
            File(33, new Extent(0, 20, 4)),                  // Live file reusing exact same LCNs
            File(34, new Extent(0, 22, 4)),                  // Partial overlap with [20..24)
            File(35, new Extent(0, 40, 2), new Extent(2, 50, 2)), // Healthy fragmented file
            File(36, new Extent(0, 56, 3)));                 // Healthy movable file

        var moves = Execute(layout, operation);

        Assert.NotEmpty(moves);
        Assert.Equal(1, layout.Table.GetExtents(3).Length); // File 35 defragmented
        Assert.Equal(1, layout.Table.GetExtents(4).Length); // File 36 packed/ordered
    }

    [Theory]
    [InlineData(Operation.PackAndDefrag)]
    [InlineData(Operation.Alphabetical)]
    [InlineData(Operation.MinimumWrite)]
    [InlineData(Operation.Pack)]
    public void LiveScanExtentInBitmapFreeSpaceDoesNotCrashOrOverlap(Operation operation)
    {
        // RawMftScanner reads the volume bitmap before scanning the MFT, so files created during
        // the scan can report extents whose clusters are still 0 (free) in layout.Bitmap.
        var layout = Layout(64,
            File(32, new Extent(0, 10, 4), new Extent(4, 18, 2)), // Created after bitmap read
            File(33, new Extent(0, 40, 2), new Extent(2, 50, 2)), // Healthy fragmented file
            File(34, new Extent(0, 56, 3)));                      // Healthy movable file
        // Simulate file 32's clusters being free in the earlier bitmap snapshot.
        BitmapOperations.SetRange(layout.Bitmap, 10, 4, false);
        BitmapOperations.SetRange(layout.Bitmap, 18, 2, false);

        var moves = Execute(layout, operation);

        Assert.NotEmpty(moves);
        if (operation != Operation.Pack)
            Assert.Equal(1, layout.Table.GetExtents(1).Length); // File 33 defragmented
    }

    [Theory]
    [InlineData(Operation.Alphabetical, false, false)]
    [InlineData(Operation.Alphabetical, true, false)]
    [InlineData(Operation.Alphabetical, false, true)]
    [InlineData(Operation.Alphabetical, true, true)]
    [InlineData(Operation.DirectoryLocality, false, false)]
    [InlineData(Operation.DirectoryLocality, true, true)]
    [InlineData(Operation.PackAndDefrag, false, false)]
    [InlineData(Operation.PackAndDefrag, true, true)]
    public void NearlyFullVolumeWithBarriersOrdersEveryFileWithoutGrowingFragmentation(Operation operation, bool scatteredSources, bool failures)
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            const int clusters = 600;
            // Immovable allocation splits the placement domain into uneven gaps. Files that
            // do not fit the ordered cursor once claimed clusters that stayed allocated,
            // and the retired goals cascaded until the plan stopped.
            var barriers = Enumerable.Range(0, clusters).Where(_ => random.Next(12) == 0).ToHashSet();
            var open = Enumerable.Range(0, clusters).Where(lcn => !barriers.Contains(lcn)).ToList();
            if (scatteredSources) open = open.OrderBy(_ => random.Next()).ToList();
            int free = Math.Max(4, open.Count / 25), next = 0;
            var files = new List<FileLayout>();
            while (open.Count - next > free + 8)
            {
                int size = 1 + random.Next(8);
                var extents = new List<Extent>();
                for (int vcn = 0; vcn < size; vcn++) extents.Add(new(vcn, open[next++], 1));
                files.Add(File(0, RawMerge(extents)));
            }
            // Physical order differs from name order.
            var layout = Layout(clusters, files.OrderBy(_ => random.Next()).Select((file, index) => file with
                { FileId = (ulong)index + 32, Path = $"V:\\{index % 7}\\{index + 32:00000}.bin" }).ToArray());
            foreach (int barrier in barriers) BitmapOperations.SetRange(layout.Bitmap, barrier, 1, true);
            int fragmentedBefore = 0;
            var denied = new HashSet<ulong>();
            for (int i = 0; i < layout.Table.Count; i++)
            {
                if (layout.Table[i].Extents.Count > 1) fragmentedBefore++;
                if (failures && i % 29 == 3) denied.Add(layout.Table[i].FileId);
            }
            // Odd seeds plan each window before the previous window completes, as the streaming scheduler does.
            int builds = ExecuteDenying(layout, operation, denied, interleaved: seed % 2 == 1, out int rejected);
            // Rejections repair the live plan. A re-plan occurs only when the plan runs dry.
            Assert.True(builds <= 1 + rejected, $"seed {seed}: {builds} plans for {rejected} rejected files");
            int fragmentedAfter = 0;
            for (int i = 0; i < layout.Table.Count; i++)
                if (layout.Table[i].Extents.Count > 1) fragmentedAfter++;
            // Every stream receives a placement. Only streams left without any contiguous
            // range after ordering stay split, and none becomes more fragmented.
            Assert.True(fragmentedAfter <= fragmentedBefore / 2, $"seed {seed}: {fragmentedAfter} of {fragmentedBefore} fragmented streams remain");
        }

        static Extent[] RawMerge(List<Extent> extents)
        {
            var merged = new List<Extent>();
            foreach (var extent in extents)
                if (merged.Count > 0 && merged[^1].Lcn + merged[^1].Length == extent.Lcn) merged[^1] = merged[^1] with { Length = merged[^1].Length + extent.Length };
                else merged.Add(extent);
            return merged.ToArray();
        }
    }

    // Mirrors ClusterRelocationDefragger for moves the filesystem refuses before submission (access
    // denied, in use): the plan continues around the file, and one re-plan follows when it runs dry.
    private static int ExecuteDenying(VolumeLayout layout, Operation operation, IReadOnlySet<ulong> denied, bool interleaved, out int rejected)
    {
        var planner = new LayoutPlanner();
        using var session = new PlanningSession();
        PlannedMove[]? outstanding = null;
        bool repairPending = false;
        int failures = 0;
        for (int window = 0; window < 10000; window++)
        {
            var plan = planner.Plan(layout, Request(operation), session: session);
            bool completed = outstanding != null;
            if (outstanding != null) { Complete(outstanding); outstanding = null; }
            if (plan.Moves.Length == 0)
            {
                // Completed moves can release more work before the plan is dry.
                if (completed) continue;
                if (!repairPending) { rejected = failures; return session.RelocationPlanBuilds; }
                repairPending = false;
                session.InvalidateAllocationPlan(operation);
                continue;
            }
            if (interleaved) outstanding = plan.Moves; else Complete(plan.Moves);
        }
        Assert.Fail("Relocation failed to converge.");
        rejected = failures;
        return 0;

        void Complete(PlannedMove[] moves)
        {
            foreach (var move in moves)
            {
                ref readonly var file = ref layout.Table[move.FileIndex];
                if (session.BlockedFiles.Contains(file.FileId)) { session.MoveRejected(move); continue; }
                if (denied.Contains(file.FileId))
                {
                    session.MoveRejected(move); session.BlockFile(file.FileId); repairPending = true; failures++;
                    layout.Table.SetFlags(move.FileIndex, file.Flags | StreamFlags.Excluded);
                    continue;
                }
                Assert.Equal(0, BitmapOperations.CountRange(layout.Bitmap, move.DestinationLcn, move.Clusters));
                LayoutMutation.Apply(layout, move);
                session.MoveVerified(move);
            }
        }
    }

    private static List<PlannedMove> Execute(VolumeLayout layout, Operation operation)
    {
        var planner = new LayoutPlanner();
        using var session = new PlanningSession();
        var moves = new List<PlannedMove>();
        long allocated = BitmapOperations.CountAllocated(layout.Bitmap);
        for (int window = 0; window < 10000; window++)
        {
            var plan = planner.Plan(layout, Request(operation), session: session);
            if (plan.Moves.Length == 0) return moves;
            Assert.InRange(plan.Moves.Length, 1, 1024);
            // Every destination is free before the batch starts, including concurrent batches.
            foreach (var move in plan.Moves) Assert.Equal(0, BitmapOperations.CountRange(layout.Bitmap, move.DestinationLcn, move.Clusters));
            foreach (var move in plan.Moves)
            {
                LayoutMutation.Apply(layout, move);
                session.MoveVerified(move);
                Assert.Equal(allocated, BitmapOperations.CountAllocated(layout.Bitmap));
                moves.Add(move);
            }
        }
        Assert.Fail("Relocation failed to converge.");
        return moves;
    }

    private static JobRequest Request(Operation operation) => new()
    {
        Volume = "V:\\", Operation = operation, MinimumFragments = 2,
        Resources = new() { AcOnly = false, MapCells = 256, MoveQueueDepth = 1 }
    };
    private static FileLayout File(ulong id, params Extent[] extents) => new(id, $"V:\\{id:00000}.bin", "", 0,
        extents.Sum(extent => extent.Length) * 4096, 0, 0, extents);
    private static VolumeLayout Layout(int clusters, params FileLayout[] files)
    {
        byte[] bitmap = new byte[(clusters + 7) / 8];
        foreach (var extent in files.SelectMany(file => file.Extents)) BitmapOperations.SetRange(bitmap, extent.Lcn, extent.Length, true);
        var info = new VolumeInfo("fixture", "V:\\", "fixture", "NTFS", clusters * 4096L,
            (clusters - BitmapOperations.CountAllocated(bitmap)) * 4096, 4096, true, false, [], "fixture");
        return new(info, clusters, bitmap, files, DateTimeOffset.UtcNow, files.Length, 0, true, []);
    }
}
