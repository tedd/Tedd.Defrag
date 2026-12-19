using System.Diagnostics;
using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Planning;
using Xunit;
using Xunit.Abstractions;

namespace Tedd.Defrag.Tests;

/// <summary>Ordered layout of a nearly full volume with many files, as a live volume presents it.
/// Set DEFRAG_SCALE_FILES to run the fixture at another size.</summary>
public sealed class RelocationScaleTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(Operation.Alphabetical, 20_000, 1)]
    [InlineData(Operation.PackAndDefrag, 20_000, 1)]
    public void OrderedLayoutOfManyFilesUsesWholeMovesAndBoundedBatches(Operation operation, int fileCount, int seed)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("DEFRAG_SCALE_FILES"), out int requested) && requested > 0) fileCount = requested;
        var random = new Random(seed);
        var sizes = new long[fileCount];
        long allocated = 0;
        for (int index = 0; index < fileCount; index++)
        {
            sizes[index] = Math.Clamp((long)Math.Round(-Math.Log(1 - random.NextDouble()) * 16) + 1, 1, 4096);
            allocated += sizes[index];
        }
        long clusters = (long)(allocated / 0.96);
        var bitmap = new byte[(clusters + 7) / 8];
        // Immovable allocation: sparse single clusters, as metadata and locked files leave on a live volume.
        for (long lcn = 0; lcn < clusters; lcn++) if (random.Next(500) == 0) BitmapOperations.SetRange(bitmap, lcn, 1, true);
        // Physical order is independent of name order; a few streams start fragmented.
        var physical = Enumerable.Range(0, fileCount).OrderBy(_ => random.Next()).ToArray();
        var files = new FileLayout[fileCount];
        long cursor = 0;
        foreach (int index in physical)
        {
            int pieces = random.Next(50) == 0 ? 2 + random.Next(5) : 1;
            var extents = new List<Extent>();
            long vcn = 0;
            for (int piece = 0; piece < pieces && vcn < sizes[index]; piece++)
            {
                long length = piece == pieces - 1 ? sizes[index] - vcn : Math.Max(1, (sizes[index] - vcn) / (pieces - piece));
                extents.Add(new(vcn, NextFree(length), length));
                vcn += length;
            }
            files[index] = new((ulong)index + 32, $"V:\\{index % 37:00}\\{random.Next():x8}.bin", "", 0, sizes[index] * 4096, 0, 0, extents.ToArray());
        }
        long NextFree(long length)
        {
            while (true)
            {
                // Skip immovable clusters; leave a free cluster behind now and then so free space is scattered.
                if (random.Next(40) == 0) cursor++;
                long end = cursor;
                while (end < clusters && end - cursor < length && BitmapOperations.CountRange(bitmap, end, 1) == 0) end++;
                if (end - cursor == length) { BitmapOperations.SetRange(bitmap, cursor, length, true); long start = cursor; cursor = end; return start; }
                cursor = end + 1;
                if (cursor >= clusters) throw new InvalidOperationException("Fixture exhausted the volume.");
            }
        }
        var info = new VolumeInfo("fixture", "V:\\", "fixture", "NTFS", clusters * 4096L, (clusters - BitmapOperations.CountAllocated(bitmap)) * 4096, 4096, true, false, [], "fixture");
        var layout = new VolumeLayout(info, clusters, bitmap, files, DateTimeOffset.UtcNow, files.Length, 0, true, []);
        var denied = files.Where((_, index) => index % 4001 == 7).Select(file => file.FileId).ToHashSet();
        output.WriteLine($"{fileCount:N0} files, {clusters:N0} clusters, {allocated:N0} allocated, {files.Count(f => f.Fragmented):N0} fragmented, {denied.Count} denied");

        var request = new JobRequest { Volume = "V:\\", Operation = operation, MinimumFragments = 2, Resources = new() { AcOnly = false, MapCells = 256, MoveQueueDepth = 16 } };
        var planner = new LayoutPlanner();
        using var session = new PlanningSession();
        var total = Stopwatch.StartNew();
        long moves = 0, movedClusters = 0, planningMs = 0, finalMoves = 0;
        int batches = 0, failures = 0, lastBlocked = 0;
        bool failed = false;
        var movesPerFile = new int[fileCount];
        var sizeBuckets = new long[6];
        Dictionary<(ulong, string), ClusterRange>? goals = null;
        for (int window = 0; window < 100_000; window++)
        {
            var planWatch = Stopwatch.StartNew();
            var plan = planner.Plan(layout, request, session: session);
            planningMs += planWatch.ElapsedMilliseconds;
            lastBlocked = plan.FilesBlocked;
            goals ??= session.CapturePlacementGoals();
            if (plan.Moves.Length == 0)
            {
                // Rejected files stay in the plan as barriers; one re-plan follows when it runs dry.
                if (!failed) break;
                failed = false;
                session.InvalidateAllocationPlan(operation);
                continue;
            }
            batches++;
            foreach (var move in plan.Moves)
            {
                sizeBuckets[Math.Min(5, (int)Math.Log2(move.Clusters))]++;
                if (goals != null && goals.TryGetValue((move.FileId, ""), out var goal) && goal.Start + move.Vcn == move.DestinationLcn) finalMoves++;
                ref readonly var file = ref layout.Table[move.FileIndex];
                if (session.BlockedFiles.Contains(file.FileId)) { session.MoveRejected(move); continue; }
                if (denied.Contains(file.FileId))
                {
                    session.MoveRejected(move); session.BlockFile(file.FileId); failed = true; failures++;
                    layout.Table.SetFlags(move.FileIndex, file.Flags | StreamFlags.Excluded);
                    continue;
                }
                LayoutMutation.Apply(layout, move);
                session.MoveVerified(move);
                moves++; movedClusters += move.Clusters; movesPerFile[move.FileIndex]++;
            }
        }
        output.WriteLine($"{session.RelocationPlanBuilds} relocation plans built");
        // All rejected files are absorbed by the live plan; one re-plan follows when it runs dry.
        Assert.Equal(2, session.RelocationPlanBuilds);
        var ordered = files.Select((_, index) => index).OrderBy(index => layout.Table.FormatPath(index), StringComparer.OrdinalIgnoreCase).ToArray();
        long previous = -1; int outOfOrder = 0;
        int fragmentedCount = 0;
        long packedEnd = 0;
        for (int i = 0; i < layout.Table.Count; i++)
        {
            ref readonly var f = ref layout.Table[i];
            if (f.Fragmented) fragmentedCount++;
            if (f.Movable) foreach (var extent in layout.Table.GetExtents(i)) packedEnd = Math.Max(packedEnd, extent.End);
        }
        foreach (int index in ordered)
        {
            ref readonly var file = ref layout.Table[index];
            if (!file.Movable) continue;
            long lcn = layout.Table.GetExtents(index)[0].Lcn;
            if (lcn < previous) outOfOrder++;
            previous = lcn;
        }
        output.WriteLine($"{batches:N0} batches, {moves:N0} moves ({finalMoves:N0} into final placements), {movedClusters:N0} clusters moved of {allocated:N0} allocated, " +
            $"{movesPerFile.Count(count => count > 0):N0} files moved, {failures} failures, {lastBlocked:N0} constrained, {total.Elapsed.TotalSeconds:F1} s total, {planningMs / 1000.0:F1} s planning");
        output.WriteLine($"{outOfOrder:N0} files out of name order, {fragmentedCount:N0} fragmented; " +
            $"move sizes 1: {sizeBuckets[0]:N0}, 2-3: {sizeBuckets[1]:N0}, 4-7: {sizeBuckets[2]:N0}, 8-15: {sizeBuckets[3]:N0}, 16-31: {sizeBuckets[4]:N0}, 32+: {sizeBuckets[5]:N0}; " +
            $"files moved more than four times: {movesPerFile.Count(count => count > 4):N0}");
        // Only the denied files stay out of order. Clearing a goal range before filling it
        // costs displaced bytes, but every file arrives whole and in few moves, and a batch
        // is bounded by the free space rather than by one dependency at a time.
        if (operation == Operation.PackAndDefrag)
        {
            // Packing leaves only holes that no later stream fits below the packed end.
            long end = packedEnd;
            long freeBelow = end - BitmapOperations.CountRange(layout.Bitmap, 0, end);
            output.WriteLine($"packed end {end:N0} of {clusters:N0} clusters; {freeBelow:N0} free clusters below it");
            Assert.True(freeBelow <= clusters / 50, $"{freeBelow} free clusters below the packed end {end}");
        }
        else Assert.True(outOfOrder <= denied.Count, $"{outOfOrder} files out of order");
        Assert.True(moves <= 4L * fileCount, $"{moves} moves for {fileCount} files");
        Assert.True(movedClusters <= 2 * allocated, $"{movedClusters} clusters moved for {allocated} allocated");
        Assert.True(batches <= 200, $"{batches} batches");
        Assert.True(fragmentedCount <= denied.Count, "streams left fragmented");
    }
}
