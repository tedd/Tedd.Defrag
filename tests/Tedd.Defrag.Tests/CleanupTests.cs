using System.Diagnostics;
using Tedd.Defrag.Cleanup;
using Tedd.Defrag.Persistence;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class CleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-3);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Create(string relative, int bytes = 10, bool old = true)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        if (old) { File.SetCreationTimeUtc(path, Old); File.SetLastWriteTimeUtc(path, Old); }
        return path;
    }

    private void Age(string relativeDirectory)
    {
        string path = Path.Combine(_root, relativeDirectory);
        Directory.SetCreationTimeUtc(path, Old); Directory.SetLastWriteTimeUtc(path, Old);
    }

    private CleanupContext Context(params string[] users) => new()
    {
        Users = users.Select(u => new UserProfile(u, Path.Combine(_root, "Users", u))).ToList(),
        WindowsDirectory = Path.Combine(_root, "Windows")
    };

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(link), "The junction fixture could not be created.");
    }

    [Fact]
    public void TempModuleFindsWindowsAndUserTempFolders()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Windows", "Temp"));
        Directory.CreateDirectory(Path.Combine(_root, "Users", "Alice", "AppData", "Local", "Temp"));
        Directory.CreateDirectory(Path.Combine(_root, "Users", "Bob", "AppData", "Local")); // no Temp folder

        var targets = new TempFilesModule().Discover(Context("Alice", "Bob"), CancellationToken.None);

        Assert.Equal(["temp:windows", "temp:user:alice"], targets.Select(t => t.Id));
        Assert.Equal(TempFilesModule.CategoryUser, targets[1].Category);
        Assert.Equal("Alice", targets[1].User);
        Assert.All(targets, t => Assert.True(t.DefaultSelected));
    }

    [Fact]
    public void TempCleanupRemovesOldContentButKeepsRecentFilesRootAndJunctionTargets()
    {
        string temp = Path.Combine("Users", "Alice", "AppData", "Local", "Temp");
        string oldFile = Create(Path.Combine(temp, "old.tmp"), 100);
        string hidden = Create(Path.Combine(temp, "hidden.tmp"), 50);
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.ReadOnly);
        string nested = Create(Path.Combine(temp, "setup", "inner", "payload.bin"), 1000);
        Age(Path.Combine(temp, "setup", "inner")); Age(Path.Combine(temp, "setup"));
        string recent = Create(Path.Combine(temp, "recent.tmp"), 7, old: false);
        string outside = Create(Path.Combine("Precious", "data.txt"), 20);
        CreateJunction(Path.Combine(_root, temp, "link"), Path.Combine(_root, "Precious"));

        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context("Alice"), CancellationToken.None));

        Assert.Equal(new CleanupEstimate(3, 1150), module.Scan(target, CancellationToken.None));
        var messages = new List<string>();
        var result = module.Clean(target, new DelegateCleanupLog(messages.Add), CancellationToken.None);

        Assert.Equal(new CleanupResult(3, 1150, 0), result);
        Assert.False(File.Exists(oldFile));
        Assert.False(File.Exists(hidden));
        Assert.False(File.Exists(nested));
        Assert.False(Directory.Exists(Path.Combine(_root, temp, "setup")));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(outside));
        Assert.True(Directory.Exists(Path.Combine(_root, temp, "link")));
        Assert.True(Directory.Exists(Path.Combine(_root, temp)));
        Assert.Empty(messages);
    }

    [Fact]
    public void UserTempCleanupKeepsDotNetSingleFileExtraction()
    {
        string temp = Path.Combine("Users", "Alice", "AppData", "Local", "Temp");
        string extracted = Create(Path.Combine(temp, ".net", "App", "hash", "native.dll"), 100);
        string other = Create(Path.Combine(temp, "other.tmp"), 5);
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context("Alice"), CancellationToken.None));

        Assert.Equal(new CleanupEstimate(1, 5), module.Scan(target, CancellationToken.None));
        module.Clean(target, new DelegateCleanupLog(_ => { }), CancellationToken.None);
        Assert.True(File.Exists(extracted));
        Assert.False(File.Exists(other));
    }

    [Fact]
    public void LockedFilesAreLoggedAndCleanupContinues()
    {
        string temp = Path.Combine("Windows", "Temp");
        string locked = Create(Path.Combine(temp, "a-locked.tmp"));
        string free = Create(Path.Combine(temp, "b-free.tmp"));
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context(), CancellationToken.None));
        var messages = new List<string>();

        CleanupResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            result = CleanupCatalog.Clean([target], new DelegateCleanupLog(messages.Add), CancellationToken.None, [module]);

        Assert.Equal(1, result.ItemsRemoved);
        Assert.Equal(1, result.Failed);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
        Assert.Contains(messages, m => m.Contains(locked, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BrowserModuleSeparatesCacheFromCookiesForEachUser()
    {
        string edge = Path.Combine("Users", "Alice", "AppData", "Local", "Microsoft", "Edge", "User Data");
        Create(Path.Combine(edge, "Default", "Preferences"));
        Create(Path.Combine(edge, "Profile 1", "Preferences"));
        Create(Path.Combine(edge, "Default", "Cache", "Cache_Data", "f_000001"), 300);
        Create(Path.Combine(edge, "Profile 1", "Code Cache", "js", "index"), 200);
        Create(Path.Combine(edge, "ShaderCache", "data_0"), 100);
        string cookies = Create(Path.Combine(edge, "Default", "Network", "Cookies"), 40);
        string history = Create(Path.Combine(edge, "Default", "History"), 40);
        Create(Path.Combine(edge, "Crashpad", "Preferences-not-a-profile"));
        string firefoxRoaming = Path.Combine("Users", "Bob", "AppData", "Roaming", "Mozilla", "Firefox", "Profiles", "abc.default-release");
        string firefoxCookies = Create(Path.Combine(firefoxRoaming, "cookies.sqlite"), 60);
        string places = Create(Path.Combine(firefoxRoaming, "places.sqlite"), 60);
        Create(Path.Combine("Users", "Bob", "AppData", "Local", "Mozilla", "Firefox", "Profiles", "abc.default-release", "cache2", "entries", "x"), 500);

        var module = new BrowserModule();
        var targets = module.Discover(Context("Alice", "Bob"), CancellationToken.None).ToDictionary(t => t.Id);

        Assert.Equal(["browser:edge:cache:alice", "browser:edge:cookies:alice", "browser:firefox:cache:bob", "browser:firefox:cookies:bob"], targets.Keys);
        var edgeCache = targets["browser:edge:cache:alice"];
        var edgeCookies = targets["browser:edge:cookies:alice"];
        Assert.True(edgeCache.DefaultSelected);
        Assert.False(edgeCookies.DefaultSelected);
        Assert.Contains("sign", edgeCookies.Warning, StringComparison.OrdinalIgnoreCase);
        Assert.Null(edgeCache.Warning);
        Assert.Contains("Close Microsoft Edge", edgeCache.CloseRequirement);
        Assert.Equal(["msedge"], edgeCache.RequiredClosedProcesses);
        Assert.Equal(new CleanupEstimate(3, 600), module.Scan(edgeCache, CancellationToken.None));
        Assert.Equal(new CleanupEstimate(1, 40), module.Scan(edgeCookies, CancellationToken.None));

        var log = new DelegateCleanupLog(_ => { });
        module.Clean(edgeCookies, log, CancellationToken.None);
        module.Clean(targets["browser:firefox:cookies:bob"], log, CancellationToken.None);
        Assert.False(File.Exists(cookies));
        Assert.False(File.Exists(firefoxCookies));
        Assert.True(File.Exists(history));
        Assert.True(File.Exists(places));
    }

    [Fact]
    public void FailingModuleDoesNotHideOtherModules()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Windows", "Temp"));
        var messages = new List<string>();
        var targets = CleanupCatalog.Discover(Context(), new DelegateCleanupLog(messages.Add), CancellationToken.None, [new ThrowingModule(), new TempFilesModule()]);
        Assert.Single(targets);
        Assert.Single(messages);
    }

    [Fact]
    public void SelectionsPersistAndNewTargetsUseModuleDefaults()
    {
        var store = new JobStore(Path.Combine(_root, "store"));
        var settings = store.CleanupSettings;
        Assert.False(settings.RunBeforeDefrag);
        settings.Selections["temp:windows"] = false;
        settings.Selections["browser:edge:cookies:alice"] = true;
        store.SaveCleanupSettings(settings with { RunBeforeDefrag = true });

        var loaded = store.CleanupSettings;
        Assert.True(loaded.RunBeforeDefrag);
        CleanupTarget Target(string id, bool selected) => new() { Id = id, ModuleId = "x", Category = "c", Name = "n", DefaultSelected = selected };
        Assert.False(CleanupSelection.IsSelected(Target("TEMP:windows", true), loaded.Selections));
        Assert.True(CleanupSelection.IsSelected(Target("browser:edge:cookies:alice", false), loaded.Selections));
        Assert.True(CleanupSelection.IsSelected(Target("temp:user:new", true), loaded.Selections));
        Assert.False(CleanupSelection.IsSelected(Target("browser:chrome:cookies:new", false), loaded.Selections));
    }

    private sealed class ThrowingModule : ICleanupModule
    {
        public string Id => "throw";
        public string Name => "Throwing";
        public IReadOnlyList<CleanupTarget> Discover(CleanupContext context, CancellationToken token) => throw new InvalidOperationException("boom");
        public CleanupEstimate Scan(CleanupTarget target, CancellationToken token) => default;
        public CleanupResult Clean(CleanupTarget target, ICleanupLog log, CancellationToken token) => default;
    }
}
