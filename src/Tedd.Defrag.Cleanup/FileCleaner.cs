namespace Tedd.Defrag.Cleanup;

public enum CleanupPathKind
{
    /// <summary>Remove the files and subdirectories inside the directory. The directory itself stays.</summary>
    DirectoryContents,
    /// <summary>Remove one file.</summary>
    File
}

/// <param name="ExcludedChildren">Names of entries directly inside a <see cref="CleanupPathKind.DirectoryContents"/> path that stay untouched.</param>
public sealed record CleanupPath(string Path, CleanupPathKind Kind, IReadOnlyList<string>? ExcludedChildren = null);

/// <summary>Module state of file-based targets.</summary>
public sealed record FileCleanupState(IReadOnlyList<CleanupPath> Paths, TimeSpan MinimumAge);

/// <summary>
/// Scans and deletes files. Reparse points (junctions, symbolic links, mount points) are never
/// followed or deleted, so a link inside a temporary folder cannot lead to data outside it.
/// Hidden and system files are included. Items changed more recently than the minimum age stay.
/// </summary>
public static class FileCleaner
{
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    public static CleanupEstimate Scan(FileCleanupState state, DateTime utcNow, CancellationToken token)
    {
        var total = new CleanupEstimate();
        foreach (var path in state.Paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (path.Kind == CleanupPathKind.File)
                {
                    var file = new FileInfo(path.Path);
                    if (file.Exists && !IsReparsePoint(file) && IsOldEnough(file, state.MinimumAge, utcNow)) total += new CleanupEstimate(1, file.Length);
                }
                else
                {
                    var directory = new DirectoryInfo(path.Path);
                    if (directory.Exists && !IsReparsePoint(directory)) total += ScanDirectory(directory, state.MinimumAge, utcNow, token, path.ExcludedChildren);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return total;
    }

    public static CleanupResult Clean(FileCleanupState state, DateTime utcNow, ICleanupLog log, CancellationToken token)
    {
        var total = new CleanupResult();
        foreach (var path in state.Paths)
        {
            token.ThrowIfCancellationRequested();
            if (path.Kind == CleanupPathKind.File)
            {
                var file = new FileInfo(path.Path);
                if (file.Exists && !IsReparsePoint(file) && IsOldEnough(file, state.MinimumAge, utcNow)) total += DeleteFile(file, log);
            }
            else
            {
                var directory = new DirectoryInfo(path.Path);
                if (directory.Exists && !IsReparsePoint(directory)) total += CleanDirectory(directory, state.MinimumAge, utcNow, log, token, out _, path.ExcludedChildren);
            }
        }
        return total;
    }

    private static CleanupEstimate ScanDirectory(DirectoryInfo directory, TimeSpan minimumAge, DateTime utcNow, CancellationToken token, IReadOnlyList<string>? excluded = null)
    {
        var total = new CleanupEstimate();
        IEnumerable<FileSystemInfo> entries;
        try { entries = directory.EnumerateFileSystemInfos("*", Options); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return total; }
        foreach (var entry in SafeEnumerate(entries, null))
        {
            token.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry) || IsExcluded(entry, excluded)) continue;
            if (entry is DirectoryInfo child) total += ScanDirectory(child, minimumAge, utcNow, token);
            else if (entry is FileInfo file && IsOldEnough(file, minimumAge, utcNow)) total += new CleanupEstimate(1, file.Length);
        }
        return total;
    }

    private static CleanupResult CleanDirectory(DirectoryInfo directory, TimeSpan minimumAge, DateTime utcNow, ICleanupLog log, CancellationToken token, out bool empty, IReadOnlyList<string>? excluded = null)
    {
        var total = new CleanupResult();
        empty = true;
        IEnumerable<FileSystemInfo> entries;
        try { entries = directory.EnumerateFileSystemInfos("*", Options); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Write($"Unable to read {directory.FullName}: {e.Message}");
            empty = false;
            return total with { Failed = 1 };
        }
        // Materialize the entries first: deleting while the directory handle enumerates is undefined.
        var list = SafeEnumerate(entries, log).ToList();
        foreach (var entry in list)
        {
            token.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry) || IsExcluded(entry, excluded)) { empty = false; continue; }
            if (entry is DirectoryInfo child)
            {
                // Read the age before the children change the directory timestamp.
                bool oldEnough = IsOldEnough(child, minimumAge, utcNow);
                total += CleanDirectory(child, minimumAge, utcNow, log, token, out bool childEmpty);
                if (!childEmpty || !oldEnough) { empty = false; continue; }
                try
                {
                    if ((child.Attributes & FileAttributes.ReadOnly) != 0) child.Attributes &= ~FileAttributes.ReadOnly;
                    child.Delete(recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    log.Write($"Unable to remove folder {child.FullName}: {e.Message}");
                    total += new CleanupResult(0, 0, 1);
                    empty = false;
                }
            }
            else if (entry is FileInfo file)
            {
                if (!IsOldEnough(file, minimumAge, utcNow)) { empty = false; continue; }
                var result = DeleteFile(file, log);
                if (result.Failed != 0) empty = false;
                total += result;
            }
        }
        return total;
    }

    private static CleanupResult DeleteFile(FileInfo file, ICleanupLog log)
    {
        try
        {
            long length = file.Length;
            if ((file.Attributes & FileAttributes.ReadOnly) != 0) file.Attributes &= ~FileAttributes.ReadOnly;
            file.Delete();
            return new CleanupResult(1, length, 0);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Write($"Unable to delete {file.FullName}: {e.Message}");
            return new CleanupResult(0, 0, 1);
        }
    }

    private static IEnumerable<FileSystemInfo> SafeEnumerate(IEnumerable<FileSystemInfo> entries, ICleanupLog? log)
    {
        using var enumerator = entries.GetEnumerator();
        while (true)
        {
            FileSystemInfo current;
            try
            {
                if (!enumerator.MoveNext()) yield break;
                current = enumerator.Current;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                log?.Write($"Unable to read folder: {e.Message}");
                yield break;
            }
            yield return current;
        }
    }

    private static bool IsExcluded(FileSystemInfo entry, IReadOnlyList<string>? excluded) =>
        excluded != null && excluded.Contains(entry.Name, StringComparer.OrdinalIgnoreCase);

    private static bool IsReparsePoint(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    // Creation time also counts: extraction tools often preserve an old last-write time on new files.
    private static bool IsOldEnough(FileSystemInfo entry, TimeSpan minimumAge, DateTime utcNow) =>
        minimumAge <= TimeSpan.Zero || utcNow - Max(entry.LastWriteTimeUtc, entry.CreationTimeUtc) >= minimumAge;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}

/// <summary>Base class for modules that remove files and folder contents.</summary>
public abstract class FileCleanupModule : ICleanupModule
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract IReadOnlyList<CleanupTarget> Discover(CleanupContext context, CancellationToken token);
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    public CleanupEstimate Scan(CleanupTarget target, CancellationToken token) => FileCleaner.Scan(StateOf(target), Clock(), token);
    public CleanupResult Clean(CleanupTarget target, ICleanupLog log, CancellationToken token) => FileCleaner.Clean(StateOf(target), Clock(), log, token);

    private FileCleanupState StateOf(CleanupTarget target) =>
        target.ModuleId == Id && target.State is FileCleanupState state ? state : throw new ArgumentException($"Target {target.Id} does not belong to module {Id}.", nameof(target));

    protected static bool DirectoryExists(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    protected static IEnumerable<string> Subdirectories(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return []; }
    }
}
