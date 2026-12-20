using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Tedd.Defrag.Windows;

public sealed record DeduplicationResult(DeduplicationStatistics Statistics, string[] Warnings)
{
    public static DeduplicationResult Empty { get; } = new(DeduplicationStatistics.NotConfigured, []);
}

public static unsafe class RefsDeduplication
{
    public const uint FsctlDuplicateExtentsToFile = 0x00098344u;
    public const uint FsctlGetIntegrityInformation = 0x0009027Cu;
    public const int MaxSafeRefCount = 8100; // ReFS documented maximum is 8,175.

    public static DeduplicationResult Run(
        JobRequest request,
        VolumeInfo volume,
        Action<DeduplicationStatistics> progress,
        Action checkpoint,
        CancellationToken token)
    {
        if (!request.DeduplicateBeforeDefrag) return DeduplicationResult.Empty;
        if (!FileSystemCapabilities.IsRefs(volume.FileSystem))
            throw new NotSupportedException($"Deduplication requires ReFS; {volume.Root} uses {volume.FileSystem}.");

        long clusterSize = volume.BytesPerCluster;
        if (clusterSize <= 0) throw new IOException("Invalid volume cluster size.");
        long chunkClusters = request.DeduplicationChunkClusters;
        long chunkBytes = checked(clusterSize * chunkClusters);
        if (chunkBytes >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(request), "Deduplication chunk size must be less than 4 GiB.");

        var rules = PathRules.ForJob(request);
        var warnings = new List<string>();
        var watch = Stopwatch.StartNew();

        // Phase 1: Enumerate eligible files and total bytes for accurate % progress.
        var candidates = new List<(string Path, long Size)>();
        long totalBytes = 0;
        long lastReportMs = -1000;
        int filesTotal = 0, filesProcessed = 0, filesSkipped = 0, filesFailed = 0;
        long bytesProcessed = 0, clustersScanned = 0, clustersDeduplicated = 0, bytesSaved = 0;
        long hashMatches = 0, hashCollisions = 0;
        Report("Enumerating ReFS files for deduplication", null, force: true);

        EnumerateCandidates(volume.Root, rules, request, candidates, ref totalBytes, warnings, checkpoint, token, path =>
        {
            if (watch.ElapsedMilliseconds - lastReportMs >= 200)
                Report("Enumerating ReFS files for deduplication", path, force: false);
        });

        filesTotal = candidates.Count;

        // Memory cap for hash index (each entry ~96 bytes with dictionary overhead).
        long maxIndexEntries = request.Resources.MemoryMiB > 0
            ? Math.Max(4096, (request.Resources.MemoryMiB * 1024L * 1024 / 4) / 96)
            : 4_000_000;
        var index = new Dictionary<Sha256Key, IndexedChunk>();
        bool indexCapWarned = false;

        byte[] readBuf = new byte[chunkBytes];
        byte[] verifyBuf = request.VerifyDeduplicationMatches ? new byte[chunkBytes] : [];
        Span<byte> hashBuf = stackalloc byte[32];

        // Track pacing if IoMiBPerSecond is configured.
        long pacedBytes = 0;
        var paceWatch = Stopwatch.StartNew();

        Report(request.Preview ? "Scanning ReFS clusters (deduplication preview)" : "Deduplicating ReFS clusters", null, force: true);

        for (int fileIndex = 0; fileIndex < candidates.Count; fileIndex++)
        {
            token.ThrowIfCancellationRequested();
            checkpoint();

            var (path, expectedSize) = candidates[fileIndex];
            SafeFileHandle? targetHandle = null;
            bool openedForWrite = false;
            try
            {
                // Open with FILE_SHARE_READ (no concurrent writers) so data stays stable while hashing & cloning.
                if (!request.Preview)
                {
                    targetHandle = OpenNoWriteShare(path, write: true, out int openError);
                    if (targetHandle != null)
                    {
                        openedForWrite = true;
                        SuppressTimestampUpdates(targetHandle);
                    }
                    else if (openError is 32 or 33 or 5) // sharing violation / lock violation / access denied
                    {
                        filesSkipped++;
                        bytesProcessed += expectedSize;
                        filesProcessed++;
                        continue;
                    }
                    else
                    {
                        throw new Win32Exception(openError);
                    }
                }
                else
                {
                    targetHandle = OpenNoWriteShare(path, write: false, out int openError);
                    if (targetHandle == null)
                    {
                        filesSkipped++;
                        bytesProcessed += expectedSize;
                        filesProcessed++;
                        continue;
                    }
                }

                uint attrs = FileSystemQueries.Attributes(targetHandle);
                if ((attrs & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Encrypted)) != 0)
                {
                    filesSkipped++;
                    bytesProcessed += expectedSize;
                    filesProcessed++;
                    continue;
                }

                bool isSparse = (attrs & (uint)FileAttributes.SparseFile) != 0;
                var integrity = QueryIntegrity(targetHandle);
                ExtentRefCount[] extents = FileSystemQueries.RetrievalPointersWithRefCount(targetHandle, token, checkpoint);
                if (extents.Length == 0)
                {
                    filesSkipped++;
                    bytesProcessed += expectedSize;
                    filesProcessed++;
                    continue;
                }

                long fileLength = RandomAccess.GetLength(targetHandle);
                long alignedEnd = (fileLength / chunkBytes) * chunkBytes;
                long offset = 0;
                int extentCursor = 0;

                // Cache source handle if consecutive chunks match the same source file.
                int cachedSourceIndex = -1;
                SafeFileHandle? cachedSourceHandle = null;
                try
                {
                    while (offset < alignedEnd)
                    {
                        token.ThrowIfCancellationRequested();
                        checkpoint();

                        long vcn = offset / clusterSize;
                        if (!TryFindExtentRange(extents, ref extentCursor, vcn, chunkClusters, out long dstLcn, out uint dstMaxRefCount))
                        {
                            // Sparse or unallocated chunk — skip.
                            offset += chunkBytes;
                            bytesProcessed += chunkBytes;
                            continue;
                        }

                        int read = ReadChunkExact(targetHandle, readBuf, offset);
                        if (read < chunkBytes) break;

                        Pace(chunkBytes);
                        clustersScanned += chunkClusters;
                        bytesProcessed += chunkBytes;

                        SHA256.HashData(readBuf, hashBuf);
                        var key = Sha256Key.FromSpan(hashBuf);

                        if (index.TryGetValue(key, out var match))
                        {
                            bool compatible =
                                match.Lcn != dstLcn &&
                                match.IntegrityAlgorithm == integrity.Algorithm &&
                                match.IntegrityFlags == integrity.Flags &&
                                match.IsSparse == isSparse &&
                                match.RefCount < MaxSafeRefCount &&
                                !(match.FileIndex == fileIndex && Math.Abs(match.Offset - offset) < chunkBytes);

                            if (compatible)
                            {
                                if (cachedSourceIndex != match.FileIndex)
                                {
                                    cachedSourceHandle?.Dispose();
                                    cachedSourceHandle = OpenNoWriteShare(candidates[match.FileIndex].Path, write: false, out _);
                                    cachedSourceIndex = cachedSourceHandle != null ? match.FileIndex : -1;
                                }

                                if (cachedSourceHandle != null)
                                {
                                    bool bytesEqual = true;
                                    if (request.VerifyDeduplicationMatches)
                                    {
                                        int verifyRead = ReadChunkExact(cachedSourceHandle, verifyBuf, match.Offset);
                                        Pace(verifyRead);
                                        bytesEqual = verifyRead == chunkBytes && readBuf.AsSpan().SequenceEqual(verifyBuf);
                                    }

                                    if (!bytesEqual)
                                    {
                                        hashCollisions++;
                                    }
                                    else
                                    {
                                        hashMatches++;
                                        if (!request.Preview && openedForWrite)
                                        {
                                            if (TryDuplicateExtents(targetHandle, cachedSourceHandle, match.Offset, offset, chunkBytes, out int dupError))
                                            {
                                                clustersDeduplicated += chunkClusters;
                                                bytesSaved += chunkBytes;
                                                index[key] = match with { RefCount = match.RefCount + 1 };
                                            }
                                            else if (warnings.Count < 50)
                                            {
                                                warnings.Add($"{path} @ {offset}: FSCTL_DUPLICATE_EXTENTS_TO_FILE failed (Win32 {dupError}).");
                                            }
                                        }
                                        else if (request.Preview)
                                        {
                                            clustersDeduplicated += chunkClusters;
                                            bytesSaved += chunkBytes;
                                            index[key] = match with { RefCount = match.RefCount + 1 };
                                        }
                                    }
                                }
                            }
                        }
                        else if (index.Count < maxIndexEntries)
                        {
                            index[key] = new IndexedChunk(fileIndex, offset, dstLcn, integrity.Algorithm, integrity.Flags, isSparse, (int)Math.Max(1u, dstMaxRefCount));
                        }
                        else if (!indexCapWarned)
                        {
                            indexCapWarned = true;
                            warnings.Add($"Deduplication hash index reached the {maxIndexEntries:N0}-entry memory cap; subsequent unique clusters are not indexed.");
                        }

                        offset += chunkBytes;
                        if (watch.ElapsedMilliseconds - lastReportMs >= 200)
                            Report(request.Preview ? "Scanning ReFS clusters (deduplication preview)" : "Deduplicating ReFS clusters", path, force: false);
                    }

                    // Account for tail bytes beyond alignedEnd in progress totals.
                    long tailBytes = Math.Max(0, expectedSize - alignedEnd);
                    bytesProcessed += tailBytes;
                }
                finally
                {
                    cachedSourceHandle?.Dispose();
                }

                filesProcessed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                filesFailed++;
                filesProcessed++;
                bytesProcessed = Math.Min(totalBytes, bytesProcessed + expectedSize);
                if (warnings.Count < 50) warnings.Add($"{path}: {ex.Message}");
            }
            finally
            {
                targetHandle?.Dispose();
            }

            if (watch.ElapsedMilliseconds - lastReportMs >= 200)
                Report(request.Preview ? "Scanning ReFS clusters (deduplication preview)" : "Deduplicating ReFS clusters", path, force: false);
        }

