using System.Globalization;
using Tedd.Defrag.Core;
using Tedd.TUI;

namespace Tedd.Defrag.Cli.Tui;

internal enum SpeedDiskBlockKind
{
    Unused,
    Used,
    Fragmented,
    Metadata,
    Unmovable,
    Reading,
    Writing,
    Scanning
}

internal readonly record struct SpeedDiskGlyph(char Symbol, TuiColor Foreground, TuiColor Background);

internal static class SpeedDiskMap
{
    public const char UsedChar = '■';       // CP437 0xFE — classic Speed Disk used block
    public const char FragmentedChar = '▒'; // CP437 0xB1 — fragmented used block
    public const char UnusedChar = '░';     // CP437 0xB0 — speckled unused space
    public const char MetadataChar = 'M';   // NTFS MFT / directory indexes
    public const char UnmovableChar = 'X';  // Classic Speed Disk unmovable/system block
    public const char ReadingChar = 'r';    // Classic Speed Disk active read head
    public const char WritingChar = 'W';    // Classic Speed Disk active write/verify head
    public const char ScanningChar = '·';   // Unscanned cluster during live scan

    public static MapCell AggregateBlock(MapCell[] map, int blockIndex, int totalBlocks)
    {
        if (map.Length == 0 || totalBlocks <= 0) return default;
        int start = (int)((long)blockIndex * map.Length / totalBlocks);
        int end = (int)((long)(blockIndex + 1) * map.Length / totalBlocks);
        if (end <= start) end = Math.Min(map.Length, start + 1);

        long clusters = 0, allocated = 0, fragmented = 0, metadata = 0, excluded = 0, moving = 0, verified = 0, unknown = 0;
        for (int i = start; i < end; i++)
        {
            ref readonly var c = ref map[i];
            clusters += c.Clusters;
            allocated += c.Allocated;
            fragmented += c.Fragmented;
            metadata += c.Metadata;
            excluded += c.Excluded;
            moving += c.Moving;
            verified += c.Verified;
            unknown += c.Unknown;
        }
        return new(clusters, allocated, fragmented, metadata, excluded, moving, verified, unknown);
    }

    public static SpeedDiskBlockKind Classify(in MapCell cell)
    {
        if (cell.Clusters <= 0) return SpeedDiskBlockKind.Unused;
        if (cell.Unknown > 0 && cell.Unknown >= cell.Clusters / 2) return SpeedDiskBlockKind.Scanning;
        if (cell.Moving > 0) return SpeedDiskBlockKind.Reading;
        if (cell.Verified > 0) return SpeedDiskBlockKind.Writing;
        if (cell.Allocated <= 0) return cell.Unknown > 0 ? SpeedDiskBlockKind.Scanning : SpeedDiskBlockKind.Unused;
        long known = Math.Max(1, cell.Clusters - cell.Unknown);
        if (cell.Metadata > known / 8) return SpeedDiskBlockKind.Metadata;
        if (cell.Allocated < known - cell.Allocated) return SpeedDiskBlockKind.Unused;
        if (cell.Excluded > cell.Allocated / 3) return SpeedDiskBlockKind.Unmovable;
        if (cell.Fragmented > 0) return SpeedDiskBlockKind.Fragmented;
        return SpeedDiskBlockKind.Used;
    }

    public static SpeedDiskGlyph GlyphFor(SpeedDiskBlockKind kind, SpeedDiskPalette palette) => kind switch
    {
        SpeedDiskBlockKind.Used => new(UsedChar, palette.MapUsedFg, palette.MapBg),
        SpeedDiskBlockKind.Fragmented => new(FragmentedChar, palette.MapFragmentedFg, palette.MapBg),
        SpeedDiskBlockKind.Metadata => new(MetadataChar, palette.MapMetadataFg, palette.MapBg),
        SpeedDiskBlockKind.Unmovable => new(UnmovableChar, palette.MapUnmovableFg, palette.MapBg),
        SpeedDiskBlockKind.Reading => new(ReadingChar, palette.MapReadingFg, palette.MapReadingBg),
        SpeedDiskBlockKind.Writing => new(WritingChar, palette.MapWritingFg, palette.MapWritingBg),
        SpeedDiskBlockKind.Scanning => new(ScanningChar, palette.MapScanningFg, palette.MapBg),
        _ => new(UnusedChar, palette.MapUnusedFg, palette.MapBg)
    };

