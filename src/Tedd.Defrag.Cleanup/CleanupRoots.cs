namespace Tedd.Defrag.Cleanup;

/// <summary>A location under which cleanup may remove items.</summary>
/// <param name="Base">Full path of the location.</param>
/// <param name="IncludeBase">True when the location itself may be a cleanup root (its contents are removed); otherwise only paths beneath it.</param>
public sealed record AllowedRoot(string Base, bool IncludeBase);

/// <summary>
/// Decides whether a path may be a cleanup root. A root must lie inside an allowed location and must
/// not be a protected system or personal folder. Both lists are kept here, in one reviewable place;
/// a new module that removes files elsewhere must add its locations to <see cref="CleanupRoots.Allowed"/>.
/// The handle walk in <see cref="SafeDirectory"/> separately refuses links on the way to the root.
/// </summary>
public sealed class RootPolicy(IReadOnlyList<AllowedRoot> allowed, IReadOnlySet<string> forbidden)
{
    public IReadOnlyList<AllowedRoot> Allowed { get; } = allowed;
    public IReadOnlySet<string> Forbidden { get; } = forbidden;

    /// <summary>Returns a reason when <paramref name="path"/> is not acceptable as a cleanup root, otherwise null.</summary>
    public string? Check(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return "the path is not absolute";
        if (path.Split('\\', '/').Any(part => part is ".." or ".")) return "the path contains relative components";
        string full;
        try { full = CleanupRoots.Normalize(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return $"the path is not valid ({e.Message})"; }
        string? root = Path.GetPathRoot(full);
        if (root == null || root.Length != 3 || root[1] != ':') return "only local drive paths are accepted";
        if (full.Length <= 3) return "it is a drive root";
        if (Forbidden.Contains(full)) return "it is a protected system or personal folder";
        foreach (var allowed in Allowed)
        {
            string location = CleanupRoots.Normalize(allowed.Base);
            if (allowed.IncludeBase && full.Equals(location, StringComparison.OrdinalIgnoreCase)) return null;
            if (full.StartsWith(location + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        }
        return "it is outside the locations that cleanup may change";
    }
}

public static class CleanupRoots
{
    private static readonly string[] PersonalFolders = ["Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "AppData", @"AppData\Local", @"AppData\Roaming", @"AppData\LocalLow"];

    // Per-user locations, relative to the profile folder. Browser locations allow only paths beneath
    // them, never the whole browser data folder.
    private static readonly AllowedRoot[] UserLocations =
    [
        new(@"AppData\Local\Temp", true),
        new(@"AppData\Local\Microsoft\Edge\User Data", false),
        new(@"AppData\Local\Google\Chrome\User Data", false),
        new(@"AppData\Local\BraveSoftware\Brave-Browser\User Data", false),
        new(@"AppData\Local\Vivaldi\User Data", false),
        new(@"AppData\Local\Mozilla\Firefox\Profiles", false),
        new(@"AppData\Roaming\Mozilla\Firefox\Profiles", false),
    ];

    // Machine locations, relative to the Windows folder.
    private static readonly AllowedRoot[] WindowsLocations = [new("Temp", true)];

    private static readonly Lazy<HashSet<string>> MachineForbidden = new(() => Build(UserProfiles.Discover()));

    /// <summary>The policy for the users and Windows folder of <paramref name="context"/>.</summary>
    public static RootPolicy For(CleanupContext context)
    {
        var forbidden = Build(context.Users);
        forbidden.UnionWith(MachineForbidden.Value);
        return new RootPolicy(Allowed(context), forbidden);
    }

    public static IReadOnlyList<AllowedRoot> Allowed(CleanupContext context) =>
    [
        .. WindowsLocations.Select(l => l with { Base = Path.Combine(context.WindowsDirectory, l.Base) }),
        .. context.Users.SelectMany(u => UserLocations.Select(l => l with { Base = Path.Combine(u.Path, l.Base) }))
    ];

    /// <summary>Protected system folders, plus the profile, profiles and personal folders of <paramref name="users"/>.</summary>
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

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
