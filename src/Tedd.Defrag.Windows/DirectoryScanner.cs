using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Windows;

internal sealed class DirectoryScanner
{
    private const int DirBufferBytes = 128 * 1024;
    private const int IoctlBufferBytes = 64 * 1024;

    public VolumeLayout Scan(VolumeInfo volume, JobRequest request, Action<double, long, string> progress,
        Action checkpoint, CancellationToken token, Action<WorkProgress>? diagnostics = null, Action<ScanMapUpdate>? mapProgress = null)
    {
        var fileSystem = FileSystemCapabilities.Get(volume.FileSystem);
        if (!fileSystem.UsesDirectoryScan) throw new NotSupportedException("This filesystem requires its native scanner.");
        var watch = Stopwatch.StartNew();
        using var handle = NativeIo.Open(VolumeDiscovery.Device(volume.Root));
        long totalClusters = VolumeBitmap.QueryTotalClusters(handle);
        byte[] bitmap = VolumeBitmap.Read(handle, totalClusters, request.Resources.MemoryMiB, p =>
        {
            checkpoint();
            progress(p * .1, 0, $"Reading {volume.FileSystem} allocation bitmap");
        }, token, mapProgress);

        var warnings = new List<string>
        {
            fileSystem.CoverageDescription,
            fileSystem.SupportsCustomRelocation
                ? $"{volume.FileSystem} observations are live. File relocation uses Windows FSCTL_MOVE_FILE with mandatory post-move verification; directory clusters and filesystem metadata are not moved."
                : $"{volume.FileSystem} observations are live. Custom relocation is unavailable; use WindowsDefrag or Automatic for Windows-managed maintenance."
        };

        var result = ScanTree(
            volume.Root,
            volume.FileSystem,
            totalClusters,
            isRefs: FileSystemCapabilities.IsRefs(volume.FileSystem),
            supportsCustomRelocation: fileSystem.SupportsCustomRelocation,
            request,
            watch,
            warnings,
            progress,
            checkpoint,
            token,
            diagnostics,
            mapProgress);

        return new(volume, totalClusters, bitmap, result.Table, DateTimeOffset.UtcNow, result.Scanned, result.Skipped, false, warnings.ToArray());
    }

    internal readonly record struct TreeScanResult(FileTable Table, long Scanned, long Skipped, int PeakWorkers);