    public static (long StartCluster, long ClusterCount) ClusterRangeForBlock(long totalClusters, int blockIndex, int totalBlocks)
    {
        if (totalClusters <= 0 || totalBlocks <= 0) return (0, 0);
        int clamped = Math.Clamp(blockIndex, 0, totalBlocks - 1);
        long start = (long)((double)clamped * totalClusters / totalBlocks);
        long next = (long)((double)(clamped + 1) * totalClusters / totalBlocks);
        long count = Math.Max(1, Math.Min(totalClusters - start, next - start));
        return (start, count);
    }

    public static long ClustersPerBlock(long totalClusters, int totalBlocks)
    {
        if (totalClusters <= 0 || totalBlocks <= 0) return 0;
        return Math.Max(1, (totalClusters + totalBlocks - 1) / totalBlocks);
    }

    public static long EstimateActiveCluster(JobSnapshot? snapshot, long totalClusters)
    {
        if (snapshot is null || totalClusters <= 0) return 0;
        if (snapshot.Map is { Length: > 0 } map)
        {
            for (int i = 0; i < map.Length; i++)
            {
                if (map[i].Moving > 0 || map[i].Verified > 0)
                    return (long)((double)i * totalClusters / map.Length);
            }
        }
        double fraction = Math.Clamp(snapshot.TotalProgress ?? snapshot.Progress, 0, 1);
        return (long)(fraction * totalClusters);
    }

    public static string FormatBlockScale(long totalClusters, int bytesPerCluster, int totalBlocks, int maxWidth)
    {
        if (totalClusters <= 0 || totalBlocks <= 0)
            return "1 block = awaiting scan";
        long perBlock = ClustersPerBlock(totalClusters, totalBlocks);
        string clusterText = perBlock == 1 ? "1 cluster" : $"{perBlock.ToString("N0", CultureInfo.InvariantCulture)} clusters";
        if (bytesPerCluster > 0)
        {
            long bytes = perBlock > long.MaxValue / bytesPerCluster ? long.MaxValue : perBlock * bytesPerCluster;
            string full = $"1 block = {clusterText} ({Format.Bytes(bytes)})";
            if (full.Length <= maxWidth) return full;
        }
        string compact = $"1 block = {clusterText}";
        if (compact.Length <= maxWidth) return compact;
        return $"■ = {perBlock.ToString("N0", CultureInfo.InvariantCulture)} cl.";
    }

    public static string DescribeBlock(in MapCell cell)
    {
        if (cell.Clusters <= 0) return "Empty";
        if (cell.Unknown >= cell.Clusters) return "Scanning...";
        if (cell.Allocated <= 0) return "Unused (free space)";
        double n = cell.Clusters;
        var parts = new List<string>(5) { $"{Pct(cell.Allocated / n)} used" };
        if (cell.Fragmented > 0) parts.Add($"{Pct(cell.Fragmented / n)} frag");
        if (cell.Metadata > 0) parts.Add($"{Pct(cell.Metadata / n)} meta");
        if (cell.Excluded > 0) parts.Add($"{Pct(cell.Excluded / n)} unmovable");
        if (cell.Moving > 0) parts.Add("reading");
        if (cell.Verified > 0) parts.Add("writing");
        return string.Join(", ", parts);
    }

    private static string Pct(double ratio)
    {
        double clamped = Math.Clamp(ratio, 0, 1);
        if (clamped > 0 && clamped < 0.01) return "<1%";
        return $"{Math.Round(clamped * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}%";
    }
}
