namespace Tedd.Defrag.Cleanup;

/// <summary>
/// A source of cleanup targets. A module discovers what it can remove, estimates the
/// saving, and removes it. Modules are independent: file-based modules use
/// <see cref="FileCleaner"/>, other kinds (for example registry cleanup) supply their own logic.
/// </summary>
public interface ICleanupModule
{
    /// <summary>Stable identifier. It is part of every target identifier and of saved selections.</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>Find the targets present on this machine. Discovery must be fast and must not change anything.</summary>
    IReadOnlyList<CleanupTarget> Discover(CleanupContext context, CancellationToken token);
    /// <summary>Estimate the number of items and bytes that <see cref="Clean"/> would remove.</summary>
    CleanupEstimate Scan(CleanupTarget target, CancellationToken token);
    /// <summary>Remove the target content. Errors on single items are logged and do not stop the run.</summary>
    CleanupResult Clean(CleanupTarget target, ICleanupLog log, CancellationToken token);
}

/// <summary>One selectable cleanup item, for example "Microsoft Edge · cache" for one user.</summary>
public sealed class CleanupTarget
{
    /// <summary>Stable identifier, used to persist the selection. Format: "&lt;module&gt;:&lt;item&gt;".</summary>
    public required string Id { get; init; }
    public required string ModuleId { get; init; }
    /// <summary>Group heading in the user interface, for example "Temporary files (User)".</summary>
    public required string Category { get; init; }
    /// <summary>Item label inside the category, for example "Cache".</summary>
    public required string Name { get; init; }
    /// <summary>The account the item belongs to, or null for machine-wide items.</summary>
    public string? User { get; init; }
    /// <summary>Drive root of the volume the item is on, for example "C:\", or null when unknown.</summary>
    public string? Volume { get; init; }
    public string? Description { get; init; }
    /// <summary>Selection when the user has not made a choice for this target.</summary>
    public bool DefaultSelected { get; init; }
    /// <summary>Consequence the user must know before cleanup, or null. Process requirements are separate: see <see cref="CloseRequirement"/>.</summary>
    public string? Warning { get; init; }
    /// <summary>Process names (without ".exe") that must not run during cleanup.</summary>
    public IReadOnlyList<string> RequiredClosedProcesses { get; init; } = [];
    /// <summary>Product name of <see cref="RequiredClosedProcesses"/>, for messages.</summary>
    public string? ApplicationName { get; init; }
    /// <summary>Instruction to close the application before cleanup, or null.</summary>
    public string? CloseRequirement => RequiredClosedProcesses.Count == 0 ? null
        : $"Close {ApplicationName ?? RequiredClosedProcesses[0]} before cleanup. While it runs, these items are skipped.";
    /// <summary>Module-private data. Callers must not interpret it.</summary>
    public object? State { get; init; }
}

/// <param name="Approximate">True when the module reports only a total that it cannot itemize (for example a Windows cleanup handler).</param>
public readonly record struct CleanupEstimate(long Items, long Bytes, bool Approximate = false)
{
    public static CleanupEstimate operator +(CleanupEstimate a, CleanupEstimate b) => new(a.Items + b.Items, a.Bytes + b.Bytes, a.Approximate || b.Approximate);
}

public readonly record struct CleanupResult(long ItemsRemoved, long BytesRemoved, long Failed)
{
    public static CleanupResult operator +(CleanupResult a, CleanupResult b) => new(a.ItemsRemoved + b.ItemsRemoved, a.BytesRemoved + b.BytesRemoved, a.Failed + b.Failed);
}

/// <param name="Sid">Security identifier of the account, or null when unknown.</param>
public sealed record UserProfile(string Name, string Path, string? Sid = null);

/// <summary>User choices that change what file modules remove.</summary>
public sealed record CleanupOptions
{
    /// <summary>Also remove hidden, system and read-only files and enter hidden or system folders. Off by default.</summary>
    public bool IncludeHiddenSystemReadOnly { get; init; }
    /// <summary>Also remove folders that are empty after cleanup. Off by default.</summary>
    public bool RemoveEmptyFolders { get; init; }
}

/// <summary>Machine facts that modules read. Tests replace them with a fixture tree.</summary>
public sealed class CleanupContext
{
    public required IReadOnlyList<UserProfile> Users { get; init; }
    public required string WindowsDirectory { get; init; }
    /// <summary>The user signed in to this session. With elevation, this can differ from the account the process runs as.</summary>
    public string? CurrentUserSid { get; init; }
    public CleanupOptions Options { get; init; } = new();

    /// <summary>Items of other users are not selected by default.</summary>
    public bool IsCurrentUser(UserProfile user) => CurrentUserSid != null && string.Equals(user.Sid, CurrentUserSid, StringComparison.OrdinalIgnoreCase);

    public static CleanupContext ForMachine(CleanupOptions? options = null) => new()
    {
        Users = UserProfiles.Discover(), WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        CurrentUserSid = UserProfiles.SessionUserSid(), Options = options ?? new()
    };
}

public interface ICleanupLog
{
    void Write(string message);
}

public sealed class DelegateCleanupLog(Action<string> write) : ICleanupLog
{
    public void Write(string message) => write(message);
}
