using System.ComponentModel;
using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Engine;

namespace Tedd.Defrag.Tests.FakeDrive;

/// <summary>
/// Realistic cluster-backed virtual drive implementing <see cref="IJobVolume"/>.
/// Simulates physical clusters with deterministic content hashes, volume bitmap, MFT zone,
/// NTFS/FAT32/ReFS preflight and verification semantics, concurrent I/O execution with race detection,
/// fault injection, and live OS mutations.
/// </summary>
public sealed class FakeDrive : IJobVolume
{
    private readonly Lock _gate = new();
    private readonly ClusterSlot[] _clusters;
    private readonly byte[] _bitmap;
    private readonly List<FakeDriveFile> _files = [];
    private readonly Dictionary<ulong, List<FakeDriveFile>> _filesById = [];
    private readonly Dictionary<(string Path, string Stream), FakeDriveFile> _filesByPath = new(PathStreamComparer.Instance);
    private readonly List<FakeMoveRecord> _moveHistory = [];
    private readonly HashSet<ulong> _inFlightFileIds = [];
    private readonly List<(long Start, long End, ulong FileId)> _inFlightDestinations = [];
    private readonly List<FileLayout> _scanOnlyAnomalies = [];
    private readonly HashSet<long> _scanBitmapFreeOverrideClusters = [];
    private readonly HashSet<long> _externallyRelocatedClusters = [];
    private readonly long _payloadSeed;

    private int _activeMoves;
    private int _peakConcurrentMoves;
    private int _scanCount;
    private int _bitmapRefreshCount;
    private int _moveAttempts;
    private int _moveSuccesses;
    private int _preflightFailures;
    private int _accessFailures;
    private int _allocationFailures;
    private int _verificationFailures;
    private int _silentNoOpCount;
    private long _clustersMoved;
    private int _concurrentSameFileViolations;
    private int _concurrentDestinationOverlapViolations;
    private int _plannerDestinationCollisions;
    private int _liveDestinationCollisions;
    private int _mftZoneViolations;
    private int _externalAllocations;
    private int _nextEntryKey = 1;
    private ulong _nextExternalFileId = 10_000_000;
    private VolumeInfo _info;

