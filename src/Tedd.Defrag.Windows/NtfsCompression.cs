using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;

namespace Tedd.Defrag.Windows;

public readonly record struct CompressionProgress(string Status, string? Path, int FilesTotal, int FilesProcessed,
    int FilesWaiting, int FilesChanged, int FilesSkipped, int FilesFailed, long BytesTotal, long BytesProcessed,
    long BytesWaiting, long BytesSaved);
public sealed record CompressionResult(int FilesMatched, int FilesChanged, int FilesSkipped, int FilesFailed,
    long BytesSaved, string[] Warnings)
{
    public static CompressionResult Empty { get; } = new(0, 0, 0, 0, 0, []);
}
public sealed record CompressionInventoryResult(CompressedFileSummary[] Files, int TotalFiles, long TotalSize,
    long BytesSaved, string[] Warnings)
{
    public static CompressionInventoryResult Empty { get; } = new([], 0, 0, 0, []);
}

public static class NtfsCompression
{
    public static CompressionResult Run(JobRequest request, VolumeInfo volume, Action<CompressionProgress> progress,
        Action checkpoint, CancellationToken token)
        => Run(request, volume, progress, checkpoint, token, _ => new NativeCompressionPlatform(volume.Root));

    internal static CompressionResult Run(JobRequest request, VolumeInfo volume, Action<CompressionProgress> progress,
        Action checkpoint, CancellationToken token, Func<string, ICompressionPlatform> platformForPath)
    {
        if (request.CompressionTargets.Length == 0) return CompressionResult.Empty;
        if (!volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Compression targets require NTFS; {volume.Root} uses {volume.FileSystem}.");

        var warnings = new List<string>();
        var excludedExtensions = new ExcludedExtensionMatcher(request.CompressionExcludedExtensions);
        int matched = 0, changed = 0, skipped = 0, failed = 0;
        long bytesTotal = 0, bytesProcessed = 0, bytesSaved = 0;
        var active = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        object stateLock = new();
        using var awake = request.Preview ? null : new ExecutionStateScope();
        var candidates = new List<(string Path, CompressionMode Mode, long Size)>();
        Report("Finding compression candidates", null);
        foreach (var candidate in Enumerate(request.CompressionTargets, volume.Root, request.Snapshots.ExcludeSystemVolumeInformation, warnings, checkpoint, token))
        {
            if (excludedExtensions.IsExcluded(candidate.Path)) continue;
            long size = 0;
            try { size = Math.Max(0, new FileInfo(candidate.Path).Length); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (warnings.Count < 50) warnings.Add($"{candidate.Path}: logical size is unavailable: {error.Message}");
            }
            candidates.Add((candidate.Path, candidate.Mode, size));
            bytesTotal = checked(bytesTotal + size);
            Report("Finding compression candidates", candidate.Path);
        }
        matched = candidates.Count;
        Report(request.Preview ? "Compression preview ready" : "Compression queue ready", null);
        int nextCandidate = -1;
        int workerCount = Math.Min(candidates.Count, WorkerPolicy.CompressionWorkers(request.Resources));
        Task[] workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(ProcessCandidates)).ToArray();
        Task.WhenAll(workers).GetAwaiter().GetResult();
        Report(candidates.Count == 0 ? "No matching compression targets" :
            request.Preview ? "Compression preview complete" : "Compression complete", null);
        return new(matched, changed, skipped, failed, bytesSaved, warnings.ToArray());

        void ProcessCandidates()
        {
            while (true)
            {
                int index = Interlocked.Increment(ref nextCandidate);
                if (index >= candidates.Count) return;
                var candidate = candidates[index];
                lock (stateLock)
                {
                    token.ThrowIfCancellationRequested();
                    checkpoint();
                    active.Add(candidate.Path, candidate.Size);
                }
                try
                {
                    if (request.Preview)
                    {
                        Report("Inspecting compression target", candidate.Path);
                        lock (stateLock) skipped++;
                    }
                    else
                    {
                        var outcome = CompressionFileProcessor.Apply(candidate.Path, candidate.Mode, platformForPath(candidate.Path),
                            status => Report(status, candidate.Path));
                        lock (stateLock)
                        {
                            if (outcome.Changed) { changed++; bytesSaved += outcome.BytesSaved; }
                            else skipped++;
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or NotSupportedException)
                {
                    lock (stateLock)
                    {
                        failed++;
                        if (warnings.Count < 50) warnings.Add($"{candidate.Path}: {error.Message}");
                    }
                }
                lock (stateLock)
                {
                    active.Remove(candidate.Path);
                    bytesProcessed = checked(bytesProcessed + candidate.Size);
                }
                Report(request.Preview ? "Compression target inspected" : "Compression target processed", null);
            }
        }

        void Report(string status, string? path)
        {
            lock (stateLock)
            {
                int filesProcessed = changed + skipped + failed;
                int waiting = Math.Max(0, candidates.Count - filesProcessed - active.Count);
                long activeBytes = active.Values.Sum();
                long waitingBytes = Math.Max(0, bytesTotal - bytesProcessed - activeBytes);
                progress(new(status, path, candidates.Count, filesProcessed, waiting, changed, skipped, failed,
                    bytesTotal, bytesProcessed, waitingBytes, bytesSaved));
            }
        }
    }

    internal static bool IsFileTypeExcluded(string path, IEnumerable<string> extensions)
    {
        if (extensions is string[] arr)
            return IsFileTypeExcluded(path.AsSpan(), arr);
        ReadOnlySpan<char> pathSpan = path.AsSpan();
        foreach (string extension in extensions)
            if (pathSpan.EndsWith(extension.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsFileTypeExcluded(ReadOnlySpan<char> path, string[] extensions)
    {
        for (int i = 0; i < extensions.Length; i++)
            if (path.EndsWith(extensions[i].AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private sealed class ExcludedExtensionMatcher
    {
        private readonly FrozenSet<string>? _singleDot;
        private readonly string[] _multiDot;

        public ExcludedExtensionMatcher(IEnumerable<string> extensions)
        {
            var single = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var multi = new List<string>();
            foreach (string raw in extensions)
            {
                string ext = CompressionFileTypes.Normalize(raw);
                if (ext.IndexOf('.', 1) >= 0) multi.Add(ext);
                else single.Add(ext);
            }
            _singleDot = single.Count > 0 ? single.ToFrozenSet(StringComparer.OrdinalIgnoreCase) : null;
            _multiDot = multi.Count > 0 ? multi.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
        }

        public bool IsExcluded(ReadOnlySpan<char> path)
        {
            if (_singleDot != null)
            {
                int dot = path.LastIndexOf('.');
                if (dot >= 0 && path.Slice(dot).IndexOfAny('\\', '/') < 0)
                {
                    if (_singleDot.GetAlternateLookup<ReadOnlySpan<char>>().Contains(path.Slice(dot)))
                        return true;
                }
            }
            for (int i = 0; i < _multiDot.Length; i++)
                if (path.EndsWith(_multiDot[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    private static IEnumerable<(string Path, CompressionMode Mode)> Enumerate(CompressionTarget[] targets, string root,
        bool excludeSystemVolumeInformation, List<string> warnings, Action checkpoint, CancellationToken token)
    {
        var compiled = targets.Select(target => (target.Mode, Rules: new PathRules([target.Rule], []))).ToArray();
        var timedOut = new HashSet<int>();
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool broad = targets.Any(target => target.Rule.Kind != PathRuleKind.Path);
        if (broad)
        {
            foreach (string path in EnumerateFiles(root, excludeSystemVolumeInformation, warnings))
            {
                token.ThrowIfCancellationRequested(); checkpoint();
                if (excludeSystemVolumeInformation && PathRules.IsSystemVolumeInformationPath(path)) continue;
                if (ModeFor(path) is { } mode && yielded.Add(path)) yield return (path, mode);
            }
            yield break;
        }

        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested(); checkpoint();
            string path;
            try { path = Path.GetFullPath(target.Rule.Pattern); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (warnings.Count < 50) warnings.Add($"{target.Rule.Pattern}: {error.Message}");
                continue;
            }
            if (!IsWithinRoot(path, root))
            {
                if (warnings.Count < 50) warnings.Add($"{path}: compression target is outside {root}.");
                continue;
            }
            if (excludeSystemVolumeInformation && PathRules.IsSystemVolumeInformationPath(path))
            {
                if (warnings.Count < 50) warnings.Add($"{path}: skipped because System Volume Information is excluded by snapshot settings.");
                continue;
            }
            if (File.Exists(path))
            {
                if (ModeFor(path) is { } mode && yielded.Add(path)) yield return (path, mode);
                continue;
            }
            if (Directory.Exists(path))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (warnings.Count < 50) warnings.Add($"{path}: {error.Message}");
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (warnings.Count < 50) warnings.Add($"{path}: reparse-point directories are not traversed for compression.");
                    continue;
                }
                foreach (string file in EnumerateFiles(path, excludeSystemVolumeInformation, warnings))
                {
                    token.ThrowIfCancellationRequested(); checkpoint();
                    if (excludeSystemVolumeInformation && PathRules.IsSystemVolumeInformationPath(file)) continue;
                    if (ModeFor(file) is { } mode && yielded.Add(file)) yield return (file, mode);
                }
                continue;
            }
            if (warnings.Count < 50) warnings.Add($"{path}: compression target was not found.");
        }

        CompressionMode? ModeFor(string path)
        {
            CompressionMode? result = null;
            for (int i = 0; i < compiled.Length; i++)
            {
                try { if (compiled[i].Rules.IsSelected(path)) result = compiled[i].Mode; }
                catch (RegexMatchTimeoutException)
                {
                    if (timedOut.Add(i) && warnings.Count < 50)
                        warnings.Add($"{targets[i].Rule.Pattern}: matching timed out; affected paths were omitted.");
                }
            }
            return result;
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root, bool excludeSystemVolumeInformation, List<string> warnings)
    {
        var pending = new Stack<IEnumerator<FileSystemInfo>>();
        if (!Open(new DirectoryInfo(root))) yield break;
        try
        {
            while (pending.Count > 0)
            {
                FileSystemInfo entry;
                try
                {
                    if (!pending.Peek().MoveNext()) { pending.Pop().Dispose(); continue; }
                    entry = pending.Peek().Current;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    pending.Pop().Dispose();
                    if (warnings.Count < 50) warnings.Add($"{root}: a compression directory could not be enumerated: {error.Message}");
                    continue;
                }
                FileAttributes attributes;
                try { attributes = entry.Attributes; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (warnings.Count < 50) warnings.Add($"{entry.FullName}: {error.Message}");
                    continue;
                }
                if (entry is DirectoryInfo directory)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0 &&
                        !(excludeSystemVolumeInformation && PathRules.IsSystemVolumeInformationPath(directory.FullName)))
                        _ = Open(directory);
                    continue;
                }
                yield return entry.FullName;
            }
        }
        finally { while (pending.TryPop(out var enumerator)) enumerator.Dispose(); }

        bool Open(DirectoryInfo directory)
        {
            try
            {
                pending.Push(directory.EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = false,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false
                }).GetEnumerator());
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (warnings.Count < 50) warnings.Add($"{directory.FullName}: compression directory could not be opened: {error.Message}");
                return false;
            }
        }
    }

    private static bool IsWithinRoot(string path, string root)
    {
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalizedPath = Path.GetFullPath(path);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}

public static class CompressionInventory
{
    internal const int MaximumFiles = 500;
    private const int ParallelFallbackThreshold = 64;

    public static CompressionInventoryResult Read(VolumeLayout layout, Action checkpoint, CancellationToken token,
        Action<WorkProgress>? progress = null)
    {
        if (!layout.Volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Invoke(new("Compression inventory complete", 0, 0, "files"));
            return CompressionInventoryResult.Empty;
        }

        var watch = Stopwatch.StartNew();
        FileTable table = layout.Table;
        int tableCount = table.Count;
        if (tableCount == 0)
        {
            progress?.Invoke(new("Compression inventory complete", 0, 0, "files"));
            return CompressionInventoryResult.Empty;
        }

        int totalFiles = 0;
        long totalSize = 0, totalSaved = 0;
        int mftCandidates = 0;
        int[]? fallbackIndices = null;
        int fallbackCount = 0;
        var top = new TopCompressedHeap(MaximumFiles);
        var seenIds = new PooledUlongSet(256);
        var unresolvedCache = new UnresolvedDirCache(table.Paths);
        try
        {
            for (int i = 0; i < tableCount; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                ref readonly FileEntry file = ref table[i];
                if (!file.StreamName.IsEmpty) continue;
                StreamFlags flags = file.Flags;
                if ((flags & (StreamFlags.Compressed | StreamFlags.ReparsePoint)) == 0) continue;
                if ((flags & (StreamFlags.Directory | StreamFlags.Incomplete)) != 0) continue;
                if (unresolvedCache.IsUnresolved(file.Path)) continue;
                if (!seenIds.Add(file.FileId)) continue;

                FileCompressionKind kind = file.CompressionKind;
                if (kind == FileCompressionKind.NotCompressed)
                {
                    mftCandidates++;
                    continue;
                }
                if (kind != FileCompressionKind.Unknown && table.TryGetCompressedAllocatedSize(i, out long allocated))
                {
                    mftCandidates++;
                    CompressionFileState state = FromCompressionKind(kind);
                    long size = file.Size;
                    long saved = Math.Max(0, size - allocated);
                    totalFiles++;
                    totalSize = checked(totalSize + size);
                    totalSaved = checked(totalSaved + saved);
                    top.TryAdd(table, new TopCompressedEntry(i, size, saved, state));
                    continue;
                }

                if (fallbackIndices == null)
                    fallbackIndices = ArrayPool<int>.Shared.Rent(256);
                else if (fallbackCount == fallbackIndices.Length)
                {
                    int[] bigger = ArrayPool<int>.Shared.Rent(fallbackIndices.Length * 2);
                    fallbackIndices.AsSpan(0, fallbackCount).CopyTo(bigger);
                    ArrayPool<int>.Shared.Return(fallbackIndices);
                    fallbackIndices = bigger;
                }
                fallbackIndices[fallbackCount++] = i;
            }
        }
        finally
        {
            seenIds.Dispose();
            unresolvedCache.Dispose();
        }

        int totalCandidates = mftCandidates + fallbackCount;
        if (totalCandidates == 0)
        {
            top.Dispose();
            if (fallbackIndices != null) ArrayPool<int>.Shared.Return(fallbackIndices);
            progress?.Invoke(new("Compression inventory complete", 0, 0, "files"));
            return CompressionInventoryResult.Empty;
        }

        var warnings = new List<string>();
        try
        {
            if (fallbackCount > 0)
            {
                var platform = new NativeCompressionPlatform(layout.Volume.Root);
                int completed = mftCandidates;
                long lastReport = -1000;
                int workerCount = fallbackCount >= ParallelFallbackThreshold
                    ? Math.Clamp(Environment.ProcessorCount, 2, 16)
                    : 1;
                object reportLock = new();

                void ReportFallback(bool force = false)
                {
                    long elapsed = watch.ElapsedMilliseconds;
                    if (!force && elapsed - Volatile.Read(ref lastReport) < 200) return;
                    lock (reportLock)
                    {
                        elapsed = watch.ElapsedMilliseconds;
                        if (!force && elapsed - lastReport < 200) return;
                        int done = Volatile.Read(ref completed);
                        bool finished = done == totalCandidates;
                        progress?.Invoke(new(finished ? "Compression inventory complete" : "Inspecting compressed files",
                            done, totalCandidates, "files", ActiveWorkers: finished ? 0 : workerCount,
                            PeakWorkers: workerCount, ElapsedMilliseconds: elapsed));
                        lastReport = elapsed;
                    }
                }

                ReportFallback(true);

                if (workerCount == 1)
                {
                    Span<int> indices = fallbackIndices.AsSpan(0, fallbackCount);
                    for (int k = 0; k < indices.Length; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        checkpoint();
                        int index = indices[k];
                        long size = table[index].Size;
                        try
                        {
                            if (platform.TryInspectCompressed(table, index, out CompressionFileState state, out long allocated))
                            {
                                long saved = Math.Max(0, size - allocated);
                                totalFiles++;
                                totalSize = checked(totalSize + size);
                                totalSaved = checked(totalSaved + saved);
                                top.TryAdd(table, new TopCompressedEntry(index, size, saved, state));
                            }
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or NotSupportedException)
                        {
                            if (warnings.Count < 50) warnings.Add($"{table.FormatPath(index)}: compressed-size inspection failed: {error.Message}");
                        }
                        finally
                        {
                            completed++;
                            ReportFallback(completed == totalCandidates);
                        }
                    }
                }
                else
                {
                    int next = -1;
                    long lastCheckpoint = 0;
                    object mergeLock = new();
                    int[] capturedIndices = fallbackIndices!;
                    int capturedCount = fallbackCount;
                    Task[] tasks = new Task[workerCount];
                    for (int w = 0; w < workerCount; w++)
                    {
                        tasks[w] = Task.Run(() =>
                        {
                            var localTop = new TopCompressedHeap(MaximumFiles);
                            int localFiles = 0;
                            long localSize = 0, localSaved = 0;
                            try
                            {
                                while (true)
                                {
                                    int k = Interlocked.Increment(ref next);
                                    if (k >= capturedCount) break;
                                    token.ThrowIfCancellationRequested();
                                    long now = watch.ElapsedMilliseconds;
                                    if (now - Volatile.Read(ref lastCheckpoint) >= 100 &&
                                        Interlocked.Exchange(ref lastCheckpoint, now) != now)
                                    {
                                        checkpoint();
                                    }
                                    int index = capturedIndices[k];
                                    long size = table[index].Size;
                                    try
                                    {
                                        if (platform.TryInspectCompressed(table, index, out CompressionFileState state, out long allocated))
                                        {
                                            long saved = Math.Max(0, size - allocated);
                                            localFiles++;
                                            localSize = checked(localSize + size);
                                            localSaved = checked(localSaved + saved);
                                            localTop.TryAdd(table, new TopCompressedEntry(index, size, saved, state));
                                        }
                                    }
                                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or NotSupportedException)
                                    {
                                        lock (mergeLock)
                                        {
                                            if (warnings.Count < 50)
                                                warnings.Add($"{table.FormatPath(index)}: compressed-size inspection failed: {error.Message}");
                                        }
                                    }
                                    finally
                                    {
                                        int done = Interlocked.Increment(ref completed);
                                        ReportFallback(done == totalCandidates);
                                    }
                                }
                                lock (mergeLock)
                                {
                                    totalFiles += localFiles;
                                    totalSize = checked(totalSize + localSize);
                                    totalSaved = checked(totalSaved + localSaved);
                                    top.MergeFrom(table, ref localTop);
                                }
                            }
                            finally
                            {
                                localTop.Dispose();
                            }
                        }, token);
                    }
                    Task.WhenAll(tasks).GetAwaiter().GetResult();
                    checkpoint();
                    ReportFallback(true);
                }
            }
            else
            {
                checkpoint();
                progress?.Invoke(new("Compression inventory complete", totalCandidates, totalCandidates, "files",
                    ActiveWorkers: 0, PeakWorkers: 1, ElapsedMilliseconds: watch.ElapsedMilliseconds));
            }

            return new(top.Materialize(table), totalFiles, totalSize, totalSaved, warnings.ToArray());
        }
        finally
        {
            top.Dispose();
            if (fallbackIndices != null) ArrayPool<int>.Shared.Return(fallbackIndices);
        }
    }

    internal static CompressionInventoryResult Read(VolumeLayout layout, Func<string, CompressionFileState> getState,
        Func<string, long> getAllocatedSize, Action checkpoint, CancellationToken token, Action<WorkProgress>? progress = null)
    {
        var watch = Stopwatch.StartNew();
        FileTable table = layout.Table;
        int tableCount = table.Count;
        int[] candidateIndices = ArrayPool<int>.Shared.Rent(Math.Max(256, tableCount >> 2));
        int candidateCount = 0;
        var seenIds = new PooledUlongSet(256);
        var unresolvedCache = new UnresolvedDirCache(table.Paths);
        try
        {
            for (int i = 0; i < tableCount; i++)
            {
                ref readonly FileEntry file = ref table[i];
                if (!file.StreamName.IsEmpty) continue;
                StreamFlags flags = file.Flags;
                if ((flags & (StreamFlags.Compressed | StreamFlags.ReparsePoint)) == 0) continue;
                if ((flags & (StreamFlags.Directory | StreamFlags.Incomplete)) != 0) continue;
                if (unresolvedCache.IsUnresolved(file.Path)) continue;
                if (!seenIds.Add(file.FileId)) continue;

                if (candidateCount == candidateIndices.Length)
                {
                    int[] bigger = ArrayPool<int>.Shared.Rent(candidateIndices.Length * 2);
                    candidateIndices.AsSpan(0, candidateCount).CopyTo(bigger);
                    ArrayPool<int>.Shared.Return(candidateIndices);
                    candidateIndices = bigger;
                }
                candidateIndices[candidateCount++] = i;
            }
        }
        finally
        {
            seenIds.Dispose();
            unresolvedCache.Dispose();
        }

        int completed = 0;
        long lastReport = -1000;
        var top = new TopCompressedHeap(MaximumFiles);
        var warnings = new List<string>();
        int totalFiles = 0;
        long totalSize = 0, totalSaved = 0;
        Report(true);
        try
        {
            Span<int> indices = candidateIndices.AsSpan(0, candidateCount);
            for (int k = 0; k < indices.Length; k++)
            {
                token.ThrowIfCancellationRequested(); checkpoint();
                int index = indices[k];
                string path = table.FormatPath(index);
                long size = table[index].Size;
                try
                {
                    CompressionFileState state = getState(path);
                    if (!state.IsCompressed) continue;
                    long allocated = getAllocatedSize(path);
                    long saved = Math.Max(0, size - allocated);
                    totalFiles++;
                    totalSize = checked(totalSize + size);
                    totalSaved = checked(totalSaved + saved);
                    top.TryAdd(table, new TopCompressedEntry(index, size, saved, state));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or NotSupportedException)
                {
                    if (warnings.Count < 50) warnings.Add($"{path}: compressed-size inspection failed: {error.Message}");
                }
                finally { completed++; Report(completed == candidateCount); }
            }
            return new(top.Materialize(table), totalFiles, totalSize, totalSaved, warnings.ToArray());
        }
        finally
        {
            top.Dispose();
            ArrayPool<int>.Shared.Return(candidateIndices);
        }

        void Report(bool force = false)
        {
            if (!force && watch.ElapsedMilliseconds - lastReport < 200) return;
            bool finished = completed == candidateCount;
            progress?.Invoke(new(finished ? "Compression inventory complete" : "Inspecting compressed files", completed,
                candidateCount, "files", ActiveWorkers: finished ? 0 : 1, PeakWorkers: candidateCount > 0 ? 1 : 0,
                ElapsedMilliseconds: watch.ElapsedMilliseconds));
            lastReport = watch.ElapsedMilliseconds;
        }
    }

    private static CompressionFileState FromCompressionKind(FileCompressionKind kind)
    {
        bool ntfs = (kind & FileCompressionKind.NtfsFlag) != 0;
        return (kind & FileCompressionKind.BaseMask) switch
        {
            FileCompressionKind.Ntfs => new(false, 0, 0, true),
            FileCompressionKind.WofXpress4K => new(true, NativeCompressionPlatform.WofProviderFile, 0, ntfs),
            FileCompressionKind.WofLzx => new(true, NativeCompressionPlatform.WofProviderFile, 1, ntfs),
            FileCompressionKind.WofXpress8K => new(true, NativeCompressionPlatform.WofProviderFile, 2, ntfs),
            FileCompressionKind.WofXpress16K => new(true, NativeCompressionPlatform.WofProviderFile, 3, ntfs),
            FileCompressionKind.WofWim => new(true, NativeCompressionPlatform.WofProviderWim, 0, ntfs),
            _ => default
        };
    }

    private static string TypeName(CompressionFileState state)
    {
        if (!state.IsExternal)
            return state.IsNtfsCompressed ? "NTFS" : string.Empty;

        if (!state.IsNtfsCompressed)
        {
            return state.Provider switch
            {
                NativeCompressionPlatform.WofProviderFile => state.Algorithm switch
                {
                    0 => "XPRESS 4K",
                    1 => "LZX",
                    2 => "XPRESS 8K",
                    3 => "XPRESS 16K",
                    _ => $"WOF algorithm {state.Algorithm}"
                },
                NativeCompressionPlatform.WofProviderWim => "WIM",
                _ => $"WOF provider {state.Provider}"
            };
        }

        return state.Provider switch
        {
            NativeCompressionPlatform.WofProviderFile => state.Algorithm switch
            {
                0 => "XPRESS 4K + NTFS",
                1 => "LZX + NTFS",
                2 => "XPRESS 8K + NTFS",
                3 => "XPRESS 16K + NTFS",
                _ => $"WOF algorithm {state.Algorithm} + NTFS"
            },
            NativeCompressionPlatform.WofProviderWim => "WIM + NTFS",
            _ => $"WOF provider {state.Provider} + NTFS"
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct TopCompressedEntry
    {
        public readonly long BytesSaved;
        public readonly long Size;
        public readonly int TableIndex;
        public readonly uint Provider;
        public readonly uint Algorithm;
        public readonly byte Flags;

        public TopCompressedEntry(int tableIndex, long size, long bytesSaved, CompressionFileState state)
        {
            BytesSaved = bytesSaved;
            Size = size;
            TableIndex = tableIndex;
            Provider = state.Provider;
            Algorithm = state.Algorithm;
            Flags = (byte)((state.IsExternal ? 1 : 0) | (state.IsNtfsCompressed ? 2 : 0));
        }

        public CompressionFileState State => new((Flags & 1) != 0, Provider, Algorithm, (Flags & 2) != 0);
    }

    private ref struct UnresolvedDirCache
    {
        private readonly PathTree _tree;
        private byte[] _states; // 0 = unknown, 1 = clean, 2 = unresolved

        public UnresolvedDirCache(PathTree tree)
        {
            _tree = tree;
            int dirCount = tree.DirectoryCount;
            _states = ArrayPool<byte>.Shared.Rent(dirCount);
            _states.AsSpan(0, dirCount).Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsUnresolved(PathHandle path)
        {
            if (path.ParentDir >= 0 && IsDirUnresolved(path.ParentDir))
                return true;
            ReadOnlySpan<byte> leaf = _tree.GetLeafNameUtf8(path);
            return leaf.Length >= 12 && leaf.IndexOf("<unresolved>"u8) >= 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsDirUnresolved(int dirIndex)
        {
            byte state = _states[dirIndex];
            if (state != 0) return state == 2;
            return ResolveDirState(dirIndex);
        }

        private bool ResolveDirState(int dirIndex)
        {
            ref readonly DirNode node = ref _tree.GetDirectory(dirIndex);
            ReadOnlySpan<byte> name = _tree.Slab.GetUtf8Span(node.Name);
            bool unresolved = (name.Length >= 12 && name.IndexOf("<unresolved>"u8) >= 0)
                || (node.ParentDir >= 0 && IsDirUnresolved(node.ParentDir));
            _states[dirIndex] = unresolved ? (byte)2 : (byte)1;
            return unresolved;
        }

        public void Dispose()
        {
            if (_states != null)
            {
                ArrayPool<byte>.Shared.Return(_states);
                _states = null!;
            }
        }
    }

    private struct PooledUlongSet
    {
        private ulong[] _slots;
        private int _mask;
        private int _count;
        private int _growAt;
        private bool _hasZero;

        public PooledUlongSet(int initialCapacity)
        {
            int size = 1;
            while (size < initialCapacity) size <<= 1;
            _slots = ArrayPool<ulong>.Shared.Rent(size);
            _slots.AsSpan(0, size).Clear();
            _mask = size - 1;
            _count = 0;
            _growAt = (size * 3) >> 2;
            _hasZero = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Add(ulong key)
        {
            if (key == 0)
            {
                if (_hasZero) return false;
                _hasZero = true;
                return true;
            }
            if (_count >= _growAt) Grow();
            int idx = (int)((key * 11400714819323198485UL) >> 32) & _mask;
            ulong[] slots = _slots;
            while (true)
            {
                ulong cur = slots[idx];
                if (cur == 0)
                {
                    slots[idx] = key;
                    _count++;
                    return true;
                }
                if (cur == key) return false;
                idx = (idx + 1) & _mask;
            }
        }

        private void Grow()
        {
            int oldSize = _mask + 1;
            int newSize = oldSize << 1;
            ulong[] newSlots = ArrayPool<ulong>.Shared.Rent(newSize);
            newSlots.AsSpan(0, newSize).Clear();
            int newMask = newSize - 1;
            ulong[] oldSlots = _slots;
            for (int i = 0; i < oldSize; i++)
            {
                ulong key = oldSlots[i];
                if (key == 0) continue;
                int idx = (int)((key * 11400714819323198485UL) >> 32) & newMask;
                while (newSlots[idx] != 0) idx = (idx + 1) & newMask;
                newSlots[idx] = key;
            }
            ArrayPool<ulong>.Shared.Return(oldSlots);
            _slots = newSlots;
            _mask = newMask;
            _growAt = (newSize * 3) >> 2;
        }

        public void Dispose()
        {
            if (_slots != null)
            {
                ArrayPool<ulong>.Shared.Return(_slots);
                _slots = null!;
            }
        }
    }

    private struct TopCompressedHeap
    {
        private TopCompressedEntry[] _items;
        private readonly int _capacity;
        private int _count;

        public TopCompressedHeap(int capacity)
        {
            _capacity = capacity;
            _items = ArrayPool<TopCompressedEntry>.Shared.Rent(capacity);
            _count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdd(FileTable table, in TopCompressedEntry entry)
        {
            if (_count < _capacity)
            {
                int i = _count++;
                _items[i] = entry;
                SiftUp(table, i);
                return;
            }

            ref readonly TopCompressedEntry root = ref _items[0];
            if (entry.BytesSaved < root.BytesSaved) return;
            if (entry.BytesSaved == root.BytesSaved && ComparePathOrdinalIgnoreCase(table, entry.TableIndex, root.TableIndex) >= 0) return;

            _items[0] = entry;
            SiftDown(table, 0);
        }

        public void MergeFrom(FileTable table, ref TopCompressedHeap other)
        {
            for (int i = 0; i < other._count; i++)
                TryAdd(table, in other._items[i]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWorse(FileTable table, in TopCompressedEntry a, in TopCompressedEntry b)
        {
            if (a.BytesSaved != b.BytesSaved) return a.BytesSaved < b.BytesSaved;
            return ComparePathOrdinalIgnoreCase(table, a.TableIndex, b.TableIndex) > 0;
        }

        private void SiftUp(FileTable table, int i)
        {
            TopCompressedEntry item = _items[i];
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (!IsWorse(table, item, _items[parent])) break;
                _items[i] = _items[parent];
                i = parent;
            }
            _items[i] = item;
        }

        private void SiftDown(FileTable table, int i)
        {
            TopCompressedEntry item = _items[i];
            int half = _count >> 1;
            while (i < half)
            {
                int child = (i << 1) + 1;
                int right = child + 1;
                if (right < _count && IsWorse(table, _items[right], _items[child]))
                    child = right;
                if (!IsWorse(table, _items[child], item)) break;
                _items[i] = _items[child];
                i = child;
            }
            _items[i] = item;
        }

        public CompressedFileSummary[] Materialize(FileTable table)
        {
            if (_count == 0) return [];
            var result = new CompressedFileSummary[_count];
            for (int i = 0; i < _count; i++)
            {
                ref readonly TopCompressedEntry e = ref _items[i];
                result[i] = new CompressedFileSummary(table.FormatPath(e.TableIndex), TypeName(e.State), e.Size, e.BytesSaved);
            }
            Array.Sort(result, static (a, b) =>
            {
                int cmp = b.BytesSaved.CompareTo(a.BytesSaved);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
            });
            return result;
        }

        public void Dispose()
        {
            if (_items != null)
            {
                ArrayPool<TopCompressedEntry>.Shared.Return(_items);
                _items = null!;
            }
        }

        private static int ComparePathOrdinalIgnoreCase(FileTable table, int indexA, int indexB)
        {
            if (indexA == indexB) return 0;
            char[]? rentedA = null, rentedB = null;
            Span<char> bufA = stackalloc char[512];
            Span<char> bufB = stackalloc char[512];
            try
            {
                ReadOnlySpan<char> spanA = table.TryFormatPath(indexA, bufA, out int lenA)
                    ? bufA.Slice(0, lenA)
                    : FormatRented(table, indexA, out rentedA);
                ReadOnlySpan<char> spanB = table.TryFormatPath(indexB, bufB, out int lenB)
                    ? bufB.Slice(0, lenB)
                    : FormatRented(table, indexB, out rentedB);
                return spanA.CompareTo(spanB, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (rentedA != null) ArrayPool<char>.Shared.Return(rentedA);
                if (rentedB != null) ArrayPool<char>.Shared.Return(rentedB);
            }
        }

        private static ReadOnlySpan<char> FormatRented(FileTable table, int index, out char[] rented)
        {
            int needed = table.Paths.GetPathCharCount(table[index].Path);
            rented = ArrayPool<char>.Shared.Rent(needed);
            table.TryFormatPath(index, rented, out int len);
            return rented.AsSpan(0, len);
        }
    }
}

internal readonly record struct CompressionFileState(bool IsExternal, uint Provider, uint Algorithm, bool IsNtfsCompressed)
{
    public bool IsCompressed => IsExternal || IsNtfsCompressed;
    public bool IsFileProvider => IsExternal && Provider == NativeCompressionPlatform.WofProviderFile;
}

internal readonly record struct CompressionFileOutcome(bool Changed, long BytesSaved);

internal interface ICompressionPlatform
{
    CompressionFileState GetState(string path);
    long GetAllocatedSize(string path);
    bool ApplyWof(string path, CompressionMode mode);
    void Decompress(string path, CompressionFileState state);
}

internal static class CompressionFileProcessor
{
    private static readonly CompressionMode[] Algorithms =
        [CompressionMode.Xpress4K, CompressionMode.Xpress8K, CompressionMode.Xpress16K, CompressionMode.Lzx];

    public static CompressionFileOutcome Apply(string path, CompressionMode target, ICompressionPlatform platform,
        Action<string>? progress = null)
    {
        var state = platform.GetState(path);
        long before = platform.GetAllocatedSize(path);
        if (target == CompressionMode.Smallest)
        {
            if (state.IsCompressed) return new(false, 0);
            return TryAll(path, before, platform, progress);
        }
        if (target == CompressionMode.None)
        {
            if (!state.IsCompressed) return new(false, 0);
            progress?.Invoke("Removing compression");
            platform.Decompress(path, state);
            return new(true, before - platform.GetAllocatedSize(path));
        }

        uint algorithm = NativeCompressionPlatform.Algorithm(target);
        if (state.IsFileProvider && state.Algorithm == algorithm && !state.IsNtfsCompressed) return new(false, 0);
        progress?.Invoke($"Compressing with {CompressionModes.DisplayName(target)}");
        if (state.IsCompressed) platform.Decompress(path, state);
        if (!platform.ApplyWof(path, target)) return new(false, 0);
        Verify(path, target, platform);
        return new(true, before - platform.GetAllocatedSize(path));
    }

    private static CompressionFileOutcome TryAll(string path, long before, ICompressionPlatform platform,
        Action<string>? progress)
    {
        CompressionMode best = CompressionMode.None;
        long bestSize = before;
        CompressionMode current = CompressionMode.None;
        try
        {
            foreach (var algorithm in Algorithms)
            {
                progress?.Invoke($"Finding best compression · testing {CompressionModes.DisplayName(algorithm)}");
                if (current != CompressionMode.None)
                {
                    platform.Decompress(path, platform.GetState(path));
                    current = CompressionMode.None;
                }
                if (!platform.ApplyWof(path, algorithm)) continue;
                current = algorithm;
                Verify(path, algorithm, platform);
                long size = platform.GetAllocatedSize(path);
                if (size < bestSize) { best = algorithm; bestSize = size; }
            }
            if (current != best)
            {
                if (current != CompressionMode.None) platform.Decompress(path, platform.GetState(path));
                if (best != CompressionMode.None)
                {
                    progress?.Invoke($"Applying smallest result · {CompressionModes.DisplayName(best)}");
                    if (!platform.ApplyWof(path, best)) throw new IOException($"{CompressionModes.DisplayName(best)} was no longer beneficial when reapplied.");
                    Verify(path, best, platform);
                }
            }
            return new(best != CompressionMode.None, before - platform.GetAllocatedSize(path));
        }
        catch
        {
            try
            {
                var state = platform.GetState(path);
                if (state.IsFileProvider) platform.Decompress(path, state);
            }
            catch { }
            throw;
        }
    }

    private static void Verify(string path, CompressionMode expected, ICompressionPlatform platform)
    {
        var state = platform.GetState(path);
        if (!state.IsFileProvider || state.Algorithm != NativeCompressionPlatform.Algorithm(expected))
            throw new IOException($"The requested {CompressionModes.DisplayName(expected)} state could not be verified.");
    }
}

internal sealed unsafe class NativeCompressionPlatform : ICompressionPlatform
{
    internal const uint WofProviderWim = 1;
    internal const uint WofProviderFile = 2;
    private const int CompressionNotBeneficialHResult = unchecked((int)0x80070158);
    private readonly long _clusterSize;

    public NativeCompressionPlatform(string root)
    {
        if (!PInvoke.GetDiskFreeSpace(root, out uint sectors, out uint bytesPerSector, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot query allocation geometry for {root}.");
        _clusterSize = checked((long)sectors * bytesPerSector);
        if (_clusterSize <= 0) throw new IOException($"Invalid allocation geometry for {root}.");
    }

    public CompressionFileState GetState(string path)
    {
        var (state, attributes) = QueryState(path);
        bool isExternal = state.IsExternal;
        uint provider = state.Provider;
        if ((attributes & (FileAttributes.Directory | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0)
            throw new NotSupportedException("Directories, encrypted files, and sparse files cannot use this compression target.");
        if ((attributes & FileAttributes.ReparsePoint) != 0 && (!isExternal || provider != WofProviderFile))
            throw new NotSupportedException("Non-WOF reparse points are not compressed.");
        return state;
    }

    internal CompressionFileState InspectState(string path) => QueryState(path).State;

    /// <summary>
    /// Zero-string-allocation inspection for fallback candidates using stack/pooled UTF-16 buffers and direct PCWSTR P/Invoke.
    /// Skips WofIsExternalFile when the file does not have <see cref="StreamFlags.ReparsePoint"/>.
    /// </summary>
    internal bool TryInspectCompressed(FileTable table, int index, out CompressionFileState state, out long allocatedBytes)
    {
        StreamFlags flags = table[index].Flags;
        char[]? rented = null;
        Span<char> stackBuf = stackalloc char[512];
        try
        {
            Span<char> buf = stackBuf;
            if (!table.TryFormatPath(index, buf.Slice(0, buf.Length - 1), out int written))
            {
                int needed = table.Paths.GetPathCharCount(table[index].Path) + 1;
                rented = ArrayPool<char>.Shared.Rent(needed);
                buf = rented;
                table.TryFormatPath(index, buf.Slice(0, buf.Length - 1), out written);
            }
            buf[written] = '\0';

            fixed (char* ptr = buf)
            {
                var pcwstr = new PCWSTR(ptr);
                uint rawAttrs = PInvoke.GetFileAttributes(pcwstr);
                if (rawAttrs == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot query file attributes.");
                bool isNtfs = (rawAttrs & (uint)FileAttributes.Compressed) != 0;

                bool isExternal = false;
                uint provider = 0;
                uint algorithm = 0;
                if ((flags & StreamFlags.ReparsePoint) != 0 || (rawAttrs & (uint)FileAttributes.ReparsePoint) != 0)
                {
                    WofCompressionInfo info = default;
                    uint length = (uint)sizeof(WofCompressionInfo);
                    BOOL externalBool = default;
                    var result = PInvoke.WofIsExternalFile(pcwstr, &externalBool, &provider, &info, &length);
                    if (result.Failed && TryShortPath(pcwstr, out string? shortPath) && shortPath != null)
                    {
                        length = (uint)sizeof(WofCompressionInfo);
                        result = PInvoke.WofIsExternalFile(shortPath, out externalBool, out provider, &info, ref length);
                    }
                    result.ThrowOnFailure();
                    isExternal = externalBool;
                    algorithm = info.Algorithm;
                }

                state = new CompressionFileState(isExternal, provider, algorithm, isNtfs);
                if (!state.IsCompressed)
                {
                    allocatedBytes = 0;
                    return false;
                }

                Marshal.SetLastPInvokeError(0);
                uint high = 0;
                uint low = PInvoke.GetCompressedFileSize(pcwstr, &high);
                int error = Marshal.GetLastPInvokeError();
                if (low == uint.MaxValue && error != 0 && TryShortPath(pcwstr, out string? shortPath2) && shortPath2 != null)
                {
                    Marshal.SetLastPInvokeError(0);
                    low = PInvoke.GetCompressedFileSize(shortPath2, out high);
                    error = Marshal.GetLastPInvokeError();
                }
                if (low == uint.MaxValue && error != 0)
                    throw new Win32Exception(error, "Cannot query allocated size.");
                long bytes = checked((long)(((ulong)high << 32) | low));
                allocatedBytes = bytes == 0 ? 0 : checked((bytes + _clusterSize - 1) / _clusterSize * _clusterSize);
                return true;
            }
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool TryShortPath(PCWSTR path, out string? shortPath)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            fixed (char* dst = buffer)
            {
                uint length = PInvoke.GetShortPathName(path, new PWSTR(dst), 32768);
                shortPath = length is > 0 and < 32768 ? new string(buffer, 0, (int)length) : null;
                return shortPath != null;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static (CompressionFileState State, FileAttributes Attributes) QueryState(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        WofCompressionInfo info = default;
        uint length = (uint)sizeof(WofCompressionInfo);
        var result = PInvoke.WofIsExternalFile(path, out var external, out uint provider, &info, ref length);
        if (result.Failed && TryShortPath(path) is { } shortPath)
        {
            length = (uint)sizeof(WofCompressionInfo);
            result = PInvoke.WofIsExternalFile(shortPath, out external, out provider, &info, ref length);
        }
        result.ThrowOnFailure();
        return (new(external, provider, info.Algorithm, (attributes & FileAttributes.Compressed) != 0), attributes);
    }

    public long GetAllocatedSize(string path)
    {
        Marshal.SetLastPInvokeError(0);
        uint low = PInvoke.GetCompressedFileSize(path, out uint high);
        int error = Marshal.GetLastPInvokeError();
        if (low == uint.MaxValue && error != 0 && TryShortPath(path) is { } shortPath)
        {
            Marshal.SetLastPInvokeError(0);
            low = PInvoke.GetCompressedFileSize(shortPath, out high);
            error = Marshal.GetLastPInvokeError();
        }
        if (low == uint.MaxValue && error != 0) throw new Win32Exception(error, $"Cannot query allocated size for {path}.");
        long bytes = checked((long)(((ulong)high << 32) | low));
        return bytes == 0 ? 0 : checked((bytes + _clusterSize - 1) / _clusterSize * _clusterSize);
    }

    public bool ApplyWof(string path, CompressionMode mode)
    {
        using SafeFileHandle handle = OpenCompressionHandle(path, write: true);
        var info = new WofCompressionInfo { Algorithm = Algorithm(mode) };
        var result = PInvoke.WofSetFileDataLocation(handle, WofProviderFile, &info, (uint)sizeof(WofCompressionInfo));
        if ((int)result == CompressionNotBeneficialHResult) return false;
        result.ThrowOnFailure();
        return true;
    }

    public void Decompress(string path, CompressionFileState state)
    {
        if (state.IsExternal)
        {
            if (!state.IsFileProvider) throw new NotSupportedException("Externally backed files not owned by the WOF file provider are not modified.");
            using SafeFileHandle externalHandle = OpenCompressionHandle(path, write: false);
            _ = NativeIo.Control(externalHandle, PInvoke.FSCTL_DELETE_EXTERNAL_BACKING, [], [], out int error);
            if (error != 0) throw new Win32Exception(error, $"Cannot remove WOF compression from {path} (Win32 error {error}: {new Win32Exception(error).Message}).");
        }
        if (state.IsNtfsCompressed)
        {
            using SafeFileHandle ntfsHandle = OpenCompressionHandle(path, write: true);
            Span<byte> format = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(format, 0);
            _ = NativeIo.Control(ntfsHandle, PInvoke.FSCTL_SET_COMPRESSION, format, [], out int error);
            if (error != 0) throw new Win32Exception(error, $"Cannot remove NTFS compression from {path}.");
        }
    }

    internal static uint Algorithm(CompressionMode mode) => mode switch
    {
        CompressionMode.Xpress4K => 0,
        CompressionMode.Lzx => 1,
        CompressionMode.Xpress8K => 2,
        CompressionMode.Xpress16K => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static string? TryShortPath(string path)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            uint length = PInvoke.GetShortPathName(path, buffer.AsSpan(0, 32768));
            return length is > 0 and < 32768 ? new string(buffer, 0, (int)length) : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static SafeFileHandle OpenCompressionHandle(string path, bool write)
    {
        SafeFileHandle handle = NativeIo.Open(path, write, openReparsePoint: false);
        try
        {
            string requested = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            string resolved = Path.GetFullPath(FileSystemQueries.FinalPath(handle)).TrimEnd(Path.DirectorySeparatorChar);
            if (!requested.Equals(resolved, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Compression target resolved to a different path: {resolved}.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WofCompressionInfo
    {
        public uint Algorithm;
        public uint Flags;
    }
}

internal sealed class ExecutionStateScope : IDisposable
{
    private readonly bool _active;
    public ExecutionStateScope()
    {
        _active = PInvoke.SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS | EXECUTION_STATE.ES_SYSTEM_REQUIRED) != 0;
    }
    public void Dispose()
    {
        if (_active) _ = PInvoke.SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
    }
}