    internal TreeScanResult ScanTree(
        string root,
        string fileSystemName,
        long totalClusters,
        bool isRefs,
        bool supportsCustomRelocation,
        JobRequest request,
        Stopwatch watch,
        List<string> warnings,
        Action<double, long, string>? progress,
        Action? checkpoint,
        CancellationToken token,
        Action<WorkProgress>? diagnostics = null,
        Action<ScanMapUpdate>? mapProgress = null)
    {
        var table = new FileTable(root);
        var rules = new PathRules(request.SelectedPaths, request.Exclusions);
        bool hasExclusions = rules.HasExclusions;
        int workers = WorkerPolicy.DirectoryScanWorkers(request.Resources);
        var activity = new WorkerActivity();

        long heapBudget = request.Resources.MemoryMiB == 0 ? long.MaxValue : request.Resources.MemoryMiB * 1024L * 1024 / 4;
        long scanned = 0, skipped = 0, hardLinksDeduped = 0, zeroAllocFastPath = 0, nextId = 0;
        long enumTicks = 0, openTicks = 0, ioctlTicks = 0;
        long lastReport = -1000;
        // 0 = unknown, 1 = supported, -1 = unsupported (avoids repeated exception overhead on older ReFS volumes)
        int refCountSupport = 0;
        // 1 = use FileIdExtdDirectoryInformation (128-bit FileId), 0 = fallback to FileFullDirectoryInformation (e.g. FAT)
        int useExtendedFileId = 1;
        var seenFileIds = new ConcurrentDictionary<NativeDirectoryIo.FileId128, byte>();

        var commitLock = new Lock();
        var pendingDirs = new ConcurrentQueue<int>();
        pendingDirs.Enqueue(table.Paths.RootDir);
        int pendingOrActiveDirs = 1;
        using var dirAvailable = new SemaphoreSlim(1);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scanToken = linkedCts.Token;

        int stopScanning = 0;
        int memoryCapReached = 0;
        ExceptionDispatchInfo? fatalError = null;

        void SignalStop()
        {
            if (Interlocked.Exchange(ref stopScanning, 1) == 0)
                dirAvailable.Release(workers);
        }

        void RecordWarningLocked(string message)
        {
            if (warnings.Count < 20) warnings.Add(message);
        }

        bool CheckMemoryLimit()
        {
            if (request.Resources.MemoryMiB == 0) return false;
            if (GC.GetTotalMemory(false) >= heapBudget) return true;
            using var process = Process.GetCurrentProcess();
            return process.PrivateMemorySize64 > request.Resources.MemoryMiB * 1024L * 1024 * .65;
        }

        void ReportProgress(bool force = false)
        {
            if (!force && watch.ElapsedMilliseconds - lastReport < 200) return;
            long currentScanned = Interlocked.Read(ref scanned);
            long currentSkipped = Interlocked.Read(ref skipped);
            diagnostics?.Invoke(new(
                $"Enumerating {fileSystemName} files",
                currentScanned,
                0,
                "entries",
                WorkerLimit: workers,
                ActiveWorkers: activity.Active,
                PeakWorkers: activity.Peak,
                InFlightIo: activity.Io,
                PeakIo: activity.PeakIo,
                ElapsedMilliseconds: watch.ElapsedMilliseconds,
                Detail: $"Parallel NT directory traversal (FILE_READ_ATTRIBUTES) and extent queries; {currentSkipped:N0} entries skipped. Total entry count is unknown."));
            progress?.Invoke(.1, currentScanned, $"Enumerating {fileSystemName} files; total count unknown");
            lastReport = watch.ElapsedMilliseconds;
        }

        void WorkerLoop()
        {
            var worker = new ScanWorker();
            while (Volatile.Read(ref stopScanning) == 0 && !scanToken.IsCancellationRequested)
            {
                bool acquired;
                try { acquired = dirAvailable.Wait(100, scanToken); }
                catch (OperationCanceledException) { break; }

                if (!acquired)
                {
                    if (Volatile.Read(ref pendingOrActiveDirs) == 0 || Volatile.Read(ref stopScanning) != 0)
                        break;
                    continue;
                }

                if (Volatile.Read(ref stopScanning) != 0 || !pendingDirs.TryDequeue(out int dirIndex))
                {
                    if (Volatile.Read(ref pendingOrActiveDirs) == 0 || Volatile.Read(ref stopScanning) != 0)
                        break;
                    continue;
                }

                activity.Enter();
                try
                {
                    ProcessDirectory(dirIndex, worker);
                }
                catch (OperationCanceledException)
                {
                    SignalStop();
                    break;
                }
                catch (Exception ex) when (IsScanError(ex))
                {
                    Interlocked.Increment(ref skipped);
                    lock (commitLock) RecordWarningLocked(ex.Message);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fatalError, ExceptionDispatchInfo.Capture(ex), null);
                    SignalStop();
                    linkedCts.Cancel();
                    break;
                }
                finally
                {
                    activity.Exit();
                    if (Interlocked.Decrement(ref pendingOrActiveDirs) == 0)
                        SignalStop();
                }
            }
        }

