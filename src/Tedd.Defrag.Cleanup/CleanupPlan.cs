using System.Runtime.InteropServices;

namespace Tedd.Defrag.Cleanup;

/// <summary>
/// An immutable, confirmed cleanup: exactly the targets the user saw, scoped to a volume when given,
/// valid until <see cref="ExpiresUtc"/>. Execution never adds targets; it can only skip them.
/// </summary>
public sealed class CleanupPlan
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime CreatedUtc { get; }
    public DateTime ExpiresUtc { get; }
    /// <summary>Drive root the plan is limited to, or null for all volumes.</summary>
    public string? Volume { get; }
    /// <summary>The targets that run.</summary>
    public IReadOnlyList<CleanupTarget> Targets { get; }
    /// <summary>Selected targets that do not run, because their application was running when the plan was made.</summary>
    public IReadOnlyList<CleanupTarget> Skipped { get; }
    public IReadOnlyList<string> RunningApplications { get; }
    /// <summary>Estimates from the last scan, by target identifier, when known.</summary>
    public IReadOnlyDictionary<string, CleanupEstimate> Estimates { get; }
    /// <summary>Volume serial numbers when the plan was made, by drive root; a different volume at that letter is refused.</summary>
    public IReadOnlyDictionary<string, uint> VolumeSerials { get; }

    private CleanupPlan(DateTime createdUtc, TimeSpan lifetime, string? volume, IReadOnlyList<CleanupTarget> targets, IReadOnlyList<CleanupTarget> skipped,
        IReadOnlyList<string> running, IReadOnlyDictionary<string, CleanupEstimate> estimates, IReadOnlyDictionary<string, uint> serials)
    {
        CreatedUtc = createdUtc; ExpiresUtc = createdUtc + lifetime; Volume = volume;
        Targets = targets; Skipped = skipped; RunningApplications = running; Estimates = estimates; VolumeSerials = serials;
    }

    /// <summary>
    /// Makes a plan from the selected targets. Targets on other volumes than <paramref name="volume"/> are left out,
    /// and targets of running applications are moved to <see cref="Skipped"/>.
    /// </summary>
    public static CleanupPlan Create(IEnumerable<CleanupTarget> selected, string? volume, TimeSpan lifetime, DateTime utcNow,
        IReadOnlyDictionary<string, CleanupEstimate>? estimates = null, Func<IEnumerable<CleanupTarget>, IReadOnlyList<string>>? runningApplications = null)
    {
        string? scope = volume == null ? null : NormalizeVolume(volume);
        var inScope = selected.Where(t => scope == null || string.Equals(t.Volume, scope, StringComparison.OrdinalIgnoreCase)).ToList();
        var running = (runningApplications ?? CleanupCatalog.RunningApplications)(inScope);
        var skipped = inScope.Where(t => CleanupCatalog.RequiresClosed(t, running)).ToList();
        var targets = inScope.Except(skipped).ToList();
        var known = new Dictionary<string, CleanupEstimate>(StringComparer.OrdinalIgnoreCase);
        if (estimates != null)
            foreach (var target in targets)
                if (estimates.TryGetValue(target.Id, out var estimate)) known[target.Id] = estimate;
        var serials = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in targets.Select(t => t.Volume).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            if (VolumeSpace.Serial(root) is { } serial) serials[root] = serial;
        return new CleanupPlan(utcNow, lifetime, scope, targets, skipped, running, known, serials);
    }

    public static string NormalizeVolume(string volume)
    {
        string root = volume.Trim().Replace('/', '\\');
        if (root.Length == 2 && root[1] == ':') root += "\\";
        return root.ToUpperInvariant();
    }
}

/// <summary>Outcome of one planned target.</summary>
/// <param name="SkipReason">Why the target did not run, or null when it ran.</param>
public sealed record CleanupTargetReport(CleanupTarget Target, CleanupResult Result, string? SkipReason);

/// <summary>Free space of a volume before and after cleanup. Other activity on the volume also changes it.</summary>
public sealed partial record VolumeSpace(string Volume, long FreeBefore, long FreeAfter)
{
    public long Change => FreeAfter - FreeBefore;

    public static long? Free(string root) =>
        GetDiskFreeSpaceExW(root, out _, out _, out ulong free) ? (long)free : null;

    public static uint? Serial(string root) =>
        GetVolumeInformationW(root, 0, 0, out uint serial, out _, out _, 0, 0) ? serial : null;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directory, out ulong availableToCaller, out ulong total, out ulong totalFree);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string root, nint name, uint nameSize, out uint serial, out uint maxComponent, out uint flags, nint fileSystem, uint fileSystemSize);
}

/// <summary>What a plan did.</summary>
/// <param name="Expired">True when the plan had expired and nothing ran.</param>
public sealed record CleanupReport(CleanupPlan Plan, IReadOnlyList<CleanupTargetReport> Targets, IReadOnlyList<VolumeSpace> Space, bool Expired)
{
    /// <summary>Logical totals of the targets that ran. The free-space change in <see cref="Space"/> is measured separately.</summary>
    public CleanupResult Total => Targets.Aggregate(new CleanupResult(), (sum, t) => sum + t.Result);
    public IEnumerable<CleanupTargetReport> SkippedTargets => Targets.Where(t => t.SkipReason != null);
}
