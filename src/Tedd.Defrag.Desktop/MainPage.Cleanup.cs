using Tedd.Defrag.Cleanup;
using Tedd.Defrag.Core;
using Tedd.Defrag.Persistence;

namespace Tedd.Defrag.Desktop;

public partial class MainPage
{
    private enum PageView { Overview, Cleanup, Settings }

    private CleanupSettings _cleanupSettings = new();
    private IReadOnlyList<CleanupTarget>? _cleanupTargets;
    private readonly Dictionary<string, CleanupEstimate> _cleanupEstimates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Label> _cleanupEstimateLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Label> _cleanupCategoryLabels = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cleanupCancellation;
    private FileCleanupLog? _cleanupLog;
    private bool _restoringCleanup;

    private FileCleanupLog CleanupLog => _cleanupLog ??= new FileCleanupLog(_store.CleanupLogPath);
    private bool CleanupBusy => _cleanupCancellation != null;

    private void ShowPage(PageView page)
    {
        OverviewContent.IsVisible = ActionContent.IsVisible = page == PageView.Overview;
        CleanupContent.IsVisible = page == PageView.Cleanup;
        SettingsContent.IsVisible = page == PageView.Settings;
        _scheduler.SetSurfaceVisible(page == PageView.Overview);
        SetNavigationSelected(OverviewButton, page == PageView.Overview);
        SetNavigationSelected(CleanupButton, page == PageView.Cleanup);
        SetNavigationSelected(SettingsButton, page == PageView.Settings);
        if (page == PageView.Cleanup && _cleanupTargets == null && !CleanupBusy) _ = ScanCleanup();
    }

    private static void SetNavigationSelected(Button button, bool selected)
    {
        if (selected)
        {
            button.SetDynamicResource(Button.BackgroundColorProperty, "NavSelected");
            button.SetDynamicResource(Button.TextColorProperty, "Accent");
        }
        else
        {
            button.BackgroundColor = Colors.Transparent;
            button.SetDynamicResource(Button.TextColorProperty, "Ink");
        }
    }

    private void OnCleanup(object? sender, EventArgs e) => ShowPage(PageView.Cleanup);

