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

public readonly record struct CleanupEstimate(long Items, long Bytes)
{
    public static CleanupEstimate operator +(CleanupEstimate a, CleanupEstimate b) => new(a.Items + b.Items, a.Bytes + b.Bytes);
}

public readonly record struct CleanupResult(long ItemsRemoved, long BytesRemoved, long Failed)
{
    public static CleanupResult operator +(CleanupResult a, CleanupResult b) => new(a.ItemsRemoved + b.ItemsRemoved, a.BytesRemoved + b.BytesRemoved, a.Failed + b.Failed);
}

public sealed record UserProfile(string Name, string Path);

/// <summary>Machine facts that modules read. Tests replace them with a fixture tree.</summary>
public sealed class CleanupContext
{
    public required IReadOnlyList<UserProfile> Users { get; init; }
    public required string WindowsDirectory { get; init; }

    public static CleanupContext ForMachine() => new() { Users = UserProfiles.Discover(), WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
}

public interface ICleanupLog
{
    void Write(string message);
}

public sealed class DelegateCleanupLog(Action<string> write) : ICleanupLog
{
    public void Write(string message) => write(message);
}
