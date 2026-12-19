using System.Diagnostics;

namespace Tedd.Defrag.Cleanup;

/// <summary>The registered modules and the operations that span them.</summary>
public static class CleanupCatalog
{
    /// <summary>Register new modules here (for example registry cleanup).</summary>
    public static IReadOnlyList<ICleanupModule> Modules { get; } = [new TempFilesModule(), new BrowserModule()];

    /// <summary>Discover the targets of all modules. A failing module is logged and skipped.</summary>
    public static IReadOnlyList<CleanupTarget> Discover(CleanupContext context, ICleanupLog log, CancellationToken token, IEnumerable<ICleanupModule>? modules = null)
    {
        var targets = new List<CleanupTarget>();
        foreach (var module in modules ?? Modules)
        {
            token.ThrowIfCancellationRequested();
            try { targets.AddRange(module.Discover(context, token)); }
            catch (Exception e) when (e is not OperationCanceledException) { log.Write($"Cleanup module {module.Name} failed during discovery: {e.Message}"); }
        }
        return targets;
    }

    public static ICleanupModule ModuleOf(CleanupTarget target, IEnumerable<ICleanupModule>? modules = null) =>
        (modules ?? Modules).FirstOrDefault(m => m.Id == target.ModuleId) ?? throw new InvalidOperationException($"No cleanup module {target.ModuleId}.");

    public static CleanupEstimate Scan(CleanupTarget target, ICleanupLog log, CancellationToken token, IEnumerable<ICleanupModule>? modules = null)
    {
        try { return ModuleOf(target, modules).Scan(target, token); }
        catch (Exception e) when (e is not OperationCanceledException) { log.Write($"Unable to scan {Describe(target)}: {e.Message}"); return default; }
    }

    /// <summary>Clean the targets in order. An error in one target is logged, and the next target continues.</summary>
    public static CleanupResult Clean(IEnumerable<CleanupTarget> targets, ICleanupLog log, CancellationToken token, IEnumerable<ICleanupModule>? modules = null,
        Action<CleanupTarget>? starting = null)
    {
        var total = new CleanupResult();
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            starting?.Invoke(target);
            try
            {
                var result = ModuleOf(target, modules).Clean(target, log, token);
                log.Write($"{Describe(target)}: removed {result.ItemsRemoved:N0} items ({result.BytesRemoved:N0} bytes), {result.Failed:N0} not removed.");
                total += result;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Write($"Cleanup of {Describe(target)} failed: {e.Message}");
                total += new CleanupResult(0, 0, 1);
            }
        }
        return total;
    }

    /// <summary>
    /// Runs a confirmed plan. Nothing runs when the plan has expired. A target is skipped when its volume
    /// changed, or when its application started after the plan was made. Each module checks every item
    /// again as it removes it. Free space is measured on each volume before and after.
    /// </summary>
    public static CleanupReport Execute(CleanupPlan plan, ICleanupLog log, CancellationToken token, DateTime utcNow,
        IEnumerable<ICleanupModule>? modules = null, Action<CleanupTarget>? starting = null,
        Func<IEnumerable<CleanupTarget>, IReadOnlyList<string>>? runningApplications = null)
    {
        if (utcNow > plan.ExpiresUtc)
        {
            log.Write($"Cleanup plan {plan.Id} expired at {plan.ExpiresUtc:u}; nothing was removed.");
            return new CleanupReport(plan, [], [], Expired: true);
        }
        log.Write($"Cleanup plan {plan.Id}: {plan.Targets.Count} items" + (plan.Volume == null ? "." : $" on {plan.Volume}."));
        var running = (runningApplications ?? RunningApplications)(plan.Targets);
        var volumes = plan.Targets.Select(t => t.Volume).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var before = volumes.ToDictionary(v => v, v => VolumeSpace.Free(v), StringComparer.OrdinalIgnoreCase);
        var reports = new List<CleanupTargetReport>();
        foreach (var target in plan.Targets)
        {
            token.ThrowIfCancellationRequested();
            string? skip = null;
            if (RequiresClosed(target, running)) skip = $"{target.ApplicationName} started after the cleanup was confirmed";
            else if (target.Volume != null && plan.VolumeSerials.TryGetValue(target.Volume, out uint serial) && VolumeSpace.Serial(target.Volume) != serial)
                skip = $"the volume at {target.Volume} changed after the cleanup was confirmed";
            if (skip != null)
            {
                log.Write($"Skipped {Describe(target)}: {skip}.");
                reports.Add(new CleanupTargetReport(target, default, skip));
                continue;
            }
            reports.Add(new CleanupTargetReport(target, Clean([target], log, token, modules, starting), null));
        }
        var space = volumes.Where(v => before[v] != null).Select(v => new VolumeSpace(v, before[v]!.Value, VolumeSpace.Free(v) ?? before[v]!.Value)).ToList();
        foreach (var s in space) log.Write($"Free space on {s.Volume}: {s.FreeBefore:N0} → {s.FreeAfter:N0} bytes ({s.Change:+#,0;-#,0;0}).");
        return new CleanupReport(plan, reports, space, Expired: false);
    }

    /// <summary>Names of the applications that run now and that some of the targets require to be closed.</summary>
    public static IReadOnlyList<string> RunningApplications(IEnumerable<CleanupTarget> targets)
    {
        var running = new List<string>();
        foreach (var group in targets.Where(t => t.RequiredClosedProcesses.Count > 0).GroupBy(t => t.ApplicationName ?? t.RequiredClosedProcesses[0]))
        {
            if (group.SelectMany(t => t.RequiredClosedProcesses).Distinct(StringComparer.OrdinalIgnoreCase).Any(IsRunning)) running.Add(group.Key);
        }
        return running;
    }

    public static bool RequiresClosed(CleanupTarget target, IReadOnlyCollection<string> runningApplications) =>
        target.RequiredClosedProcesses.Count > 0 && runningApplications.Contains(target.ApplicationName ?? target.RequiredClosedProcesses[0]);

    public static string Describe(CleanupTarget target) => target.User == null ? $"{target.Category} · {target.Name}" : $"{target.Category} · {target.Name} ({target.User})";

    private static bool IsRunning(string process)
    {
        var processes = Process.GetProcessesByName(process);
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }
}

public static class CleanupSelection
{
    /// <summary>An explicit user choice wins; a target without a saved choice uses the module default.</summary>
    public static bool IsSelected(CleanupTarget target, IReadOnlyDictionary<string, bool>? choices) =>
        choices != null && choices.TryGetValue(target.Id, out bool selected) ? selected : target.DefaultSelected;
}

/// <summary>Appends cleanup messages to a text file. Write errors are ignored.</summary>
public sealed class FileCleanupLog(string path) : ICleanupLog
{
    private readonly Lock _gate = new();
    public string Path { get; } = path;

    public void Write(string message)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                // Keep one previous log; a cleanup with many locked files can write many lines.
                if (File.Exists(Path) && new FileInfo(Path).Length > 4 * 1024 * 1024) File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
