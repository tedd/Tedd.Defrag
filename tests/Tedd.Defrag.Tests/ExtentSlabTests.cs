using System.Runtime.CompilerServices;
using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public class ExtentSlabTests
{
    [Fact]
    public void FileEntryIsCompactAndMatchesFileLayoutMovableForAllFlags()
    {
        Assert.Equal(48, Unsafe.SizeOf<FileEntry>());
        Assert.Equal(12, Unsafe.SizeOf<ExtentHandle>());

        var slab = new ExtentSlab(slabShift: 6);
        Extent[] oneExtent = [new Extent(0, 100, 4)];
        Extent[] twoExtents = [new Extent(0, 100, 4), new Extent(4, 200, 4)];
        ExtentHandle h1 = slab.Add(oneExtent);
        ExtentHandle h2 = slab.Add(twoExtents);

        StreamFlags[] allFlags = [StreamFlags.None, .. Enum.GetValues<StreamFlags>()];
        foreach (StreamFlags flag in allFlags)
        {
            var layout1 = new FileLayout(1, "a", "", flag, 4096, 0, 0, oneExtent);
            var entry1 = new FileEntry(1, new PathHandle(0, StringHandle.Empty), StringHandle.Empty, flag, 4096, h1);
            Assert.Equal(layout1.Movable, entry1.Movable);
            Assert.Equal(layout1.Fragmented, entry1.Fragmented);

            var layout2 = new FileLayout(2, "b", "", flag, 8192, 0, 0, twoExtents);
            var entry2 = new FileEntry(2, new PathHandle(0, StringHandle.Empty), StringHandle.Empty, flag, 8192, h2);
            Assert.Equal(layout2.Movable, entry2.Movable);
            Assert.Equal(layout2.Fragmented, entry2.Fragmented);

            var layoutEmpty = new FileLayout(3, "c", "", flag, 0, 0, 0, []);
            var entryEmpty = new FileEntry(3, new PathHandle(0, StringHandle.Empty), StringHandle.Empty, flag, 0, ExtentHandle.Empty);
            Assert.Equal(layoutEmpty.Movable, entryEmpty.Movable);
            Assert.Equal(layoutEmpty.Fragmented, entryEmpty.Fragmented);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(25)]
    [InlineData(-1)]
    public void InvalidSlabShiftThrows(int shift)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExtentSlab(shift));
    }

    [Fact]
    public void DefaultSlabLengthAndLazyAllocationWorkAsExpected()
    {
        var slab = new ExtentSlab();
        Assert.Equal(262_144, slab.SlabLength);
        Assert.Equal(0, slab.SlabCount);
        Assert.Equal(0, slab.ExtentsUsed);
        Assert.Equal(0, slab.BytesAllocated);

        Assert.Equal(ExtentHandle.Empty, slab.Add(ReadOnlySpan<Extent>.Empty));
        Assert.Equal(0, slab.SlabCount);
        Assert.True(slab.GetSpan(ExtentHandle.Empty).IsEmpty);
        Assert.True(slab.GetMutableSpan(ExtentHandle.Empty).IsEmpty);
    }

    [Fact]
    public void OversizedExtentSlicesExceedingSlabLengthAndUshortMaxWorkTransparently()
    {
        // Exceeding a small slab (64 extents) uses overflow transparently.
        var smallSlab = new ExtentSlab(slabShift: 6);
        Extent[] big = Enumerable.Range(0, 150).Select(i => new Extent(i * 2L, i * 10L, 2)).ToArray();
        ExtentHandle h = smallSlab.Add(big);
        Assert.Equal(0, smallSlab.SlabCount);
        Assert.Equal(1, smallSlab.OversizedCount);
        Assert.Equal(150, h.Count);
        Assert.Equal(big, smallSlab.GetSpan(h).ToArray());

        // Shrink in-place within overflow capacity, then grow beyond it, then ApplyMove, then Clone.
        h = smallSlab.Update(h, big.AsSpan(0, 100));
        Assert.Equal(100, h.Count);
        Assert.Equal(150, h.Capacity);
        Assert.Equal(1, smallSlab.OversizedCount);

        Extent[] bigger = Enumerable.Range(0, 200).Select(i => new Extent(i * 2L, i * 10L, 2)).ToArray();
        h = smallSlab.Update(h, bigger);
        Assert.Equal(200, h.Count);
        Assert.Equal(1, smallSlab.OversizedCount);

        h = smallSlab.ApplyMove(h, vcn: 0, destinationLcn: 50_000, clusters: 400);
        Assert.Equal([new Extent(0, 50_000, 400)], smallSlab.GetSpan(h).ToArray());

        ExtentSlab clone = smallSlab.Clone();
        smallSlab.GetMutableSpan(h)[0] = new Extent(0, 77_777, 400);
        Assert.Equal(77_777, smallSlab.GetSpan(h)[0].Lcn);
        Assert.Equal(50_000, clone.GetSpan(h)[0].Lcn);

        // Real-world ReFS case: > 65,535 extents (e.g. 124,580 extents) on default 262,144-extent slab.
        var defaultSlab = new ExtentSlab();
        Extent[] refsFile = new Extent[124_580];
        for (int i = 0; i < refsFile.Length; i++) refsFile[i] = new Extent(i, i * 2L, 1);
        ExtentHandle refsHandle = defaultSlab.Add(refsFile);
        Assert.Equal(1, defaultSlab.SlabCount);
        Assert.Equal(0, defaultSlab.OversizedCount);
        Assert.Equal(124_580, defaultSlab.GetSpan(refsHandle).Length);
        Assert.Equal(refsFile[^1], defaultSlab.GetSpan(refsHandle)[^1]);
    }

    [Fact]
    public void UpdateInPlaceWithinCapacityIncludingZeroAndAppendOnOverflow()
    {
        var slab = new ExtentSlab(slabShift: 6);
        ExtentHandle handle = slab.Add([
            new Extent(0, 10, 5),
            new Extent(5, 50, 5),
            new Extent(10, 90, 5)
        ]);
        Assert.Equal(1, slab.SlabCount);
        Assert.Equal(3, slab.ExtentsUsed);

        // Shrink 3 -> 0 preserves slot offset and capacity.
        ExtentHandle zeroed = slab.Update(handle, ReadOnlySpan<Extent>.Empty);
        Assert.Equal(handle.Offset, zeroed.Offset);
        Assert.Equal(0, zeroed.Count);
        Assert.Equal(3, zeroed.Capacity);
        Assert.True(zeroed.HasAllocation);
        Assert.True(slab.GetSpan(zeroed).IsEmpty);

        // Re-grow 0 -> 2 (<= Capacity 3) reuses exact slot with 0 new extents used.
        ExtentHandle regrown = slab.Update(zeroed, [new Extent(0, 500, 8), new Extent(8, 600, 7)]);
        Assert.Equal(handle.Offset, regrown.Offset);
        Assert.Equal(2, regrown.Count);
        Assert.Equal(3, regrown.Capacity);
        Assert.Equal(3, slab.ExtentsUsed);

        // Mutable span edits in-place without disturbing neighbors.
        ExtentHandle other = slab.Add([new Extent(0, 999, 1)]);
        slab.GetMutableSpan(regrown)[0] = new Extent(0, 555, 8);
        Assert.Equal(555, slab.GetSpan(regrown)[0].Lcn);
        Assert.Equal(999, slab.GetSpan(other)[0].Lcn);

        // Overflow 2 -> 4 (> Capacity 3) appends cleanly.
        ExtentHandle grown = slab.Update(regrown, [
            new Extent(0, 1, 2),
            new Extent(2, 10, 3),
            new Extent(5, 20, 4),
            new Extent(9, 30, 6)
        ]);
        Assert.NotEqual(handle.Offset, grown.Offset);
        Assert.Equal(4, grown.Count);
        Assert.Equal(4, grown.Capacity);
        Assert.Equal(8, slab.ExtentsUsed);
    }

    [Fact]
    public void UpdateEmptyHandleToNonEmptyAllocatesNewSlot()
    {
        var slab = new ExtentSlab(slabShift: 6);
        ExtentHandle h = slab.Update(ExtentHandle.Empty, [new Extent(0, 42, 7)]);
        Assert.True(h.HasAllocation);
        Assert.Equal(1, h.Count);
        Assert.Equal(1, h.Capacity);
        Assert.Equal(new Extent(0, 42, 7), slab.GetSpan(h)[0]);
    }

    [Fact]
    public void ApplyMovePrefixAndSuffixSplitsWorkAccurately()
    {
        var slab = new ExtentSlab(slabShift: 6);

        // Prefix split: [0..10 @ 100] move [0..4 -> 500] => [0..4 @ 500], [4..10 @ 104]
        ExtentHandle h1 = slab.Add([new Extent(0, 100, 10)]);
        h1 = slab.ApplyMove(h1, vcn: 0, destinationLcn: 500, clusters: 4);
        Assert.Equal([new Extent(0, 500, 4), new Extent(4, 104, 6)], slab.GetSpan(h1).ToArray());

        // Suffix split: [0..10 @ 200] move [6..10 -> 600] => [0..6 @ 200], [6..10 @ 600]
        ExtentHandle h2 = slab.Add([new Extent(0, 200, 10)]);
        h2 = slab.ApplyMove(h2, vcn: 6, destinationLcn: 600, clusters: 4);
        Assert.Equal([new Extent(0, 200, 6), new Extent(6, 600, 4)], slab.GetSpan(h2).ToArray());
    }

    [Fact]
    public void ApplyMoveMiddleSplitThenMergeBackReusesSlotInPlace()
    {
        var slab = new ExtentSlab(slabShift: 7);
        ExtentHandle h = slab.Add([new Extent(0, 100, 10)]);

        h = slab.ApplyMove(h, vcn: 3, destinationLcn: 500, clusters: 4);
        Assert.Equal([new Extent(0, 100, 3), new Extent(3, 500, 4), new Extent(7, 107, 3)], slab.GetSpan(h).ToArray());

        long usedAfterSplit = slab.ExtentsUsed;
        int offsetAfterSplit = h.Offset;
        h = slab.ApplyMove(h, vcn: 0, destinationLcn: 497, clusters: 3);
        h = slab.ApplyMove(h, vcn: 7, destinationLcn: 504, clusters: 3);
        Assert.Equal([new Extent(0, 497, 10)], slab.GetSpan(h).ToArray());
        Assert.Equal(offsetAfterSplit, h.Offset);
        Assert.Equal(usedAfterSplit, slab.ExtentsUsed);
    }

    [Fact]
    public void ApplyMoveNeverMergesSparseExtentsAndHandlesArrayPoolPath()
    {
        var slab = new ExtentSlab(slabShift: 7);

        // Sparse LCN (-1) must never merge with relocated non-sparse extent.
        ExtentHandle sparse = slab.Add([new Extent(0, -1, 5), new Extent(5, 200, 5)]);
        sparse = slab.ApplyMove(sparse, vcn: 5, destinationLcn: 4, clusters: 5);
        Assert.Equal([new Extent(0, -1, 5), new Extent(5, 4, 5)], slab.GetSpan(sparse).ToArray());

        // >32 extents exercises ArrayPool<Extent> scratch path.
        Extent[] many = Enumerable.Range(0, 40).Select(i => new Extent(i * 2L, 1000L + i * 10L, 2)).ToArray();
        ExtentHandle hMany = slab.Add(many);
        hMany = slab.ApplyMove(hMany, vcn: 0, destinationLcn: 5000, clusters: 80);
        Assert.Equal([new Extent(0, 5000, 80)], slab.GetSpan(hMany).ToArray());

        // Zero / negative cluster count or empty handle are safe no-ops.
        Assert.Equal(hMany, slab.ApplyMove(hMany, vcn: 0, destinationLcn: 1, clusters: 0));
        Assert.Equal(hMany, slab.ApplyMove(hMany, vcn: 0, destinationLcn: 1, clusters: -5));
        Assert.Equal(ExtentHandle.Empty, slab.ApplyMove(ExtentHandle.Empty, vcn: 0, destinationLcn: 1, clusters: 5));
    }

    [Fact]
    public void ExactSlabBoundaryRolloverAndIndependentCloneWorkCorrectly()
    {
        var slab = new ExtentSlab(slabShift: 6); // 64 extents per slab
        ExtentHandle first = slab.Add(Enumerable.Range(0, 62).Select(i => new Extent(i, i * 10, 1)).ToArray());
        Assert.Equal(1, slab.SlabCount);

        // Next 5 extents do not fit in remaining 2 slots -> must roll over to slab 1 at offset 64.
        Extent[] five =
        [
            new Extent(0, 10, 1),
            new Extent(1, 20, 1),
            new Extent(2, 30, 1),
            new Extent(3, 40, 1),
            new Extent(4, 50, 1)
        ];
        ExtentHandle second = slab.Add(five);
        Assert.Equal(2, slab.SlabCount);
        Assert.Equal(64, second.Offset);
        Assert.Equal(62, slab.GetSpan(first).Length);
        Assert.Equal(five, slab.GetSpan(second).ToArray());

        ExtentSlab clone = slab.Clone();
        slab.Update(second, [new Extent(0, 999, 5)]);
        Assert.Equal(999, slab.GetSpan(second)[0].Lcn);
        Assert.Equal(10, clone.GetSpan(second)[0].Lcn);
    }

    [Fact]
    public void ApplyMoveMatchesReferenceImplementationUnderRandomFuzzing()
    {
        var rng = new Random(4242);
        var slab = new ExtentSlab(slabShift: 8);
        const int fileCount = 100;
        var handles = new ExtentHandle[fileCount];
        var reference = new Extent[fileCount][];

        for (int f = 0; f < fileCount; f++)
        {
            int count = rng.Next(1, 38);
            var list = new List<Extent>(count);
            long vcn = 0;
            for (int e = 0; e < count; e++)
            {
                long len = rng.Next(1, 20);
                long lcn = rng.Next(10) == 0 ? -1 : rng.Next(0, 100_000);
                list.Add(new Extent(vcn, lcn, len));
                vcn += len;
            }
            reference[f] = RawMftScanner.MergeAdjacent(list.ToArray());
            handles[f] = slab.Add(reference[f]);
        }

        for (int step = 0; step < 500; step++)
        {
            int f = rng.Next(fileCount);
            Extent[] cur = reference[f];
            long totalLen = cur[^1].Vcn + cur[^1].Length;
            long vcn = rng.NextInt64(0, totalLen);
            long clusters = rng.NextInt64(1, Math.Min(40, totalLen - vcn) + 1);
            long destLcn = rng.Next(0, 200_000);

            handles[f] = slab.ApplyMove(handles[f], vcn, destLcn, clusters);
            reference[f] = ApplyReferenceMove(cur, vcn, destLcn, clusters);

            Assert.Equal(reference[f], slab.GetSpan(handles[f]).ToArray());
        }
    }

    private static Extent[] ApplyReferenceMove(Extent[] extents, long vcn, long destinationLcn, long clusters)
    {
        var updated = new List<Extent>(extents.Length + 2);
        foreach (var e in extents)
        {
            long a = Math.Max(e.Vcn, vcn);
            long b = Math.Min(e.Vcn + e.Length, vcn + clusters);
            if (a >= b) { updated.Add(e); continue; }
            if (a > e.Vcn) updated.Add(new Extent(e.Vcn, e.Lcn, a - e.Vcn));
            updated.Add(new Extent(a, destinationLcn + a - vcn, b - a));
            if (b < e.Vcn + e.Length) updated.Add(new Extent(b, e.Lcn + b - e.Vcn, e.Vcn + e.Length - b));
        }
        return RawMftScanner.MergeAdjacent(updated.ToArray());
    }
}
