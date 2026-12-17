using System.Buffers;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Planning;

/// <summary>
/// Persistent data-oriented state for a pack pass. Sources are stored in ascending
/// physical order and consumed from the tail; free ranges are consumed from the head.
/// Every destination therefore comes from the original bitmap and never depends on
/// source space produced by an unverified move.
/// </summary>
internal sealed class PackPlanningState
{
    private readonly FileTable files;
    private readonly PackSource[] sources;
    private readonly ClusterRange[] destinations;
    private readonly IReadOnlySet<ulong>? blockedFiles;
    private PriorityQueue<ClusterRange, long>? releasedDestinations;
    private int sourceIndex;
    private long sourceRemaining;
    private int destinationIndex;
    private long destinationOffset;

    private PackPlanningState(FileTable files, PackSource[] sources, ClusterRange[] destinations,
        IReadOnlySet<ulong>? blockedFiles, int filesConsidered, int filesBlocked)
    {
        this.files = files;
        this.sources = sources;
        this.destinations = destinations;
        this.blockedFiles = blockedFiles;
        sourceIndex = sources.Length - 1;
        FilesConsidered = filesConsidered;
        FilesBlocked = filesBlocked;
    }

    public int FilesConsidered { get; }
    public int FilesBlocked { get; }
    public int SourceCount => sources.Length;
    public int SourcesConsumed => sources.Length - Math.Max(0, sourceIndex + 1);

