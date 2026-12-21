using Tedd.Defrag.Core;

namespace Tedd.Defrag.Visualization;

public static class MapAggregator
{
    /// <summary>Caller owns the cells. No allocation in aggregation; cells represent mixtures, not exclusive states.</summary>
    public static void Build(VolumeLayout layout, Span<MapCell> cells, long start = 0, long length = 0)
    {
        if (cells.IsEmpty) return;
        if (length == 0) length = layout.TotalClusters - start;
        if (start < 0 || length < 0 || start > layout.TotalClusters - length) throw new ArgumentOutOfRangeException(nameof(start));
        cells.Clear();
        long step = Math.Max(1, (length + cells.Length - 1) / cells.Length), end = start + length;
        for (int i = 0; i < cells.Length; i++)
        {
            long pos = start + i * step, count = Math.Clamp(end - pos, 0, step);
            if (count == 0) continue;
            long occupied = count >= 512 && (pos & 7) == 0 && (count & 7) == 0
                ? BitmapKernel.CountAllocated(layout.Bitmap.AsSpan((int)(pos >> 3), (int)(count >> 3)))
                : BitmapOperations.CountRange(layout.Bitmap, pos, count);
            cells[i] = new(count, occupied, 0, 0, 0, 0, 0);
        }
        var table = layout.Table;
        for (int index = 0; index < table.Count; index++)
        {
            ref readonly FileEntry file = ref table[index];
            AddExtents(table.GetExtents(index), file.Fragmented, file.Movable, file.Flags, cells, layout.TotalClusters, start, length);
        }
    }

    /// <summary>Add one observed stream's classifications to an existing allocation map.</summary>
    public static void AddFile(FileLayout file, Span<MapCell> cells, long totalClusters, long start = 0, long length = 0)
        => AddExtents(file.Extents, file.Fragmented, file.Movable, file.Flags, cells, totalClusters, start, length);

    public static void AddExtents(ReadOnlySpan<Extent> extents, bool fragmented, bool movable, StreamFlags flags,
        Span<MapCell> cells, long totalClusters, long start = 0, long length = 0)
    {
        if (cells.IsEmpty) return;
        if (length == 0) length = totalClusters - start;
        if (start < 0 || length < 0 || start > totalClusters - length) throw new ArgumentOutOfRangeException(nameof(start));
        long step = Math.Max(1, (length + cells.Length - 1) / cells.Length), end = start + length;
        bool metadata = (flags & (StreamFlags.Metadata | StreamFlags.Directory)) != 0,
            excluded = !movable || (flags & StreamFlags.Excluded) != 0;
        if (!fragmented && !metadata && !excluded) return;
        foreach (var extent in extents)
        {
            if (extent.IsSparse) continue;
            long a = Math.Max(start, extent.Lcn), b = Math.Min(end, extent.End);
            if (a >= b) continue;
            int first = (int)((a - start) / step), last = (int)((b - 1 - start) / step);
            for (int i = first; i <= last && i < cells.Length; i++)
            {
                long overlap = Math.Min(b, start + (i + 1) * step) - Math.Max(a, start + i * step);
                ref var cell = ref cells[i];
                cell = cell with {
                    Fragmented = Math.Min(cell.Allocated, cell.Fragmented + (fragmented ? overlap : 0)),
                    Metadata = Math.Min(cell.Allocated, cell.Metadata + (metadata ? overlap : 0)),
                    Excluded = Math.Min(cell.Allocated, cell.Excluded + (excluded ? overlap : 0)) };
            }
        }
    }
    public static void Activity(Span<MapCell> cells, long totalClusters, long start, long length, bool verified)
    {
        long step = Math.Max(1, (totalClusters + cells.Length - 1) / cells.Length);
        int first = (int)(start / step), last = (int)((start + length - 1) / step);
        for (int i = Math.Max(0, first); i <= last && i < cells.Length; i++)
        {
            long n = Math.Min(start + length, (i + 1) * step) - Math.Max(start, i * step);
            cells[i] = verified ? cells[i] with { Verified = n, Moving = 0 } : cells[i] with { Moving = n };
        }
    }
    public static uint Color(in MapCell c) => Color(c, MapPalette.Dark);

    public static uint Color(in MapCell c, MapPalette palette)
    {
        if (c.Clusters <= 0 || c.Unknown > 0) return palette.Canvas;
        if (c.Moving > 0) return palette.Moving;
        if (c.Verified > 0) return palette.Verified;
        if (c.Allocated <= 0) return palette.FreeSpace;

        // Classify the allocated portion of the cell so sparse leftover files in a mostly-free
        // cell retain their true category instead of falling back to ordinary allocation.
        uint content;
        if (c.Metadata > c.Allocated / 8) content = palette.Metadata;
        else if (c.Excluded > c.Allocated / 3) content = palette.Excluded;
        else if (c.Fragmented > 0)
        {
            // Density of fragmented-file clusters within this cell's allocated space, not extent
            // count or predicted performance. Keep ordinary allocation a separate hue.
            double density = Math.Clamp((double)c.Fragmented / c.Allocated, 0, 1);
            content = Blend(palette.FragmentedLow, palette.Fragmented, density);
        }
        else content = palette.Allocated;

        if (c.Allocated >= c.Clusters) return content;

        // Blend proportionally toward FreeSpace by occupancy so partially-free cells visually
        // reflect how much free space they contain rather than rendering as 100% solid.
        double occupancy = Math.Clamp((double)c.Allocated / c.Clusters, 0, 1);
        return Blend(palette.FreeSpace, content, occupancy);
    }

    private static uint Blend(uint from, uint to, double weight)
    {
        double inverse = 1.0 - weight;
        uint r = (uint)Math.Round(((from >> 16) & 255) * inverse + ((to >> 16) & 255) * weight);
        uint g = (uint)Math.Round(((from >> 8) & 255) * inverse + ((to >> 8) & 255) * weight);
        uint b = (uint)Math.Round((from & 255) * inverse + (to & 255) * weight);
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }
}