        string finalStatus = filesTotal == 0
            ? "No eligible ReFS files for deduplication"
            : request.Preview ? "Deduplication preview complete" : "Deduplication complete";
        var finalStats = BuildStats(finalStatus, null, completed: true);
        progress(finalStats);
        return new DeduplicationResult(finalStats, warnings.ToArray());

        void Report(string status, string? currentPath, bool force)
        {
            if (!force && watch.ElapsedMilliseconds - lastReportMs < 200) return;
            lastReportMs = watch.ElapsedMilliseconds;
            progress(BuildStats(status, currentPath, completed: false));
        }

        DeduplicationStatistics BuildStats(string status, string? currentPath, bool completed)
        {
            long elapsedMs = Math.Max(1, watch.ElapsedMilliseconds);
            double elapsedSec = elapsedMs / 1000.0;
            double pct = completed
                ? 1.0
                : totalBytes > 0 ? Math.Clamp((double)bytesProcessed / totalBytes, 0, 0.999)
                : filesTotal > 0 ? Math.Clamp((double)filesProcessed / filesTotal, 0, 0.999)
                : 0;
            return new DeduplicationStatistics(
                Status: status,
                CurrentPath: currentPath,
                Progress: pct,
                FilesTotal: filesTotal,
                FilesProcessed: filesProcessed,
                FilesSkipped: filesSkipped,
                FilesFailed: filesFailed,
                BytesTotal: totalBytes,
                BytesProcessed: completed ? totalBytes : Math.Min(bytesProcessed, totalBytes),
                ClustersScanned: clustersScanned,
                ClustersDeduplicated: clustersDeduplicated,
                BytesSaved: bytesSaved,
                HashMatches: hashMatches,
                HashCollisions: hashCollisions,
                BytesPerSecond: bytesProcessed / elapsedSec,
                ClustersPerSecond: clustersScanned / elapsedSec,
                FilesPerSecond: filesProcessed / elapsedSec,
                ElapsedMilliseconds: watch.ElapsedMilliseconds,
                VerifiedByteByByte: request.VerifyDeduplicationMatches);
        }