    public static PackPlanningState Create(VolumeLayout layout, JobRequest request, PathRules rules,
        IReadOnlySet<ulong>? blockedFiles, ClusterRange[] destinations, Action<int>? indexProgress, Action<long, long>? sortProgress,
        Action checkpoint, CancellationToken cancellationToken)
    {
        var files = layout.Table;
        long firstDestination = destinations.Length == 0 ? long.MaxValue : destinations[0].Start;
        byte[] eligible = ArrayPool<byte>.Shared.Rent(Math.Max(1, files.Count));
        int sourceCount = 0, considered = 0, blocked = 0;
        try
        {
            for (int index = 0; index < files.Count; index++)
            {
                if ((index & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    checkpoint(); indexProgress?.Invoke(index);
                }
                ref readonly FileEntry file = ref files[index];
                bool candidate = rules.IsSelected(files, index)
                    && (file.Flags & (StreamFlags.Metadata | StreamFlags.Directory)) == 0
                    && file.Size >= request.MinimumFileBytes
                    && (request.MaximumFileBytes == 0 || file.Size <= request.MaximumFileBytes);
                if (!candidate) { eligible[index] = 0; continue; }
                considered++;
                if (!file.Movable || rules.IsExcluded(files, index) || blockedFiles?.Contains(file.FileId) == true)
                {
                    eligible[index] = 0; blocked++; continue;
                }
                eligible[index] = 1;
                foreach (var extent in files.GetExtents(index))
                    if (!extent.IsSparse && extent.Lcn > firstDestination && extent.End <= layout.TotalClusters &&
                        BitmapOperations.CountRange(layout.Bitmap, extent.Lcn, extent.Length) == extent.Length)
                        sourceCount = checked(sourceCount + 1);
            }
            indexProgress?.Invoke(files.Count);

            var sources = GC.AllocateUninitializedArray<PackSource>(sourceCount);
            int position = 0;
            ulong maxLcn = 0;
            for (int index = 0; index < files.Count; index++)
            {
                if (eligible[index] == 0) continue;
                foreach (var extent in files.GetExtents(index))
                {
                    if (extent.IsSparse || extent.Lcn <= firstDestination || extent.End > layout.TotalClusters ||
                        BitmapOperations.CountRange(layout.Bitmap, extent.Lcn, extent.Length) != extent.Length) continue;
                    ulong lcn = (ulong)extent.Lcn;
                    if (lcn > maxLcn) maxLcn = lcn;
                    sources[position++] = new(index, extent.Vcn, extent.Lcn, extent.Length);
                }
            }
            if (position != sources.Length) Array.Resize(ref sources, position);
            PackSourceRadixSort.Sort(sources, maxLcn, sortProgress, checkpoint, cancellationToken);
            // Drop any overlapping extents introduced by live MFT scan mutation so source LCNs stay strictly disjoint.
            if (sources.Length > 1)
            {
                int kept = 1;
                long prevEnd = sources[0].Lcn + sources[0].Length;
                for (int i = 1; i < sources.Length; i++)
                {
                    if (sources[i].Lcn < prevEnd) continue;
                    sources[kept++] = sources[i];
                    prevEnd = sources[i].Lcn + sources[i].Length;
                }
                if (kept != sources.Length) Array.Resize(ref sources, kept);
            }
            return new(files, sources, destinations, blockedFiles, considered, blocked);
        }
        finally { ArrayPool<byte>.Shared.Return(eligible); }
    }

    public void ReleaseDestination(long start, long length)
    {
        if (length <= 0) return;
        releasedDestinations ??= new PriorityQueue<ClusterRange, long>();
        releasedDestinations.Enqueue(new ClusterRange(start, length), start);
    }

    public MovePlan NextBatch(long maximumClusters, long chunkClusters, int maximumMoves)
    {
        using var moves = new PooledBuffer<PlannedMove>(maximumMoves);
        long planned = 0;
        while (sourceIndex >= 0 && maximumClusters > 0 && moves.Count < maximumMoves)
        {
            ref readonly var source = ref sources[sourceIndex];
            ref readonly FileEntry file = ref files[source.FileIndex];
            if ((file.Flags & StreamFlags.Excluded) != 0 || blockedFiles?.Contains(file.FileId) == true)
            {
                sourceRemaining = 0;
                sourceIndex--;
                continue;
            }
            if (!TryPeekNextDestination(out long target, out long available, out bool fromReleased)) break;

            // Sources are globally descending and destinations are globally ascending.
            // If the earliest available hole is not below this source, it cannot be used
            // by any remaining source either.
            if (target >= source.Lcn) break;

            if (sourceRemaining == 0) sourceRemaining = source.Length;
            long count;
            if (fromReleased)
            {
                var recycled = releasedDestinations!.Dequeue();
                long rangeStart = recycled.Start, rangeLength = recycled.Length;
                while (releasedDestinations.TryPeek(out var adjacent, out _) && adjacent.Start == rangeStart + rangeLength)
                {
                    releasedDestinations.Dequeue();
                    rangeLength += adjacent.Length;
                }
                count = Math.Min(Math.Min(chunkClusters, sourceRemaining), Math.Min(maximumClusters, rangeLength));
                if (count <= 0) throw new InvalidOperationException("Pack cursor failed to make progress.");
                if (count < rangeLength)
                    releasedDestinations.Enqueue(new ClusterRange(rangeStart + count, rangeLength - count), rangeStart + count);
            }
            else
            {
                count = Math.Min(Math.Min(chunkClusters, sourceRemaining), Math.Min(maximumClusters, available));
                if (count <= 0) throw new InvalidOperationException("Pack cursor failed to make progress.");
                destinationOffset += count;
                if (destinationOffset == destinations[destinationIndex].Length)
                {
                    destinationIndex++;
                    destinationOffset = 0;
                }
            }

            long sourceLcn = source.Lcn + sourceRemaining - count;
            long sourceVcn = source.Vcn + sourceRemaining - count;
            moves.Add(new(file.FileId, source.FileIndex, sourceVcn, sourceLcn, target, count));
            planned += count;
            maximumClusters -= count;
            sourceRemaining -= count;

            if (sourceRemaining == 0) sourceIndex--;
        }
        return new(moves.ToArray(), planned, FilesConsidered, FilesBlocked,
            "Tail-to-hole pack plan. Physical source and destination cursors persist across execution windows; rejected destinations are recycled in physical order.");
    }

    private bool TryPeekNextDestination(out long start, out long length, out bool fromReleased)
    {
        bool hasOriginal = destinationIndex < destinations.Length;
        long originalStart = hasOriginal ? destinations[destinationIndex].Start + destinationOffset : long.MaxValue;
        ClusterRange recycled = default;
        bool hasReleased = releasedDestinations is { Count: > 0 } && releasedDestinations.TryPeek(out recycled, out _);
        if (!hasOriginal && !hasReleased)
        {
            start = 0; length = 0; fromReleased = false;
            return false;
        }
        if (hasReleased && (!hasOriginal || recycled.Start <= originalStart))
        {
            start = recycled.Start;
            length = recycled.Length;
            fromReleased = true;
            return true;
        }
        start = originalStart;
        length = destinations[destinationIndex].Length - destinationOffset;
        fromReleased = false;
        return true;
    }

    private readonly record struct PackSource(int FileIndex, long Vcn, long Lcn, long Length);

    private static class PackSourceRadixSort
    {
        private const int Radix = 1 << 16;
        private const int Passes = 4;

        public static void Sort(PackSource[] values, ulong maxLcn, Action<long, long>? progress, Action checkpoint, CancellationToken token)
        {
            int activePasses = maxLcn <= 0xFFFFUL ? 1 : maxLcn <= 0xFFFF_FFFFUL ? 2 : maxLcn <= 0xFFFF_FFFF_FFFFUL ? 3 : Passes;
            long total = (long)values.Length * activePasses;
            progress?.Invoke(0, total);
            if (values.Length < 2) { progress?.Invoke(total, total); return; }
            if (values.Length < 4096)
            {
                Array.Sort(values, static (a, b) => a.Lcn.CompareTo(b.Lcn));
                progress?.Invoke(total, total); return;
            }

            int len = values.Length;
            var scratch = ArrayPool<PackSource>.Shared.Rent(len);
            var counts = ArrayPool<int>.Shared.Rent(Radix);
            try
            {
                PackSource[] input = values, output = scratch;
                Span<int> countsSpan = counts.AsSpan(0, Radix);
                for (int pass = 0; pass < activePasses; pass++)
                {
                    token.ThrowIfCancellationRequested(); checkpoint();
                    countsSpan.Clear();
                    int shift = pass * 16;
                    ReadOnlySpan<PackSource> inSpan = input.AsSpan(0, len);
                    Span<PackSource> outSpan = output.AsSpan(0, len);
                    for (int blockStart = 0; blockStart < len; blockStart += 1 << 20)
                    {
                        token.ThrowIfCancellationRequested();
                        int blockEnd = Math.Min(len, blockStart + (1 << 20));
                        for (int index = blockStart; index < blockEnd; index++)
                            countsSpan[(int)(((ulong)inSpan[index].Lcn >> shift) & 0xFFFF)]++;
                    }
                    int offset = 0;
                    for (int bucket = 0; bucket < Radix; bucket++)
                    {
                        int count = countsSpan[bucket]; countsSpan[bucket] = offset; offset += count;
                    }
                    for (int blockStart = 0; blockStart < len; blockStart += 1 << 20)
                    {
                        token.ThrowIfCancellationRequested();
                        int blockEnd = Math.Min(len, blockStart + (1 << 20));
                        for (int index = blockStart; index < blockEnd; index++)
                        {
                            var value = inSpan[index];
                            outSpan[countsSpan[(int)(((ulong)value.Lcn >> shift) & 0xFFFF)]++] = value;
                        }
                    }
                    (input, output) = (output, input);
                    progress?.Invoke((long)(pass + 1) * len, total);
                }
                if (!ReferenceEquals(input, values)) input.AsSpan(0, len).CopyTo(values);
            }
            finally
            {
                ArrayPool<PackSource>.Shared.Return(scratch);
                ArrayPool<int>.Shared.Return(counts);
            }
        }
    }
}
