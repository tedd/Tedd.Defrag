using System.ComponentModel;
using System.Diagnostics;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Windows;

internal sealed class DirectoryScanner
{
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
        var table = new FileTable(volume.Root);
        var warnings = new List<string>
        {
            fileSystem.CoverageDescription,
            fileSystem.SupportsCustomRelocation
                ? $"{volume.FileSystem} observations are live. File relocation uses Windows FSCTL_MOVE_FILE with mandatory post-move verification; directory clusters and filesystem metadata are not moved."
                : $"{volume.FileSystem} observations are live. Custom relocation is unavailable; use WindowsDefrag or Automatic for Windows-managed maintenance."
        };
        var rules = new PathRules(request.SelectedPaths, request.Exclusions);
        var pending = new Stack<(IEnumerator<FileSystemInfo> Enumerator, int DirIndex)>();
        long scanned = 0, skipped = 0, lastReport = -1000;
        long heapBudget = request.Resources.MemoryMiB == 0 ? long.MaxValue : request.Resources.MemoryMiB * 1024L * 1024 / 4;
        // IDs are snapshot-local keys, not native filesystem identities. Consumers
        // track paths across scans; these keys must never be used with OpenFileById.
        ulong nextId = 1;
        try
        {
            OpenDirectory(new DirectoryInfo(volume.Root), table.Paths.RootDir);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested(); checkpoint();
                if (watch.ElapsedMilliseconds - lastReport >= 200)
                {
                    diagnostics?.Invoke(new($"Enumerating {volume.FileSystem} files", scanned, 0, "entries", ActiveWorkers: 1, PeakWorkers: 1,
                        ElapsedMilliseconds: watch.ElapsedMilliseconds, Detail: $"Directory traversal and filesystem extent queries; {skipped:N0} entries skipped. Total entry count is unknown."));
                    progress(.1, scanned, $"Enumerating {volume.FileSystem} files; total count unknown");
                    lastReport = watch.ElapsedMilliseconds;
                }
                if (MemoryLimitReached())
                {
                    warnings.Add($"File coverage is limited by the {request.Resources.MemoryMiB:N0} MiB memory cap; the allocation bitmap covers the entire volume.");
                    break;
                }
                FileSystemInfo entry;
                int currentDirIndex;
                try
                {
                    var top = pending.Peek();
                    if (!top.Enumerator.MoveNext()) { pending.Pop().Enumerator.Dispose(); continue; }
                    entry = top.Enumerator.Current;
                    currentDirIndex = top.DirIndex;
                }
                catch (Exception e) when (IsScanError(e))
                {
                    pending.Pop().Enumerator.Dispose(); Skip(e); continue;
                }
                scanned++;
                FileLayout? observed = null;
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                    if (entry is DirectoryInfo directory)
                    {
                        int childDir = table.Paths.AddDirectory(currentDirIndex, directory.Name);
                        OpenDirectory(directory, childDir);
                        continue;
                    }
                    using var file = NativeIo.Open(entry.FullName);
                    // The handle is opened with OPEN_REPARSE_POINT; re-check the final
                    // attributes after opening in case the directory entry changed.
                    uint attributes = FileSystemQueries.Attributes(file);
                    if ((attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    { skipped++; continue; }
                    // GET_RETRIEVAL_POINTERS supports FAT and ReFS without raw parsing.
                    // On ReFS, query refcounts so shared/block-cloned extents are excluded from relocation.
                    Extent[] extents;
                    bool hasSharedExtents = false;
                    bool refCountUnavailable = false;
                    if (FileSystemCapabilities.IsRefs(volume.FileSystem))
                    {
                        try
                        {
                            ExtentRefCount[] refExtents = FileSystemQueries.RetrievalPointersWithRefCount(file, token, checkpoint);
                            hasSharedExtents = refExtents.Any(e => e.IsShared);
                            extents = FileSystemQueries.NormalizeExtents(refExtents.Select(e => e.ToExtent()).ToArray(), totalClusters);
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode is 1 or 50)
                        {
                            refCountUnavailable = true;
                            extents = FileSystemQueries.NormalizeExtents(FileSystemQueries.RetrievalPointers(file, token, checkpoint), totalClusters);
                        }
                    }
                    else
                    {
                        extents = FileSystemQueries.NormalizeExtents(FileSystemQueries.RetrievalPointers(file, token, checkpoint), totalClusters);
                    }
                    var flags = fileSystem.SupportsCustomRelocation && !refCountUnavailable ? StreamFlags.None : StreamFlags.AnalysisOnly;
                    if ((attributes & (uint)FileAttributes.Compressed) != 0) flags |= StreamFlags.Compressed;
                    if ((attributes & (uint)FileAttributes.Encrypted) != 0) flags |= StreamFlags.Encrypted;
                    if ((attributes & (uint)FileAttributes.SparseFile) != 0) flags |= StreamFlags.Sparse;
                    if (hasSharedExtents || rules.IsExcluded(entry.FullName)) flags |= StreamFlags.Excluded;
                    if (extents.Any(e => e.IsSparse)) flags |= StreamFlags.Sparse;
                    ulong id = nextId++;
                    long length = ((FileInfo)entry).Length;
                    long created = entry.CreationTimeUtc.Ticks, modified = entry.LastWriteTimeUtc.Ticks;
                    PathHandle pathHandle = table.Paths.AddFile(currentDirIndex, entry.Name);
                    table.Add(id, pathHandle, StringHandle.Empty, flags, length, extents, created, modified);
                    if (mapProgress != null) observed = new(id, entry.FullName, "", flags, length, created, modified, extents);
                }
                catch (Exception e) when (IsScanError(e)) { Skip(e); }
                if (observed != null) mapProgress?.Invoke(new(totalClusters, File: observed));
            }
        }
        finally { while (pending.TryPop(out var item)) item.Enumerator.Dispose(); }
        if (skipped > 0) warnings.Add($"{skipped:N0} entries or directory enumerations were skipped; their allocation remains represented in the volume bitmap.");
        diagnostics?.Invoke(new($"{volume.FileSystem} analysis complete", scanned, scanned, "entries", PeakWorkers: 1,
            ElapsedMilliseconds: watch.ElapsedMilliseconds, Detail: $"{table.Count:N0} observed streams; {skipped:N0} skipped entries. File coverage is partial."));
        progress(1, scanned, $"{volume.FileSystem} analysis complete; partial file coverage");
        return new(volume, totalClusters, bitmap, table, DateTimeOffset.UtcNow, scanned, skipped, false, warnings.ToArray());

        void OpenDirectory(DirectoryInfo directory, int dirIndex)
        {
            pending.Push((directory.EnumerateFileSystemInfos("*", new EnumerationOptions
            { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false }).GetEnumerator(), dirIndex));
        }
        void Skip(Exception error)
        {
            skipped++;
            if (warnings.Count < 20) warnings.Add(error.Message);
        }
        bool MemoryLimitReached()
        {
            if (request.Resources.MemoryMiB == 0) return false;
            if (GC.GetTotalMemory(false) >= heapBudget) return true;
            if (scanned % 256 != 0) return false;
            using var process = Process.GetCurrentProcess();
            return process.PrivateMemorySize64 > request.Resources.MemoryMiB * 1024L * 1024 * .65;
        }
    }

    private static bool IsScanError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;

}
