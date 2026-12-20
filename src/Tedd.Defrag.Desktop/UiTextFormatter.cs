using System.Globalization;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// Produces plain-language status headlines, volume labels, and cluster-index-free map descriptions
/// so the UI always explains what is happening without exposing raw LCN numbers or internal jargon.
/// </summary>
public static class UiTextFormatter
{
    public static string OperationName(Operation operation) => operation switch
    {
        Operation.Analyze => "Analysis",
        Operation.MinimumWrite => "Minimum-write defrag",
        Operation.FilesOnly => "Defragment files",
        Operation.Pack => "Pack toward beginning",
        Operation.PackAndDefrag => "Pack + defragment",
        Operation.Alphabetical => "Alphabetical layout",
        Operation.Size => "Order by size",
        Operation.Created => "Order by creation time",
        Operation.Modified => "Order by modification time",
        Operation.Extension => "Order by extension",
        Operation.DirectoryLocality => "Directory locality",
        Operation.PrepareShrink => "Prepare for shrink",
        Operation.ReTrim => "ReTRIM",
        Operation.SlabConsolidate => "Slab consolidation",
        Operation.Automatic => "Windows automatic",
        Operation.OptimizeMft => "Optimize movable MFT",
        Operation.DirectoryIndexes => "Directory indexes",
        Operation.ZeroFreeSpace => "Prepare virtual disk (zero)",
        Operation.WindowsDefrag => "Windows defrag",
        _ => operation.ToString()
    };

    public static string StateLabel(JobState state) => state switch
    {
        JobState.Queued => "Queued",
        JobState.Scanning => "Analyzing",
        JobState.Planning => "Planning",
        JobState.Running => "Optimizing",
        JobState.Paused => "Paused",
        JobState.WaitingForIdle => "Waiting for idle",
        JobState.Completed => "Complete",
        JobState.Partial => "Partial",
        JobState.Cancelled => "Cancelled",
        JobState.Failed => "Failed",
        JobState.Interrupted => "Interrupted",
        _ => state.ToString()
    };

    public static string MediaLabel(VolumeInfo? volume) => volume?.SeekPenalty switch
    {
        true when volume.TrimEnabled == true => "HDD · TRIM",
        true => "HDD",
        false when volume.TrimEnabled == true => "SSD · TRIM",
        false => "SSD",
        _ => "Storage"
    };

    public static string MediaShortName(VolumeInfo? volume) => volume?.SeekPenalty switch
    {
        true => "HDD",
        false => "SSD",
        _ => "Drive"
    };

    public static string FormatVolumeSubtitle(VolumeInfo? volume, DateTimeOffset? observedAt, bool isScanning, double scanProgress, bool isTerminal)
    {
        if (volume == null) return "Connect a volume and refresh to begin.";
        string baseInfo = $"{volume.FileSystem} · {MediaShortName(volume)} · {Format.Bytes(volume.SizeBytes)}";
        if (isScanning && !isTerminal)
            return $"{baseInfo} · Analyzing {FormatPercent(scanProgress)}";
        if (observedAt.HasValue)
            return $"{baseInfo} · Updated {observedAt.Value.ToLocalTime():HH:mm:ss}";
        return $"{baseInfo} · Ready to analyze";
    }

    public static string FormatMapSubtitle(DateTimeOffset? observedAt, bool isScanning, bool isRunning, double scanProgress, bool isTerminal)
    {
        if (isScanning && !isTerminal)
            return $"Live scan · {FormatPercent(scanProgress)} analyzed";
        if (isRunning)
            return "Live view · updating as files move";
        if (observedAt.HasValue)
            return $"Updated {observedAt.Value.ToLocalTime():HH:mm:ss}";
        return "Analyze to visualize drive layout";
    }

    public static string FormatProgressBadge(JobSnapshot snapshot)
    {
        if (snapshot.IsTerminal) return StateLabel(snapshot.State).ToUpperInvariant();
        if (snapshot.TotalProgress is { } total)
        {
            if (total is > 0 and < 0.01) return "<1%";
            return FormatPercent(total);
        }
        return StateLabel(snapshot.State).ToUpperInvariant();
    }

    public static (string Headline, string Detail) DescribeActivity(JobSnapshot snapshot)
    {
        string op = OperationName(snapshot.Operation);
        bool compressing = !snapshot.IsTerminal
            && !string.IsNullOrWhiteSpace(snapshot.CompressionStatus)
            && !snapshot.CompressionStatus.Equals("Not configured", StringComparison.OrdinalIgnoreCase)
            && !snapshot.CompressionStatus.StartsWith("Completed", StringComparison.OrdinalIgnoreCase)
            && !snapshot.CompressionStatus.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase)
            && snapshot.State == JobState.Scanning
            && snapshot.ObservedAt == null
            && snapshot.CompressionFilesWaiting > 0;

