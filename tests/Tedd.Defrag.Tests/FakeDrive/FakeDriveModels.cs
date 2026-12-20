using Tedd.Defrag.Core;

namespace Tedd.Defrag.Tests.FakeDrive;

/// <summary>
/// Configurable failure mode for an individual file on a <see cref="FakeDrive"/>,
/// mirroring real Windows filesystem and kernel errors encountered during defragmentation.
/// </summary>
public enum FakeFileFailurePolicy
{
    None = 0,
    /// <summary>Rejected during preflight before FSCTL_MOVE_FILE (throws <see cref="Tedd.Defrag.Engine.MovePreconditionException"/>).</summary>
    PreflightLocked,
    /// <summary>Fails during/after submission with Win32 ERROR_ACCESS_DENIED (5).</summary>
    AccessDenied,
    /// <summary>Fails during/after submission with Win32 ERROR_SHARING_VIOLATION (32).</summary>
    SharingViolation,
    /// <summary>Fails during/after submission with Win32 ERROR_LOCK_VIOLATION (33).</summary>
    LockViolation,
    /// <summary>Fails during submission with Win32 ERROR_INVALID_PARAMETER (87), simulating stale allocation.</summary>
    AllocationInvalidParameter,
    /// <summary>Fails during submission with Win32 ERROR_DISK_FULL (112).</summary>
    AllocationDiskFull,
    /// <summary>FSCTL_MOVE_FILE returns success without moving clusters (FASTFAT quirk); caught when verification is enabled.</summary>
    SilentNoOp,
    /// <summary>Clusters physically move on disk, then verification throws IOException (ambiguous state requiring bitmap refresh).</summary>
    AmbiguousMoveAppliedThenThrow,
    /// <summary>Clusters do NOT move on disk, and execution throws IOException (ambiguous state requiring bitmap refresh).</summary>
    AmbiguousMoveNotAppliedThenThrow,
}

/// <summary>
/// Per-cluster physical storage cell on a <see cref="FakeDrive"/>.
/// Tracks exact ownership and deterministic content payload so any corruption, overwrite,
/// or extent mismatch is caught immediately.
/// </summary>
public readonly record struct ClusterSlot(int OwnerEntryKey, long Vcn, ulong PayloadHash)
{
    public const int FreeOwner = 0;
    public const int UnownedBarrierOwner = -1;
    public const int ExternalAllocationOwner = -2;

    public bool IsFree => OwnerEntryKey == FreeOwner;
    public bool IsUnownedBarrier => OwnerEntryKey == UnownedBarrierOwner;
    public bool IsExternalAllocation => OwnerEntryKey == ExternalAllocationOwner;
}

/// <summary>
/// Live file or alternate stream residing on a <see cref="FakeDrive"/>.
/// </summary>
public sealed class FakeDriveFile
{
    public required int EntryKey { get; init; }
    public required ulong FileId { get; set; }
    public required string Path { get; set; }
    public string StreamName { get; set; } = "";
    public StreamFlags Flags { get; set; } = StreamFlags.None;
    public long Size { get; set; }
    public long CreatedUtcTicks { get; set; }
    public long ModifiedUtcTicks { get; set; }
    public List<Extent> Extents { get; } = [];
    public uint HardLinkCount { get; set; } = 1;
    public uint Win32Attributes { get; set; }
    public bool SharedExtents { get; set; }
    public bool Deleted { get; set; }
    public FakeFileFailurePolicy FailurePolicy { get; set; } = FakeFileFailurePolicy.None;
    /// <summary>
    /// When positive and <see cref="FailurePolicy"/> is non-None, allows this many moves to succeed
    /// before triggering the configured failure (useful for testing mid-file failures on multi-chunk/multi-extent files).
    /// </summary>
    public int SucceedMovesBeforeFailure { get; set; }
    public long OriginalAllocatedClusters { get; init; }

    public bool IsMovableMetadataOrData =>
        !Deleted && Extents.Count > 0 &&
        (Flags & (StreamFlags.Sparse | StreamFlags.Compressed | StreamFlags.Encrypted |
            StreamFlags.ReparsePoint | StreamFlags.Incomplete | StreamFlags.HardLinked |
            StreamFlags.Excluded | StreamFlags.Resident | StreamFlags.AnalysisOnly)) == 0;

    public bool IsOrdinaryMovableData =>
        IsMovableMetadataOrData && (Flags & (StreamFlags.Metadata | StreamFlags.Directory)) == 0;

    public long AllocatedClusters => Extents.Where(e => !e.IsSparse).Sum(e => e.Length);
}

/// <summary>
/// Custom per-move hook result for injecting specialized behavior in tests.
/// </summary>
public enum FakeMoveOverride
{
    ProceedNormally = 0,
    ThrowPreflight,
    ThrowAccessDenied,
    ThrowSharingViolation,
    ThrowAllocationError,
    ApplyThenThrowUnverified,
    SilentNoOp,
}

/// <summary>
/// Detailed record of a single <see cref="FakeDrive.ExecuteMove"/> invocation.
/// </summary>
public sealed record FakeMoveRecord(
    int Sequence,
    PlannedMove Move,
    string Path,
    bool VerifyRequested,
    bool Succeeded,
    string Outcome,
    int ConcurrentActiveAtStart);

/// <summary>
/// Point-in-time layout and fragmentation measurements of a <see cref="FakeDrive"/>.
/// </summary>
public sealed record FakeDriveMetrics(
    long TotalClusters,
    long AllocatedClusters,
    long FreeClusters,
    int TotalFiles,
    int MovableDataFiles,
    int FragmentedMovableDataFiles,
    int TotalMovableDataExtents,
    int FragmentedMftExtents,
    int FragmentedDirectoryIndexes,
    long HighestMovableDataEndCluster,
    long FreeClustersBelowHighestMovableData,
    long LargestContiguousFreeRun,
    int FreeRunCount);

/// <summary>
/// Execution telemetry gathered by <see cref="FakeDrive"/> during a defrag run.
/// </summary>
public sealed record FakeDriveTelemetry(
    int ScanCount,
    int BitmapRefreshCount,
    int MoveAttempts,
    int MoveSuccesses,
    int PreflightFailures,
    int AccessFailures,
    int AllocationFailures,
    int VerificationFailures,
    int SilentNoOpCount,
    long ClustersMoved,
    int PeakConcurrentMoves,
    int ConcurrentSameFileViolations,
    int ConcurrentDestinationOverlapViolations,
    int PlannerDestinationCollisions,
    int LiveDestinationCollisions,
    int MftZoneViolations,
    int ExternalAllocations);
