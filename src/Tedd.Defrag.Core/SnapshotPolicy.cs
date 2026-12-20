using System.Text.Json.Serialization;

namespace Tedd.Defrag.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SnapshotDetectionState>))]
public enum SnapshotDetectionState { Unknown, None, Present }

[JsonConverter(typeof(JsonStringEnumConverter<SnapshotHandlingMode>))]
public enum SnapshotHandlingMode { Protect, Block, Allow }

public sealed record VolumeSnapshotInfo(
    SnapshotDetectionState State,
    int Count = 0,
    long DiffUsedBytes = 0,
    long DiffAllocatedBytes = 0,
    long DiffMaxBytes = 0,
    DateTimeOffset? OldestCreatedAt = null,
    DateTimeOffset? NewestCreatedAt = null,
    string? Detail = null)
{
    public bool HasSnapshots => State == SnapshotDetectionState.Present && Count > 0;
    public static VolumeSnapshotInfo Unknown(string? detail = null) => new(SnapshotDetectionState.Unknown, Detail: detail);
    public static VolumeSnapshotInfo None(long diffMaxBytes = 0, string? detail = null) => new(SnapshotDetectionState.None, 0, 0, 0, diffMaxBytes, Detail: detail);
}

public sealed record SnapshotActionResult(
    string Volume,
    VolumeSnapshotInfo Snapshots,
    int AffectedCount,
    string? CreatedSnapshotId,
    string Message);

public sealed record SnapshotPolicy
{
    public const int DefaultMaxFragmentMiB = 64;
    public const int VssBlockBytes = 16 * 1024;

    public SnapshotHandlingMode Mode { get; init; } = SnapshotHandlingMode.Protect;
    public bool ExcludeSystemVolumeInformation { get; init; } = true;
    public bool AlignToVssBlockSize { get; init; } = true;
    public long MaxFragmentBytes { get; init; } = DefaultMaxFragmentMiB * 1024L * 1024;
    public bool ClearBeforeAndCreateAfter { get; init; }

