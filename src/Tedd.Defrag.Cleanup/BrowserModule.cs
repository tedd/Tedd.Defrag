namespace Tedd.Defrag.Cleanup;

/// <summary>Cache and cookie storage of known browsers, for each user profile.</summary>
public sealed class BrowserModule : FileCleanupModule
{
    private sealed record Chromium(string Key, string Name, string UserDataPath, string Process);

    // Paths relative to %LOCALAPPDATA%.
    private static readonly Chromium[] ChromiumBrowsers =
    [
        new("edge", "Microsoft Edge", @"Microsoft\Edge\User Data", "msedge"),
        new("chrome", "Google Chrome", @"Google\Chrome\User Data", "chrome"),
        new("brave", "Brave", @"BraveSoftware\Brave-Browser\User Data", "brave"),
        new("vivaldi", "Vivaldi", @"Vivaldi\User Data", "vivaldi"),
    ];
    private static readonly string[] ChromiumProfileCaches = ["Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache"];
    private static readonly string[] ChromiumSharedCaches = ["ShaderCache", "GrShaderCache", "GraphiteDawnCache"];
    private static readonly string[] ChromiumCookieFiles = [@"Network\Cookies", @"Network\Cookies-journal", "Cookies", "Cookies-journal"];
    private static readonly string[] FirefoxCaches = ["cache2", "startupCache"];
    private static readonly string[] FirefoxCookieFiles = ["cookies.sqlite", "cookies.sqlite-wal", "cookies.sqlite-shm"];

    public override string Id => "browser";
    public override string Name => "Web browsers";

    public override IReadOnlyList<CleanupTarget> Discover(CleanupContext context, CancellationToken token)
    {
        var targets = new List<CleanupTarget>();
        var policy = CleanupRoots.For(context);
        foreach (var browser in ChromiumBrowsers)
            foreach (var user in context.Users)
            {
                token.ThrowIfCancellationRequested();
                string userData = Path.Combine(user.Path, "AppData", "Local", browser.UserDataPath);
                if (!DirectoryExists(userData)) continue;
                // A Chromium profile directory ("Default", "Profile 1", ...) contains a Preferences file.
                var profiles = Subdirectories(userData).Where(d => File.Exists(Path.Combine(d, "Preferences"))).ToList();
                var caches = profiles.SelectMany(p => ChromiumProfileCaches.Select(c => Path.Combine(p, c)))
                    .Concat(ChromiumSharedCaches.Select(c => Path.Combine(userData, c)))
                    .Where(DirectoryExists).Select(p => new CleanupPath(p, CleanupPathKind.DirectoryContents)).ToList();
                var cookies = profiles.SelectMany(p => ChromiumCookieFiles.Select(c => Path.Combine(p, c)))
                    .Where(File.Exists).Select(p => new CleanupPath(p, CleanupPathKind.File)).ToList();
                AddTargets(targets, context, policy, browser.Key, browser.Name, browser.Process, user, profiles.Count, caches, cookies);
            }
        foreach (var user in context.Users)
        {
            token.ThrowIfCancellationRequested();
            string roaming = Path.Combine(user.Path, "AppData", "Roaming", "Mozilla", "Firefox", "Profiles");
            string local = Path.Combine(user.Path, "AppData", "Local", "Mozilla", "Firefox", "Profiles");
            if (!DirectoryExists(roaming) && !DirectoryExists(local)) continue;
            var roamingProfiles = DirectoryExists(roaming) ? Subdirectories(roaming).ToList() : [];
            var localProfiles = DirectoryExists(local) ? Subdirectories(local).ToList() : [];
            var caches = localProfiles.SelectMany(p => FirefoxCaches.Select(c => Path.Combine(p, c)))
                .Where(DirectoryExists).Select(p => new CleanupPath(p, CleanupPathKind.DirectoryContents)).ToList();
            var cookies = roamingProfiles.SelectMany(p => FirefoxCookieFiles.Select(c => Path.Combine(p, c)))
                .Where(File.Exists).Select(p => new CleanupPath(p, CleanupPathKind.File)).ToList();
            AddTargets(targets, context, policy, "firefox", "Mozilla Firefox", "firefox", user, Math.Max(roamingProfiles.Count, localProfiles.Count), caches, cookies);
        }
        return targets;
    }

    private void AddTargets(List<CleanupTarget> targets, CleanupContext context, RootPolicy policy, string key, string browser, string process, UserProfile user, int profiles,
        List<CleanupPath> caches, List<CleanupPath> cookies)
    {
        string profileText = profiles == 1 ? "1 browser profile" : $"{profiles} browser profiles";
        string userKey = user.Name.ToLowerInvariant();
        if (caches.Count > 0)
            targets.Add(new CleanupTarget
            {
                Id = $"browser:{key}:cache:{userKey}", ModuleId = Id, Category = browser, Name = "Cache", User = user.Name,
                Description = $"Downloaded copies of web pages, scripts and images · {profileText}. Pages load more slowly until the cache fills again.",
                DefaultSelected = context.IsCurrentUser(user), Volume = VolumeOf(caches), RequiredClosedProcesses = [process], ApplicationName = browser,
                State = new FileCleanupState(caches, TimeSpan.Zero, context.Options, policy)
            });
        if (cookies.Count > 0)
            targets.Add(new CleanupTarget
            {
                Id = $"browser:{key}:cookies:{userKey}", ModuleId = Id, Category = browser, Name = "Cookies", User = user.Name,
                Description = $"Site cookies · {profileText}.",
                DefaultSelected = false, Volume = VolumeOf(cookies),
                Warning = $"This signs you out of all websites in {browser} and removes saved site preferences.",
                RequiredClosedProcesses = [process], ApplicationName = browser,
                State = new FileCleanupState(cookies, TimeSpan.Zero, context.Options, policy)
            });
    }
}
