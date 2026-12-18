namespace Tedd.Defrag.Cleanup;

/// <summary>
/// Locations that a cleanup root must never be, whatever a module composes: drive roots, system
/// folders, user profile roots and personal folders. This is a second line of defense behind the
/// module rules; the handle walk in <see cref="SafeDirectory"/> already refuses redirected paths.
/// </summary>
public static class CleanupRoots
{
    private static readonly string[] PersonalFolders = ["Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "AppData", @"AppData\Local", @"AppData\Roaming", @"AppData\LocalLow"];
    private static readonly Lazy<HashSet<string>> Forbidden = new(() => Build(UserProfiles.Discover()));

    /// <summary>Returns a reason when <paramref name="path"/> is not acceptable as a cleanup root, otherwise null.</summary>
    public static string? Check(string path) => Check(path, Forbidden.Value);

    public static string? Check(string path, IReadOnlySet<string> forbidden)
    {
        string full;
        try { full = Normalize(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return $"the path is not valid ({e.Message})"; }
        if (!Path.IsPathFullyQualified(path)) return "the path is not absolute";
        if (path.Split('\\', '/').Any(part => part is ".." or ".")) return "the path contains relative components";
        string? root = Path.GetPathRoot(full);
        if (root == null || root.Length != 3 || root[1] != ':') return "only local drive paths are accepted";
        if (full.Length <= 3) return "it is a drive root";
        if (forbidden.Contains(full)) return "it is a protected system or personal folder";
        return null;
    }

    public static HashSet<string> Build(IEnumerable<UserProfile> users)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path) { if (!string.IsNullOrWhiteSpace(path)) set.Add(Normalize(path)); }
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Add(windows);
        if (windows.Length > 0) { Add(Path.Combine(windows, "System32")); Add(Path.Combine(windows, "SysWOW64")); Add(Path.Combine(windows, "WinSxS")); }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        foreach (var user in users)
        {
            Add(user.Path);
            Add(Path.GetDirectoryName(user.Path)); // The profiles folder, for example C:\Users.
            foreach (string folder in PersonalFolders) Add(Path.Combine(user.Path, folder));
        }
        return set;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