    public static SnapshotPolicy Default { get; } = new();

    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Select a valid drive snapshot handling mode.");
        if (MaxFragmentBytes < 0)
            throw new ArgumentException("Snapshot maximum fragment size must be zero or greater; zero means unlimited.");
        if (ClearBeforeAndCreateAfter && Mode == SnapshotHandlingMode.Block)
            throw new ArgumentException("Cannot clear and recreate snapshots while Snapshot handling is set to Block writes. Choose Protect or Allow instead.");
    }

    public static bool IsHighChurnOperation(Operation operation) => operation is
        Operation.Pack or
        Operation.PackAndDefrag or
        Operation.Alphabetical or
        Operation.Size or
        Operation.Created or
        Operation.Modified or
        Operation.Extension or
        Operation.DirectoryLocality or
        Operation.PrepareShrink or
        Operation.ZeroFreeSpace;

    public static bool HasMutatingWork(JobRequest request) =>
        request.Operation != Operation.Analyze ||
        request.CompressionTargets.Length > 0 ||
        request.DeduplicateBeforeDefrag;

    public static bool HasHighChurnWork(JobRequest request, VolumeInfo volume) =>
        IsHighChurnOperation(request.Operation) ||
        (request.CompressionTargets.Length > 0 && FileSystemCapabilities.Find(volume.FileSystem)?.SupportsCompression == true) ||
        (request.DeduplicateBeforeDefrag && FileSystemCapabilities.Find(volume.FileSystem)?.SupportsDeduplication == true);

    public static bool IsProtectionActive(JobRequest request, VolumeInfo volume) =>
        request.Snapshots.Mode == SnapshotHandlingMode.Protect && volume.Snapshots is { HasSnapshots: true };

    public static int AlignmentClusters(JobRequest request, VolumeInfo volume) =>
        IsProtectionActive(request, volume) &&
        request.Snapshots.AlignToVssBlockSize &&
        volume.BytesPerCluster is > 0 and < VssBlockBytes &&
        VssBlockBytes % volume.BytesPerCluster == 0
            ? VssBlockBytes / volume.BytesPerCluster
            : 1;

    public static long MaxFragmentClusters(JobRequest request, VolumeInfo volume) =>
        IsProtectionActive(request, volume) &&
        request.Snapshots.MaxFragmentBytes > 0 &&
        volume.BytesPerCluster > 0
            ? Math.Max(1, request.Snapshots.MaxFragmentBytes / volume.BytesPerCluster)
            : 0;

    /// <summary>
    /// Evaluates whether the requested job is prohibited by the volume's detected shadow copies
    /// and the configured <see cref="SnapshotHandlingMode"/>. Returns null when permitted.
    /// </summary>
    public static string? CheckExecutionPolicy(JobRequest request, VolumeInfo volume)
    {
        if (volume.Snapshots is not { HasSnapshots: true } snapshots) return null;
        if (!HasMutatingWork(request)) return null;

        string countLabel = snapshots.Count == 1 ? "1 active Volume Shadow Copy" : $"{snapshots.Count:N0} active Volume Shadow Copies";
        if (request.Snapshots.Mode == SnapshotHandlingMode.Block)
        {
            return $"{volume.Root} has {countLabel}, and snapshot handling is set to Block writes. " +
                   "Change Snapshot handling in Settings (or pass --snapshot-mode protect or --snapshot-mode allow) to modify this volume.";
        }

        if (request.Snapshots.Mode == SnapshotHandlingMode.Protect && HasHighChurnWork(request, volume))
        {
            var reasons = new List<string>(3);
            if (IsHighChurnOperation(request.Operation)) reasons.Add(request.Operation.ToString());
            if (request.CompressionTargets.Length > 0 && FileSystemCapabilities.Find(volume.FileSystem)?.SupportsCompression == true)
                reasons.Add("NTFS compression");
            if (request.DeduplicateBeforeDefrag && FileSystemCapabilities.Find(volume.FileSystem)?.SupportsDeduplication == true)
                reasons.Add("ReFS deduplication");

            return $"{volume.Root} has {countLabel}. Snapshot protection blocks high-write work ({string.Join(", ", reasons)}) " +
                   "to avoid Volume Shadow Copy diff-area growth or snapshot eviction. Use MinimumWrite, FilesOnly, or Windows maintenance, " +
                   "or switch Snapshot handling to Allow in Settings (--snapshot-mode allow).";
        }

        return null;
    }

    public static string Describe(VolumeSnapshotInfo? info)
    {
        if (info is null) return "Not checked";
        return info.State switch
        {
            SnapshotDetectionState.None => info.DiffMaxBytes > 0
                ? $"No active snapshots (diff limit {Format.Bytes(info.DiffMaxBytes)})"
                : "No active snapshots",
            SnapshotDetectionState.Present => FormatPresent(info),
            _ => string.IsNullOrWhiteSpace(info.Detail) ? "Snapshot status unknown" : info.Detail
        };
    }

    public static string DescribeShort(VolumeSnapshotInfo? info)
    {
        if (info is null) return "not checked";
        return info.State switch
        {
            SnapshotDetectionState.None => "none",
            SnapshotDetectionState.Present => info.DiffUsedBytes > 0
                ? $"{info.Count:N0} ({Format.Bytes(info.DiffUsedBytes)} diff)"
                : $"{info.Count:N0}",
            _ => "unknown"
        };
    }

    public static string FormatWarning(string volumeRoot, VolumeSnapshotInfo info)
    {
        if (info.HasSnapshots)
            return $"{volumeRoot} has {FormatPresent(info)}. Writing to snapshot-covered clusters increases shadow-copy diff storage.";
        return string.IsNullOrWhiteSpace(info.Detail)
            ? $"{volumeRoot}: Volume Shadow Copy status could not be verified."
            : $"{volumeRoot}: {info.Detail}";
    }

    public static string FormatProtectionActiveWarning(JobRequest request, VolumeInfo volume)
    {
        var safeguards = new List<string>(3);
        if (request.Snapshots.ExcludeSystemVolumeInformation)
            safeguards.Add("System Volume Information excluded");
        long maxFragClusters = MaxFragmentClusters(request, volume);
        if (maxFragClusters > 0)
            safeguards.Add($"fragments ≥ {Format.Bytes(request.Snapshots.MaxFragmentBytes)} preserved in place");
        if (AlignmentClusters(request, volume) > 1)
            safeguards.Add("destinations aligned to 16 KiB VSS blocks");
        return safeguards.Count == 0
            ? "Snapshot protection active."
            : $"Snapshot protection active: {string.Join("; ", safeguards)}.";
    }

    private static string FormatPresent(VolumeSnapshotInfo info)
    {
        string count = info.Count == 1 ? "1 Volume Shadow Copy" : $"{info.Count:N0} Volume Shadow Copies";
        if (info.DiffUsedBytes > 0 && info.DiffMaxBytes > 0)
            return $"{count} · {Format.Bytes(info.DiffUsedBytes)} diff used / {Format.Bytes(info.DiffMaxBytes)} max";
        if (info.DiffUsedBytes > 0)
            return $"{count} · {Format.Bytes(info.DiffUsedBytes)} diff used";
        if (info.DiffAllocatedBytes > 0 && info.DiffMaxBytes > 0)
            return $"{count} · {Format.Bytes(info.DiffAllocatedBytes)} diff allocated / {Format.Bytes(info.DiffMaxBytes)} max";
        if (info.DiffAllocatedBytes > 0)
            return $"{count} · {Format.Bytes(info.DiffAllocatedBytes)} diff allocated";
        return count;
    }
}
