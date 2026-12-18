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
/// Scans and deletes files through <see cref="SafeDirectory"/>: every folder is opened by handle relative
/// to its already-checked parent, links of any kind are never followed or deleted, and each file is
/// checked again and deleted through its own handle. Roots must pass <see cref="CleanupRoots"/>.
/// Hidden, system and read-only files are included; the read-only attribute is not changed.
/// Files with more than one hard link, offline and cloud placeholder files, and items changed more
/// recently than the minimum age stay.
/// </summary>
public static class FileCleaner
{
    public static CleanupEstimate Scan(FileCleanupState state, DateTime utcNow, CancellationToken token) =>
        Scan(state, utcNow, token, CleanupRoots.Check);

    public static CleanupResult Clean(FileCleanupState state, DateTime utcNow, ICleanupLog log, CancellationToken token) =>
        Clean(state, utcNow, log, token, CleanupRoots.Check);

    internal static CleanupEstimate Scan(FileCleanupState state, DateTime utcNow, CancellationToken token, Func<string, string?> checkRoot)
    {
        var total = new CleanupEstimate();
        foreach (var path in state.Paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (RootOf(path) is not { } root || checkRoot(root) != null) continue;
                using var directory = SafeDirectory.Open(root);
                if (path.Kind == CleanupPathKind.File)
                {
                    string name = Path.GetFileName(path.Path);
                    var entry = directory.List().FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (entry.Name != null && !entry.IsDirectory && !entry.IsReparsePoint && IsOldEnough(entry.CreationUtc, entry.LastWriteUtc, state.MinimumAge, utcNow))
                        total += new CleanupEstimate(1, entry.Length);
                }
                else total += ScanDirectory(directory, state.MinimumAge, utcNow, token, path.ExcludedChildren);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return total;
    }

    internal static CleanupResult Clean(FileCleanupState state, DateTime utcNow, ICleanupLog log, CancellationToken token, Func<string, string?> checkRoot)
    {
        var total = new CleanupResult();
        foreach (var path in state.Paths)
        {
            token.ThrowIfCancellationRequested();
            string? root = RootOf(path);
            if (root == null) continue;
            if (checkRoot(root) is { } refused)
            {
                log.Write($"Refused {path.Path}: {refused}.");
                total += new CleanupResult(0, 0, 1);
                continue;
            }
            SafeDirectory directory;
            try { directory = SafeDirectory.Open(root); }
            catch (DirectoryNotFoundException) { continue; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write($"Unable to open {root} safely: {e.Message}");
                total += new CleanupResult(0, 0, 1);
                continue;
            }
            using (directory)
            {
                if (path.Kind == CleanupPathKind.File) total += DeleteFile(directory, Path.GetFileName(path.Path), state.MinimumAge, utcNow, log, out _);
                else total += CleanDirectory(directory, state.MinimumAge, utcNow, log, token, out _, path.ExcludedChildren);
            }
        }
        return total;
    }

    private static string? RootOf(CleanupPath path) => path.Kind == CleanupPathKind.File ? Path.GetDirectoryName(path.Path) : path.Path;

    private static CleanupEstimate ScanDirectory(SafeDirectory directory, TimeSpan minimumAge, DateTime utcNow, CancellationToken token, IReadOnlyList<string>? excluded = null)
    {
        var total = new CleanupEstimate();
        List<DirectoryEntry> entries;
        try { entries = directory.List(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return total; }
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsReparsePoint || IsExcluded(entry.Name, excluded) || IsOffline(entry.Attributes)) continue;
            if (entry.IsDirectory)
            {
                try
                {
                    using var child = directory.OpenDirectory(entry.Name);
                    total += ScanDirectory(child, minimumAge, utcNow, token);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            else if (IsOldEnough(entry.CreationUtc, entry.LastWriteUtc, minimumAge, utcNow)) total += new CleanupEstimate(1, entry.Length);
        }
        return total;
    }

    private static CleanupResult CleanDirectory(SafeDirectory directory, TimeSpan minimumAge, DateTime utcNow, ICleanupLog log, CancellationToken token, out bool empty, IReadOnlyList<string>? excluded = null)
    {
        var total = new CleanupResult();
        empty = true;
        List<DirectoryEntry> entries;
        try { entries = directory.List(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write(e.Message);
            empty = false;
            return total with { Failed = 1 };
        }
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsReparsePoint || IsExcluded(entry.Name, excluded) || IsOffline(entry.Attributes)) { empty = false; continue; }
            if (entry.IsDirectory)
            {
                SafeDirectory child;
                try { child = OpenForCleanup(directory, entry.Name); }
                catch (DirectoryNotFoundException) { continue; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Write(e.Message);
                    total += new CleanupResult(0, 0, 1);
                    empty = false;
                    continue;
                }
                using (child)
                {
                    // The age is read from the open handle, before the children change the folder timestamp.
                    bool oldEnough = IsOldEnough(child.Info.CreationUtc, child.Info.LastWriteUtc, minimumAge, utcNow);
                    total += CleanDirectory(child, minimumAge, utcNow, log, token, out bool childEmpty);
                    if (!childEmpty || !oldEnough || !child.CanDelete) { empty = false; continue; }
                    if (!child.TryDelete(out string? reason))
                    {
                        log.Write($"Unable to remove folder {child.Path}: {reason}");
                        total += new CleanupResult(0, 0, 1);
                        empty = false;
                    }
                }
            }
            else
            {
                // Recent files are not opened at all: opening for delete denies other writers for a moment.
                // The handle check in DeleteFile stays the authority for files that pass this filter.
                if (!IsOldEnough(entry.CreationUtc, entry.LastWriteUtc, minimumAge, utcNow)) { empty = false; continue; }
                var result = DeleteFile(directory, entry.Name, minimumAge, utcNow, log, out bool kept);
                if (kept) empty = false;
                total += result;
            }
        }
        return total;
    }

    // Folders are opened with delete access so that they can be removed when empty. Without that right,
    // the folder is still cleaned inside.
    private static SafeDirectory OpenForCleanup(SafeDirectory parent, string name)
    {
        try { return parent.OpenDirectory(name, forDelete: true); }
        catch (IOException e) when (e is not UnsafePathException && e is not DirectoryNotFoundException) { return parent.OpenDirectory(name); }
    }

    private static CleanupResult DeleteFile(SafeDirectory directory, string name, TimeSpan minimumAge, DateTime utcNow, ICleanupLog log, out bool kept)
    {
        bool tooRecent = false;
        var outcome = directory.DeleteFile(name, info =>
        {
            if (info.Links > 1) return "it has more than one hard link";
            if (info.IsOffline) return "it is an offline or cloud placeholder file";
            if (!IsOldEnough(info.CreationUtc, info.LastWriteUtc, minimumAge, utcNow)) { tooRecent = true; return "it changed recently"; }
            return null;
        }, out var info, out string? reason);
        kept = outcome != DeleteOutcome.Deleted && outcome != DeleteOutcome.NotFound;
        if (outcome == DeleteOutcome.Deleted) return new CleanupResult(1, info.Length, 0);
        if (outcome == DeleteOutcome.NotFound || tooRecent) return default;
        log.Write($"Unable to delete {Path.Combine(directory.Path, name)}: {reason}");
        return new CleanupResult(0, 0, 1);
    }

    private static bool IsExcluded(string name, IReadOnlyList<string>? excluded) =>
        excluded != null && excluded.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool IsOffline(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | HandleInfo.RecallOnOpen | HandleInfo.RecallOnDataAccess)) != 0;

    // Creation time also counts: extraction tools often preserve an old last-write time on new files.
    private static bool IsOldEnough(DateTime creationUtc, DateTime lastWriteUtc, TimeSpan minimumAge, DateTime utcNow) =>
        minimumAge <= TimeSpan.Zero || utcNow - (lastWriteUtc > creationUtc ? lastWriteUtc : creationUtc) >= minimumAge;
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
