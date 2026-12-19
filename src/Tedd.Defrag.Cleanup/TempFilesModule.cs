namespace Tedd.Defrag.Cleanup;

/// <summary>Temporary folders of Windows and of each user profile.</summary>
public sealed class TempFilesModule : FileCleanupModule
{
    public const string CategoryWindows = "Temporary files (Windows)";
    public const string CategoryUser = "Temporary files (User)";

    /// <summary>
    /// Running installers and applications often keep files in a temporary folder for some time.
    /// Like Windows Disk Cleanup, only files that did not change recently are removed.
    /// </summary>
    public TimeSpan MinimumAge { get; init; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Single-file .NET applications (this one included) extract native libraries to "%TEMP%\.net"
    /// and load them from there on each start. Removing them breaks or slows those applications.
    /// </summary>
    public static IReadOnlyList<string> ProtectedUserTempFolders { get; } = [".net"];

    public override string Id => "temp";
    public override string Name => "Temporary files";

    public override IReadOnlyList<CleanupTarget> Discover(CleanupContext context, CancellationToken token)
    {
        string description = $"Files not changed in the last {Describe(MinimumAge)}. Files in use are skipped.";
        var policy = CleanupRoots.For(context);
        var targets = new List<CleanupTarget>();
        string windowsTemp = Path.Combine(context.WindowsDirectory, "Temp");
        if (DirectoryExists(windowsTemp))
            targets.Add(new CleanupTarget
            {
                Id = "temp:windows", ModuleId = Id, Category = CategoryWindows, Name = "Windows temporary folder",
                Description = description, DefaultSelected = true, Volume = Path.GetPathRoot(windowsTemp)?.ToUpperInvariant(),
                State = new FileCleanupState([new CleanupPath(windowsTemp, CleanupPathKind.DirectoryContents)], MinimumAge, context.Options, policy)
            });
        foreach (var user in context.Users)
        {
            token.ThrowIfCancellationRequested();
            string temp = Path.Combine(user.Path, "AppData", "Local", "Temp");
            if (!DirectoryExists(temp)) continue;
            targets.Add(new CleanupTarget
            {
                Id = $"temp:user:{user.Name.ToLowerInvariant()}", ModuleId = Id, Category = CategoryUser, Name = "Temporary folder", User = user.Name,
                Description = description, DefaultSelected = context.IsCurrentUser(user), Volume = Path.GetPathRoot(temp)?.ToUpperInvariant(),
                State = new FileCleanupState([new CleanupPath(temp, CleanupPathKind.DirectoryContents, ProtectedUserTempFolders)], MinimumAge, context.Options, policy)
            });
        }
        return targets;
    }

    private static string Describe(TimeSpan age) => age.TotalHours < 48 ? $"{age.TotalHours:0} hours" : $"{age.TotalDays:0} days";
}
