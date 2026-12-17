using System.Buffers.Binary;
using System.Diagnostics;
using Tedd.Defrag.Core;
using Tedd.Defrag.Ntfs;
using Microsoft.Win32.SafeHandles;

namespace Tedd.Defrag.Windows;

public sealed class RawMftScanner
{
    public VolumeLayout Scan(NtfsVolume volume, JobRequest request, Action<double, long, string>? progress, Action? checkpoint, CancellationToken token,
        Action<WorkProgress>? diagnostics = null, Action<ScanMapUpdate>? mapProgress = null)
    {
        var watch = Stopwatch.StartNew(); long lastUpdate = -1000;
        byte[] bitmap = volume.ReadBitmap(request.Resources.MemoryMiB, p =>
        {
            checkpoint?.Invoke();
            diagnostics?.Invoke(new("Reading allocation bitmap", (long)(p * volume.TotalClusters), volume.TotalClusters, "clusters",
                ActiveWorkers: 1, PeakWorkers: 1, ElapsedMilliseconds: watch.ElapsedMilliseconds,
                Detail: "Windows allocation bitmap query; raw MFT reads follow."));
            progress?.Invoke(p * .1, 0, "Reading allocation bitmap");
        }, token, mapProgress);
        var warnings = new List<string>();
        var records = new Dictionary<ulong, NtfsRecord>();
        long skipped = 0, scanned = 0; bool complete = true;
        var mft = Parse(volume.ReadRecord(0), 0);
        var runs = GetMftRuns(volume, mft);
        // Keep space for resolved paths, the final layout and temporary allocations. Check
        // every batch rather than waiting for the UI update timer or the OS hard limit.
        long scanHeapBudget = request.Resources.MemoryMiB == 0 ? long.MaxValue : request.Resources.MemoryMiB * 1024L * 1024 / 4;
        long totalRecords = volume.MftLength / volume.RecordSize;
        int workers = WorkerPolicy.ScanWorkers(request.Resources);
        var activity = new WorkerActivity(); long bytesRead = 0;
        ReportScan(true);
        OrderedPipeline.Run(Batches(), workers,
            () => new ScanWorker(volume.Info.Root),
            (worker, batch) =>
            {
                activity.Enter();
                try
                {
                    activity.EnterIo();
                    try { NativeIo.ReadExactly(worker.Handle, worker.Buffer.AsSpan(0, batch.Count), batch.Offset); }
                    finally { activity.ExitIo(); }
                    Interlocked.Add(ref bytesRead, batch.Count);
                    var parsed = new List<NtfsRecord>(); long invalid = 0;
                    for (int p = 0; p < batch.Count; p += volume.RecordSize)
                    {
                        token.ThrowIfCancellationRequested();
                        var span = worker.Buffer.AsSpan(p, volume.RecordSize);
                        if (span[..4].SequenceEqual("FILE"u8) && (BinaryPrimitives.ReadUInt16LittleEndian(span[22..]) & 1) == 0) continue;
                        if (!NtfsRecordParser.TryParse(span, batch.FirstRecord + p / volume.RecordSize, volume.TotalClusters, out var record)) { invalid++; continue; }
                        if (record!.BaseFileId == 0) parsed.Add(record);
                    }
                    return (Records: parsed, Skipped: invalid);
                }
                finally { activity.Exit(); }
            },
            (batch, result) =>
            {
                scanned += batch.Count / volume.RecordSize; skipped += result.Skipped;
                foreach (var record in result.Records)
                {
                    records[record.FileId] = record;
                    if (mapProgress == null) continue;
                    foreach (var stream in record.Streams)
                    {
                        if (stream.Type == 0x20) continue;
                        bool mftData = (record.FileId & 0xFFFFFFFFFFFF) == 0 && stream.Type == 0x80 && stream.Name == "";
                        var flags = mftData ? record.Flags & ~StreamFlags.Incomplete : record.Flags | (stream.Incomplete ? StreamFlags.Incomplete : 0);
                        mapProgress(new(volume.TotalClusters, File: new(record.FileId, "", stream.Name, flags,
                            stream.Size, record.Created, record.Modified, MergeAdjacent(mftData ? runs : stream.Extents))));
                    }
                }
                ReportScan();
            },
            () => { token.ThrowIfCancellationRequested(); checkpoint?.Invoke(); ReportScan(); }, CanSchedule);
        ReportScan(true);

        bool CanSchedule()
        {
            if (!complete) return false;
            using var process = Process.GetCurrentProcess();
            if (GC.GetTotalMemory(false) >= scanHeapBudget ||
                (request.Resources.MemoryMiB > 0 && process.PrivateMemorySize64 > request.Resources.MemoryMiB * 1024L * 1024 * .65))
            {
                warnings.Add($"File coverage is limited by the {request.Resources.MemoryMiB:N0} MiB memory cap. Increase the cap for a more complete scan; the allocation bitmap covers the entire volume.");
                complete = false;
            }
            return complete;
        }
        void ReportScan(bool force = false)
        {
            if (!force && watch.ElapsedMilliseconds - lastUpdate < 200) return;
            diagnostics?.Invoke(new("Scanning MFT", scanned, totalRecords, "records", workers, activity.Active, activity.Peak,
                activity.Io, activity.PeakIo, Interlocked.Read(ref bytesRead), watch.ElapsedMilliseconds,
                Detail: $"1 MiB sequential batches per worker; independent volume handles. Scalar record validation. {records.Count:N0} base records retained; {skipped:N0} rejected."));
            progress?.Invoke(.1 + .8 * scanned / Math.Max(1d, totalRecords), scanned, "Scanning NTFS master file table");
            lastUpdate = watch.ElapsedMilliseconds;
        }
        IEnumerable<ReadBatch> Batches()
        {
            foreach (var run in runs)
            {
                long byteOffset = run.Vcn * volume.Info.BytesPerCluster;
                long runBytes = Math.Min(run.Length * volume.Info.BytesPerCluster, volume.MftLength - byteOffset);
                for (long offset = 0; offset < runBytes;)
                {
                    int count = (int)Math.Min(1024 * 1024, runBytes - offset);
                    count -= count % volume.RecordSize;
                    if (count == 0) { complete = false; yield break; }
                    yield return new(checked(run.Lcn * volume.Info.BytesPerCluster + offset), (byteOffset + offset) / volume.RecordSize, count);
                    offset += count;
                }
            }
        }
        var rules = new PathRules(request.SelectedPaths, request.Exclusions);
        bool hasExclusions = rules.HasExclusions;
        var table = new FileTable(volume.Info.Root, initialFileCapacity: Math.Max(16, records.Count),
            initialDirectoryCapacity: Math.Max(16, records.Count / 16));
        int unresolvedDir = -1;
        StringHandle unresolvedHandle = StringHandle.None;
        int GetUnresolvedDir() => unresolvedDir >= 0 ? unresolvedDir : (unresolvedDir = table.Paths.AddDirectory(table.Paths.RootDir, "<unresolved>"));
        StringHandle GetUnresolvedHandle() => !unresolvedHandle.IsNone ? unresolvedHandle : (unresolvedHandle = table.Strings.Add("<unresolved>"));

        // Pass 1: register all directory records in PathTree (out of MFT order).
        var dirMap = new Dictionary<ulong, int>(Math.Max(16, records.Count / 16));
        var dirParents = new List<(int DirIndex, ulong ParentId)>(Math.Max(16, records.Count / 16));
        foreach (var (id, record) in records)
        {
            if ((id & 0xFFFFFFFFFFFF) == 5) continue;
            if ((record.Flags & StreamFlags.Directory) == 0) continue;
            NtfsName? primary = PrimaryName(record);
            if (primary == null) continue;
            int dirIndex = table.Paths.AddUnlinkedDirectory(primary.Name);
            dirMap[id] = dirIndex;
            dirParents.Add((dirIndex, primary.ParentId));
        }

        // Pass 2: link directories to their parents and detect cycles / unresolved ancestry.
        byte[] dirState = new byte[table.Paths.DirectoryCount + 1]; // 0=unknown, 1=visiting, 2=resolved, 3=unresolved
        dirState[table.Paths.RootDir] = 2;
        var parentLookup = new Dictionary<int, ulong>(dirParents.Count);
        foreach (var (dirIndex, parentId) in dirParents) parentLookup[dirIndex] = parentId;

        byte ResolveDir(int dirIndex, int depth)
        {
            byte s = dirState[dirIndex];
            if (s is 2 or 3) return s;
            if (s == 1 || depth > 128)
            {
                dirState[dirIndex] = 3;
                table.Paths.LinkDirectory(dirIndex, GetUnresolvedDir());
                return 3;
            }
            dirState[dirIndex] = 1;
            ulong parentId = parentLookup[dirIndex];
            if ((parentId & 0xFFFFFFFFFFFF) == 5)
            {
                table.Paths.LinkDirectory(dirIndex, table.Paths.RootDir);
                return dirState[dirIndex] = 2;
            }
            if (!dirMap.TryGetValue(parentId, out int parentDir))
            {
                table.Paths.LinkDirectory(dirIndex, GetUnresolvedDir());
                return dirState[dirIndex] = 3;
            }
            byte parentState = ResolveDir(parentDir, depth + 1);
            if (parentState == 3)
            {
                table.Paths.LinkDirectory(dirIndex, GetUnresolvedDir());
                return dirState[dirIndex] = 3;
            }
            table.Paths.LinkDirectory(dirIndex, parentDir);
            return dirState[dirIndex] = 2;
        }
        foreach (var (dirIndex, _) in dirParents) _ = ResolveDir(dirIndex, 0);

        // Pass 3: populate FileTable with zero full-path string allocations.
        var streamHandles = new Dictionary<string, StringHandle>(StringComparer.Ordinal) { [""] = StringHandle.Empty };
        int resolved = 0, incomplete = 0;
        foreach (var (id, record) in records)
        {
            token.ThrowIfCancellationRequested();
            if (resolved++ % 1024 == 0)
            {
                checkpoint?.Invoke();
                if (watch.ElapsedMilliseconds - lastUpdate >= 200)
                {
                    diagnostics?.Invoke(new("Resolving paths and streams", resolved - 1, records.Count, "base records", ActiveWorkers: 1,
                        PeakWorkers: 1, BytesProcessed: bytesRead, ElapsedMilliseconds: watch.ElapsedMilliseconds,
                        Detail: "Normalized directory tree resolution after ordered parallel record parsing."));
                    progress?.Invoke(.9 + .1 * (resolved - 1) / Math.Max(1d, records.Count), scanned, "Resolving paths and streams");
                    lastUpdate = watch.ElapsedMilliseconds;
                }
            }
            PathHandle pathHandle;
            bool isUnresolved = false;
            if ((id & 0xFFFFFFFFFFFF) == 5)
            {
                pathHandle = new PathHandle(-1, table.Paths.GetDirectory(table.Paths.RootDir).Name);
            }
            else if (dirMap.TryGetValue(id, out int selfDir))
            {
                ref readonly DirNode node = ref table.Paths.GetDirectory(selfDir);
                pathHandle = new PathHandle(node.ParentDir, node.Name);
                isUnresolved = dirState[selfDir] == 3;
            }
            else
            {
                NtfsName? primary = PrimaryName(record);
                if (primary == null)
                {
                    pathHandle = new PathHandle(table.Paths.RootDir, GetUnresolvedHandle());
                    isUnresolved = true;
                }
                else
                {
                    int parentDir = ResolveParentDir(primary.ParentId, out isUnresolved);
                    pathHandle = table.Paths.AddFile(parentDir, primary.Name);
                }
            }
            StreamFlags flags = record.Flags;
            if (isUnresolved) flags |= StreamFlags.Incomplete;
            if (hasExclusions)
            {
                if (rules.IsExcluded(table.Paths, pathHandle)) flags |= StreamFlags.Excluded;
                else if (record.Names.Length > 1)
                {
                    foreach (var name in record.Names)
                    {
                        int aliasParent = ResolveParentDir(name.ParentId, out _);
                        PathHandle aliasHandle = table.Paths.AddFile(aliasParent, name.Name);
                        if (rules.IsExcluded(table.Paths, aliasHandle)) { flags |= StreamFlags.Excluded; break; }
                    }
                }
            }
            foreach (var stream in record.Streams)
            {
                if (stream.Type == 0x20) continue;
                string streamName = stream.Type switch { 0xA0 => $":{stream.Name}:$INDEX_ALLOCATION", 0xB0 => $":{stream.Name}:$BITMAP", _ => stream.Name.Length == 0 ? "" : $":{stream.Name}:$DATA" };
                if (!streamHandles.TryGetValue(streamName, out StringHandle streamHandle))
                {
                    streamHandle = table.Strings.Add(streamName);
                    streamHandles[streamName] = streamHandle;
                }
                bool mftData = (id & 0xFFFFFFFFFFFF) == 0 && stream.Type == 0x80 && stream.Name == "";
                var streamFlags = mftData ? flags & ~StreamFlags.Incomplete : flags | (stream.Incomplete ? StreamFlags.Incomplete : 0);
                if ((streamFlags & StreamFlags.Incomplete) != 0) incomplete++;
                int entryIndex = table.Add(id, pathHandle, streamHandle, streamFlags, stream.Size,
                    MergeAdjacent(mftData ? runs : stream.Extents), record.Created, record.Modified);
                if (stream.Type == 0x80 && stream.Name.Length == 0 &&
                    (streamFlags & (StreamFlags.Directory | StreamFlags.Incomplete)) == 0 &&
                    record.CompressionKind != FileCompressionKind.Unknown)
                {
                    long allocatedBytes = -1;
                    FileCompressionKind baseKind = record.CompressionKind & FileCompressionKind.BaseMask;
                    if (baseKind == FileCompressionKind.Ntfs)
                    {
                        long nonSparseClusters = 0;
                        foreach (var e in stream.Extents)
                            if (!e.IsSparse) nonSparseClusters += e.Length;
                        allocatedBytes = checked(nonSparseClusters * volume.Info.BytesPerCluster);
                    }
                    else if (baseKind != FileCompressionKind.NotCompressed && record.WofCompressedBytes >= 0)
                    {
                        long cs = volume.Info.BytesPerCluster;
                        allocatedBytes = record.WofCompressedBytes == 0 ? 0 : checked((record.WofCompressedBytes + cs - 1) / cs * cs);
                    }
                    table.SetCompressionMetadata(entryIndex, record.CompressionKind, allocatedBytes);
                }
            }
        }
        if (skipped > 0) warnings.Add($"{skipped:N0} records could not be validated; their allocation remains unknown.");
        if (incomplete > 0) warnings.Add($"{incomplete:N0} streams have extension attributes or unresolved ancestry and are excluded from custom moves.");
        warnings.Add(request.Resources.VerifyMoves
            ? "Live NTFS observations may change during the scan. Every relocation is revalidated through the filesystem."
            : "Live NTFS observations may change during the scan. Each relocation is preflight-validated; result verification is deferred to the final full scan.");
        diagnostics?.Invoke(new("Analysis complete", scanned, totalRecords, "records", workers, 0, activity.Peak, 0, activity.PeakIo,
            bytesRead, watch.ElapsedMilliseconds, Detail: request.Resources.VerifyMoves
                ? $"{table.Count:N0} streams; {skipped:N0} rejected records. Normalized path tree; live moves are revalidated by NTFS."
                : $"{table.Count:N0} streams; {skipped:N0} rejected records. Normalized path tree; move-result verification is deferred to the final full scan."));
        progress?.Invoke(1, scanned, "Analysis complete");
        return new(volume.Info, volume.TotalClusters, bitmap, table, DateTimeOffset.UtcNow, scanned, skipped,
            complete && skipped == 0, warnings.ToArray(), volume.MftZone);

        NtfsRecord Parse(byte[] data, long n) => NtfsRecordParser.TryParseFileSystemRecord(data, n, volume.TotalClusters, out var r) ? r! : throw new IOException($"Invalid MFT record {n} returned by NTFS (record size {volume.RecordSize}, total clusters {volume.TotalClusters}).");
        int ResolveParentDir(ulong parentId, out bool unresolved)
        {
            if ((parentId & 0xFFFFFFFFFFFF) == 5) { unresolved = false; return table.Paths.RootDir; }
            if (dirMap.TryGetValue(parentId, out int parentDir)) { unresolved = dirState[parentDir] == 3; return parentDir; }
            unresolved = true;
            return GetUnresolvedDir();
        }
        static NtfsName? PrimaryName(NtfsRecord r)
        {
            NtfsName? name = null;
            foreach (var candidate in r.Names)
            {
                if (candidate.Namespace != 2) return candidate;
                name ??= candidate;
            }
            return name;
        }
    }
    private readonly record struct ReadBatch(long Offset, long FirstRecord, int Count);
    private sealed class ScanWorker : IDisposable
    {
        public SafeFileHandle Handle { get; }
        public AlignedReadBuffer Buffer { get; }
        public ScanWorker(string root)
        {
            Handle = NativeIo.Open(VolumeDiscovery.Device(root));
            try { Buffer = new(1024 * 1024); }
            catch { Handle.Dispose(); throw; }
        }
        public void Dispose() { Buffer.Dispose(); Handle.Dispose(); }
    }
    private static Extent[] GetMftRuns(NtfsVolume volume, NtfsRecord mft)
    {
        var streams = mft.Streams.Where(s => s.Type == 0x80 && s.Name == "").ToList();
        var references = mft.References.ToList();
        foreach (var list in mft.Streams.Where(s => s.Type == 0x20))
        {
            if (list.Size > 16 * 1024 * 1024 || list.Incomplete) throw new IOException("MFT attribute list exceeds supported bounds.");
            using var bytes = new AlignedReadBuffer(checked((int)((list.Size + volume.SectorSize - 1) / volume.SectorSize * volume.SectorSize)));
            foreach (var e in list.Extents)
            {
                int start = checked((int)(e.Vcn * volume.Info.BytesPerCluster));
                int count = (int)Math.Min(e.Length * volume.Info.BytesPerCluster, bytes.Length - (long)start);
                if (e.IsSparse || start < 0 || count < 0) throw new IOException("Invalid MFT attribute-list mapping.");
                NativeIo.ReadExactly(volume.Handle, bytes.AsSpan(start, count), e.Lcn * volume.Info.BytesPerCluster);
            }
            references.AddRange(NtfsRecordParser.ParseAttributeList(bytes.AsSpan(0, (int)list.Size)));
        }
        foreach (var reference in references.Where(r => r.Type == 0x80 && r.Name == "" && r.FirstVcn > 0).DistinctBy(r => r.FileId))
        {
            long number = (long)(reference.FileId & 0xFFFFFFFFFFFF);
            if (!NtfsRecordParser.TryParseFileSystemRecord(volume.ReadRecord(number), number, volume.TotalClusters, out var extension)
                || extension!.FileId != reference.FileId || extension.BaseFileId != mft.FileId)
                throw new IOException("MFT extension identity could not be validated.");
            streams.AddRange(extension.Streams.Where(s => s.Type == 0x80 && s.Name == ""));
        }
        var runs = streams.SelectMany(s => s.Extents).OrderBy(e => e.Vcn).ToArray(); long expected = 0;
        foreach (var run in runs) { if (run.IsSparse || run.Vcn != expected) throw new IOException("MFT mapping is incomplete; raw scan refused."); expected += run.Length; }
        if (expected * volume.Info.BytesPerCluster < volume.MftLength) throw new IOException("MFT mapping does not cover its valid data length.");
        return runs;
    }
    public static Extent[] MergeAdjacent(Extent[] extents)
    {
        if (extents.Length < 2) return extents;
        bool anyMerge = false;
        for (int i = 1; i < extents.Length; i++)
        {
            var prev = extents[i - 1];
            var cur = extents[i];
            if (!cur.IsSparse && prev.End == cur.Lcn && prev.Vcn + prev.Length == cur.Vcn)
            {
                anyMerge = true;
                break;
            }
        }
        if (!anyMerge) return extents;
        var result = new List<Extent>(extents.Length);
        foreach (var e in extents)
        {
            if (result.Count > 0 && !e.IsSparse && result[^1].End == e.Lcn && result[^1].Vcn + result[^1].Length == e.Vcn)
                result[^1] = result[^1] with { Length = result[^1].Length + e.Length };
            else result.Add(e);
        }
        return result.ToArray();
    }
}