        unsafe void ProcessDirectory(int dirIndex, ScanWorker worker)
        {
            string extendedDirPath;
            lock (commitLock)
                extendedDirPath = FormatExtendedDirectoryPath(table.Paths, dirIndex, ref worker.PathBuffer);

            activity.EnterIo();
            using var dirHandle = NativeDirectoryIo.OpenDirectory(extendedDirPath, out int openError);
            activity.ExitIo();
            if (dirHandle.IsInvalid)
            {
                Interlocked.Increment(ref skipped);
                lock (commitLock) RecordWarningLocked(new Win32Exception(openError).Message);
                return;
            }

            bool restartScan = true;
            while (Volatile.Read(ref stopScanning) == 0 && !scanToken.IsCancellationRequested)
            {
                bool useExtId = Volatile.Read(ref useExtendedFileId) != 0;
                int infoClass = useExtId
                    ? NativeDirectoryIo.FileIdExtdDirectoryInformationClass
                    : NativeDirectoryIo.FileFullDirectoryInformationClass;

                long tEnum = Stopwatch.GetTimestamp();
                activity.EnterIo();
                int status = NativeDirectoryIo.QueryDirectory(dirHandle, worker.DirBuffer, infoClass, restartScan, out int bytesReturned);
                if (useExtId && restartScan && NativeDirectoryIo.IsInfoClassUnsupported(status))
                {
                    Volatile.Write(ref useExtendedFileId, 0);
                    useExtId = false;
                    status = NativeDirectoryIo.QueryDirectory(
                        dirHandle, worker.DirBuffer, NativeDirectoryIo.FileFullDirectoryInformationClass, restartScan: true, out bytesReturned);
                }
                activity.ExitIo();
                Interlocked.Add(ref enumTicks, Stopwatch.GetTimestamp() - tEnum);
                restartScan = false;

                if (status == NativeDirectoryIo.StatusNoMoreFiles || status == NativeDirectoryIo.StatusNoSuchFile)
                    break;
                if (status < 0)
                {
                    Interlocked.Increment(ref skipped);
                    lock (commitLock) RecordWarningLocked(NativeDirectoryIo.ExceptionFromNtStatus(status).Message);
                    break;
                }
                if (bytesReturned <= 0)
                    break;

                worker.ResetBatch();
                long batchScanned = 0;
                long batchSkipped = 0;
                long batchHardLinks = 0;
                long batchZeroAlloc = 0;
                long batchOpenTicks = 0;
                long batchIoctlTicks = 0;
                int offset = 0;
                int fileNameOffset = useExtId
                    ? NativeDirectoryIo.FileIdExtdDirInformationFileNameOffset
                    : NativeDirectoryIo.FileFullDirInformationFileNameOffset;

                fixed (byte* pBuf = worker.DirBuffer)
                {
                    while (offset >= 0 && offset + fileNameOffset <= bytesReturned)
                    {
                        if (Volatile.Read(ref stopScanning) != 0 || scanToken.IsCancellationRequested)
                            break;

                        // Both FILE_FULL_DIR_INFORMATION and FILE_ID_EXTD_DIR_INFORMATION share identical bytes 0..67.
                        var header = (NativeDirectoryIo.FileFullDirInformationHeader*)(pBuf + offset);
                        uint nextOffset = header->NextEntryOffset;
                        int nameByteLen = checked((int)header->FileNameLength);
                        int nameStart = offset + fileNameOffset;
                        if (nameByteLen > 0 && nameStart + nameByteLen <= bytesReturned)
                        {
                            var nameBytes = new ReadOnlySpan<byte>(pBuf + nameStart, nameByteLen);
                            if (!NativeDirectoryIo.IsDotOrDotDot(nameBytes))
                            {
                                batchScanned++;
                                uint attrs = header->FileAttributes;
                                if ((attrs & (uint)FileAttributes.ReparsePoint) != 0)
                                {
                                    batchSkipped++;
                                }
                                else if ((attrs & (uint)FileAttributes.Directory) != 0)
                                {
                                    worker.StageChildDirectory(nameBytes);
                                }
                                else
                                {
                                    // Deduplicate hard-linked files via 128-bit FileId so extents are not queried or counted twice.
                                    if (useExtId)
                                    {
                                        var fileId = ((NativeDirectoryIo.FileIdExtdDirInformationHeader*)(pBuf + offset))->FileId;
                                        if (fileId.IsValid && !seenFileIds.TryAdd(fileId, 0))
                                        {
                                            batchHardLinks++;
                                            if (nextOffset == 0) break;
                                            offset = checked(offset + (int)nextOffset);
                                            continue;
                                        }
                                    }

                                    long fileSize = header->EndOfFile;
                                    long allocSize = header->AllocationSize;
                                    long created = NativeDirectoryIo.FileTimeToUtcTicks(header->CreationTime);
                                    long modified = NativeDirectoryIo.FileTimeToUtcTicks(header->LastWriteTime);

                                    uint finalAttrs = attrs;
                                    bool hasShared = false;
                                    bool hasSparse = false;
                                    bool refCountUnavailable = false;
                                    worker.ExtentsScratch.Clear();
                                    bool fileOk = true;

                                    // Files with AllocationSize == 0 (empty or resident) have no on-disk cluster extents.
                                    if (allocSize == 0)
                                    {
                                        batchZeroAlloc++;
                                    }
                                    else
                                    {
                                        activity.EnterIo();
                                        IntPtr fileHandle = IntPtr.Zero;
                                        try
                                        {
                                            long tOpen = Stopwatch.GetTimestamp();
                                            int fileStatus = NativeDirectoryIo.OpenRelativeFileForAttributes(
                                                dirHandle, pBuf + nameStart, nameByteLen, out fileHandle);
                                            batchOpenTicks += Stopwatch.GetTimestamp() - tOpen;
                                            if (fileStatus < 0)
                                            {
                                                fileOk = false;
                                                batchSkipped++;
                                                worker.StageWarning(NativeDirectoryIo.ExceptionFromNtStatus(fileStatus).Message);
                                            }
                                            else
                                            {
                                                if (NativeDirectoryIo.TryQueryBasicAttributes(fileHandle, out uint liveAttrs))
                                                    finalAttrs = liveAttrs;

                                                if ((finalAttrs & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                                                {
                                                    fileOk = false;
                                                    batchSkipped++;
                                                }
                                                else
                                                {
                                                    long tIoctl = Stopwatch.GetTimestamp();
                                                    if (isRefs)
                                                    {
                                                        if (Volatile.Read(ref refCountSupport) >= 0)
                                                        {
                                                            if (FileSystemQueries.TryQueryNormalizedExtentsWithRefCount(
                                                                    fileHandle, totalClusters, worker.IoctlBuffer, worker.ExtentsScratch,
                                                                    out hasShared, out hasSparse, scanToken))
                                                            {
                                                                if (Volatile.Read(ref refCountSupport) == 0)
                                                                    Volatile.Write(ref refCountSupport, 1);
                                                            }
                                                            else
                                                            {
                                                                Volatile.Write(ref refCountSupport, -1);
                                                                refCountUnavailable = true;
                                                                FileSystemQueries.QueryNormalizedExtents(
                                                                    fileHandle, totalClusters, worker.IoctlBuffer, worker.ExtentsScratch,
                                                                    out hasSparse, scanToken);
                                                            }
                                                        }
                                                        else
                                                        {
                                                            refCountUnavailable = true;
                                                            FileSystemQueries.QueryNormalizedExtents(
                                                                fileHandle, totalClusters, worker.IoctlBuffer, worker.ExtentsScratch,
                                                                out hasSparse, scanToken);
                                                        }
                                                    }
                                                    else
                                                    {
                                                        FileSystemQueries.QueryNormalizedExtents(
                                                            fileHandle, totalClusters, worker.IoctlBuffer, worker.ExtentsScratch,
                                                            out hasSparse, scanToken);
                                                    }
                                                    batchIoctlTicks += Stopwatch.GetTimestamp() - tIoctl;
                                                }
                                            }
                                        }
                                        catch (Exception ex) when (IsScanError(ex))
                                        {
                                            fileOk = false;
                                            batchSkipped++;
                                            worker.StageWarning(ex.Message);
                                        }
                                        finally
                                        {
                                            NativeDirectoryIo.CloseHandle(fileHandle);
                                            activity.ExitIo();
                                        }
                                    }

                                    if (fileOk)
                                    {
                                        var flags = supportsCustomRelocation && !refCountUnavailable ? StreamFlags.None : StreamFlags.AnalysisOnly;
                                        if ((finalAttrs & (uint)FileAttributes.Compressed) != 0) flags |= StreamFlags.Compressed;
                                        if ((finalAttrs & (uint)FileAttributes.Encrypted) != 0) flags |= StreamFlags.Encrypted;
                                        if ((finalAttrs & (uint)FileAttributes.SparseFile) != 0 || hasSparse) flags |= StreamFlags.Sparse;
                                        if (hasShared) flags |= StreamFlags.Excluded;
                                        worker.StageFile(nameBytes, flags, fileSize, created, modified, CollectionsMarshal.AsSpan(worker.ExtentsScratch));
                                    }
                                }
                            }
                        }

                        if (nextOffset == 0) break;
                        offset = checked(offset + (int)nextOffset);
                    }
                }

                if (batchScanned > 0) Interlocked.Add(ref scanned, batchScanned);
                if (batchSkipped > 0) Interlocked.Add(ref skipped, batchSkipped);
                if (batchHardLinks > 0) Interlocked.Add(ref hardLinksDeduped, batchHardLinks);
                if (batchZeroAlloc > 0) Interlocked.Add(ref zeroAllocFastPath, batchZeroAlloc);
                if (batchOpenTicks > 0) Interlocked.Add(ref openTicks, batchOpenTicks);
                if (batchIoctlTicks > 0) Interlocked.Add(ref ioctlTicks, batchIoctlTicks);

                if (worker.HasStagedItems)
                {
                    int newDirs = 0;
                    lock (commitLock)
                    {
                        foreach (string warn in worker.StagedWarnings)
                            RecordWarningLocked(warn);

                        for (int i = 0; i < worker.StagedDirs.Count; i++)
                        {
                            var slice = worker.StagedDirs[i];
                            int childDir = table.Paths.AddDirectoryUtf16(dirIndex, worker.NameBytes.AsSpan(slice.Offset, slice.Length));
                            worker.EnqueuedDirIds.Add(childDir);
                        }
                        newDirs = worker.EnqueuedDirIds.Count;
                        if (newDirs > 0)
                        {
                            // Increment pending count before enqueuing so termination cannot race with child discovery.
                            Interlocked.Add(ref pendingOrActiveDirs, newDirs);
                            for (int i = 0; i < newDirs; i++)
                                pendingDirs.Enqueue(worker.EnqueuedDirIds[i]);
                        }

                        for (int i = 0; i < worker.StagedFiles.Count; i++)
                        {
                            ref readonly var f = ref CollectionsMarshal.AsSpan(worker.StagedFiles)[i];
                            PathHandle pathHandle = table.Paths.AddFileUtf16(dirIndex, worker.NameBytes.AsSpan(f.NameOffset, f.NameLength));
                            StreamFlags flags = f.Flags;
                            if (hasExclusions && (flags & StreamFlags.Excluded) == 0 && rules.IsExcluded(table.Paths, pathHandle))
                                flags |= StreamFlags.Excluded;

                            // IDs are snapshot-local keys, not native filesystem identities. Consumers
                            // track paths across scans; these keys must never be used with OpenFileById.
                            ulong id = (ulong)++nextId;
                            ReadOnlySpan<Extent> extentsSpan = CollectionsMarshal.AsSpan(worker.StagedExtents).Slice(f.ExtentOffset, f.ExtentCount);
                            table.Add(id, pathHandle, StringHandle.Empty, flags, f.Size, extentsSpan, f.Created, f.Modified);

                            if (mapProgress != null)
                            {
                                var observed = new FileLayout(id, table.Paths.FormatPath(pathHandle), "", flags, f.Size, f.Created, f.Modified, extentsSpan.ToArray());
                                mapProgress(new(totalClusters, File: observed));
                            }
                        }
                    }

                    if (newDirs > 0)
                        dirAvailable.Release(newDirs);
                }
            }
        }

        ReportProgress(force: true);
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
            tasks[i] = Task.Factory.StartNew(WorkerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task allWorkers = Task.WhenAll(tasks);
        try
        {
            while (!allWorkers.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                checkpoint?.Invoke();
                if (Volatile.Read(ref memoryCapReached) == 0 && CheckMemoryLimit())
                {
                    if (Interlocked.Exchange(ref memoryCapReached, 1) == 0)
                    {
                        lock (commitLock)
                            warnings.Add($"File coverage is limited by the {request.Resources.MemoryMiB:N0} MiB memory cap; the allocation bitmap covers the entire volume.");
                        SignalStop();
                    }
                }
                ReportProgress();
                allWorkers.Wait(100);
            }
        }
        finally
        {
            // Always drain worker threads before disposing shared SemaphoreSlim / CTS.
            SignalStop();
            linkedCts.Cancel();
            allWorkers.GetAwaiter().GetResult();
        }
        fatalError?.Throw();
        token.ThrowIfCancellationRequested();

        long finalScanned = Interlocked.Read(ref scanned);
        long finalSkipped = Interlocked.Read(ref skipped);
        long finalHardLinks = Interlocked.Read(ref hardLinksDeduped);
        long finalZeroAlloc = Interlocked.Read(ref zeroAllocFastPath);
        double tickToMs = 1000.0 / Stopwatch.Frequency;
        double enumMs = Interlocked.Read(ref enumTicks) * tickToMs;
        double openMs = Interlocked.Read(ref openTicks) * tickToMs;
        double ioctlMs = Interlocked.Read(ref ioctlTicks) * tickToMs;
        if (finalSkipped > 0)
            warnings.Add($"{finalSkipped:N0} entries or directory enumerations were skipped; their allocation remains represented in the volume bitmap.");
        diagnostics?.Invoke(new(
            $"{fileSystemName} analysis complete",
            finalScanned,
            finalScanned,
            "entries",
            WorkerLimit: workers,
            PeakWorkers: activity.Peak,
            PeakIo: activity.PeakIo,
            ElapsedMilliseconds: watch.ElapsedMilliseconds,
            Detail: $"{table.Count:N0} observed streams ({finalHardLinks:N0} hard links deduped, {finalZeroAlloc:N0} zero-alloc fast-path); {finalSkipped:N0} skipped. Worker I/O time: enum {enumMs:F0} ms, open {openMs:F0} ms, extents {ioctlMs:F0} ms. File coverage is partial."));
        progress?.Invoke(1, finalScanned, $"{fileSystemName} analysis complete; partial file coverage");
        return new(table, finalScanned, finalSkipped, activity.Peak);
    }

    private static string FormatExtendedDirectoryPath(PathTree paths, int dirIndex, ref char[] buffer)
    {
        int pathChars = paths.GetDirectoryPathCharCount(dirIndex);
        // Reserve room for optional "\\?\" prefix (4 chars) and trailing '\' (1 char).
        int needed = pathChars + 5;
        if (buffer.Length < needed)
            buffer = new char[Math.Max(needed, buffer.Length * 2)];

        // Format starting at offset 4 so we can prepend "\\?\" in place without shifting.
        if (!paths.TryFormatDirectoryPath(dirIndex, buffer.AsSpan(4, pathChars), out int written))
            throw new InvalidOperationException("Failed to format directory path.");

        ReadOnlySpan<char> formatted = buffer.AsSpan(4, written);
        bool hasExtendedPrefix = formatted.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal);
        int start = hasExtendedPrefix ? 4 : 0;
        if (!hasExtendedPrefix)
        {
            buffer[0] = '\\';
            buffer[1] = '\\';
            buffer[2] = '?';
            buffer[3] = '\\';
        }
        int end = 4 + written;
        if (written == 0 || buffer[end - 1] != '\\')
            buffer[end++] = '\\';

        return new string(buffer, start, end - start);
    }

    private static bool IsScanError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;

    private readonly record struct NameSlice(int Offset, int Length);

    private readonly record struct StagedFile(
        int NameOffset,
        int NameLength,
        StreamFlags Flags,
        long Size,
        long Created,
        long Modified,
        int ExtentOffset,
        int ExtentCount);

    private sealed class ScanWorker
    {
        public readonly byte[] DirBuffer = new byte[DirBufferBytes];
        public readonly byte[] IoctlBuffer = new byte[IoctlBufferBytes];
        public readonly List<Extent> ExtentsScratch = new(16);
        public readonly List<NameSlice> StagedDirs = new(64);
        public readonly List<int> EnqueuedDirIds = new(64);
        public readonly List<StagedFile> StagedFiles = new(256);
        public readonly List<Extent> StagedExtents = new(256);
        public readonly List<string> StagedWarnings = new(4);
        public byte[] NameBytes = new byte[16 * 1024];
        public int NameByteCount;
        public char[] PathBuffer = new char[1024];

        public bool HasStagedItems => StagedDirs.Count > 0 || StagedFiles.Count > 0 || StagedWarnings.Count > 0;

        public void ResetBatch()
        {
            StagedDirs.Clear();
            EnqueuedDirIds.Clear();
            StagedFiles.Clear();
            StagedExtents.Clear();
            StagedWarnings.Clear();
            NameByteCount = 0;
        }

        public void StageChildDirectory(ReadOnlySpan<byte> utf16NameBytes)
        {
            int offset = AppendName(utf16NameBytes);
            StagedDirs.Add(new(offset, utf16NameBytes.Length));
        }

        public void StageFile(ReadOnlySpan<byte> utf16NameBytes, StreamFlags flags, long size, long created, long modified, ReadOnlySpan<Extent> extents)
        {
            int nameOffset = AppendName(utf16NameBytes);
            int extentOffset = StagedExtents.Count;
            for (int i = 0; i < extents.Length; i++)
                StagedExtents.Add(extents[i]);
            StagedFiles.Add(new(nameOffset, utf16NameBytes.Length, flags, size, created, modified, extentOffset, extents.Length));
        }

        public void StageWarning(string message)
        {
            if (StagedWarnings.Count < 20)
                StagedWarnings.Add(message);
        }

        private int AppendName(ReadOnlySpan<byte> bytes)
        {
            int needed = NameByteCount + bytes.Length;
            if (needed > NameBytes.Length)
                Array.Resize(ref NameBytes, Math.Max(needed, NameBytes.Length * 2));
            int offset = NameByteCount;
            bytes.CopyTo(NameBytes.AsSpan(offset));
            NameByteCount = needed;
            return offset;
        }
    }
}