    private void RestoreCleanupSettings()
    {
        _restoringCleanup = true;
        try
        {
            _cleanupSettings = _store.CleanupSettings;
            CleanupBeforeDefragSwitch.IsToggled = _cleanupSettings.RunBeforeDefrag;
        }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine($"Unable to restore cleanup settings: {exception}"); }
        finally { _restoringCleanup = false; }
    }

    private void SaveCleanupSettings()
    {
        if (_restoringCleanup) return;
        try { _store.SaveCleanupSettings(_cleanupSettings); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine($"Unable to save cleanup settings: {exception}"); }
    }

    private void OnCleanupBeforeDefragToggled(object? sender, ToggledEventArgs e)
    {
        if (_restoringCleanup) return;
        _cleanupSettings = _cleanupSettings with { RunBeforeDefrag = e.Value };
        SaveCleanupSettings();
    }

    private bool IsCleanupSelected(CleanupTarget target) => CleanupSelection.IsSelected(target, _cleanupSettings.Selections);

    private async void OnCleanupScan(object? sender, EventArgs e)
    {
        if (CleanupBusy) { _cleanupCancellation?.Cancel(); return; }
        await ScanCleanup();
    }

    private async Task ScanCleanup()
    {
        if (CleanupBusy) return;
        var cancellation = BeginCleanupWork("Finding cleanup locations…");
        try
        {
            var log = CleanupLog;
            var targets = await Task.Run(() => CleanupCatalog.Discover(CleanupContext.ForMachine(), log, cancellation.Token), cancellation.Token);
            _cleanupTargets = targets;
            _cleanupEstimates.Clear();
            RenderCleanup();
            await ScanTargets(targets, cancellation.Token);
            CleanupStatus.Text = targets.Count == 0 ? "No cleanup locations were found." : "Scan complete. Estimates include only items that cleanup would remove.";
        }
        catch (OperationCanceledException) { CleanupStatus.Text = "Scan stopped."; }
        catch (Exception exception) { CleanupStatus.Text = $"Scan failed: {exception.Message}"; CleanupLog.Write($"Scan failed: {exception}"); }
        finally { EndCleanupWork(); }
    }

    private async Task ScanTargets(IReadOnlyList<CleanupTarget> targets, CancellationToken token)
    {
        var log = CleanupLog;
        for (int i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            CleanupStatus.Text = $"Scanning {CleanupCatalog.Describe(target)}…";
            CleanupProgress.Progress = (double)i / targets.Count;
            _cleanupEstimates[target.Id] = await Task.Run(() => CleanupCatalog.Scan(target, log, token), token);
            UpdateCleanupTotals();
        }
        CleanupProgress.Progress = 1;
    }

    private async void OnCleanupRun(object? sender, EventArgs e)
    {
        if (CleanupBusy) return;
        if (_cleanupTargets == null) { await ScanCleanup(); if (_cleanupTargets == null) return; }
        var selected = _cleanupTargets.Where(IsCleanupSelected).ToList();
        if (selected.Count == 0) { await DisplayAlertAsync("Clean up", "Select at least one item to clean.", "Close"); return; }

        var running = CleanupCatalog.RunningApplications(selected);
        if (running.Count > 0)
        {
            string names = string.Join(", ", running);
            if (!await DisplayAlertAsync("Close applications first",
                $"{names} must be closed before its cache or cookies can be removed. A browser can keep running in the background after its last window closes; check the notification area or Task Manager.\n\nClose {names} and select Clean selected again, or continue without these items.",
                "Continue without them", "Cancel")) return;
            selected.RemoveAll(t => CleanupCatalog.RequiresClosed(t, running));
            if (selected.Count == 0) return;
        }

        long bytes = selected.Sum(t => _cleanupEstimates.TryGetValue(t.Id, out var estimate) ? estimate.Bytes : 0);
        string details = $"Remove {selected.Count:N0} selected items" + (bytes > 0 ? $" (about {Format.Bytes(bytes)})" : "") + "? Removed files cannot be restored.";
        var warnings = selected.Select(t => t.Warning).OfType<string>().Distinct().ToList();
        if (warnings.Count > 0) details += "\n\n" + string.Join("\n", warnings.Select(w => "•  " + w));
        if (!await DisplayAlertAsync("Clean up", details, "Clean now", "Cancel")) return;

        var cancellation = BeginCleanupWork("Cleaning…");
        try
        {
            var result = await RunCleanup(selected, cancellation.Token, text => CleanupStatus.Text = text);
            CleanupStatus.Text = DescribeCleanupResult(result);
            FooterStatus.Text = "Clean up · " + DescribeCleanupResult(result);
            await ScanTargets(selected, cancellation.Token);
        }
        catch (OperationCanceledException) { CleanupStatus.Text = "Cleanup stopped. Items removed before the stop stay removed."; }
        catch (Exception exception) { CleanupStatus.Text = $"Cleanup failed: {exception.Message}"; CleanupLog.Write($"Cleanup failed: {exception}"); }
        finally { EndCleanupWork(); }
    }

    private Task<CleanupResult> RunCleanup(IReadOnlyList<CleanupTarget> targets, CancellationToken token, Action<string> status)
    {
        var log = CleanupLog;
        log.Write($"Cleanup started: {targets.Count} items.");
        return Task.Run(() => CleanupCatalog.Clean(targets, log, token,
            starting: target => MainThread.BeginInvokeOnMainThread(() => status($"Cleaning {CleanupCatalog.Describe(target)}…"))), token);
    }

    private string DescribeCleanupResult(CleanupResult result)
    {
        string text = $"Removed {result.ItemsRemoved:N0} files · {Format.Bytes(result.BytesRemoved)}.";
        if (result.Failed > 0) text += $" {result.Failed:N0} items were in use or protected and stay. Details: {CleanupLog.Path}";
        return text;
    }

    /// <summary>The cleanup that runs before a job, fixed when the user confirms the job.</summary>
    private sealed record CleanupPlan(IReadOnlyList<CleanupTarget> Targets, IReadOnlyList<CleanupTarget> Skipped, IReadOnlyList<string> Running);

    /// <summary>Finds the saved cleanup selection on this machine now. Returns null when cleanup before defrag is off or fails.</summary>
    private async Task<CleanupPlan?> PlanCleanupBeforeDefrag()
    {
        if (!_cleanupSettings.RunBeforeDefrag) return null;
        if (CleanupBusy)
        {
            FooterStatus.Text = "Waiting for clean up to finish…";
            while (CleanupBusy) await Task.Delay(100);
        }
        try
        {
            var log = CleanupLog;
            return await Task.Run(() =>
            {
                var selected = CleanupCatalog.Discover(CleanupContext.ForMachine(), log, CancellationToken.None).Where(IsCleanupSelected).ToList();
                var running = CleanupCatalog.RunningApplications(selected);
                var skipped = selected.Where(t => CleanupCatalog.RequiresClosed(t, running)).ToList();
                selected.RemoveAll(t => CleanupCatalog.RequiresClosed(t, running));
                return new CleanupPlan(selected, skipped, running);
            });
        }
        catch (Exception exception)
        {
            CleanupLog.Write($"Cleanup before defrag could not be prepared: {exception}");
            return null;
        }
    }

    /// <summary>Text for the run confirmation: what cleanup removes first, its warnings, and what it skips.</summary>
    private static string DescribeCleanupPlan(CleanupPlan? plan)
    {
        if (plan == null) return "";
        if (plan.Targets.Count == 0 && plan.Skipped.Count == 0) return "\n\nClean up before defrag: no items are selected.";
        var text = new System.Text.StringBuilder();
        if (plan.Targets.Count > 0)
        {
            text.Append("\n\nClean up runs first and removes:");
            foreach (var target in plan.Targets) text.Append("\n•  ").Append(CleanupCatalog.Describe(target));
            foreach (var warning in plan.Targets.Select(t => t.Warning).OfType<string>().Distinct())
                text.Append("\n⚠  ").Append(warning);
        }
        if (plan.Skipped.Count > 0)
            text.Append($"\n\nSkipped because {string.Join(", ", plan.Running)} is running: {string.Join(", ", plan.Skipped.Select(t => t.Name + (t.User == null ? "" : $" ({t.User})")).Distinct())}. " +
                "A browser can keep running in the background after its last window closes.");
        return text.ToString();
    }

    /// <summary>Runs a confirmed cleanup plan before a job. Errors are logged and never stop the job.</summary>
    private async Task RunCleanupBeforeDefrag(CleanupPlan? plan)
    {
        if (plan == null) return;
        foreach (var skipped in plan.Skipped)
            CleanupLog.Write($"Skipped {CleanupCatalog.Describe(skipped)}: {skipped.ApplicationName} is running.");
        if (plan.Targets.Count == 0) return;
        var cancellation = BeginCleanupWork("Cleaning up before defrag…");
        FooterStatus.Text = "●  Cleaning up before defrag…";
        try
        {
            var result = await RunCleanup(plan.Targets, cancellation.Token, text => FooterStatus.Text = "●  " + text);
            string summary = DescribeCleanupResult(result) + (plan.Running.Count > 0 ? $" Skipped while running: {string.Join(", ", plan.Running)}." : "");
            FooterStatus.Text = "Clean up · " + summary;
            CleanupStatus.Text = summary;
            _cleanupTargets = null; // Estimates are stale now; the next page visit scans again.
        }
        catch (Exception exception)
        {
            CleanupLog.Write($"Cleanup before defrag failed: {exception}");
            FooterStatus.Text = $"Clean up failed, the job continues: {exception.Message}";
        }
        finally { EndCleanupWork(); }
    }

    private CancellationTokenSource BeginCleanupWork(string status)
    {
        var cancellation = _cleanupCancellation = new CancellationTokenSource();
        CleanupStatus.Text = status;
        CleanupProgress.Progress = 0;
        CleanupProgress.IsVisible = true;
        CleanupScanButton.Text = "Stop";
        CleanupRunButton.IsEnabled = false;
        return cancellation;
    }

    private void EndCleanupWork()
    {
        _cleanupCancellation?.Dispose();
        _cleanupCancellation = null;
        CleanupProgress.IsVisible = false;
        CleanupScanButton.Text = "Scan";
        CleanupRunButton.IsEnabled = true;
        UpdateCleanupTotals();
    }

    private void RenderCleanup()
    {
        CleanupCategories.Clear();
        _cleanupEstimateLabels.Clear();
        _cleanupCategoryLabels.Clear();
        if (_cleanupTargets == null) return;
        foreach (var category in _cleanupTargets.GroupBy(t => t.Category))
        {
            var items = category.ToList();
            bool severalUsers = items.Select(t => t.User).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            bool severalNames = items.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            var total = new Label { FontSize = 11, HorizontalTextAlignment = TextAlignment.End, VerticalOptions = LayoutOptions.Center };
            total.SetDynamicResource(Label.TextColorProperty, "Muted");
            _cleanupCategoryLabels[category.Key] = total;
            var header = new Grid { ColumnDefinitions = Columns("*,Auto") };
            header.Add(new Label { Text = category.Key, FontSize = 17, FontFamily = "OpenSansSemibold" });
            header.Add(total, 1);
            var rows = new VerticalStackLayout { Spacing = 10 };
            rows.Add(header);
            foreach (var target in items)
            {
                string name = !severalUsers || target.User == null ? target.Name : severalNames ? $"{target.User} · {target.Name}" : target.User;
                rows.Add(CleanupRow(target, name));
            }
            var card = new Border { Content = rows };
            if (Application.Current?.Resources.TryGetValue("Card", out var style) == true) card.Style = (Style)style;
            CleanupCategories.Add(card);
        }
        UpdateCleanupTotals();
    }

    private View CleanupRow(CleanupTarget target, string name)
    {
        var check = new CheckBox { IsChecked = IsCleanupSelected(target), VerticalOptions = LayoutOptions.Start };
        check.SetDynamicResource(CheckBox.ColorProperty, "Accent");
        check.CheckedChanged += (_, e) =>
        {
            _cleanupSettings.Selections[target.Id] = e.Value;
            SaveCleanupSettings();
            UpdateCleanupTotals();
        };
        var text = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        var title = new Label { Text = name, FontSize = 13 };
        title.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => check.IsChecked = !check.IsChecked) });
        text.Add(title);
        if (target.Description != null)
        {
            var description = new Label { Text = target.Description, FontSize = 10, LineHeight = 1.25 };
            description.SetDynamicResource(Label.TextColorProperty, "Muted");
            text.Add(description);
        }
        foreach (string notice in new[] { target.Warning, target.CloseRequirement }.OfType<string>())
        {
            var warning = new Label { Text = "⚠  " + notice, FontSize = 10, LineHeight = 1.25 };
            warning.SetDynamicResource(Label.TextColorProperty, "DangerText");
            text.Add(warning);
        }
        var estimate = new Label { FontSize = 11, HorizontalTextAlignment = TextAlignment.End, VerticalOptions = LayoutOptions.Center, WidthRequest = 170 };
        _cleanupEstimateLabels[target.Id] = estimate;
        var row = new Grid { ColumnDefinitions = Columns("Auto,*,Auto"), ColumnSpacing = 8 };
        row.Add(check);
        row.Add(text, 1);
        row.Add(estimate, 2);
        return row;
    }

    private static ColumnDefinitionCollection Columns(string definition) =>
        [.. definition.Split(',').Select(part => new ColumnDefinition(part switch { "*" => GridLength.Star, "Auto" => GridLength.Auto, _ => new GridLength(double.Parse(part, System.Globalization.CultureInfo.InvariantCulture)) }))];

    private void UpdateCleanupTotals()
    {
        if (_cleanupTargets == null)
        {
            CleanupSummary.Text = "Not scanned";
            return;
        }
        foreach (var target in _cleanupTargets)
            if (_cleanupEstimateLabels.TryGetValue(target.Id, out var label))
                label.Text = _cleanupEstimates.TryGetValue(target.Id, out var estimate) ? DescribeEstimate(estimate) : "—";
        foreach (var category in _cleanupTargets.GroupBy(t => t.Category))
            if (_cleanupCategoryLabels.TryGetValue(category.Key, out var label))
                label.Text = "Selected: " + DescribeEstimate(Sum(category.Where(IsCleanupSelected)));
        var selected = _cleanupTargets.Where(IsCleanupSelected).ToList();
        bool complete = selected.All(t => _cleanupEstimates.ContainsKey(t.Id));
        var sum = Sum(selected);
        CleanupSummary.Text = selected.Count == 0 ? "Nothing selected"
            : $"{(complete ? "" : "At least ")}{Format.Bytes(sum.Bytes)} in {sum.Items:N0} files · {selected.Count:N0} selected items";
    }

    private CleanupEstimate Sum(IEnumerable<CleanupTarget> targets)
    {
        var total = new CleanupEstimate();
        foreach (var target in targets)
            if (_cleanupEstimates.TryGetValue(target.Id, out var estimate)) total += estimate;
        return total;
    }

    private static string DescribeEstimate(CleanupEstimate estimate) => $"{estimate.Items:N0} files · {Format.Bytes(estimate.Bytes)}";
}