    public FakeDrive(
        long totalClusters,
        int bytesPerCluster = 4096,
        string fileSystem = "NTFS",
        string root = @"V:\",
        ClusterRange mftZone = default,
        bool? seekPenalty = true,
        bool? trimEnabled = false,
        bool? completeScan = null,
        long payloadSeed = 0x5EED_CAFE)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalClusters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerCluster);

        TotalClusters = totalClusters;
        BytesPerCluster = bytesPerCluster;
        MftZone = mftZone;
        _payloadSeed = payloadSeed;
        _clusters = new ClusterSlot[totalClusters];
        _bitmap = new byte[(totalClusters + 7) / 8];
        CompleteScan = completeScan ?? FileSystemCapabilities.IsNtfs(fileSystem);
        _info = new VolumeInfo(
            Id: $"fake-{fileSystem.ToLowerInvariant()}-{payloadSeed:x}",
            Root: root,
            Label: $"Fake {fileSystem} Drive",
            FileSystem: fileSystem,
            SizeBytes: checked(totalClusters * bytesPerCluster),
            FreeBytes: checked(totalClusters * bytesPerCluster),
            BytesPerCluster: bytesPerCluster,
            SeekPenalty: seekPenalty,
            TrimEnabled: trimEnabled,
            Resources: ["fake-disk:0"],
            TopologyConfidence: "Virtual test drive");
    }

    public long TotalClusters { get; }
    public int BytesPerCluster { get; }
    public ClusterRange MftZone { get; }
    public bool CompleteScan { get; set; }
    public bool Dirty { get; set; }
    public bool FailBitmapRefresh { get; set; }
    public ulong RescanFileIdOffset { get; set; }
    public int SimulatedMoveLatencyMs { get; set; }
    public int SimulatedLatencyJitterMs { get; set; }
    public Action<FakeDrive, int>? OnBeforeScan { get; set; }
    public Action<FakeDrive, int>? OnAfterMoveAttempt { get; set; }
    public Func<FakeDrive, FileLayout, PlannedMove, FakeMoveOverride?>? CustomMoveHandler { get; set; }

    public VolumeInfo Info
    {
        get { lock (_gate) return _info; }
        set { lock (_gate) _info = value; }
    }

    public FileSystemSupport FileSystem => FileSystemCapabilities.Get(Info.FileSystem);

    public IReadOnlyList<FakeMoveRecord> MoveHistory
    {
        get { lock (_gate) return _moveHistory.ToArray(); }
    }

    public IReadOnlyList<FakeDriveFile> Files
    {
        get { lock (_gate) return _files.ToArray(); }
    }

    public bool IsDirty() => Dirty;

    public static ulong ComputeClusterPayload(ulong fileId, string streamName, long vcn, long seed)
    {
        unchecked
        {
            ulong h = (ulong)seed ^ (fileId * 0x9E3779B97F4A7C15UL) ^ ((ulong)vcn * 0xBF58476D1CE4E5B9UL);
            foreach (char c in streamName)
                h = (h ^ c) * 0x94D049BB133111EBUL;
            h ^= h >> 30;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27;
            h *= 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return h == 0 ? 1UL : h;
        }
    }

    /// <summary>Adds a file with explicit extents onto the physical fake drive, populating cluster payloads and bitmap.</summary>
    public FakeDriveFile AddFile(
        ulong fileId,
        string path,
        Extent[] extents,
        StreamFlags flags = StreamFlags.None,
        string streamName = "",
        long? sizeBytes = null,
        long createdUtcTicks = 0,
        long modifiedUtcTicks = 0,
        uint hardLinkCount = 1,
        uint win32Attributes = 0,
        bool sharedExtents = false,
        FakeFileFailurePolicy failurePolicy = FakeFileFailurePolicy.None,
        int succeedMovesBeforeFailure = 0,
        bool allowSharedClusterOverlap = false)
    {
        lock (_gate)
        {
            int key = _nextEntryKey++;
            long allocated = 0;
            foreach (var extent in extents)
            {
                if (extent.Length <= 0)
                    throw new ArgumentOutOfRangeException(nameof(extents), "Extent length must be positive.");
                if (extent.IsSparse) continue;
                if (extent.Lcn < 0 || extent.End > TotalClusters)
                    throw new ArgumentOutOfRangeException(nameof(extents), $"Extent [{extent.Lcn}..{extent.End}) is out of volume bounds [0..{TotalClusters}).");
                for (long offset = 0; offset < extent.Length; offset++)
                {
                    long lcn = extent.Lcn + offset;
                    if (!_clusters[lcn].IsFree && !(allowSharedClusterOverlap && sharedExtents))
                        throw new InvalidOperationException($"Cluster {lcn} is already allocated on FakeDrive (owner={_clusters[lcn].OwnerEntryKey}).");
                }
                allocated += extent.Length;
            }

            long logicalSize = sizeBytes ?? allocated * BytesPerCluster;
            var file = new FakeDriveFile
            {
                EntryKey = key,
                FileId = fileId,
                Path = path,
                StreamName = streamName,
                Flags = flags,
                Size = logicalSize,
                CreatedUtcTicks = createdUtcTicks,
                ModifiedUtcTicks = modifiedUtcTicks,
                HardLinkCount = hardLinkCount,
                Win32Attributes = win32Attributes,
                SharedExtents = sharedExtents,
                FailurePolicy = failurePolicy,
                SucceedMovesBeforeFailure = succeedMovesBeforeFailure,
                OriginalAllocatedClusters = allocated
            };
            file.Extents.AddRange(extents);

            foreach (var extent in extents)
            {
                if (extent.IsSparse) continue;
                for (long offset = 0; offset < extent.Length; offset++)
                {
                    long lcn = extent.Lcn + offset;
                    long vcn = extent.Vcn + offset;
                    if (_clusters[lcn].IsFree)
                    {
                        ulong hash = ComputeClusterPayload(fileId, streamName, vcn, _payloadSeed);
                        _clusters[lcn] = new ClusterSlot(key, vcn, hash);
                    }
                    BitmapOperations.SetRange(_bitmap, lcn, 1, true);
                }
            }

            _files.Add(file);
            if (!_filesById.TryGetValue(fileId, out var idList))
            {
                idList = [];
                _filesById[fileId] = idList;
            }
            idList.Add(file);
            _filesByPath[(path, streamName)] = file;
            RefreshFreeBytesLocked();
            return file;
        }
    }

    /// <summary>Marks cluster ranges as allocated in the bitmap with no file owner (simulates unknown metadata/system barriers).</summary>
    public void AddUnownedBarrier(long startLcn, long length)
    {
        lock (_gate)
        {
            if (startLcn < 0 || length <= 0 || startLcn + length > TotalClusters)
                throw new ArgumentOutOfRangeException(nameof(startLcn));
            for (long lcn = startLcn; lcn < startLcn + length; lcn++)
            {
                if (!_clusters[lcn].IsFree)
                    throw new InvalidOperationException($"Barrier cluster {lcn} is already allocated.");
                _clusters[lcn] = new ClusterSlot(ClusterSlot.UnownedBarrierOwner, -1, 0);
            }
            BitmapOperations.SetRange(_bitmap, startLcn, length, true);
            RefreshFreeBytesLocked();
        }
    }

    /// <summary>
    /// Injects a scan-only anomaly (e.g. a stale/overlapping file from a concurrent live MFT scan)
    /// that appears in scan output without corrupting the underlying physical drive model.
    /// </summary>
    public void AddScanOnlyAnomalyFile(FileLayout ghostFile)
    {
        lock (_gate) _scanOnlyAnomalies.Add(ghostFile);
    }

    /// <summary>
    /// Simulates clusters that are allocated to a newly created file on disk but appear free (0)
    /// in the initial scan's bitmap snapshot (RawMftScanner reads bitmap before MFT).
    /// </summary>
    public void MarkScanBitmapFreeAnomaly(long startLcn, long length)
    {
        lock (_gate)
        {
            for (long lcn = startLcn; lcn < startLcn + length; lcn++)
                _scanBitmapFreeOverrideClusters.Add(lcn);
        }
    }

    /// <summary>
    /// Simulates another OS process allocating free clusters on disk while defrag is running.
    /// Returns the number of clusters actually allocated (skipping already-allocated ones).
    /// </summary>
    public long AllocateExternalClusters(long startLcn, long count)
    {
        lock (_gate)
        {
            long allocated = 0;
            long end = Math.Min(TotalClusters, startLcn + count);
            for (long lcn = Math.Max(0, startLcn); lcn < end; lcn++)
            {
                if (!_clusters[lcn].IsFree) continue;
                _clusters[lcn] = new ClusterSlot(ClusterSlot.ExternalAllocationOwner, -1, 0);
                BitmapOperations.SetRange(_bitmap, lcn, 1, true);
                allocated++;
                _externalAllocations++;
            }
            RefreshFreeBytesLocked();
            return allocated;
        }
    }

    /// <summary>
    /// Simulates another OS process allocating the first <paramref name="count"/> free clusters starting at or after <paramref name="fromLcn"/>.
    /// </summary>
    public long AllocateNextFreeExternalClusters(long count, long fromLcn = 0)
    {
        lock (_gate)
        {
            long allocated = 0;
            for (long lcn = Math.Max(0, fromLcn); lcn < TotalClusters && allocated < count; lcn++)
            {
                if (!_clusters[lcn].IsFree) continue;
                _clusters[lcn] = new ClusterSlot(ClusterSlot.ExternalAllocationOwner, -1, 0);
                BitmapOperations.SetRange(_bitmap, lcn, 1, true);
                allocated++;
                _externalAllocations++;
            }
            RefreshFreeBytesLocked();
            return allocated;
        }
    }

    /// <summary>
    /// Simulates another OS process creating a new file on free space while defrag is running.
    /// </summary>
    public FakeDriveFile? TryCreateExternalFile(string path, long clusterCount)
    {
        lock (_gate)
        {
            var extents = new List<Extent>();
            long vcn = 0;
            long lcn = 0;
            while (vcn < clusterCount && lcn < TotalClusters)
            {
                if (!_clusters[lcn].IsFree) { lcn++; continue; }
                long runStart = lcn;
                while (lcn < TotalClusters && lcn - runStart < clusterCount - vcn && _clusters[lcn].IsFree) lcn++;
                long runLen = lcn - runStart;
                extents.Add(new Extent(vcn, runStart, runLen));
                vcn += runLen;
            }
            if (vcn < clusterCount) return null;
            ulong id = _nextExternalFileId++;
            _externalAllocations += (int)clusterCount;
            return AddFile(id, path, extents.ToArray());
        }
    }

    /// <summary>Simulates an external OS process deleting a file on disk.</summary>
    public bool DeleteExternalFile(ulong fileId)
    {
        lock (_gate)
        {
            if (!_filesById.TryGetValue(fileId, out var list)) return false;
            bool deletedAny = false;
            foreach (var file in list)
            {
                if (file.Deleted) continue;
                file.Deleted = true;
                deletedAny = true;
                foreach (var extent in file.Extents)
                {
                    if (extent.IsSparse) continue;
                    for (long lcn = extent.Lcn; lcn < extent.End; lcn++)
                    {
                        if (_clusters[lcn].OwnerEntryKey == file.EntryKey)
                        {
                            _clusters[lcn] = default;
                            BitmapOperations.SetRange(_bitmap, lcn, 1, false);
                        }
                    }
                }
                file.Extents.Clear();
            }
            RefreshFreeBytesLocked();
            return deletedAny;
        }
    }

    /// <summary>
    /// Simulates another process relocating one extent of a file externally so the defragger's
    /// planned source LCN is now stale (which triggers <see cref="MovePreconditionException"/> on preflight).
    /// </summary>
    public bool RelocateFileExternally(ulong fileId)
    {
        lock (_gate)
        {
            if (!_filesById.TryGetValue(fileId, out var list)) return false;
            var file = list.FirstOrDefault(f => !f.Deleted && f.Extents.Count > 0 && !f.Extents[0].IsSparse);
            if (file == null) return false;
            var ext = file.Extents[0];
            long dest = FindFreeRunLocked(ext.Length);
            if (dest < 0) return false;
            ApplyPhysicalMoveLocked(file, new PlannedMove(file.FileId, 0, ext.Vcn, ext.Lcn, dest, ext.Length));
            for (long lcn = dest; lcn < dest + ext.Length; lcn++) _externallyRelocatedClusters.Add(lcn);
            return true;
        }
    }

    public VolumeLayout Scan(
        JobRequest request,
        Action<double, long, string> progress,
        Action checkpoint,
        CancellationToken token,
        Action<WorkProgress>? diagnostics = null,
        Action<ScanMapUpdate>? mapProgress = null)
    {
        checkpoint();
        token.ThrowIfCancellationRequested();

        int scanNumber;
        lock (_gate) scanNumber = _scanCount + 1;
        OnBeforeScan?.Invoke(this, scanNumber);

        checkpoint();
        token.ThrowIfCancellationRequested();

        byte[] bitmapCopy;
        List<FileLayout> layouts;
        VolumeInfo infoSnapshot;
        bool isComplete;
        string[] warnings;
        long scannedRecords;

        lock (_gate)
        {
            _scanCount++;
            bitmapCopy = _bitmap.ToArray();

            // First scan can optionally expose live-scan bitmap-free anomalies (like RawMftScanner).
            if (_scanCount == 1 && _scanBitmapFreeOverrideClusters.Count > 0)
            {
                foreach (long lcn in _scanBitmapFreeOverrideClusters)
                    BitmapOperations.SetRange(bitmapCopy, lcn, 1, false);
            }

            layouts = new List<FileLayout>(_files.Count + _scanOnlyAnomalies.Count);
            ulong idOffset = _scanCount > 1 && FileSystem.UsesDirectoryScan ? RescanFileIdOffset : 0;

            foreach (var file in _files)
            {
                if (file.Deleted) continue;
                layouts.Add(new FileLayout(
                    FileId: file.FileId + idOffset,
                    Path: file.Path,
                    StreamName: file.StreamName,
                    Flags: file.Flags,
                    Size: file.Size,
                    CreatedUtcTicks: file.CreatedUtcTicks,
                    ModifiedUtcTicks: file.ModifiedUtcTicks,
                    Extents: file.Extents.ToArray()));
            }

            if (_scanCount == 1 && _scanOnlyAnomalies.Count > 0)
                layouts.AddRange(_scanOnlyAnomalies);

            infoSnapshot = _info;
            isComplete = CompleteScan;
            warnings = isComplete ? [] : [$"Partial {infoSnapshot.FileSystem} file coverage (fake drive)."];
            scannedRecords = layouts.Count;
        }

        progress(0.5, scannedRecords / 2, $"Scanning {infoSnapshot.FileSystem} fake drive");
        diagnostics?.Invoke(new WorkProgress($"Scanning {infoSnapshot.FileSystem}", scannedRecords, scannedRecords, "records", ActiveWorkers: 1, PeakWorkers: 1));
        mapProgress?.Invoke(new ScanMapUpdate(TotalClusters, bitmapCopy, TotalClusters));
        checkpoint();
        token.ThrowIfCancellationRequested();
        progress(1.0, scannedRecords, $"Scanned {infoSnapshot.FileSystem} fake drive");

        return new VolumeLayout(
            volume: infoSnapshot,
            totalClusters: TotalClusters,
            bitmap: bitmapCopy,
            files: layouts.ToArray(),
            observedAt: DateTimeOffset.UtcNow,
            recordsScanned: scannedRecords,
            recordsSkipped: 0,
            complete: isComplete,
            warnings: warnings,
            mftZone: MftZone);
    }

    public byte[] ReadBitmap(JobRequest request, Action checkpoint, CancellationToken token)
    {
        checkpoint();
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _bitmapRefreshCount++;
            if (FailBitmapRefresh)
                throw new IOException("Cannot refresh bitmap on fake drive.");
            return _bitmap.ToArray();
        }
    }

    public void ExecuteMove(FileLayout file, PlannedMove move, PathRules rules, bool verifyResult)
    {
        int activeAtStart;
        bool sameFileViolation = false;
        bool destOverlapViolation = false;

        lock (_gate)
        {
            _moveAttempts++;
            _activeMoves++;
            activeAtStart = _activeMoves;
            if (_activeMoves > _peakConcurrentMoves)
                _peakConcurrentMoves = _activeMoves;

            if (!_inFlightFileIds.Add(move.FileId))
            {
                sameFileViolation = true;
                _concurrentSameFileViolations++;
            }

            long dstStart = move.DestinationLcn;
            long dstEnd = checked(move.DestinationLcn + move.Clusters);
            for (int i = 0; i < _inFlightDestinations.Count; i++)
            {
                var other = _inFlightDestinations[i];
                if (dstStart < other.End && other.Start < dstEnd)
                {
                    destOverlapViolation = true;
                    _concurrentDestinationOverlapViolations++;
                    break;
                }
            }
            _inFlightDestinations.Add((dstStart, dstEnd, move.FileId));
        }

        int attemptNumber;
        try
        {
            if (sameFileViolation)
                throw new InvalidOperationException($"Concurrency violation: FileId {move.FileId} has multiple moves executing concurrently.");
            if (destOverlapViolation)
                throw new InvalidOperationException($"Concurrency violation: Destination range [{move.DestinationLcn}..{move.DestinationLcn + move.Clusters}) overlaps another in-flight move.");

            // Optional simulated I/O latency outside the lock so concurrent tasks genuinely overlap and reorder.
            if (SimulatedMoveLatencyMs > 0 || SimulatedLatencyJitterMs > 0)
            {
                int delay = SimulatedMoveLatencyMs;
                if (SimulatedLatencyJitterMs > 0)
                    delay += (int)(HashCode.Combine(move.FileId, move.Vcn, move.DestinationLcn) & 0x7FFFFFFF) % (SimulatedLatencyJitterMs + 1);
                if (delay > 0) Thread.Sleep(delay);
            }

            var customOverride = CustomMoveHandler?.Invoke(this, file, move);

            lock (_gate)
            {
                attemptNumber = _moveAttempts;
                ExecuteMoveCoreLocked(file, move, rules, verifyResult, customOverride, activeAtStart);
            }

            OnAfterMoveAttempt?.Invoke(this, attemptNumber);
        }
        finally
        {
            lock (_gate)
            {
                _activeMoves--;
                if (!sameFileViolation)
                    _inFlightFileIds.Remove(move.FileId);
                for (int i = 0; i < _inFlightDestinations.Count; i++)
                {
                    var item = _inFlightDestinations[i];
                    if (item.FileId == move.FileId && item.Start == move.DestinationLcn && item.End == move.DestinationLcn + move.Clusters)
                    {
                        _inFlightDestinations.RemoveAt(i);
                        break;
                    }
                }
            }
        }
    }

    private void ExecuteMoveCoreLocked(
        FileLayout file,
        PlannedMove move,
        PathRules rules,
        bool verifyResult,
        FakeMoveOverride? customOverride,
        int activeAtStart)
    {
        var fs = FileSystem;
        bool isFat = fs is FatFileSystem;
        bool isRefs = fs is RefsFileSystem;
        bool isNtfs = fs is NtfsFileSystem;
        bool effectiveVerify = verifyResult || fs.RequiresMoveVerification;

        // 1. Preflight checks (mirroring NtfsJobVolume / FatJobVolume / RefsJobVolume)
        FakeDriveFile? live = null;
        try
        {
            if (move.Clusters <= 0 || move.DestinationLcn < 0 || move.DestinationLcn > TotalClusters - move.Clusters)
                throw new IOException($"Move destination [{move.DestinationLcn}..{move.DestinationLcn + move.Clusters}) is out of range.");

            if (file.StreamName.Length > 0 && (isFat || isRefs))
                throw new IOException($"{_info.FileSystem} does not support moving named alternate data streams.");

            live = ResolveLiveFileLocked(file);
            if (live == null || live.Deleted)
                throw new IOException("File no longer exists.");

            if (isNtfs && live.HardLinkCount > 1)
                throw new IOException("Hard-linked files cannot be safely relocated.");

            if (!live.Path.StartsWith(_info.Root, StringComparison.OrdinalIgnoreCase) ||
                !rules.IsSelected(live.Path) || rules.IsExcluded(live.Path))
                throw new IOException("Current identity, selection or exclusions prohibit this move.");

            uint forbiddenAttrs = isNtfs ? (0x400u | 0x800u | 0x200u | 0x4000u) : (0x10u | 0x400u | 0x800u | 0x200u | 0x4000u);
            if ((live.Win32Attributes & forbiddenAttrs) != 0)
                throw new IOException("Current file attributes prohibit this move.");

            if (isRefs && live.SharedExtents)
                throw new IOException("File contains shared or block-cloned extents (RefCount > 1).");

            if (customOverride == FakeMoveOverride.ThrowPreflight)
                throw new IOException("Injected preflight rejection.");

            if (live.FailurePolicy == FakeFileFailurePolicy.PreflightLocked && live.SucceedMovesBeforeFailure <= 0)
                throw new IOException("File is locked or changed before submission.");

            if (!MatchesExtents(live.Extents, move.Vcn, move.SourceLcn, move.Clusters))
                throw new IOException("Source extent changed since planning.");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            _preflightFailures++;
            _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, $"PreflightRejected: {ex.Message}", activeAtStart));
            throw new MovePreconditionException(ex.Message, ex);
        }

        // 2. Check MFT zone invariant (non-MFT streams should never be moved into MFT zone)
        if (MftZone.Length > 0 && (live.Flags & StreamFlags.Metadata) == 0 &&
            move.DestinationLcn < MftZone.End && move.DestinationLcn + move.Clusters > MftZone.Start)
        {
            _mftZoneViolations++;
        }

        // 3. Evaluate post-submission fault injection (custom override takes priority over file policy)
        FakeFileFailurePolicy activePolicy = FakeFileFailurePolicy.None;
        if (customOverride.HasValue && customOverride.Value != FakeMoveOverride.ProceedNormally)
        {
            activePolicy = customOverride.Value switch
            {
                FakeMoveOverride.ThrowAccessDenied => FakeFileFailurePolicy.AccessDenied,
                FakeMoveOverride.ThrowSharingViolation => FakeFileFailurePolicy.SharingViolation,
                FakeMoveOverride.ThrowAllocationError => FakeFileFailurePolicy.AllocationInvalidParameter,
                FakeMoveOverride.ApplyThenThrowUnverified => FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow,
                FakeMoveOverride.SilentNoOp => FakeFileFailurePolicy.SilentNoOp,
                _ => FakeFileFailurePolicy.None
            };
        }
        else if (live.FailurePolicy != FakeFileFailurePolicy.None)
        {
            if (live.SucceedMovesBeforeFailure > 0)
                live.SucceedMovesBeforeFailure--;
            else
                activePolicy = live.FailurePolicy;
        }

        switch (activePolicy)
        {
            case FakeFileFailurePolicy.AccessDenied:
                _accessFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "Win32(5) AccessDenied", activeAtStart));
                throw new Win32Exception(5);
            case FakeFileFailurePolicy.SharingViolation:
                _accessFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "Win32(32) SharingViolation", activeAtStart));
                throw new Win32Exception(32);
            case FakeFileFailurePolicy.LockViolation:
                _accessFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "Win32(33) LockViolation", activeAtStart));
                throw new Win32Exception(33);
            case FakeFileFailurePolicy.AllocationInvalidParameter:
                _allocationFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "Win32(87) InvalidParameter", activeAtStart));
                throw new Win32Exception(87);
            case FakeFileFailurePolicy.AllocationDiskFull:
                _allocationFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "Win32(112) DiskFull", activeAtStart));
                throw new Win32Exception(112);
            case FakeFileFailurePolicy.AmbiguousMoveNotAppliedThenThrow:
                _verificationFailures++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "AmbiguousNotApplied", activeAtStart));
                throw new IOException("Move result could not be verified; fresh analysis required.");
            case FakeFileFailurePolicy.SilentNoOp:
                _silentNoOpCount++;
                if (effectiveVerify)
                {
                    _verificationFailures++;
                    _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "SilentNoOpCaughtByVerify", activeAtStart));
                    throw new IOException("Move result could not be verified; fresh analysis required.");
                }
                // Without verification, the driver returned success even though clusters did not move.
                _moveSuccesses++;
                _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, true, "SilentNoOpUnverified", activeAtStart));
                return;
        }

        // 4. Verify physical destination clusters are free before moving
        bool hitExternalAllocation = false;
        bool hitOtherAllocation = false;
        long firstCollisionLcn = -1;
        for (long offset = 0; offset < move.Clusters; offset++)
        {
            long dstLcn = move.DestinationLcn + offset;
            if (!_clusters[dstLcn].IsFree)
            {
                if (firstCollisionLcn < 0) firstCollisionLcn = dstLcn;
                if (_clusters[dstLcn].IsExternalAllocation || _externallyRelocatedClusters.Contains(dstLcn)) hitExternalAllocation = true;
                else hitOtherAllocation = true;
            }
        }
        if (firstCollisionLcn >= 0)
        {
            _allocationFailures++;
            if (hitOtherAllocation) _plannerDestinationCollisions++;
            else if (hitExternalAllocation) _liveDestinationCollisions++;
            _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false,
                hitOtherAllocation ? $"PlannerDestinationCollision@{firstCollisionLcn}" : $"LiveDestinationCollision@{firstCollisionLcn}", activeAtStart));
            throw new Win32Exception(hitExternalAllocation ? 112 : 87);
        }

        // 5. Physically copy cluster payloads and update live extents + bitmap
        ApplyPhysicalMoveLocked(live, move);

        // 6. Optional ambiguous failure AFTER physical move landed on disk
        if (activePolicy == FakeFileFailurePolicy.AmbiguousMoveAppliedThenThrow)
        {
            _verificationFailures++;
            _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "AmbiguousAppliedThenThrow", activeAtStart));
            throw new IOException("Move result could not be verified; fresh analysis required.");
        }

        // 7. Post-move verification
        if (effectiveVerify && !MatchesExtents(live.Extents, move.Vcn, move.DestinationLcn, move.Clusters))
        {
            _verificationFailures++;
            _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, false, "PostMoveVerifyFailed", activeAtStart));
            throw new IOException("Move result could not be verified; fresh analysis required.");
        }

        _moveSuccesses++;
        _clustersMoved += move.Clusters;
        _moveHistory.Add(new FakeMoveRecord(_moveAttempts, move, file.Path, effectiveVerify, true, "Moved", activeAtStart));
    }

    private FakeDriveFile? ResolveLiveFileLocked(FileLayout file)
    {
        if (FileSystem.UsesDirectoryScan)
        {
            return _filesByPath.TryGetValue((file.Path, file.StreamName), out var byPath) ? byPath : null;
        }
        if (!_filesById.TryGetValue(file.FileId, out var list)) return null;
        return list.FirstOrDefault(f => string.Equals(f.StreamName, file.StreamName, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyPhysicalMoveLocked(FakeDriveFile live, PlannedMove move)
    {
        // Validate every source cluster actually belongs to this file & VCN before modifying anything.
        for (long offset = 0; offset < move.Clusters; offset++)
        {
            long srcLcn = move.SourceLcn + offset;
            long expectedVcn = move.Vcn + offset;
            var slot = _clusters[srcLcn];
            if (slot.OwnerEntryKey != live.EntryKey || slot.Vcn != expectedVcn)
                throw new InvalidOperationException(
                    $"Physical cluster mismatch at LCN {srcLcn}: expected (entry={live.EntryKey}, vcn={expectedVcn}), found (entry={slot.OwnerEntryKey}, vcn={slot.Vcn}).");
        }

        // Copy payloads to destination and clear sources.
        for (long offset = 0; offset < move.Clusters; offset++)
        {
            long srcLcn = move.SourceLcn + offset;
            long dstLcn = move.DestinationLcn + offset;
            _clusters[dstLcn] = _clusters[srcLcn];
            _clusters[srcLcn] = default;
        }

        BitmapOperations.SetRange(_bitmap, move.SourceLcn, move.Clusters, false);
        BitmapOperations.SetRange(_bitmap, move.DestinationLcn, move.Clusters, true);

        // Update live file extents (split, remap, coalesce adjacent runs).
        var updated = new List<Extent>(live.Extents.Count + 2);
        foreach (var e in live.Extents)
        {
            long a = Math.Max(e.Vcn, move.Vcn);
            long b = Math.Min(e.Vcn + e.Length, move.Vcn + move.Clusters);
            if (a >= b)
            {
                AppendMerged(updated, e);
                continue;
            }
            if (a > e.Vcn)
                AppendMerged(updated, new Extent(e.Vcn, e.Lcn, a - e.Vcn));
            AppendMerged(updated, new Extent(a, move.DestinationLcn + (a - move.Vcn), b - a));
            if (b < e.Vcn + e.Length)
                AppendMerged(updated, new Extent(b, e.Lcn + (b - e.Vcn), e.Vcn + e.Length - b));
        }
        live.Extents.Clear();
        live.Extents.AddRange(updated);
    }

    private static void AppendMerged(List<Extent> list, Extent next)
    {
        if (list.Count > 0 && !next.IsSparse)
        {
            var prev = list[^1];
            if (!prev.IsSparse && prev.End == next.Lcn && prev.Vcn + prev.Length == next.Vcn)
            {
                list[^1] = new Extent(prev.Vcn, prev.Lcn, prev.Length + next.Length);
                return;
            }
        }
        list.Add(next);
    }

    private static bool MatchesExtents(List<Extent> extents, long vcn, long lcn, long count)
    {
        foreach (var e in extents)
            if (e.Vcn <= vcn && count > 0 && vcn - e.Vcn <= e.Length - count && e.Lcn >= 0 && e.Lcn + vcn - e.Vcn == lcn)
                return true;
        return false;
    }

    private long FindFreeRunLocked(long length)
    {
        long runStart = -1;
        for (long lcn = 0; lcn < TotalClusters; lcn++)
        {
            if (_clusters[lcn].IsFree)
            {
                if (runStart < 0) runStart = lcn;
                if (lcn - runStart + 1 == length) return runStart;
            }
            else runStart = -1;
        }
        return -1;
    }

    private void RefreshFreeBytesLocked()
    {
        long freeClusters = TotalClusters - BitmapOperations.CountAllocated(_bitmap);
        _info = _info with { FreeBytes = checked(freeClusters * BytesPerCluster) };
    }

    /// <summary>
    /// Performs exhaustive disk-level verification:
    /// 1. Every cluster of every live file exists at its reported LCN with the exact original VCN and payload hash.
    /// 2. No two non-shared files overlap on any cluster.
    /// 3. The allocation bitmap matches the physical cluster table bit-for-bit.
    /// 4. No file lost or gained clusters compared to its original size.
    /// 5. Zero concurrency violations and zero MFT zone violations occurred.
    /// </summary>
    public void VerifyIntegrity()
    {
        lock (_gate)
        {
            if (_concurrentSameFileViolations > 0)
                throw new InvalidOperationException($"Integrity failure: {_concurrentSameFileViolations} concurrent same-file move violation(s) occurred.");
            if (_concurrentDestinationOverlapViolations > 0)
                throw new InvalidOperationException($"Integrity failure: {_concurrentDestinationOverlapViolations} concurrent overlapping-destination move violation(s) occurred.");
            if (_mftZoneViolations > 0)
                throw new InvalidOperationException($"Integrity failure: {_mftZoneViolations} move(s) wrote non-metadata data into the MFT zone [{MftZone.Start}..{MftZone.End}).");

            var claimed = new bool[TotalClusters];
            foreach (var file in _files)
            {
                if (file.Deleted) continue;

                long allocated = 0;
                long expectedVcn = 0;
                bool hasSparse = false;
                foreach (var ext in file.Extents)
                {
                    if (ext.Length <= 0)
                        throw new InvalidOperationException($"Integrity failure: file '{file.Path}' has non-positive extent length {ext.Length}.");
                    if (ext.IsSparse)
                    {
                        hasSparse = true;
                        expectedVcn = ext.Vcn + ext.Length;
                        continue;
                    }
                    if (!hasSparse && ext.Vcn != expectedVcn)
                        throw new InvalidOperationException($"Integrity failure: file '{file.Path}' has VCN gap/disorder (expected {expectedVcn}, got {ext.Vcn}).");
                    expectedVcn = ext.Vcn + ext.Length;

                    if (ext.Lcn < 0 || ext.End > TotalClusters)
                        throw new InvalidOperationException($"Integrity failure: file '{file.Path}' extent [{ext.Lcn}..{ext.End}) is out of bounds.");

                    for (long offset = 0; offset < ext.Length; offset++)
                    {
                        long lcn = ext.Lcn + offset;
                        long vcn = ext.Vcn + offset;
                        if (claimed[lcn] && !file.SharedExtents)
                            throw new InvalidOperationException($"Integrity failure: cluster {lcn} is claimed by multiple files (including '{file.Path}').");
                        claimed[lcn] = true;

                        var slot = _clusters[lcn];
                        if (!file.SharedExtents)
                        {
                            if (slot.OwnerEntryKey != file.EntryKey)
                                throw new InvalidOperationException($"Integrity failure: cluster {lcn} belongs to entry {slot.OwnerEntryKey}, expected entry {file.EntryKey} ('{file.Path}').");
                            if (slot.Vcn != vcn)
                                throw new InvalidOperationException($"Integrity failure: cluster {lcn} for '{file.Path}' holds VCN {slot.Vcn}, expected VCN {vcn}.");
                            ulong expectedHash = ComputeClusterPayload(file.FileId, file.StreamName, vcn, _payloadSeed);
                            if (slot.PayloadHash != expectedHash)
                                throw new InvalidOperationException($"Integrity failure: data corruption at LCN {lcn} (file '{file.Path}', VCN {vcn}): hash mismatch.");
                        }
                    }
                    allocated += ext.Length;
                }

                if (allocated != file.OriginalAllocatedClusters)
                    throw new InvalidOperationException($"Integrity failure: file '{file.Path}' allocated clusters changed from {file.OriginalAllocatedClusters} to {allocated}.");
            }

            // Verify physical cluster array <-> bitmap consistency and no orphaned file clusters.
            for (long lcn = 0; lcn < TotalClusters; lcn++)
            {
                var slot = _clusters[lcn];
                bool bit = BitmapOperations.IsSet(_bitmap, lcn);
                if (slot.IsFree && bit)
                    throw new InvalidOperationException($"Integrity failure: cluster {lcn} is free in cluster table but set in bitmap.");
                if (!slot.IsFree && !bit)
                    throw new InvalidOperationException($"Integrity failure: cluster {lcn} is allocated in cluster table (owner={slot.OwnerEntryKey}) but clear in bitmap.");
                if (slot.OwnerEntryKey > 0 && !claimed[lcn])
                    throw new InvalidOperationException($"Integrity failure: cluster {lcn} is orphaned (still owned by entry {slot.OwnerEntryKey} but not referenced by any live file extent).");
            }
        }
    }

    public FakeDriveTelemetry GetTelemetry()
    {
        lock (_gate)
        {
            return new FakeDriveTelemetry(
                ScanCount: _scanCount,
                BitmapRefreshCount: _bitmapRefreshCount,
                MoveAttempts: _moveAttempts,
                MoveSuccesses: _moveSuccesses,
                PreflightFailures: _preflightFailures,
                AccessFailures: _accessFailures,
                AllocationFailures: _allocationFailures,
                VerificationFailures: _verificationFailures,
                SilentNoOpCount: _silentNoOpCount,
                ClustersMoved: _clustersMoved,
                PeakConcurrentMoves: _peakConcurrentMoves,
                ConcurrentSameFileViolations: _concurrentSameFileViolations,
                ConcurrentDestinationOverlapViolations: _concurrentDestinationOverlapViolations,
                PlannerDestinationCollisions: _plannerDestinationCollisions,
                LiveDestinationCollisions: _liveDestinationCollisions,
                MftZoneViolations: _mftZoneViolations,
                ExternalAllocations: _externalAllocations);
        }
    }

    public FakeDriveMetrics GetMetrics()
    {
        lock (_gate)
        {
            long allocated = BitmapOperations.CountAllocated(_bitmap);
            long free = TotalClusters - allocated;
            int totalFiles = 0, movableData = 0, fragmentedMovable = 0, totalMovableExtents = 0;
            int mftExtents = 0, fragDirIdx = 0;
            long highestMovableEnd = 0;

            foreach (var file in _files)
            {
                if (file.Deleted) continue;
                totalFiles++;
                if ((file.Flags & StreamFlags.Metadata) != 0 && (file.FileId & 0xFFFFFFFFFFFF) == 0 && file.StreamName.Length == 0)
                    mftExtents = file.Extents.Count;
                if (file.StreamName.EndsWith(":$INDEX_ALLOCATION", StringComparison.OrdinalIgnoreCase) && file.Extents.Count > 1)
                    fragDirIdx++;
                if (file.IsOrdinaryMovableData)
                {
                    movableData++;
                    totalMovableExtents += file.Extents.Count;
                    if (file.Extents.Count > 1) fragmentedMovable++;
                    foreach (var ext in file.Extents)
                        if (!ext.IsSparse && ext.End > highestMovableEnd) highestMovableEnd = ext.End;
                }
            }

            long freeBelowHighest = highestMovableEnd > 0
                ? highestMovableEnd - BitmapOperations.CountRange(_bitmap, 0, highestMovableEnd)
                : 0;

            long largestFree = 0, currentFree = 0;
            int freeRuns = 0;
            for (long lcn = 0; lcn < TotalClusters; lcn++)
            {
                if (!BitmapOperations.IsSet(_bitmap, lcn))
                {
                    if (currentFree == 0) freeRuns++;
                    currentFree++;
                    if (currentFree > largestFree) largestFree = currentFree;
                }
                else currentFree = 0;
            }

            return new FakeDriveMetrics(
                TotalClusters: TotalClusters,
                AllocatedClusters: allocated,
                FreeClusters: free,
                TotalFiles: totalFiles,
                MovableDataFiles: movableData,
                FragmentedMovableDataFiles: fragmentedMovable,
                TotalMovableDataExtents: totalMovableExtents,
                FragmentedMftExtents: mftExtents,
                FragmentedDirectoryIndexes: fragDirIdx,
                HighestMovableDataEndCluster: highestMovableEnd,
                FreeClustersBelowHighestMovableData: freeBelowHighest,
                LargestContiguousFreeRun: largestFree,
                FreeRunCount: freeRuns);
        }
    }

    /// <summary>
    /// Counts movable data files that violate the expected sort order along ascending physical LCN.
    /// Correctly handles tied keys (e.g. equal sizes or timestamps) without depending on unstable tie-breaking.
    /// </summary>
    public int CountOutOfOrderMovableFiles(Comparison<FakeDriveFile> orderComparison, Func<FakeDriveFile, bool>? filter = null)
    {
        lock (_gate)
        {
            var byPhysicalLcn = _files
                .Where(f => !f.Deleted && f.IsOrdinaryMovableData && f.Extents.Count > 0 && (filter == null || filter(f)))
                .OrderBy(f => f.Extents[0].Lcn)
                .ToList();
            int outOfOrder = 0;
            for (int i = 1; i < byPhysicalLcn.Count; i++)
            {
                if (orderComparison(byPhysicalLcn[i - 1], byPhysicalLcn[i]) > 0)
                    outOfOrder++;
            }
            return outOfOrder;
        }
    }

    /// <summary>Counts movable data clusters located at or above <paramref name="boundaryCluster"/>.</summary>
    public long CountMovableClustersAbove(long boundaryCluster, Func<FakeDriveFile, bool>? filter = null)
    {
        lock (_gate)
        {
            long count = 0;
            foreach (var file in _files)
            {
                if (file.Deleted || !file.IsOrdinaryMovableData) continue;
                if (filter != null && !filter(file)) continue;
                foreach (var ext in file.Extents)
                {
                    if (ext.IsSparse || ext.End <= boundaryCluster) continue;
                    count += ext.End - Math.Max(ext.Lcn, boundaryCluster);
                }
            }
            return count;
        }
    }

    public void Dispose() { }

    private sealed class PathStreamComparer : IEqualityComparer<(string Path, string Stream)>
    {
        public static readonly PathStreamComparer Instance = new();
        public bool Equals((string Path, string Stream) x, (string Path, string Stream) y) =>
            string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Stream, y.Stream, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Path, string Stream) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Stream));
    }
}
