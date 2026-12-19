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

    private static readonly CleanupOptions Everything = new() { IncludeHiddenSystemReadOnly = true, RemoveEmptyFolders = true };

    // The first user is the signed-in user.
    private CleanupContext Context(params string[] users) => Context(new CleanupOptions(), users);

    private CleanupContext Context(CleanupOptions options, params string[] users) => new()
    {
        Users = users.Select(u => new UserProfile(u, Path.Combine(_root, "Users", u), $"S-1-5-21-test-{u}")).ToList(),
        WindowsDirectory = Path.Combine(_root, "Windows"),
        CurrentUserSid = users.Length > 0 ? $"S-1-5-21-test-{users[0]}" : null,
        Options = options
    };

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(link), "The junction fixture could not be created.");
    }

    private static void CreateHardLink(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.True(File.Exists(link), "The hard-link fixture could not be created.");
    }

    [Fact]
    public void CleanupRefusesARootReachedThroughAJunctionAncestor()
    {
        string victim = Create(Path.Combine("Users", "Alice", "AppData", "Local", "Temp", "victim.tmp"));
        CreateJunction(Path.Combine(_root, "UsersLink"), Path.Combine(_root, "Users"));
        var context = new CleanupContext { Users = [new UserProfile("Alice", Path.Combine(_root, "UsersLink", "Alice"))], WindowsDirectory = Path.Combine(_root, "NoWindows") };
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(context, CancellationToken.None));
        var messages = new List<string>();

        var result = module.Clean(target, new DelegateCleanupLog(messages.Add), CancellationToken.None);

        Assert.Equal(new CleanupResult(0, 0, 1), result);
        Assert.True(File.Exists(victim));
        Assert.Contains(messages, m => m.Contains("link", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(default, module.Scan(target, CancellationToken.None));
    }

    [Fact]
    public void HeldDirectoryHandleIsNotRedirectedByAJunctionSwap()
    {
        string held = Create(Path.Combine("work", "x.tmp"));
        string precious = Create(Path.Combine("precious", "x.tmp"));
        using var directory = SafeDirectory.Open(Path.Combine(_root, "work"));

        // An attacker moves the folder away and puts a junction to protected data at its old path.
        Directory.Move(Path.Combine(_root, "work"), Path.Combine(_root, "moved"));
        CreateJunction(Path.Combine(_root, "work"), Path.Combine(_root, "precious"));

        var outcome = directory.DeleteFile("x.tmp", _ => null, out _, out _);

        Assert.Equal(DeleteOutcome.Deleted, outcome);
        Assert.False(File.Exists(Path.Combine(_root, "moved", "x.tmp")));
        Assert.True(File.Exists(precious));
        Assert.True(File.Exists(held)); // The old path now resolves through the junction to the intact protected file.
    }

    [Fact]
    public void ChildSwappedToAJunctionAfterListingIsRefused()
    {
        Create(Path.Combine("work", "sub", "a.tmp"));
        string precious = Create(Path.Combine("precious", "a.tmp"));
        using var directory = SafeDirectory.Open(Path.Combine(_root, "work"));
        var entry = Assert.Single(directory.List());
        Assert.True(entry.IsDirectory);

        // Between the listing and the open, the child folder becomes a junction.
        Directory.Move(Path.Combine(_root, "work", "sub"), Path.Combine(_root, "elsewhere"));
        CreateJunction(Path.Combine(_root, "work", "sub"), Path.Combine(_root, "precious"));

        Assert.Throws<UnsafePathException>(() => directory.OpenDirectory(entry.Name, forDelete: true));
        Assert.Equal(DeleteOutcome.Failed, directory.DeleteFile("sub", _ => null, out _, out _));
        Assert.True(File.Exists(precious));
        Assert.True(Directory.Exists(Path.Combine(_root, "work", "sub")));
    }

    [Fact]
    public void RecentFileInUseIsSkippedSilently()
    {
        string temp = Path.Combine("Windows", "Temp");
        string recent = Create(Path.Combine(temp, "recent.tmp"), old: false);
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context(), CancellationToken.None));
        var messages = new List<string>();

        CleanupResult result;
        using (new FileStream(recent, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = module.Clean(target, new DelegateCleanupLog(messages.Add), CancellationToken.None);

        Assert.Equal(default, result);
        Assert.Empty(messages);
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void FileSymbolicLinkAndItsTargetStay()
    {
        string temp = Path.Combine("Windows", "Temp");
        string target = Create(Path.Combine("precious", "data.txt"));
        string link = Path.Combine(_root, temp, "link.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { File.CreateSymbolicLink(link, target); }
        catch (IOException) { return; } // Creating symbolic links needs Developer Mode or elevation.
        catch (UnauthorizedAccessException) { return; }
        var module = new TempFilesModule { Clock = () => DateTime.UtcNow.AddDays(30) };
        var cleanupTarget = Assert.Single(module.Discover(Context(), CancellationToken.None));

        Assert.Equal(default, module.Clean(cleanupTarget, new DelegateCleanupLog(_ => { }), CancellationToken.None));
        Assert.True(File.Exists(target));
        Assert.True(new FileInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact]
    public void ConcurrentJunctionSwapsNeverReachProtectedData()
    {
        string temp = Path.Combine(_root, "Windows", "Temp");
        string precious = Path.Combine(_root, "precious");
        var canaries = Enumerable.Range(0, 20).Select(i => Create(Path.Combine("precious", "flip", $"canary{i}.dat"))).ToList();
        Age(Path.Combine("precious", "flip"));
        string flip = Path.Combine(temp, "flip");
        var module = new TempFilesModule { MinimumAge = TimeSpan.Zero };
        Directory.CreateDirectory(temp);
        var target = Assert.Single(module.Discover(Context(), CancellationToken.None));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        // An attacker alternates the child between a real folder full of files and a junction to protected data.
        int round = 0;
        var attacker = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (Directory.Exists(flip)) Directory.Delete(flip, recursive: false); // Removes a junction or an empty folder.
                    if ((round++ & 1) == 0) CreateJunctionQuietly(flip, Path.Combine(precious, "flip"));
                    else { Directory.CreateDirectory(flip); for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(flip, $"bait{i}.tmp"), "x"); }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
        int runs = 0;
        long removed = 0;
        while (!stop.IsCancellationRequested)
        {
            removed += module.Clean(target, new DelegateCleanupLog(_ => { }), CancellationToken.None).ItemsRemoved;
            runs++;
        }
        attacker.Wait();

        // Both states occurred: junctions were created, and bait files in the real folder were deleted.
        Assert.True(round > 4, $"Only {round} attacker rounds ran.");
        Assert.True(removed > 0, "Cleanup never deleted bait files, so the test did not exercise deletion.");
        Assert.All(canaries, canary => Assert.True(File.Exists(canary), $"{canary} was deleted through a junction."));
    }

    private static void CreateJunctionQuietly(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\" >nul 2>&1") { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
    }

    [Fact]
    public void HardLinkedFilesStay()
    {
        string temp = Path.Combine("Windows", "Temp");
        string original = Create(Path.Combine(temp, "original.tmp"));
        string protectedLink = Path.Combine(_root, "Protected", "linked.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(protectedLink)!);
        CreateHardLink(protectedLink, original);
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context(), CancellationToken.None));
        var messages = new List<string>();

        var result = module.Clean(target, new DelegateCleanupLog(messages.Add), CancellationToken.None);

        Assert.Equal(new CleanupResult(0, 0, 1), result);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(protectedLink));
        Assert.Contains(messages, m => m.Contains("hard link", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReadOnlyFileIsDeletedWithoutChangingAttributesFirst()
    {
        string temp = Path.Combine("Windows", "Temp");
        string file = Create(Path.Combine(temp, "readonly.tmp"));
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.System);
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context(Everything), CancellationToken.None));

        Assert.Equal(1, module.Clean(target, new DelegateCleanupLog(_ => { }), CancellationToken.None).ItemsRemoved);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ByDefaultHiddenSystemReadOnlyFilesAndEmptyFoldersStay()
    {
        string temp = Path.Combine("Windows", "Temp");
        string plain = Create(Path.Combine(temp, "plain.tmp"), 5);
        string hidden = Create(Path.Combine(temp, "hidden.tmp"), 6);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        string system = Create(Path.Combine(temp, "system.tmp"), 7);
        File.SetAttributes(system, FileAttributes.System);
        string readOnly = Create(Path.Combine(temp, "readonly.tmp"), 8);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        string inHiddenFolder = Create(Path.Combine(temp, "hiddenfolder", "inside.tmp"), 9);
        File.SetAttributes(Path.Combine(_root, temp, "hiddenfolder"), FileAttributes.Directory | FileAttributes.Hidden);
        string nested = Create(Path.Combine(temp, "folder", "nested.tmp"), 10);
        Age(Path.Combine(temp, "folder"));
        var module = new TempFilesModule();
        var target = Assert.Single(module.Discover(Context(), CancellationToken.None));
        var messages = new List<string>();

        Assert.Equal(new CleanupEstimate(2, 15), module.Scan(target, CancellationToken.None));
        Assert.Equal(new CleanupResult(2, 15, 0), module.Clean(target, new DelegateCleanupLog(messages.Add), CancellationToken.None));
        Assert.False(File.Exists(plain));
        Assert.False(File.Exists(nested));
        Assert.True(Directory.Exists(Path.Combine(_root, temp, "folder")));
        Assert.True(File.Exists(hidden));
        Assert.True(File.Exists(system));
        Assert.True(File.Exists(readOnly));
        Assert.True(File.Exists(inHiddenFolder));
        Assert.Empty(messages);
    }

    [Fact]
    public void RootPolicyAllowsOnlyListedLocationsAndRefusesProtectedFolders()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var policy = CleanupRoots.For(new CleanupContext { Users = [new UserProfile("Alice", @"C:\Users\Alice")], WindowsDirectory = windows });

        Assert.NotNull(policy.Check(@"C:\"));
        Assert.NotNull(policy.Check(windows));
        Assert.NotNull(policy.Check(Path.Combine(windows, "System32") + @"\"));
        Assert.NotNull(policy.Check(Path.Combine(windows, "System32", "drivers")));
        Assert.NotNull(policy.Check(@"C:\Users"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice"));
        Assert.NotNull(policy.Check(@"c:\users\alice\documents"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\Documents\Projects"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\AppData\Local"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\AppData\Local\Packages"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\AppData\Local\Microsoft\Edge\User Data"));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\AppData\Local\Temp\..\.."));
        Assert.NotNull(policy.Check(@"C:\Users\Alice\AppData\Local\TempX"));
        Assert.NotNull(policy.Check(@"C:\Users\Bob\AppData\Local\Temp"));
        Assert.NotNull(policy.Check(@"Temp"));
        Assert.NotNull(policy.Check(@"\\server\share\Temp"));
        Assert.Null(policy.Check(@"C:\Users\Alice\AppData\Local\Temp"));
        Assert.Null(policy.Check(@"C:\Users\Alice\AppData\Local\Temp\sub"));
        Assert.Null(policy.Check(@"C:\Users\Alice\AppData\Local\Microsoft\Edge\User Data\Default\Cache"));
        Assert.Null(policy.Check(@"C:\Users\Alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default"));
        Assert.Null(policy.Check(Path.Combine(windows, "Temp")));
    }

    [Fact]
    public void FileCleanerRefusesRootsOutsideThePolicy()
    {
        string file = Create(Path.Combine("Elsewhere", "data.tmp"));
        var context = Context("Alice");
        var state = new FileCleanupState([new CleanupPath(Path.Combine(_root, "Elsewhere"), CleanupPathKind.DirectoryContents)], TimeSpan.Zero, new(), CleanupRoots.For(context));
        var messages = new List<string>();

        Assert.Equal(default, FileCleaner.Scan(state, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(new CleanupResult(0, 0, 1), FileCleaner.Clean(state, DateTime.UtcNow, new DelegateCleanupLog(messages.Add), CancellationToken.None));
        Assert.True(File.Exists(file));
        Assert.Contains(messages, m => m.Contains("outside", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TempModuleFindsWindowsAndUserTempFolders()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Windows", "Temp"));
        Directory.CreateDirectory(Path.Combine(_root, "Users", "Alice", "AppData", "Local", "Temp"));
        Directory.CreateDirectory(Path.Combine(_root, "Users", "Bob", "AppData", "Local", "Temp"));
        Directory.CreateDirectory(Path.Combine(_root, "Users", "Carol", "AppData", "Local")); // no Temp folder

        var targets = new TempFilesModule().Discover(Context("Alice", "Bob", "Carol"), CancellationToken.None);

        Assert.Equal(["temp:windows", "temp:user:alice", "temp:user:bob"], targets.Select(t => t.Id));
        Assert.Equal(TempFilesModule.CategoryUser, targets[1].Category);
        Assert.Equal("Alice", targets[1].User);
        Assert.True(targets[0].DefaultSelected);
        Assert.True(targets[1].DefaultSelected);
        Assert.False(targets[2].DefaultSelected); // Other users' items are not selected by default.
        Assert.All(targets, t => Assert.Equal(Path.GetPathRoot(_root)!.ToUpperInvariant(), t.Volume));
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
        var target = Assert.Single(module.Discover(Context(Everything, "Alice"), CancellationToken.None));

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
        Assert.False(targets["browser:firefox:cache:bob"].DefaultSelected); // Bob is not the signed-in user.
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
        store.SaveCleanupSettings(settings with { RunBeforeDefrag = true, RemoveEmptyFolders = true });

        var loaded = store.CleanupSettings;
        Assert.True(loaded.RunBeforeDefrag);
        Assert.True(loaded.RemoveEmptyFolders);
        Assert.False(loaded.IncludeHiddenSystemReadOnly);
        CleanupTarget Target(string id, bool selected) => new() { Id = id, ModuleId = "x", Category = "c", Name = "n", DefaultSelected = selected };
        Assert.False(CleanupSelection.IsSelected(Target("TEMP:windows", true), loaded.Selections));
        Assert.True(CleanupSelection.IsSelected(Target("browser:edge:cookies:alice", false), loaded.Selections));
        Assert.True(CleanupSelection.IsSelected(Target("temp:user:new", true), loaded.Selections));
        Assert.False(CleanupSelection.IsSelected(Target("browser:chrome:cookies:new", false), loaded.Selections));
    }

    private (TempFilesModule Module, CleanupTarget Target, string File) PlanFixture()
    {
        string file = Create(Path.Combine("Windows", "Temp", "planned.tmp"), 42);
        var module = new TempFilesModule();
        return (module, Assert.Single(module.Discover(Context(), CancellationToken.None)), file);
    }

    private static CleanupTarget Fake(string id, string? volume, string? application = null) => new()
    {
        Id = id, ModuleId = "fake", Category = "c", Name = id, Volume = volume,
        RequiredClosedProcesses = application == null ? [] : ["fake-process"], ApplicationName = application
    };

    [Fact]
    public void PlanKeepsOnlyTargetsOnTheRequestedVolumeAndSkipsRunningApplications()
    {
        var targets = new[] { Fake("c1", @"C:\"), Fake("d1", @"D:\"), Fake("c2", @"C:\", "Browser"), Fake("unknown", null) };

        var plan = CleanupPlan.Create(targets, "c:", TimeSpan.FromMinutes(5), DateTime.UtcNow, runningApplications: _ => ["Browser"]);

        Assert.Equal(@"C:\", plan.Volume);
        Assert.Equal(["c1"], plan.Targets.Select(t => t.Id));
        Assert.Equal(["c2"], plan.Skipped.Select(t => t.Id));
        Assert.Equal(["Browser"], plan.RunningApplications);
        var all = CleanupPlan.Create(targets, null, TimeSpan.FromMinutes(5), DateTime.UtcNow, runningApplications: _ => []);
        Assert.Equal(4, all.Targets.Count);
    }

    [Fact]
    public void ExpiredPlanRemovesNothing()
    {
        var (module, target, file) = PlanFixture();
        var created = DateTime.UtcNow;
        var plan = CleanupPlan.Create([target], null, TimeSpan.FromMinutes(5), created, runningApplications: _ => []);

        var report = CleanupCatalog.Execute(plan, new DelegateCleanupLog(_ => { }), CancellationToken.None, created.AddMinutes(6), [module], runningApplications: _ => []);

        Assert.True(report.Expired);
        Assert.Empty(report.Targets);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void PlanExecutionRunsConfirmedTargetsAndMeasuresFreeSpace()
    {
        var (module, target, file) = PlanFixture();
        var plan = CleanupPlan.Create([target], target.Volume, TimeSpan.FromMinutes(5), DateTime.UtcNow, runningApplications: _ => []);

        var report = CleanupCatalog.Execute(plan, new DelegateCleanupLog(_ => { }), CancellationToken.None, DateTime.UtcNow, [module], runningApplications: _ => []);

        Assert.False(report.Expired);
        Assert.Equal(new CleanupResult(1, 42, 0), report.Total);
        Assert.False(File.Exists(file));
        var space = Assert.Single(report.Space);
        Assert.Equal(target.Volume, space.Volume);
        Assert.True(space.FreeBefore > 0 && space.FreeAfter > 0);
    }

    [Fact]
    public void PlanSkipsTargetWhoseApplicationStartedAfterConfirmation()
    {
        var (module, temp, file) = PlanFixture();
        var target = new CleanupTarget
        {
            Id = temp.Id, ModuleId = temp.ModuleId, Category = temp.Category, Name = temp.Name, Volume = temp.Volume, State = temp.State,
            RequiredClosedProcesses = ["fake-process"], ApplicationName = "Browser"
        };
        var plan = CleanupPlan.Create([target], null, TimeSpan.FromMinutes(5), DateTime.UtcNow, runningApplications: _ => []);
        var messages = new List<string>();

        var report = CleanupCatalog.Execute(plan, new DelegateCleanupLog(messages.Add), CancellationToken.None, DateTime.UtcNow, [module], runningApplications: _ => ["Browser"]);

        var skipped = Assert.Single(report.SkippedTargets);
        Assert.Contains("started after", skipped.SkipReason);
        Assert.True(File.Exists(file));
        Assert.Contains(messages, m => m.Contains("Skipped", StringComparison.Ordinal));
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