        void Pace(long bytes)
        {
            if (request.Resources.IoMiBPerSecond <= 0 || bytes <= 0) return;
            pacedBytes += bytes;
            double targetMs = pacedBytes / (request.Resources.IoMiBPerSecond * 1024.0 * 1024.0) * 1000.0;
            int waitMs = (int)(targetMs - paceWatch.ElapsedMilliseconds);
            if (waitMs > 0) Thread.Sleep(Math.Min(waitMs, 500));
        }
    }

    internal static bool TryFindExtentRange(ExtentRefCount[] extents, ref int cursor, long vcn, long length, out long startLcn, out uint maxRefCount)
    {
        startLcn = -1;
        maxRefCount = 0;
        while (cursor < extents.Length && extents[cursor].Vcn + extents[cursor].Length <= vcn)
            cursor++;
        if (cursor >= extents.Length) return false;

        long remaining = length;
        long currentVcn = vcn;
        int idx = cursor;
        while (remaining > 0 && idx < extents.Length)
        {
            var e = extents[idx];
            if (e.Vcn > currentVcn || e.IsSparse) return false;
            long offsetInExtent = currentVcn - e.Vcn;
            long available = e.Length - offsetInExtent;
            if (startLcn < 0) startLcn = e.Lcn + offsetInExtent;
            if (e.ReferenceCount > maxRefCount) maxRefCount = e.ReferenceCount;
            long take = Math.Min(remaining, available);
            remaining -= take;
            currentVcn += take;
            if (take == available) idx++;
        }
        return remaining == 0 && startLcn >= 0;
    }

    internal static bool TryDuplicateExtents(SafeFileHandle target, SafeFileHandle source, long sourceOffset, long targetOffset, long byteCount, out int error)
    {
        var data = new DuplicateExtentsData
        {
            FileHandle = source.DangerousGetHandle(),
            SourceFileOffset = sourceOffset,
            TargetFileOffset = targetOffset,
            ByteCount = byteCount
        };
        NativeIo.Control(target, FsctlDuplicateExtentsToFile, new ReadOnlySpan<byte>(&data, sizeof(DuplicateExtentsData)), [], out error);
        GC.KeepAlive(source);
        return error == 0;
    }

    private static (ushort Algorithm, uint Flags) QueryIntegrity(SafeFileHandle handle)
    {
        Span<byte> output = stackalloc byte[16];
        int n = NativeIo.Control(handle, FsctlGetIntegrityInformation, [], output, out int error);
        if (error != 0 || n < 8) return (0, 0);
        return (BinaryPrimitives.ReadUInt16LittleEndian(output), BinaryPrimitives.ReadUInt32LittleEndian(output[4..]));
    }

    private static SafeFileHandle? OpenNoWriteShare(string path, bool write, out int error)
    {
        var flags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;
        if (!write) flags |= FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_SEQUENTIAL_SCAN;
        var handle = PInvoke.CreateFile(
            path,
            (uint)(write ? 0xC0000000 : 0x80000000),
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            flags,
            null);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }
        error = 0;
        return handle;
    }

    private static void SuppressTimestampUpdates(SafeFileHandle handle)
    {
        var info = new FileBasicInfo
        {
            CreationTime = 0,
            LastAccessTime = -1,
            LastWriteTime = -1,
            ChangeTime = -1,
            FileAttributes = 0
        };
        _ = SetFileInformationByHandle(handle, 0 /* FileBasicInfo */, &info, (uint)sizeof(FileBasicInfo));
    }

    private static int ReadChunkExact(SafeFileHandle handle, byte[] buffer, long offset)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = RandomAccess.Read(handle, buffer.AsSpan(total), offset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static void EnumerateCandidates(
        string root,
        PathRules rules,
        JobRequest request,
        List<(string Path, long Size)> candidates,
        ref long totalBytes,
        List<string> warnings,
        Action checkpoint,
        CancellationToken token,
        Action<string> onProgress)
    {
        var pending = new Stack<IEnumerator<FileSystemInfo>>();
        try
        {
            OpenDir(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                checkpoint();
                FileSystemInfo entry;
                try
                {
                    if (!pending.Peek().MoveNext()) { pending.Pop().Dispose(); continue; }
                    entry = pending.Peek().Current;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    pending.Pop().Dispose();
                    if (warnings.Count < 50) warnings.Add(e.Message);
                    continue;
                }

                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (entry is DirectoryInfo dir)
                    {
                        if (!(request.Snapshots.ExcludeSystemVolumeInformation && PathRules.IsSystemVolumeInformationPath(dir.FullName)))
                            OpenDir(dir);
                        continue;
                    }
                    if (!rules.IsSelected(entry.FullName) || rules.IsExcluded(entry.FullName)) continue;
                    long size = ((FileInfo)entry).Length;
                    if (size <= 0) continue;
                    if (request.MinimumFileBytes > 0 && size < request.MinimumFileBytes) continue;
                    if (request.MaximumFileBytes > 0 && size > request.MaximumFileBytes) continue;
                    candidates.Add((entry.FullName, size));
                    totalBytes = checked(totalBytes + size);
                    onProgress(entry.FullName);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    if (warnings.Count < 50) warnings.Add(e.Message);
                }
            }
        }
        finally
        {
            while (pending.TryPop(out var enumerator)) enumerator.Dispose();
        }

        void OpenDir(DirectoryInfo dir)
        {
            pending.Push(dir.EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false
            }).GetEnumerator());
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, void* lpFileInformation, uint dwBufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicateExtentsData
    {
        public IntPtr FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    private readonly record struct IndexedChunk(int FileIndex, long Offset, long Lcn, ushort IntegrityAlgorithm, uint IntegrityFlags, bool IsSparse, int RefCount);

    internal readonly record struct Sha256Key(ulong H0, ulong H1, ulong H2, ulong H3)
    {
        public static Sha256Key FromSpan(ReadOnlySpan<byte> hash) => new(
            BinaryPrimitives.ReadUInt64LittleEndian(hash[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[24..32]));
    }
}