        string headline = snapshot.State switch
        {
            JobState.Queued => $"Starting {op.ToLowerInvariant()}…",
            JobState.Scanning when compressing => "Compressing files",
            JobState.Scanning => snapshot.Operation == Operation.Analyze
                ? "Analyzing drive"
                : snapshot.ObservedAt.HasValue ? "Verifying updated layout" : "Analyzing drive",
            JobState.Planning => "Planning file moves",
            JobState.Running => $"{op} in progress",
            JobState.Paused => $"{op} paused",
            JobState.WaitingForIdle => "Waiting for system idle",
            JobState.Completed => $"{op} complete",
            JobState.Partial => $"{op} finished with notes",
            JobState.Cancelled => $"{op} cancelled",
            JobState.Failed => $"{op} failed",
            JobState.Interrupted => $"{op} interrupted",
            _ => op
        };

        string detail = BuildActivityDetail(snapshot, compressing);
        return (headline, detail);
    }

    private static string BuildActivityDetail(JobSnapshot snapshot, bool compressing)
    {
        if (compressing)
        {
            string current = string.IsNullOrWhiteSpace(snapshot.CompressionCurrentPath)
                ? snapshot.CompressionStatus ?? "Applying compression"
                : ShortenPath(snapshot.CompressionCurrentPath, 76);
            return snapshot.CompressionFilesMatched > 0
                ? $"{snapshot.CompressionFilesProcessed:N0} of {snapshot.CompressionFilesMatched:N0} files · {current}"
                : current;
        }

        string rate = FormatLiveRate(snapshot);
        string msg = string.IsNullOrWhiteSpace(snapshot.Message) ? StateLabel(snapshot.State) : snapshot.Message.Trim();

        if (!snapshot.IsTerminal && snapshot.State == JobState.Running)
        {
            string progressNote = snapshot.BytesMoved > 0 ? $"{Format.Bytes(snapshot.BytesMoved)} moved" : "";
            string fileOrMsg = LooksLikePath(msg) ? $"Moving {ShortenPath(msg, 72)}" : msg;
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(fileOrMsg)) parts.Add(fileOrMsg);
            if (!string.IsNullOrEmpty(progressNote) && !fileOrMsg.Contains(progressNote, StringComparison.OrdinalIgnoreCase))
                parts.Add(progressNote);
            if (!string.IsNullOrEmpty(rate)) parts.Add(rate);
            return string.Join(" · ", parts);
        }

        if (!snapshot.IsTerminal && snapshot.State == JobState.Scanning)
        {
            var parts = new List<string>(2) { msg };
            if (!string.IsNullOrEmpty(rate)) parts.Add(rate);
            return string.Join(" · ", parts);
        }

        return msg;
    }

    public static string FormatLiveRate(JobSnapshot snapshot)
    {
        WorkProgress? progress = snapshot.State switch
        {
            JobState.Running => snapshot.Diagnostics?.Execution,
            JobState.Scanning => snapshot.Diagnostics?.Scan,
            JobState.Planning => snapshot.Diagnostics?.Planning,
            _ => null
        };
        if (progress == null || progress.ElapsedMilliseconds <= 0) return "";
        if (progress.BytesProcessed > 0)
            return $"{Format.Bytes((long)(progress.BytesProcessed * 1000d / progress.ElapsedMilliseconds))}/s";
        return "";
    }

    public static string FormatFooterStatus(JobSnapshot? snapshot, VolumeInfo? volume)
    {
        if (volume == null) return "●  No available volumes";
        if (snapshot == null) return $"●  {volume.Root} ready";
        var (headline, _) = DescribeActivity(snapshot);
        if (!snapshot.IsTerminal && snapshot.TotalProgress is { } total)
        {
            string pct = total is > 0 and < 0.01 ? "<1%" : FormatPercent(total);
            return $"●  {volume.Root} · {headline} ({pct})";
        }
        return $"●  {volume.Root} · {headline}";
    }

    public static string FormatMapRange(long startCluster, long clusterCount, long totalClusters, int bytesPerCluster, bool isSampled)
    {
        if (totalClusters <= 0 || clusterCount <= 0 || clusterCount >= totalClusters)
            return "Full volume";

        double startPct = Math.Clamp((double)startCluster / totalClusters * 100.0, 0.0, 100.0);
        double endPct = Math.Clamp((double)(startCluster + clusterCount) / totalClusters * 100.0, startPct, 100.0);
        double zoom = totalClusters / (double)clusterCount;
        string pctRange = FormatPercentRange(startPct, endPct);
        string size = bytesPerCluster > 0 ? $" · {Format.Bytes(SafeMultiply(clusterCount, bytesPerCluster))}" : "";
        string sampled = isSampled ? " · preview" : "";
        return $"{pctRange} of volume{size} · {zoom:0.#}×{sampled}";
    }

    public static string FormatHoverHeader(long startCluster, long length, long totalClusters, int bytesPerCluster)
    {
        if (totalClusters <= 0 || length <= 0) return "Drive area";
        double pct = Math.Clamp((double)startCluster / totalClusters * 100.0, 0.0, 100.0);
        string pos = pct < 0.05 ? "Start of volume" : $"{pct:0.#}% into volume";
        if (bytesPerCluster > 0)
        {
            long bytes = SafeMultiply(length, bytesPerCluster);
            return $"{pos} · {Format.Bytes(bytes)}";
        }
        return pos;
    }

    public static string FormatHoverSummary(in MapCell cell)
    {
        if (cell.Unknown > 0) return "Scanning this area…";
        if (cell.Clusters <= 0 || cell.Allocated <= 0) return "Free space";

        double n = cell.Clusters;
        var parts = new List<string>(4) { $"{FormatShare(cell.Allocated / n)} used" };
        if (cell.Fragmented > 0) parts.Add($"{FormatShare(cell.Fragmented / n)} fragmented");
        if (cell.Metadata > 0) parts.Add($"{FormatShare(cell.Metadata / n)} metadata");
        if (cell.Excluded > 0) parts.Add($"{FormatShare(cell.Excluded / n)} immovable");
        return string.Join(" · ", parts);
    }

    public static string FormatAreaTitle(long startCluster, long length, long totalClusters, int bytesPerCluster)
    {
        if (totalClusters <= 0 || length <= 0) return "Files in this area";
        double pct = Math.Clamp((double)startCluster / totalClusters * 100.0, 0.0, 100.0);
        string pos = pct < 0.05 ? "start of volume" : $"{pct:0.#}% into volume";
        return bytesPerCluster > 0
            ? $"Files at {pos} · {Format.Bytes(SafeMultiply(length, bytesPerCluster))}"
            : $"Files at {pos}";
    }

    private static string FormatShare(double ratio)
    {
        double clamped = Math.Clamp(ratio, 0, 1);
        if (clamped > 0 && clamped < 0.01) return "<1%";
        return FormatPercent(clamped);
    }

    private static string FormatPercent(double ratio) =>
        $"{Math.Round(Math.Clamp(ratio, 0, 1) * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}%";

    public static string FormatFragments(int extents) => extents switch
    {
        <= 1 => "Contiguous",
        _ => $"{extents:N0} fragments"
    };

    public static string FormatHighlightedFile(MapFileSelection selection)
    {
        string stream = selection.Stream.Length == 0 ? "" : selection.Stream;
        return $"{selection.Path}{stream} · {Format.Bytes(selection.Bytes)} · {FormatFragments(selection.Extents)}";
    }

    public static string FormatHistoryEntry(DateTimeOffset updatedAt, string volume, Operation operation, JobState state) =>
        $"{updatedAt.ToLocalTime():MM-dd HH:mm:ss} · {volume} · {OperationName(operation)} · {StateLabel(state)}";

    private static string FormatPercentRange(double startPct, double endPct)
    {
        if (endPct - startPct < 1.0)
            return $"{startPct:0.0}%–{endPct:0.0}%";
        return $"{startPct:0}%–{endPct:0}%";
    }

    private static bool LooksLikePath(string value) =>
        value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/');

    private static string ShortenPath(string path, int maxLength)
    {
        if (path.Length <= maxLength) return path;
        int rootEnd = path.IndexOf('\\');
        if (rootEnd is > 0 and < 6)
        {
            int tailLen = Math.Max(8, maxLength - rootEnd - 3);
            return path[..(rootEnd + 1)] + "…" + path[^tailLen..];
        }
        return "…" + path[^(maxLength - 1)..];
    }

    private static long SafeMultiply(long count, int bytesPerCluster)
    {
        if (count <= 0 || bytesPerCluster <= 0) return 0;
        return count > long.MaxValue / bytesPerCluster ? long.MaxValue : count * bytesPerCluster;
    }
}
