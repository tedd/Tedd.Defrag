using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Maui.Storage;
using Tedd.Defrag.Client;
using Tedd.Defrag.Core;
using Tedd.Defrag.Persistence;
using Tedd.Defrag.Update;
using Tedd.Defrag.Visualization;
using Tedd.Defrag.Windows;
using Microsoft.UI.Windowing;
using WinUIElement = Microsoft.UI.Xaml.UIElement;
using WinUIWindow = Microsoft.UI.Xaml.Window;

namespace Tedd.Defrag.Desktop;

public partial class MainPage : ContentPage
{
    private const string MapViewModePreferenceKey = "visualization.mapViewMode";
    private readonly DefragClient _client = new();
    private readonly JobStore _store = new();
    private readonly GpuDiskMapRenderer _map = new();
    private readonly GpuOverviewRenderer _overview = new();
    private readonly GpuRenderScheduler _scheduler;
    private readonly Dictionary<string, VolumeSession> _volumeSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<RuleEditorItem> _fileRules = [];
    private readonly ObservableCollection<RuleEditorItem> _exclusionRules = [];
    private readonly ObservableCollection<CompressionEditorItem> _compressionRules = [];
    private readonly ObservableCollection<string> _compressionExcludedExtensions = new(CompressionFileTypes.DefaultExcludedExtensions);
    private RuleEditorItem? _editingFileRule, _editingExclusionRule;
    private CompressionEditorItem? _editingCompressionRule;
    private VolumeInfo[] _volumes = [];
    private VolumeInfo? _volume;
    private bool _polling, _refreshing, _submitting, _managingSnapshots;
    private bool _updateCheckStarted;
    private int _shuttingDown;
    private WinUIWindow? _winUiWindow;
    private AppWindow? _appWindow;
    private IDisposable? _windowsShutdownHook;
    private bool _allowClose;
    private bool _closingPromptActive;
    private bool _systemShutdown;
    private bool _stopWorkerOnExit = true;
    private bool _workerAlreadyHandled;
    private PreparedUpdate? _updateOnExit;
    private bool _settingTheme;
    private bool _restoringSettings;
    private bool _settingsLoaded;
    private bool _selectingRegion, _mapDragged;
    private int _mapGestureStart = -1, _mapGestureCurrent = -1, _regionRequest;
    private int _hoveredMapCell = -1;
    private long _mapGestureViewportStart, _pendingPanStart;
    private MapPointerInput? _mapInput, _overviewInput;
    private Microsoft.Graphics.Canvas.UI.Xaml.CanvasControl? _diskMapNativeCanvas;
    private bool _overlayHadContent;
    private ulong? _selectedMapFileId;
    private string? _selectedMapPath;
    private string _selectedMapStream = "";
    private MapFileSelection? _selectedMapFile;
    private ClusterHitRow? _selectedClusterHit;
    private readonly IDispatcherTimer _timer;
    private TaskCompletionSource<Operation?>? _policyChoice;
    private Operation[] _recommendedOperations = [];
    private static readonly PolicyOption[] Policies =
    [
        new("↯", "Minimum-write defrag", "Prioritizes fragmented files, preserves feasible anchors, and relocates blockers within the selected scope.", Operation.MinimumWrite),
        new("✦", "Windows automatic", "Lets Windows select supported whole-volume maintenance for the detected media and current volume state.", Operation.Automatic),
        new("↻", "Windows defrag", "Asks Windows to defragment the whole volume where supported. File scope, exclusions, custom fragment thresholds and write budgets are unsupported.", Operation.WindowsDefrag),
        new("▰", "Defragment files", "Makes eligible fragmented files contiguous without trying to reorganize the whole volume.", Operation.FilesOnly),
        new("⇤", "Pack + defragment", "Moves eligible files toward lower addresses while consolidating their extents. Higher write volume.", Operation.PackAndDefrag),
        new("≪", "Pack toward beginning", "Consolidates free space by moving allocated extents toward the start of the volume.", Operation.Pack),
        new("⌁", "ReTRIM", "Resends deallocation hints to supported SSDs and thin-provisioned storage; no file relocation.", Operation.ReTrim),
        new("⌂", "Directory locality", "Places files from the same directory near each other. Useful for directory-oriented access patterns.", Operation.DirectoryLocality),
        new("◷", "Order by modification time", "Places older and newer content in modification-time order across the volume.", Operation.Modified),
        new(".x", "Order by extension", "Groups files by extension, then by path. This rewrites layout for a specialized access pattern.", Operation.Extension),
        new("A↓", "Alphabetical layout", "Places files in path order. Predictable, but potentially write-intensive.", Operation.Alphabetical),
        new("▥", "Order by size", "Places files from smallest to largest. Specialized and potentially write-intensive.", Operation.Size),
        new("◴", "Order by creation time", "Places files in creation-time order. Specialized and potentially write-intensive.", Operation.Created),
        new("⇥", "Prepare for shrink", "Moves extents below a required boundary so the partition can be reduced.", Operation.PrepareShrink),
        new("▦", "Slab consolidation", "Asks Windows to consolidate slabs on supported thin-provisioned storage.", Operation.SlabConsolidate),
        new("M", "Optimize movable MFT", "Attempts to relocate movable MFT data. Advanced NTFS maintenance.", Operation.OptimizeMft),
        new("D", "Directory indexes", "Optimizes movable NTFS directory index streams.", Operation.DirectoryIndexes),
        new("0", "Prepare virtual disk · zero", "Fills available guest free space with zeros for a later host-side compact operation. Very write-intensive.", Operation.ZeroFreeSpace)
    ];
    private PolicyOption _selectedPolicy = Policies[0];
    public MainPage()
    {
        InitializeComponent();
        _scheduler = new GpuRenderScheduler(OnAnimationTick, InvalidateGpuCanvases);
        DiskMap.CreateResources += (sender, _) => { _map.CreateResources(sender); _scheduler.Wake(); };
        DiskMap.Draw += (sender, args) => _map.Draw(sender, args.DrawingSession);
        MapEffectsOverlay.CreateResources += (sender, _) => { _map.CreateOverlayResources(sender); _scheduler.Wake(); };
        MapEffectsOverlay.Draw += OnDrawMapEffectsOverlay;
        MapOverview.CreateResources += (sender, _) => { _overview.CreateResources(sender); _scheduler.Wake(); };
        MapOverview.Draw += (sender, args) => _overview.Draw(sender, args.DrawingSession, _map.Animation);
        DiskMap.SizeChanged += (_, _) => RedrawMap();
        MapEffectsOverlay.SizeChanged += (_, _) => InvalidateMapEffectsOverlayIfNeeded();
        OverviewContent.Scrolled += (_, _) => InvalidateMapEffectsOverlayIfNeeded();
        MapOverview.SizeChanged += (_, _) => RedrawOverview();
        DiskMap.NativeCanvasChanged += OnDiskMapNativeCanvasChanged;
        MapOverview.NativeCanvasChanged += OnMapOverviewNativeCanvasChanged;
        RestoreMapViewMode();
        ThemePicker.ItemsSource = new[] { "Follow Windows", "Light", "Dark" };
        _settingTheme = true;
        ThemePicker.SelectedItem = (Application.Current as App)?.ThemePreference switch
        {
            "Light" => "Light",
            "Dark" => "Dark",
            _ => "Follow Windows"
        };
        _settingTheme = false;
        ResourcePreset.ItemsSource = new[] { "Quiet · bounded maintenance", "Balanced · responsive", "Performance · full speed" };
        SnapshotModePicker.ItemsSource = new[]
        {
            "Protect snapshots (recommended)",
            "Block writes when snapshots exist",
            "Allow all operations (warn only)"
        };
        SnapshotModePicker.SelectedIndex = 0;
        FileRuleKind.ItemsSource = ExclusionRuleKind.ItemsSource = CompressionRuleKind.ItemsSource = new[] { "File", "Folder", "Wildcard", "Glob", "Regular expression" };
        FileRuleKind.SelectedIndex = ExclusionRuleKind.SelectedIndex = CompressionRuleKind.SelectedIndex = 0;
        CompressionModePicker.ItemsSource = CompressionModes.Supported.Select(CompressionModes.DisplayName).ToArray();
        CompressionModePicker.SelectedIndex = 1;
        InitializeInputs();
        RestoreSettings();
        RestoreCleanupSettings();
        _settingsLoaded = true;
        foreach (Switch toggle in new[] { IdleSwitch, AcSwitch, BackgroundSwitch })
            toggle.Toggled += OnSettingsValueChanged;
        PolicyList.ItemsSource = Policies; UpdateSelectedPolicy();
        _timer = Dispatcher.CreateTimer(); _timer.Interval = TimeSpan.FromSeconds(1); _timer.Tick += async (_, _) => await Poll();
        Loaded += async (_, _) => { if (Application.Current is App app) app.PaletteChanged += OnMapPaletteChanged; OnMapPaletteChanged(this, EventArgs.Empty); _timer.Start(); _ = CheckForUpdate(); await RefreshVolumes(); await AttachActiveJobs(); };
        Unloaded += (_, _) => { _timer.Stop(); if (Application.Current is App app) app.PaletteChanged -= OnMapPaletteChanged; };
    }
    internal void AttachWindow(WinUIWindow? window)
    {
        DetachWindowHooks();
        _scheduler.AttachWindow(window);
        _winUiWindow = window;
        if (window == null || Volatile.Read(ref _shuttingDown) != 0) return;
        try
        {
            _appWindow = window.AppWindow;
            if (_appWindow != null) _appWindow.Closing += OnAppWindowClosing;
        }
        catch { _appWindow = null; }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _windowsShutdownHook = WindowsShutdown.RegisterWindowShutdown(hwnd, OnWindowsEndSession);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    private void DetachWindowHooks()
    {
        if (_appWindow != null)
        {
            _appWindow.Closing -= OnAppWindowClosing;
            _appWindow = null;
        }
        _windowsShutdownHook?.Dispose();
        _windowsShutdownHook = null;
    }

    private void OnWindowsEndSession()
    {
        _systemShutdown = true;
        _allowClose = true;
        Shutdown();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || _systemShutdown || Volatile.Read(ref _shuttingDown) != 0) return;
        args.Cancel = true;
        if (_closingPromptActive) return;
        _closingPromptActive = true;
        _ = HandleCloseRequestAsync();
    }

    private async Task HandleCloseRequestAsync()
    {
        try
        {
            bool hasWork = _submitting || await HasRunningOrQueuedWorkAsync();
            if (!hasWork)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    if (await _client.StopIdleWorker(timeout.Token))
                    {
                        _stopWorkerOnExit = true;
                        _workerAlreadyHandled = true;
                        CloseWindowNow();
                        return;
                    }
                    hasWork = true;
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Debug.WriteLine(exception);
                    _stopWorkerOnExit = true;
                    _workerAlreadyHandled = true;
                    CloseWindowNow();
                    return;
                }
            }

            if (Volatile.Read(ref _shuttingDown) != 0) return;

            const string stopWorkAndExit = "Stop work and exit";
            const string keepRunningAndExit = "Keep running in background";
            string? choice = await DisplayActionSheetAsync(
                "Defragmentation work is currently running. Do you want to stop it?",
                "Cancel", null, stopWorkAndExit, keepRunningAndExit);

            if (Volatile.Read(ref _shuttingDown) != 0) return;

            if (choice == stopWorkAndExit)
            {
                FooterStatus.Text = "Stopping active work and shutting down workers…";
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await _client.ShutdownWorker(timeout.Token);
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Debug.WriteLine(exception);
                }
                _stopWorkerOnExit = true;
                _workerAlreadyHandled = true;
                CloseWindowNow();
            }
            else if (choice == keepRunningAndExit)
            {
                _stopWorkerOnExit = false;
                _workerAlreadyHandled = true;
                CloseWindowNow();
            }
        }
        finally
        {
            _closingPromptActive = false;
        }
    }

    private async Task<bool> HasRunningOrQueuedWorkAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var active = await _client.GetActiveJobSummaries(timeout.Token);
            return active.Length > 0;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(exception);
            return _volumeSessions.Values.Any(HasActiveJob);
        }
    }

    private void CloseWindowNow()
    {
        _allowClose = true;
        if (_winUiWindow != null) _winUiWindow.Close();
        else if (Window != null) Application.Current?.CloseWindow(Window);
    }

    internal void Shutdown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0) return;
        _timer.Stop();
        _scheduler.Dispose();
        DetachWindowHooks();
        _winUiWindow = null;
        if (_diskMapNativeCanvas != null)
        {
            _diskMapNativeCanvas.EffectiveViewportChanged -= OnDiskMapEffectiveViewportChanged;
            _diskMapNativeCanvas = null;
        }
        _mapInput?.Dispose(); _mapInput = null;
        _overviewInput?.Dispose(); _overviewInput = null;
        _map.Dispose();
        _overview.Dispose();
        SaveDesktopSettings();
        if (_systemShutdown)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                Task.Run(() => _client.ShutdownWorker(timeout.Token)).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
            return;
        }
        if (!_workerAlreadyHandled && _stopWorkerOnExit)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task.Run(() => _client.StopIdleWorker(timeout.Token)).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
        if (!_stopWorkerOnExit || _updateOnExit is not { } prepared) return;
        try
        {
            ReleaseUpdater.LaunchPreparedUpdate(prepared, "Tedd.Defrag.Desktop.exe", [], restartAfterUpdate: false);
            _updateOnExit = null;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    private bool OnAnimationTick(float dt) => _map.Animation.Step(dt);

    private void InvalidateGpuCanvases()
    {
        if (Volatile.Read(ref _shuttingDown) != 0) return;
        DiskMap.Invalidate();
        MapOverview.Invalidate();
        InvalidateMapEffectsOverlayIfNeeded();
    }

    private void InvalidateMapEffectsOverlayIfNeeded()
    {
        if (Volatile.Read(ref _shuttingDown) != 0) return;
        if (_map.HasOverlayEffects || _overlayHadContent)
            MapEffectsOverlay.Invalidate();
    }

    private void OnDrawMapEffectsOverlay(Microsoft.Graphics.Canvas.UI.Xaml.CanvasControl sender, Microsoft.Graphics.Canvas.UI.Xaml.CanvasDrawEventArgs args)
    {
        if (!OverviewContent.IsVisible || !_map.HasOverlayEffects)
        {
            _overlayHadContent = false;
            return;
        }

        var mapCanvas = DiskMap.NativeCanvas;
        if (mapCanvas == null || !mapCanvas.IsLoaded || !sender.IsLoaded || mapCanvas.ActualWidth <= 1 || mapCanvas.ActualHeight <= 1)
        {
            _overlayHadContent = false;
            return;
        }

        System.Numerics.Vector2 mapOffset;
        global::Windows.Foundation.Rect? visibleClip = null;
        try
        {
            var origin = mapCanvas.TransformToVisual(sender).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            mapOffset = new System.Numerics.Vector2((float)origin.X, (float)origin.Y);

            if (OverviewContent.Handler?.PlatformView is Microsoft.UI.Xaml.FrameworkElement scrollElement &&
                scrollElement.IsLoaded && scrollElement.ActualWidth > 1 && scrollElement.ActualHeight > 1)
            {
                var scrollOrigin = scrollElement.TransformToVisual(sender).TransformPoint(new global::Windows.Foundation.Point(0, 0));
                visibleClip = new global::Windows.Foundation.Rect(scrollOrigin.X, scrollOrigin.Y, scrollElement.ActualWidth, scrollElement.ActualHeight);
            }
        }
        catch
        {
            _overlayHadContent = false;
            return;
        }

        _overlayHadContent = _map.DrawOverlay(sender, args.DrawingSession, mapOffset, (float)mapCanvas.ActualWidth, (float)mapCanvas.ActualHeight, visibleClip);
    }

    private void SyncOverviewAnimationBounds(bool snap = false)
    {
        if (_overview.TotalClusters <= 0)
        {
            _map.Animation.SetOverviewRange(0f, 1f, snap: true);
            return;
        }
        float start = (float)((double)_overview.StartCluster / _overview.TotalClusters);
        float end = (float)((double)(_overview.StartCluster + _overview.ClusterCount) / _overview.TotalClusters);
        _map.Animation.SetOverviewRange(start, end, snap: snap);
    }

    private void RedrawMap()
    {
        if (Volatile.Read(ref _shuttingDown) != 0) return;
        if (DiskMap.Width > 0 && DiskMap.Height > 0)
            _map.SetViewport((float)DiskMap.Width, (float)DiskMap.Height);
        MapEmptyMessage.Text = _map.EmptyMessage;
        MapEmptyMessage.IsVisible = _map.Cells.Length == 0;
        _scheduler.Wake();
    }

    private void RedrawOverview()
    {
        if (Volatile.Read(ref _shuttingDown) != 0) return;
        if (MapOverview.Width > 0)
            _overview.SetViewport((float)MapOverview.Width);
        SyncOverviewAnimationBounds();
        _scheduler.Wake();
    }

    private void RestoreMapViewMode()
    {
        string saved = Preferences.Default.Get(MapViewModePreferenceKey, nameof(MapViewMode.Linear));
        _map.ViewMode = Enum.TryParse<MapViewMode>(saved, out var mode) ? mode : MapViewMode.Linear;
        UpdateMapModeButtons();
    }

    private void SetMapViewMode(MapViewMode mode)
    {
        if (_map.ViewMode == mode) return;
        _map.ViewMode = mode;
        Preferences.Default.Set(MapViewModePreferenceKey, mode.ToString());
        _hoveredMapCell = -1;
        _map.ClearHover();
        UpdateMapModeButtons();
        RedrawMap();
    }

    private void UpdateMapModeButtons()
    {
        SetModeButtonStyle(ModeLinearButton, _map.ViewMode == MapViewMode.Linear);
        SetModeButtonStyle(ModeHilbertButton, _map.ViewMode == MapViewMode.Hilbert);
        SetModeButtonStyle(ModeRadialButton, _map.ViewMode == MapViewMode.Radial);
    }

    private static void SetModeButtonStyle(Button button, bool active)
    {
        if (active)
        {
            button.SetDynamicResource(Button.BackgroundColorProperty, "NavSelected");
            button.SetDynamicResource(Button.TextColorProperty, "Accent");
        }
        else
        {
            button.BackgroundColor = Colors.Transparent;
            button.SetDynamicResource(Button.TextColorProperty, "Muted");
        }
    }

    private void OnMapModeLinear(object? sender, EventArgs e) => SetMapViewMode(MapViewMode.Linear);
    private void OnMapModeHilbert(object? sender, EventArgs e) => SetMapViewMode(MapViewMode.Hilbert);
    private void OnMapModeRadial(object? sender, EventArgs e) => SetMapViewMode(MapViewMode.Radial);
    private async Task CheckForUpdate()
    {
        if (_updateCheckStarted) return;
        _updateCheckStarted = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            AvailableRelease? release = await ReleaseUpdater.CheckForUpdateAsync(timeout.Token);
            if (release is null || Volatile.Read(ref _shuttingDown) != 0) return;
            const string installNow = "Install now";
            const string installOnExit = "Install when I exit";
            string? choice = await DisplayActionSheetAsync(
                $"Tedd.Defrag {release.DisplayVersion} is available.",
                "Later", null, installNow, installOnExit);
            if (choice is not (installNow or installOnExit)) return;
            await PrepareUpdate(release, choice == installNow);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            FooterStatus.Text = "Update check unavailable · the application remains ready";
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }
    private async Task PrepareUpdate(AvailableRelease release, bool installNow)
    {
        UpdateProgressPanel.IsVisible = true;
        UpdateDownloadProgress.Progress = 0;
        try
        {
            var progress = new Progress<UpdateProgress>(update =>
            {
                UpdateStatus.Text = update.Message;
                if (update.Fraction is { } fraction) UpdateDownloadProgress.Progress = Math.Clamp(fraction, 0, 1);
            });
            PreparedUpdate prepared = await ReleaseUpdater.PrepareUpdateAsync(release, progress: progress);
            if (Volatile.Read(ref _shuttingDown) != 0) return;
            if (installNow)
            {
                try { await _client.Send(new("stop")); }
                catch (TimeoutException) { }
                catch (InvalidOperationException exception)
                {
                    _updateOnExit = prepared;
                    await DisplayAlertAsync("Update deferred", exception.Message + " The update will install when the application exits.", "OK");
                    return;
                }
                UpdateStatus.Text = "Starting installer…";
                ReleaseUpdater.LaunchPreparedUpdate(prepared, "Tedd.Defrag.Desktop.exe", [], restartAfterUpdate: true);
                Environment.Exit(0);
            }
            _updateOnExit = prepared;
            UpdateStatus.Text = $"Tedd.Defrag {release.DisplayVersion} is ready and will install when the application exits";
            UpdateDownloadProgress.Progress = 1;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            UpdateStatus.Text = "Update failed · the application remains ready";
            System.Diagnostics.Debug.WriteLine(exception);
            if (Volatile.Read(ref _shuttingDown) == 0)
                await DisplayAlertAsync("Update failed", exception.Message, "Close");
        }
    }
    private async Task RefreshVolumes()
    {
        if (_refreshing || _submitting) return;
        _refreshing = true;
        try
        {
            var volumes = await Task.Run(VolumeDiscovery.List);
            _volumes = volumes;
            VolumesPanel.Children.Clear();
            foreach (var volume in volumes) AddVolume(volume);
            if (_volume != null && volumes.FirstOrDefault(v => v.Id == _volume.Id) is { } current)
                _volume = current;
            else
            {
                string? systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
                SelectVolume(volumes.FirstOrDefault(v => v.Root.Equals(systemRoot, StringComparison.OrdinalIgnoreCase) && FileSystemCapabilities.IsSupported(v.FileSystem))
                    ?? volumes.FirstOrDefault(v => FileSystemCapabilities.IsSupported(v.FileSystem)) ?? volumes.FirstOrDefault());
            }
            if (volumes.Length == 0)
            {
                var empty = new Label { Text = "No available volumes", FontSize = 11 };
                empty.SetDynamicResource(Label.TextColorProperty, "SubtleText");
                VolumesPanel.Children.Add(empty);
            }
            UpdateVolumeActions();
        }
        catch (Exception e) { FooterStatus.Text = e.Message; }
        finally { _refreshing = false; }
    }
    private async Task AttachActiveJobs()
    {
        try
        {
            var jobs = await _client.GetActiveJobs();
            VolumeInfo? focus = null;
            foreach (var snapshot in jobs
                .GroupBy(job => VolumeKey(job.Volume), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderBy(job => job.State == JobState.Queued).ThenByDescending(job => job.UpdatedAt).First())
                .OrderBy(job => job.State == JobState.Queued).ThenByDescending(job => job.UpdatedAt))
            {
                var volume = _volumes.FirstOrDefault(candidate =>
                    VolumeKey(candidate.Root).Equals(VolumeKey(snapshot.Volume), StringComparison.OrdinalIgnoreCase));
                if (volume == null) continue;
                var session = SessionFor(volume);
                session.JobId = snapshot.Id;
                session.AttachedExistingJob = true;
                Apply(snapshot, session);
                focus ??= volume;
            }
            if (focus != null) SelectVolume(focus);
        }
        catch (TimeoutException)
        {
            // No broker is running, so persisted nonterminal snapshots are stale
            // until a worker explicitly resumes or terminates them.
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            FooterStatus.Text = $"Active-job synchronization unavailable · {exception.Message}";
        }
    }
    private void AddVolume(VolumeInfo volume)
    {
        var button = new Button { Text = $"▣  {volume.Root[..2]}   {volume.Label}", FontSize = 12, Padding = new Thickness(10, 12),
            HorizontalOptions = LayoutOptions.Fill, BindingContext = volume.Id };
        button.SetDynamicResource(Button.BackgroundColorProperty, "ButtonSurface");
        button.Clicked += (_, _) => SelectVolume(volume); VolumesPanel.Children.Add(button);
    }
    private void SelectVolume(VolumeInfo? volume)
    {
        CancelMapInteraction();
        _volume = volume;
        _map.BytesPerCluster = volume?.BytesPerCluster ?? 0;
        _map.SetRegion(0, 0, 0, []);
        PolicyList.ItemsSource = Policies.Where(p => volume != null && FileSystemCapabilities.Supports(volume.FileSystem, p.Operation)).ToArray();
        if (volume != null && !FileSystemCapabilities.Supports(volume.FileSystem, _selectedPolicy.Operation))
        {
            _selectedPolicy = Policy(Operation.Automatic); UpdateSelectedPolicy();
        }
        _overview.Cells = []; _overview.TotalClusters = _overview.StartCluster = _overview.ClusterCount = 0;
        ClearFileHighlight(); ClusterOverlay.IsVisible = false; DiagnosticsOverlay.IsVisible = false; ReportOverlay.IsVisible = false;
        _map.EmptyMessage = volume == null ? "Connect a volume and refresh to begin." :
            FileSystemCapabilities.IsSupported(volume.FileSystem) ? "Analyze this volume to visualize its layout." : "Select an NTFS, ReFS, FAT or FAT32 volume to analyze.";
        RedrawMap(); RedrawOverview();
        bool supported = volume != null && FileSystemCapabilities.IsSupported(volume.FileSystem);
        SetModeBadge(volume == null ? "NO VOLUME" : supported ? "READY" : "UNSUPPORTED", "BadgeSurface", "BadgeLine", "BadgeText");
        VolumeTitle.Text = volume == null ? "Select a volume" : $"{volume.Root[..2]}  {volume.Label}";
        VolumeSubtitle.Text = UiTextFormatter.FormatVolumeSubtitle(volume, null, false, 0, false);
        MapSubtitle.Text = UiTextFormatter.FormatMapSubtitle(null, false, false, 0, false);
        MapScanProgress.IsVisible = false;
        MapScanProgress.Progress = 0;
        MapNotice.IsVisible = false;
        MapNotice.Text = "";
        CompressionNotice.Text = volume == null || volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
            ? "Optional NTFS compression applied before analysis."
            : $"{volume.Root} uses {volume.FileSystem}. Compression targets are skipped on non-NTFS volumes.";
        TopologyText.Text = volume == null ? "" : string.Join(", ", volume.Resources) + " (" + volume.TopologyConfidence + ")";
        UpdateSnapshotStatusDisplay(volume, volume != null && _volumeSessions.TryGetValue(volume.Id, out var existingSession) ? existingSession : null);
        FreeMetric.Text = volume == null ? "—" : Format.Bytes(volume.FreeBytes);
        CapacityDetail.Text = volume == null ? "Select a volume" : $"of {Format.Bytes(volume.SizeBytes)}";
        FragmentMetric.Text = "—"; StreamDetail.Text = "Awaiting analysis"; MovedMetric.Text = "0 B";
        FileList.ItemsSource = null; CompressedFileList.ItemsSource = null;
        FragmentedListSummary.Text = "Available after analysis";
        CompressedSectionCard.IsVisible = volume == null || volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        CompressionInventorySummary.Text = volume?.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) == true
            ? "Available after analysis" : "NTFS only";
        ActivitySpinner.IsVisible = ActivitySpinner.IsRunning = false;
        ActivityElapsed.IsVisible = false;
        JobTitle.Text = "Ready when you are";
        JobMessage.Text = supported || volume == null ? "Analyze this volume to inspect fragmentation and layout." : "Analysis and optimization require an NTFS, ReFS, FAT or FAT32 volume.";
        JobProgress.Progress = 0; ProgressText.Text = "READY";
        WarningsCard.IsVisible = false; WarningsPanel.IsVisible = false; WarningsToggleButton.Text = "Show"; WarningsText.Text = "";
        PauseButton.IsEnabled = CancelButton.IsEnabled = false;
        DetailsButton.IsVisible = ViewReportButton.IsVisible = false;
        PhaseProgressPanel.IsVisible = false;
        BudgetDetail.Text = "No data moved yet";
        RecommendationDetailsPanel.IsVisible = false;
        RecommendationDetailsToggle.IsVisible = false;
        RecommendationDetailsToggle.Text = "Show details";
        UpdateRange();
        RenderRecommendation(null);
        FooterStatus.Text = UiTextFormatter.FormatFooterStatus(null, volume);
        if (volume != null && _volumeSessions.TryGetValue(volume.Id, out var session) && session.Snapshot != null)
        {
            Render(session);
            PresentCompletionIfNeeded(session);
        }
        UpdateVolumeActions();
        _ = Poll();
        if (volume != null && EffectiveSnapshots(volume, CurrentSession) is null or { State: SnapshotDetectionState.Unknown })
            _ = TryRefreshSnapshotsFromRunningBroker(volume);
    }
    private void SetModeBadge(string text, string surfaceKey, string lineKey, string textKey)
    {
        ModeBadge.Text = text;
        ModeBadgeBorder.SetDynamicResource(Border.BackgroundProperty, surfaceKey);
        ModeBadgeBorder.SetDynamicResource(Border.StrokeProperty, lineKey);
        ModeBadge.SetDynamicResource(Label.TextColorProperty, textKey);
    }
    private void UpdateVolumeActions()
    {
        UpdateInputApplicability();
        var session = CurrentSession;
        bool jobActive = HasActiveJob(session);
        bool showJobControls = !_submitting && jobActive;
        PauseButton.IsVisible = CancelButton.IsVisible = showJobControls;
        PauseButton.IsEnabled = CancelButton.IsEnabled = showJobControls;
        PauseButton.Text = session?.Snapshot?.Id == session?.JobId && session?.Snapshot?.State == JobState.Paused ? "Resume" : "Pause";
        DetailsButton.IsVisible = session?.Snapshot != null || _submitting;
        ViewReportButton.IsVisible = !_submitting && session?.Snapshot is { IsTerminal: true };
        bool available = !_submitting && !_managingSnapshots && !jobActive && _volume != null && FileSystemCapabilities.IsSupported(_volume.FileSystem);
        AnalyzeButton.IsEnabled = available && InvalidInput(Operation.Analyze) == null;
        PreviewButton.IsEnabled = OptimizeButton.IsEnabled = available && InvalidInput(_selectedPolicy.Operation) == null && FileSystemCapabilities.Supports(_volume!.FileSystem, _selectedPolicy.Operation);
        bool supportsVss = _volume != null && (FileSystemCapabilities.IsNtfs(_volume.FileSystem) || FileSystemCapabilities.IsRefs(_volume.FileSystem));
        bool canManageSnapshots = !_submitting && !_managingSnapshots && !jobActive && supportsVss;
        if (CreateSnapshotButton != null) CreateSnapshotButton.IsEnabled = canManageSnapshots;
        if (ClearSnapshotsButton != null)
            ClearSnapshotsButton.IsEnabled = canManageSnapshots && EffectiveSnapshots(_volume, session) is not { State: SnapshotDetectionState.None };
        var invalid = InvalidInput(_selectedPolicy.Operation);
        SettingsInputError.Text = invalid == null ? "" : $"{invalid.FieldName}: {invalid.Error}";
        SettingsInputError.IsVisible = invalid != null;
        ReviewInputButton.IsVisible = invalid != null;
        var settingsInvalid = invalid ?? (ParallelEntry?.IsInputValid == false ? ParallelEntry : null);
        SettingsPageInputError.Text = settingsInvalid == null ? "" : $"{settingsInvalid.FieldName}: {settingsInvalid.Error}";
        SettingsPageInputError.IsVisible = settingsInvalid != null;
        RecommendationSteps.IsEnabled = AnalyzeButton.IsEnabled;
        RecommendationButton.IsEnabled = RecommendationSteps.IsEnabled && CurrentSession?.LayoutSnapshot == null;
        foreach (var button in VolumesPanel.Children.OfType<Button>())
        {
            button.IsEnabled = !_submitting;
            string? id = button.BindingContext as string;
            bool selected = Equals(id, _volume?.Id);
            bool active = id != null && _volumeSessions.TryGetValue(id, out var volSession) && HasActiveJob(volSession);
            if (id != null && _volumes.FirstOrDefault(v => v.Id == id) is { } vol)
                button.Text = $"{(active ? "●" : "▣")}  {vol.Root[..2]}   {vol.Label}";
            button.SetDynamicResource(Button.BackgroundColorProperty, selected ? "NavSelected" : "ButtonSurface");
        }
    }
    private JobRequest Request(Operation operation, bool preview)
    {
        var volume = _volume ?? throw new InvalidOperationException("Select an available NTFS, ReFS, FAT or FAT32 volume first.");
        FileSystemCapabilities.Validate(volume.FileSystem, operation);
        var request = new JobRequest { Volume = volume.Root, Operation = operation, Preview = preview,
            SelectedPaths = _fileRules.Select(item => item.Rule).ToArray(),
            Exclusions = _exclusionRules.Select(item => item.Rule).ToArray(),
            CompressionTargets = _compressionRules.Select(item => item.Target).ToArray(),
            CompressionExcludedExtensions = _compressionExcludedExtensions.ToArray(),
            Resources = new() { CpuPercent = (int)CpuSlider.Value, MemoryMiB = (int)MemoryEntry.Value, IoMiBPerSecond = (int)IoEntry.Value,
                CompressionWorkers = (int)CompressionWorkersEntry.Value,
                ScanWorkers = (int)ScanWorkersEntry.Value, PlanningWorkers = (int)PlanningWorkersEntry.Value,
                MoveQueueDepth = (int)MoveQueueEntry.Value,
                VerifyMoves = VerifyMovesSwitch.IsToggled,
                AffinityMask = AffinityEntry.Value,
                IdleOnly = IdleSwitch.IsToggled, AcOnly = AcSwitch.IsToggled, Background = BackgroundSwitch.IsToggled },
            Snapshots = CurrentSnapshotPolicy(),
            MaxMoveBytes = InputBytes(BudgetEntry), MaxMinutes = (int)MinutesEntry.Value,
            MinimumFragments = MinFragmentsEntry.IsInputValid ? (int)MinFragmentsEntry.Value : 20,
            MinimumFileBytes = InputBytes(MinFileSizeEntry), MaximumFileBytes = InputBytes(MaxFileSizeEntry),
            ShrinkBoundaryBytes = operation == Operation.PrepareShrink ? InputBytes(BoundaryEntry) : 0,
            ConfirmVirtualDiskZeroing = operation == Operation.ZeroFreeSpace && !preview,
            AllowSsdRelocation = !preview // The run confirmation below explicitly discloses SSD/unknown-media relocation.
        };
        request.Validate(); return request;
    }
    private async Task Submit(Operation operation, bool preview)
    {
        if (_submitting || HasActiveJob(CurrentSession)) return;
        UpdateInputApplicability();
        if (InvalidInput(operation) is { } invalid)
        {
            ShowPage(PageView.Settings);
            if (invalid == SnapshotMaxFragmentEntry)
            {
                SnapshotAdvancedPanel.IsVisible = true;
                SnapshotAdvancedToggle.Text = "Hide options";
            }
            else AdvancedPanel.IsVisible = true;
            invalid.Focus();
            return;
        }
        _submitting = true; UpdateVolumeActions();
        try
        {
            var request = Request(operation, preview);
            if (!preview)
            {
                var effectiveVolume = EffectiveVolumeWithSnapshots(_volume!, CurrentSession);
                if (!request.Snapshots.ClearBeforeAndCreateAfter &&
                    SnapshotPolicy.CheckExecutionPolicy(request, effectiveVolume) is { } snapshotBlock)
                {
                    if (await DisplayAlertAsync("Blocked by snapshot settings", snapshotBlock, "Open Settings", "Close"))
                        ShowPage(PageView.Settings);
                    return;
                }
                string details = operation == Operation.ZeroFreeSpace ?
                    "Pre-zeroing is for virtual-disk workflows that require it. It can expand thin storage and consume host capacity; it does not compact the disk itself." :
                    $"Run {_selectedPolicy.Name} on {request.Volume}, with {Limit(request.MaxMoveBytes, Format.Bytes, "no relocation limit")} and {Limit(request.MaxMinutes, n => $"{n}-minute limit", "no time limit")}?";
                details += operation == Operation.ZeroFreeSpace
                    ? "\n\nScope: free space on the entire volume."
                    : request.SelectedPaths.Length == 0
                    ? "\n\nScope: entire volume, subject to exclusions and file-size limits."
                    : $"\n\nScope: included files only ({request.SelectedPaths.Length:N0} rules). Other files will not be moved.";
                if (_volume?.SeekPenalty != true && operation is not (Operation.ReTrim or Operation.SlabConsolidate or Operation.Automatic or Operation.ZeroFreeSpace))
                    details += "\n\nThis is SSD or unknown media. Relocation adds writes. Greater logical contiguity can reduce host I/O requests, but the device controls internal placement. Review the previewed write estimate.";
                if (request.Snapshots.ClearBeforeAndCreateAfter && SnapshotPolicy.HasMutatingWork(request))
                {
                    details += $"\n\nSnapshots: Existing Volume Shadow Copies on {effectiveVolume.Root} will be permanently cleared before optimization begins, and a new shadow copy will be created after optimization finishes.";
                }
                else if (effectiveVolume.Snapshots is { HasSnapshots: true } activeSnapshots)
                {
                    details += "\n\n" + SnapshotPolicy.FormatWarning(effectiveVolume.Root, activeSnapshots);
                    if (SnapshotPolicy.IsProtectionActive(request, effectiveVolume))
                        details += " " + SnapshotPolicy.FormatProtectionActiveWarning(request, effectiveVolume);
                }
                else if (effectiveVolume.Snapshots is { State: SnapshotDetectionState.Unknown })
                {
                    details += $"\n\nVolume Shadow Copy status will be verified by the elevated worker before changes begin (mode: {request.Snapshots.Mode}).";
                }
                if (request.CompressionTargets.Length > 0 && _volume?.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) == true)
                    details += $"\n\n{request.CompressionTargets.Length:N0} compression target rules will be applied before the MFT is read. Compression can rewrite each matched file; {request.CompressionExcludedExtensions.Length:N0} excluded extensions will be ignored.";
                else if (request.CompressionTargets.Length > 0)
                    details += $"\n\n{request.CompressionTargets.Length:N0} compression target rules are configured, but {request.Volume} uses {_volume?.FileSystem}. Compression will be skipped and {_selectedPolicy.Name} will continue.";
                var cleanupPlan = await PlanCleanupBeforeDefrag(request.Volume);
                details += DescribeCleanupPlan(cleanupPlan);
                if (!await DisplayAlertAsync("Review disk operation", details, "Start job", "Cancel")) return;
                await RunCleanupBeforeDefrag(cleanupPlan);
            }
            OptimizeButton.IsEnabled = false;
            ActivitySpinner.IsVisible = ActivitySpinner.IsRunning = true;
            ActivityElapsed.Text = "00:00:00"; ActivityElapsed.IsVisible = true;
            JobTitle.Text = $"Starting {UiTextFormatter.OperationName(operation).ToLowerInvariant()}…";
            JobMessage.Text = "Connecting to background worker…";
            JobProgress.Progress = 0;
            ProgressText.Text = "STARTING";
            SetModeBadge("STARTING", "NoticeSurface", "NoticeLine", "Accent");
            FooterStatus.Text = $"●  {request.Volume} · Starting {UiTextFormatter.OperationName(operation).ToLowerInvariant()}…";
            var session = CurrentSession ?? throw new InvalidOperationException("Select an available NTFS, ReFS, FAT or FAT32 volume first.");
            session.JobId = (await _client.Send(new("submit", Job: request), startBroker: true)).Id;
            session.AttachedExistingJob = false;
            session.AwaitingReport = session.JobId;
            // The terminal snapshot holds only the final layout, so retain the pre-job map for the report.
            session.CaptureReportLayout = !preview && operation != Operation.Analyze;
            session.ReportBeforeCells = session.CaptureReportLayout && session.Cells.Length > 0 ? session.Cells.ToArray() : null;
            DiagnosticsTitle.Text = JobTitle.Text; DiagnosticsCount.Text = "Queued";
            DiagnosticsElapsed.Text = "00:00:00"; DiagnosticsProgress.Progress = 0;
            DiagnosticsProcessors.Text = DiagnosticsThreads.Text = DiagnosticsCpu.Text = DiagnosticsMemory.Text = "—";
            DiagnosticsPlanned.Text = DiagnosticsCompleted.Text = DiagnosticsFailed.Text = "0"; DiagnosticsRelocated.Text = "0 B";
            CompressionDetailsCard.IsVisible = false;
            RenderPhase(null, ScanStatus, ScanProgress, ScanRate, ScanWorkers, ScanRequests);
            RenderPhase(null, PlanningStatus, PlanningProgress, PlanningRate, PlanningWorkers, PlanningRequests);
            RenderPhase(null, ExecutionStatus, ExecutionProgress, ExecutionRate, ExecutionWorkers, ExecutionRequests, ExecutionBytes);
            DiagnosticsBusy.IsRunning = true;
            ResetMapView(); FooterStatus.Text = $"●  {request.Volume} · {UiTextFormatter.OperationName(operation)} started"; await Poll();
        }
        catch (Exception e)
        {
            ActivitySpinner.IsVisible = ActivitySpinner.IsRunning = false;
            if (CurrentSession is { Snapshot: not null } existing) Render(existing);
            else
            {
                ActivityElapsed.IsVisible = false;
                JobTitle.Text = "Ready when you are";
                JobMessage.Text = "Analyze this volume to inspect fragmentation and layout.";
                ProgressText.Text = "READY";
                SetModeBadge("READY", "BadgeSurface", "BadgeLine", "BadgeText");
            }
            await DisplayAlertAsync("Job could not start", e.Message, "Close");
            FooterStatus.Text = $"●  {e.Message}";
        }
        finally { _submitting = false; UpdateVolumeActions(); }
    }
    private async Task Poll()
    {
        var session = CurrentSession;
        if (session?.Snapshot is { } snapshot) UpdateElapsed(snapshot, session);
        if (_polling || session == null || session.JobId == Guid.Empty) return;
        _polling = true;
        try
        {
            Guid id = session.JobId; var reply = await _client.Send(new("get", Id: id));
            if (id == session.JobId && reply.Snapshot != null &&
                (reply.Snapshot.Id != session.Snapshot?.Id || reply.Snapshot.UpdatedAt != session.Snapshot.UpdatedAt ||
                    reply.Snapshot.State != session.Snapshot.State || reply.Snapshot.Message != session.Snapshot.Message))
                Apply(reply.Snapshot, session);
        }
        catch (Exception e) { FooterStatus.Text = e.Message; }
        finally { _polling = false; }
    }
    private void Apply(JobSnapshot snapshot, VolumeSession session)
    {
        var previous = session.Snapshot?.Id == snapshot.Id ? session.Snapshot : null;
        session.Snapshot = snapshot;
        session.SnapshotReceivedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (snapshot.ObservedAt.HasValue && snapshot.TotalBytes > 0) session.LayoutSnapshot = snapshot;
        if (snapshot.Snapshots != null) session.ObservedSnapshots = snapshot.Snapshots;
        if (snapshot.Map != null && !snapshot.Map.AsSpan().SequenceEqual(session.Cells)) session.Cells = snapshot.Map;
        if (session.CaptureReportLayout && session.ReportBeforeCells == null && snapshot.Id == session.AwaitingReport &&
            snapshot.ObservedAt.HasValue && snapshot.Map is { Length: > 0 } && snapshot.BytesMoved == 0)
            session.ReportBeforeCells = snapshot.Map.ToArray();
        if (snapshot.Files != null && (previous?.Files == null || !snapshot.Files.AsSpan().SequenceEqual(previous.Files)))
            session.Files = snapshot.Files.Select(f => new FileRow(f.Path, f.Extents, Format.Bytes(f.Bytes), f.Status)).ToArray();
        if (snapshot.CompressionObservedAt.HasValue || snapshot.CompressedFileCount > 0) session.CompressionSnapshot = snapshot;
        if (snapshot.CompressedFiles != null && (previous?.CompressedFiles == null || !snapshot.CompressedFiles.AsSpan().SequenceEqual(previous.CompressedFiles)))
            session.CompressedFiles = snapshot.CompressedFiles.Select(file => new CompressedFileRow(file.Path,
            file.CompressionType, Format.Bytes(file.Size), Format.Bytes(file.BytesSaved),
            file.Size > 0 ? Math.Clamp((double)file.BytesSaved / file.Size, 0, 1).ToString("P1") : "0.0%")).ToArray();
        if (!ReferenceEquals(session, CurrentSession)) return;
        Render(session);
        PresentCompletionIfNeeded(session);
    }
    private void Render(VolumeSession session)
    {
        var snapshot = session.Snapshot ?? throw new InvalidOperationException("The volume session has no snapshot.");
        var layout = session.LayoutSnapshot;
        // The sampled cells describe allocation, but the worker's volume geometry defines
        // the display bounds. This preserves leading and trailing free volume space.
        bool buildingMap = snapshot.ObservedAt == null && snapshot.Map != null;
        bool isScanning = snapshot.State == JobState.Scanning || (buildingMap && !snapshot.IsTerminal);
        bool isRunning = snapshot.State is JobState.Running or JobState.Planning;
        bool isActive = !snapshot.IsTerminal;
        bool isBusy = isActive && snapshot.State is not (JobState.Paused or JobState.WaitingForIdle);
        double scanProgress = Math.Clamp(snapshot.Progress, 0, 1);
        _map.BytesPerCluster = _volume?.BytesPerCluster ?? 0;
        _map.Animation.SetJobActivity(isScanning, isRunning, (float)scanProgress);
        MapScanProgress.IsVisible = isScanning;
        MapScanProgress.Progress = isScanning ? scanProgress : 0;
        if (isScanning || isRunning) _scheduler.Wake();
        long totalClusters = snapshot.TotalClusters > 0 ? snapshot.TotalClusters :
            layout?.TotalClusters > 0 ? layout.TotalClusters : session.Cells.Sum(cell => cell.Clusters);
        bool mapChanged = !ReferenceEquals(_overview.Cells, session.Cells) || _overview.TotalClusters != totalClusters;
        _overview.Cells = session.Cells; _overview.TotalClusters = totalClusters;
        if (totalClusters > 0 && (_map.TotalClusters != totalClusters || _map.ClusterCount == 0 || _map.ClusterCount == _map.TotalClusters))
        {
            if (mapChanged) ApplyBaseMap(session, totalClusters);
        }
        else if (totalClusters > 0 && mapChanged)
        {
            RedrawOverview();
            _ = LoadRegion(_map.StartCluster, _map.ClusterCount);
        }

        (string badgeSurface, string badgeLine, string badgeText) = snapshot.State switch
        {
            JobState.Completed or JobState.Scanning or JobState.Planning or JobState.Running or JobState.Queued => ("NoticeSurface", "NoticeLine", "Accent"),
            JobState.Failed or JobState.Interrupted => ("DangerSurface", "DangerText", "DangerText"),
            _ => ("BadgeSurface", "BadgeLine", "BadgeText")
        };
        SetModeBadge(UiTextFormatter.StateLabel(snapshot.State).ToUpperInvariant(), badgeSurface, badgeLine, badgeText);
        VolumeSubtitle.Text = UiTextFormatter.FormatVolumeSubtitle(_volume, layout?.ObservedAt, isScanning, scanProgress, snapshot.IsTerminal);
        MapSubtitle.Text = UiTextFormatter.FormatMapSubtitle(layout?.ObservedAt, isScanning, isRunning, scanProgress, snapshot.IsTerminal);

        if (layout?.TotalBytes > 0)
        {
            FreeMetric.Text = Format.Bytes(layout.FreeBytes);
            CapacityDetail.Text = $"of {Format.Bytes(layout.TotalBytes)}";
            FragmentMetric.Text = layout.FragmentedFiles.ToString("N0");
            double pct = layout.TotalFiles > 0 ? (double)layout.FragmentedFiles / layout.TotalFiles : 0;
            StreamDetail.Text = $"{pct:P1} of {layout.TotalFiles:N0} files";
        }
        MovedMetric.Text = snapshot.BytesMoved == 0 && snapshot.State is JobState.Queued or JobState.Scanning or JobState.Planning
            ? "0 B" : Format.Bytes(snapshot.BytesMoved);
        BudgetDetail.Text = snapshot.PlannedBytes > 0 ? $"of {Format.Bytes(snapshot.PlannedBytes)} planned" : snapshot.State switch
        {
            JobState.Queued or JobState.Scanning => "Analyzing before moving",
            JobState.Planning => "Planning moves",
            JobState.Paused or JobState.WaitingForIdle => UiTextFormatter.StateLabel(snapshot.State),
            _ => snapshot.BytesMoved > 0 ? $"{CompletedMovesLabel(snapshot)} moves completed" : "No data moved yet"
        };

        var (headline, detail) = UiTextFormatter.DescribeActivity(snapshot);
        ActivitySpinner.IsVisible = ActivitySpinner.IsRunning = isBusy;
        JobTitle.Text = headline;
        JobMessage.Text = detail;
        double overallProgress = snapshot.IsTerminal && snapshot.State is JobState.Completed or JobState.Partial
            ? 1 : Math.Clamp(snapshot.TotalProgress ?? snapshot.Progress, 0, 1);
        JobProgress.Progress = overallProgress;
        ProgressText.Text = UiTextFormatter.FormatProgressBadge(snapshot);
        ActivityElapsed.IsVisible = isActive || snapshot.ElapsedMilliseconds > 0;

        bool showPhase = isActive && (
            (snapshot.State == JobState.Running && snapshot.Diagnostics?.Execution != null) ||
            (snapshot.TotalProgress.HasValue && Math.Abs(snapshot.TotalProgress.Value - snapshot.Progress) > 0.02));
        PhaseProgressPanel.IsVisible = showPhase;
        if (showPhase)
        {
            PhaseProgress.Progress = Math.Clamp(snapshot.Progress, 0, 1);
            bool batch = snapshot.State == JobState.Running && snapshot.Diagnostics?.Execution != null;
            string phaseName = snapshot.State switch
            {
                JobState.Scanning => snapshot.Diagnostics?.Scan?.Phase ?? "Scan",
                JobState.Planning => snapshot.Diagnostics?.Planning?.Phase ?? "Planning",
                JobState.Running => batch ? "Current batch" : "Current step",
                _ => "Current step"
            };
            PhaseProgressText.Text = $"{phaseName}: {Math.Clamp(snapshot.Progress, 0, 1):P0}";
        }

        if (!ReferenceEquals(FileList.ItemsSource, session.Files)) FileList.ItemsSource = session.Files;
        if (session.Files is { Length: > 0 } fragmentedFiles)
        {
            FragmentedListSummary.Text = layout != null && layout.FragmentedFiles > fragmentedFiles.Length
                ? $"Top {fragmentedFiles.Length:N0} of {layout.FragmentedFiles:N0} fragmented files"
                : $"{fragmentedFiles.Length:N0} fragmented {(fragmentedFiles.Length == 1 ? "file" : "files")}";
        }
        else FragmentedListSummary.Text = layout?.ObservedAt.HasValue == true ? "No fragmented files found" : "Available after analysis";

        if (!ReferenceEquals(CompressedFileList.ItemsSource, session.CompressedFiles)) CompressedFileList.ItemsSource = session.CompressedFiles;
        CompressedSectionCard.IsVisible = _volume == null || _volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        if (_volume?.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) != true)
            CompressionInventorySummary.Text = "NTFS only";
        else if (session.CompressionSnapshot is { } inventory)
        {
            if (inventory.CompressedFileCount == 0)
                CompressionInventorySummary.Text = "No compressed files found";
            else
            {
                double savedRatio = inventory.CompressedLogicalBytes > 0
                    ? Math.Clamp((double)inventory.CompressedBytesSaved / inventory.CompressedLogicalBytes, 0, 1) : 0;
                string limited = inventory.CompressedFileCount > (session.CompressedFiles?.Length ?? 0)
                    ? $" · top {(session.CompressedFiles?.Length ?? 0):N0} shown" : "";
                CompressionInventorySummary.Text = $"{inventory.CompressedFileCount:N0} files · {Format.Bytes(inventory.CompressedBytesSaved)} saved ({savedRatio:P1}){limited}";
            }
        }
        else CompressionInventorySummary.Text = "Available after analysis";

        var warnings = snapshot.Warnings ?? [];
        WarningsCard.IsVisible = warnings.Length > 0;
        WarningsSummary.Text = warnings.Length == 1 ? "1 note from this run" : $"{warnings.Length:N0} notes from this run";
        WarningsText.Text = string.Join("\n", warnings);
        UpdateSnapshotStatusDisplay(_volume, session);

        FooterStatus.Text = UiTextFormatter.FormatFooterStatus(snapshot, _volume);
        RenderDiagnostics(snapshot);
        RenderRecommendation(layout);
        UpdateVolumeActions();
    }
    private void OnToggleFragmentedFiles(object? sender, EventArgs e)
    {
        FragmentedFilesPanel.IsVisible = !FragmentedFilesPanel.IsVisible;
        FragmentedToggleButton.Text = FragmentedFilesPanel.IsVisible ? "Hide" : "Show";
    }
    private void OnToggleCompressedFiles(object? sender, EventArgs e)
    {
        CompressedFilesPanel.IsVisible = !CompressedFilesPanel.IsVisible;
        CompressedToggleButton.Text = CompressedFilesPanel.IsVisible ? "Hide" : "Show";
    }
    private void OnToggleWarnings(object? sender, EventArgs e)
    {
        WarningsPanel.IsVisible = !WarningsPanel.IsVisible;
        WarningsToggleButton.Text = WarningsPanel.IsVisible ? "Hide" : "Show";
    }
    private void OnToggleRecommendationDetails(object? sender, EventArgs e)
    {
        RecommendationDetailsPanel.IsVisible = !RecommendationDetailsPanel.IsVisible;
        RecommendationDetailsToggle.Text = RecommendationDetailsPanel.IsVisible ? "Hide details" : "Show details";
    }
    private void OnToggleSystemMetrics(object? sender, EventArgs e)
    {
        SystemMetricsPanel.IsVisible = !SystemMetricsPanel.IsVisible;
        SystemMetricsToggle.Text = SystemMetricsPanel.IsVisible ? "Hide system & worker metrics" : "Show system & worker metrics";
    }
    private void OnToggleReportDetails(object? sender, EventArgs e)
    {
        ReportDetailsPanel.IsVisible = !ReportDetailsPanel.IsVisible;
        ReportDetailsToggle.Text = ReportDetailsPanel.IsVisible ? "Hide details" : "Show details";
    }
    private void OnTogglePatternHelp(object? sender, EventArgs e)
    {
        PatternHelpText.IsVisible = !PatternHelpText.IsVisible;
        PatternHelpToggle.Text = PatternHelpText.IsVisible ? "Hide pattern help" : "Pattern matching help";
    }
    private void OnToggleCompressionSettings(object? sender, EventArgs e)
    {
        CompressionSettingsPanel.IsVisible = !CompressionSettingsPanel.IsVisible;
        CompressionSettingsToggle.Text = CompressionSettingsPanel.IsVisible ? "Hide options" : "Show options";
    }
    private void OnToggleSnapshotAdvanced(object? sender, EventArgs e)
    {
        SnapshotAdvancedPanel.IsVisible = !SnapshotAdvancedPanel.IsVisible;
        SnapshotAdvancedToggle.Text = SnapshotAdvancedPanel.IsVisible ? "Hide options" : "Advanced options";
    }
    private void OnOpenLastReport(object? sender, EventArgs e)
    {
        if (CurrentSession is not { Snapshot: { IsTerminal: true } snapshot } session) return;
        ShowCompletionReport(snapshot, session.LastReportBeforeCells, session.LastReportAfterCells ?? session.Cells);
    }
    private void OnClearFileHighlight(object? sender, EventArgs e) => ClearFileHighlight();
    private void OnPerformanceDetails(object? sender, EventArgs e)
    {
        if (CurrentSession?.Snapshot is not { } snapshot) return;
        RenderDiagnostics(snapshot); DiagnosticsOverlay.IsVisible = true;
    }
    private void OnClosePerformanceDetails(object? sender, EventArgs e) => DiagnosticsOverlay.IsVisible = false;
    private static string TotalProgressLabel(JobSnapshot snapshot)
    {
        if (snapshot.TotalProgress is not { } total)
            return snapshot.IsTerminal ? "Total: unavailable" : "Total: calculating…";
        string percent = total is > 0 and < .01 ? "<1%" : Math.Clamp(total, 0, 1).ToString("P0");
        return $"Total{(total < 1 ? " (estimated)" : "")}: {percent}";
    }

    private static string CompletedMovesLabel(JobSnapshot snapshot)
    {
        // Older reports lack a completion counter. Only a drained queue has no pending attempts.
        int completed = snapshot.CompletedMoves ?? (snapshot.State is JobState.Completed or JobState.Partial or JobState.Cancelled
            ? snapshot.AttemptedMoves - snapshot.FailedMoves : snapshot.VerifiedMoves);
        return completed.ToString("N0");
    }
    private void RenderDiagnostics(JobSnapshot snapshot)
    {
        var d = snapshot.Diagnostics;
        var current = snapshot.State switch
        {
            JobState.Scanning => d?.Scan,
            JobState.Planning => d?.Planning,
            JobState.Running => d?.Execution,
            _ => null
        };
        DiagnosticsTitle.Text = snapshot.IsTerminal || current == null ? UiTextFormatter.DescribeActivity(snapshot).Headline : current.Phase;
        DiagnosticsBusy.IsRunning = !snapshot.IsTerminal && snapshot.State is not (JobState.Paused or JobState.WaitingForIdle);
        DiagnosticsProgress.Progress = Math.Clamp(snapshot.TotalProgress ?? snapshot.Progress, 0, 1);
        DiagnosticsCount.Text = TotalProgressLabel(snapshot) + (current?.Total > 0
            ? $" · {current.Completed:N0} / {current.Total:N0} {current.Unit} · step: {snapshot.Progress:P0}"
            : $" · {snapshot.Message}");
        DiagnosticsPause.Text = snapshot.State == JobState.Paused ? "Resume" : "Pause";
        DiagnosticsPause.IsEnabled = DiagnosticsCancel.IsEnabled = !snapshot.IsTerminal;
        DiagnosticsPause.IsVisible = DiagnosticsCancel.IsVisible = !snapshot.IsTerminal;
        UpdateElapsed(snapshot, CurrentSession);
        DiagnosticsProcessors.Text = d?.LogicalProcessors.ToString("N0") ?? "Not reported";
        DiagnosticsThreads.Text = d?.ProcessThreads.ToString("N0") ?? "Not reported";
        DiagnosticsCpu.Text = d == null ? "Not reported" : $"{d.CpuMilliseconds / 1000:N1} s / {snapshot.CpuPercent}%";
        DiagnosticsMemory.Text = d == null ? "Not reported" : Format.Bytes(d.PrivateBytes);
        DiagnosticsPlanned.Text = snapshot.PlannedMoves.ToString("N0");
        DiagnosticsCompleted.Text = CompletedMovesLabel(snapshot);
        DiagnosticsFailed.Text = snapshot.FailedMoves.ToString("N0");
        DiagnosticsRelocated.Text = Format.Bytes(snapshot.BytesMoved);
        bool showCompression = (!string.IsNullOrWhiteSpace(snapshot.CompressionStatus) &&
            !snapshot.CompressionStatus.Equals("Not configured", StringComparison.OrdinalIgnoreCase))
            || snapshot.CompressionFilesMatched > 0 || snapshot.CompressionFilesChanged > 0;
        CompressionDetailsCard.IsVisible = showCompression;
        CompressionDetailStatus.Text = string.IsNullOrWhiteSpace(snapshot.CompressionStatus) ? "Not configured" : snapshot.CompressionStatus;
        CompressionDetailCurrent.Text = string.IsNullOrWhiteSpace(snapshot.CompressionCurrentPath) ? "—" : snapshot.CompressionCurrentPath;
        CompressionDetailWaiting.Text = $"{snapshot.CompressionFilesWaiting:N0} files · {Format.Bytes(snapshot.CompressionBytesWaiting)}";
        CompressionDetailProcessed.Text = $"{snapshot.CompressionFilesProcessed:N0} / {snapshot.CompressionFilesMatched:N0} files";
        CompressionDetailQueuedBytes.Text = Format.Bytes(snapshot.CompressionBytesTotal);
        CompressionDetailProcessedBytes.Text = Format.Bytes(snapshot.CompressionBytesProcessed);
        CompressionDetailChanged.Text = $"{snapshot.CompressionFilesChanged:N0} files";
        CompressionDetailSkippedFailed.Text = $"{snapshot.CompressionFilesSkipped:N0} / {snapshot.CompressionFilesFailed:N0} files";
        string compressionRatio = snapshot.CompressionBytesProcessed > 0
            ? $" · {Math.Clamp(Math.Abs((double)snapshot.CompressionBytesSaved / snapshot.CompressionBytesProcessed), 0, 1):P1} of processed input"
            : "";
        CompressionDetailSaved.Text = Format.StorageDelta(snapshot.CompressionBytesSaved) + compressionRatio;
        RenderPhase(d?.Scan, ScanStatus, ScanProgress, ScanRate, ScanWorkers, ScanRequests);
        RenderPhase(d?.Planning, PlanningStatus, PlanningProgress, PlanningRate, PlanningWorkers, PlanningRequests);
        RenderPhase(d?.Execution, ExecutionStatus, ExecutionProgress, ExecutionRate, ExecutionWorkers, ExecutionRequests, ExecutionBytes);
    }
    private static void RenderPhase(WorkProgress? progress, Label status, Label completed, Label rate, Label workers, Label requests, Label? bytes = null)
    {
        status.Text = progress?.Phase ?? "Not started";
        completed.Text = progress == null ? "—" : progress.Total > 0 ? $"{progress.Completed:N0} / {progress.Total:N0} {progress.Unit}" : $"{progress.Completed:N0} {progress.Unit}";
        rate.Text = progress == null || progress.ElapsedMilliseconds <= 0 ? "—" : progress.BytesProcessed > 0
            ? $"{Format.Bytes((long)(progress.BytesProcessed * 1000d / progress.ElapsedMilliseconds))}/s"
            : $"{progress.Completed * 1000d / progress.ElapsedMilliseconds:N0} {progress.Unit}/s";
        workers.Text = progress == null ? "—" : $"{progress.ActiveWorkers:N0} / {progress.WorkerLimit:N0} · peak {progress.PeakWorkers:N0}";
        requests.Text = progress == null ? "—" : $"{progress.InFlightIo:N0} active · peak {progress.PeakIo:N0}";
        if (bytes != null) bytes.Text = progress == null || progress.BytesProcessed <= 0 ? "—" : Format.Bytes(progress.BytesProcessed);
    }
    private void UpdateElapsed(JobSnapshot snapshot, VolumeSession? session)
    {
        long elapsed = snapshot.ElapsedMilliseconds;
        if (!snapshot.IsTerminal && session?.Snapshot == snapshot && session.SnapshotReceivedAt != 0)
            elapsed += (long)System.Diagnostics.Stopwatch.GetElapsedTime(session.SnapshotReceivedAt).TotalMilliseconds;
        string formatted = FormatElapsed(elapsed);
        ActivityElapsed.Text = formatted;
        DiagnosticsElapsed.Text = formatted;
    }
    private static string FormatElapsed(long milliseconds)
    {
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return elapsed.TotalDays >= 1 ? $"{(int)elapsed.TotalDays}.{elapsed:hh\\:mm\\:ss}" : elapsed.ToString(@"hh\:mm\:ss");
    }
    private void RenderRecommendation(JobSnapshot? snapshot)
    {
        var volume = _volume;
        RecommendationMedia.Text = UiTextFormatter.MediaLabel(volume).ToUpperInvariant();
        int threshold = int.TryParse(MinFragmentsEntry?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int selectedThreshold) && selectedThreshold >= 2
            ? selectedThreshold : 20;
        RecommendationThreshold.Text = $"{threshold:N0}+ fragments";
        RecommendationPerformance.Text = "Not measured";
        RecommendationMetadata.Text = "Not measured";
        RecommendationSnapshots.Text = SnapshotPolicy.DescribeShort(EffectiveSnapshots(volume, CurrentSession));
        RecommendationCulprits.Text = "Analyze to identify them.";
        RecommendationButton.Text = "Analyze now";
        RecommendationButton.IsVisible = true;
        if (volume == null)
        {
            SetRecommendedOperations([]);
            RecommendationDetailsToggle.IsVisible = false;
            RecommendationDetailsPanel.IsVisible = false;
            RecommendationTitle.Text = "Select a volume";
            RecommendationSummary.Text = "Select an NTFS, ReFS, FAT or FAT32 volume to begin.";
            RecommendationFragmentation.Text = "Not measured";
            return;
        }
        if (snapshot?.ObservedAt.HasValue != true || snapshot.TotalBytes <= 0)
        {
            SetRecommendedOperations([]);
            RecommendationDetailsToggle.IsVisible = false;
            RecommendationDetailsPanel.IsVisible = false;
            RecommendationTitle.Text = "Analyze this volume";
            RecommendationSummary.Text = $"Run an analysis to see recommended maintenance for this {MediaName(volume).ToLowerInvariant()}.";
            RecommendationFragmentation.Text = "Not measured";
            return;
        }

        RecommendationDetailsToggle.IsVisible = true;
        RecommendationDetailsToggle.Text = RecommendationDetailsPanel.IsVisible ? "Hide details" : "Show details";
        double fragmentedRatio = snapshot.TotalFiles > 0 ? (double)snapshot.FragmentedFiles / snapshot.TotalFiles : 0;
        RecommendationFragmentation.Text = $"{fragmentedRatio:P1} · {snapshot.FragmentedFiles:N0} / {snapshot.TotalFiles:N0} files";
        var thresholdCount = ThresholdCount(snapshot, threshold);
        RecommendationThreshold.Text = $"{threshold:N0}+ fragments · {(thresholdCount.LowerBound ? "at least " : "")}{thresholdCount.Total:N0} ({thresholdCount.Eligible:N0} eligible)";
        RecommendationPerformance.Text = ObservedRate(snapshot);
        int mftExtents = snapshot.MftExtents > 0 ? snapshot.MftExtents :
            (snapshot.Files ?? []).FirstOrDefault(file => file.Path.EndsWith("\\$MFT", StringComparison.OrdinalIgnoreCase) && file.Stream.Length == 0)?.Extents ?? 0;
        int fragmentedIndexes = Math.Max(snapshot.FragmentedDirectoryIndexes,
            (snapshot.Files ?? []).Count(file => file.Extents > 1 && file.Stream.EndsWith(":$INDEX_ALLOCATION", StringComparison.Ordinal)));
        string mft = mftExtents == 0 ? "MFT not reported" : $"MFT {mftExtents:N0} {(mftExtents == 1 ? "extent" : "extents")}";
        RecommendationMetadata.Text = $"{mft} · {fragmentedIndexes:N0} fragmented directories";
        RecommendationCulprits.Text = Culprits(snapshot.Files);

        var steps = MaintenanceRecommendation.SelectSteps(volume,
            mftExtents, fragmentedIndexes, thresholdCount.Eligible, thresholdCount.Total);
        SetRecommendedOperations(steps);
        RecommendationButton.IsVisible = false;
        if (FileSystemCapabilities.Find(volume.FileSystem) is { UsesDirectoryScan: true } support)
        {
            RecommendationTitle.Text = $"{volume.FileSystem} maintenance via Windows";
            RecommendationMetadata.Text = "Metadata managed by Windows";
            RecommendationThreshold.Text = $"{threshold:N0}+ fragments · {thresholdCount.Total:N0} files";
            RecommendationSummary.Text = "Windows handles whole-volume optimization for this filesystem. Choose a suggested step below.";
        }
        else if (volume.SeekPenalty == null)
        {
            RecommendationTitle.Text = "Windows automatic maintenance";
            RecommendationSummary.Text = "Storage type could not be detected; let Windows choose appropriate maintenance.";
        }
        else if (steps.Any(operation => operation is Operation.OptimizeMft or Operation.DirectoryIndexes or Operation.MinimumWrite))
        {
            RecommendationTitle.Text = volume.SeekPenalty == false ? "Targeted SSD maintenance" : "Targeted HDD maintenance";
            var reasons = new List<string>();
            if (steps.Contains(Operation.OptimizeMft)) reasons.Add($"MFT has {mftExtents:N0} fragments.");
            if (steps.Contains(Operation.DirectoryIndexes)) reasons.Add($"{fragmentedIndexes:N0} directory indexes are fragmented.");
            if (steps.Contains(Operation.MinimumWrite)) reasons.Add($"{(thresholdCount.LowerBound ? "At least " : "")}{thresholdCount.Eligible:N0} movable files meet the {threshold:N0}-fragment threshold.");
            if (steps.Contains(Operation.ReTrim)) reasons.Add("Run ReTRIM afterward to release freed space.");
            RecommendationSummary.Text = string.Join(" ", reasons);
        }
        else if (steps.Contains(Operation.ReTrim))
        {
            RecommendationTitle.Text = "Drive looks healthy · ReTRIM available";
            RecommendationSummary.Text = "No heavy file or metadata fragmentation was found. ReTRIM can notify the drive of free space.";
        }
        else if (steps.Contains(Operation.Automatic))
        {
            RecommendationTitle.Text = "Windows automatic maintenance";
            RecommendationSummary.Text = "Let Windows run standard maintenance for this volume.";
        }
        else
        {
            RecommendationTitle.Text = "Drive looks healthy";
            RecommendationSummary.Text = $"No metadata fragmentation or movable files with {threshold:N0}+ fragments were found.";
        }
    }
    private void SetRecommendedOperations(Operation[] operations)
    {
        RecommendationSteps.IsVisible = operations.Length > 0;
        RecommendationStepsLabel.IsVisible = operations.Length > 0;
        if (_recommendedOperations.SequenceEqual(operations)) return;
        _recommendedOperations = operations;
        BindableLayout.SetItemsSource(RecommendationSteps, operations.Select(Policy).ToArray());
    }
    private static (int Total, int Eligible, bool LowerBound) ThresholdCount(JobSnapshot snapshot, int threshold)
    {
        var files = snapshot.Files ?? [];
        if (snapshot.FragmentationThreshold == threshold && (snapshot.StreamsAtOrAboveThreshold > 0 || files.All(file => file.Extents < threshold)))
            return (snapshot.StreamsAtOrAboveThreshold, snapshot.EligibleStreamsAtOrAboveThreshold, false);
        int total = files.Count(file => file.Extents >= threshold);
        int eligible = files.Count(file => file.Extents >= threshold && file.Status == "Eligible" &&
            !file.Path.EndsWith("\\$MFT", StringComparison.OrdinalIgnoreCase) &&
            !file.Stream.EndsWith(":$INDEX_ALLOCATION", StringComparison.Ordinal));
        bool lowerBound = files.Length > 0 && snapshot.FragmentedFiles > files.Length && total == files.Length;
        return (total, eligible, lowerBound);
    }
    private static string ObservedRate(JobSnapshot snapshot)
    {
        WorkProgress? progress = snapshot.Diagnostics?.Execution is { BytesProcessed: > 0 } execution ? execution :
            snapshot.Diagnostics?.Scan is { BytesProcessed: > 0 } scan ? scan : null;
        if (progress == null || progress.ElapsedMilliseconds <= 0) return "Not measured";
        string phase = ReferenceEquals(progress, snapshot.Diagnostics?.Execution) ? "Relocation" : "MFT scan";
        return $"{phase} · {Format.Bytes((long)(progress.BytesProcessed * 1000d / progress.ElapsedMilliseconds))}/s";
    }
    private static string Culprits(FileSummary[]? files)
    {
        if (files == null || files.Length == 0) return "No fragmented files reported.";
        return string.Join("\n", files.Take(3).Select(file =>
        {
            string path = file.Path + file.Stream;
            if (path.Length > 44) path = "…" + path[^43..];
            return $"{path} · {file.Extents:N0} fragments · {Format.Bytes(file.Bytes)}";
        }));
    }
    private static string MediaName(VolumeInfo volume) => volume.SeekPenalty switch { true => "Hard disk", false => "Solid-state drive", _ => "Storage device" };
    private static PolicyOption Policy(Operation operation) => Policies.First(option => option.Operation == operation);
    private void PresentCompletionIfNeeded(VolumeSession session)
    {
        if (session.Snapshot is { IsTerminal: true } snapshot && snapshot.Id == session.AwaitingReport)
        {
            session.AwaitingReport = Guid.Empty;
            DiagnosticsOverlay.IsVisible = false;
            MapCell[]? before = session.CaptureReportLayout ? session.ReportBeforeCells : null;
            session.CaptureReportLayout = false; session.ReportBeforeCells = null;
            session.LastReportBeforeCells = before;
            session.LastReportAfterCells = session.Cells.Length > 0 ? session.Cells.ToArray() : null;
            ShowCompletionReport(snapshot, before, session.Cells);
        }
    }
    private async void OnAnalyze(object? sender, EventArgs e) => await Submit(Operation.Analyze, true);
    private async void OnPreview(object? sender, EventArgs e) => await Submit(_selectedPolicy.Operation, true);
    private async void OnOptimize(object? sender, EventArgs e) => await Submit(_selectedPolicy.Operation, false);
    private async void OnUseRecommendation(object? sender, EventArgs e)
    {
        if (CurrentSession?.LayoutSnapshot == null) await Submit(Operation.Analyze, true);
    }
    private void OnSelectRecommendedMethod(object? sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: Operation operation } || !_recommendedOperations.Contains(operation)) return;
        _selectedPolicy = Policy(operation); UpdateSelectedPolicy(); SaveDesktopSettings();
        FooterStatus.Text = $"●  {_selectedPolicy.Name} selected · preview or run this step";
    }
    private async void OnChooseMethod(object? sender, EventArgs e) => await ChoosePolicy();
    private Task<Operation?> ChoosePolicy()
    {
        if (_policyChoice != null) return _policyChoice.Task;
        _policyChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AlgorithmOverlay.IsVisible = true;
        return _policyChoice.Task;
    }
    private void OnPolicySelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not PolicyOption option) return;
        _selectedPolicy = option; UpdateSelectedPolicy(); SaveDesktopSettings(); CompletePolicyChoice(option.Operation);
        PolicyList.SelectedItem = null;
    }
    private void OnCancelPolicy(object? sender, EventArgs e) => CompletePolicyChoice(null);
    private void CompletePolicyChoice(Operation? operation)
    {
        AlgorithmOverlay.IsVisible = false;
        var completion = _policyChoice; _policyChoice = null; completion?.TrySetResult(operation);
    }
    private void UpdateSelectedPolicy()
    {
        SelectedMethodIcon.Text = _selectedPolicy.Icon; SelectedMethodName.Text = _selectedPolicy.Name; SelectedMethodDescription.Text = _selectedPolicy.Description;
        UpdateVolumeActions();
    }
    private async void OnPause(object? sender, EventArgs e) => await Control(CurrentSession?.Snapshot?.State == JobState.Paused ? "resume" : "pause");
    private async void OnCancel(object? sender, EventArgs e) => await Control("cancel");
    private async Task Control(string action)
    {
        var session = CurrentSession;
        if (!HasActiveJob(session) || _submitting) return;
        try { await _client.Send(new(action, Id: session!.JobId)); }
        catch (Exception e) { await DisplayAlertAsync("Job control", e.Message, "Close"); }
    }
    private async void OnRefreshVolumes(object? sender, EventArgs e) => await RefreshVolumes();
    private void OnOverview(object? sender, EventArgs e) { ShowPage(PageView.Overview); OnResetZoom(sender, e); }
    private void OnSettings(object? sender, EventArgs e) => ShowPage(PageView.Settings);
    private void OnMapPaletteChanged(object? sender, EventArgs e)
    {
        if (Application.Current is not App app) return;
        _map.SetPalette(app.ClusterPalette, app.IsDarkTheme);
        _overview.Palette = app.ClusterPalette;
        _overview.IsDark = app.IsDarkTheme;
        RedrawMap(); RedrawOverview();
    }
    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_settingTheme || ThemePicker.SelectedItem is not string selected || Application.Current is not App app) return;
        app.SetThemePreference(selected switch { "Light" => "Light", "Dark" => "Dark", _ => "System" });
    }
    private void RestoreSettings()
    {
        _restoringSettings = true;
        try
        {
            var settings = _store.DesktopSettings;
            _selectedPolicy = Enum.IsDefined(settings.SelectedOperation) ? Policy(settings.SelectedOperation) : Policies[0];
            ResourcePreset.SelectedIndex = Math.Clamp(settings.ResourcePresetIndex, 0, 2);
            AdvancedPanel.IsVisible = settings.AdvancedControlsVisible;
            AdvancedToggle.Text = AdvancedPanel.IsVisible ? "Hide controls" : "Show controls";
            CpuSlider.Value = Math.Clamp(settings.CpuPercent, 1, 100);
            CompressionWorkersEntry.Text = ValueOrDefault(settings.CompressionWorkers, "0");
            ScanWorkersEntry.Text = ValueOrDefault(settings.ScanWorkers, "0");
            PlanningWorkersEntry.Text = ValueOrDefault(settings.PlanningWorkers, "0");
            MoveQueueEntry.Text = ValueOrDefault(settings.MoveQueueDepth, "16");
            VerifyMovesSwitch.IsToggled = settings.VerifyMoves;
            MemoryEntry.Text = ValueOrDefault(settings.MemoryMiB, "0");
            IoEntry.Text = ValueOrDefault(settings.IoMiBPerSecond, "0");
            IdleSwitch.IsToggled = settings.IdleOnly;
            AcSwitch.IsToggled = settings.AcOnly;
            BackgroundSwitch.IsToggled = settings.Background;
            AffinityEntry.Text = settings.AffinityMask ?? "";
            BudgetEntry.Text = ValueOrDefault(settings.MaxMoveMiB, "0");
            MinutesEntry.Text = ValueOrDefault(settings.MaxMinutes, "0");
            BoundaryEntry.Text = settings.ShrinkBoundaryMiB ?? "";
            MinFragmentsEntry.Text = ValueOrDefault(settings.MinimumFragments, "20");
            MinFileSizeEntry.Text = settings.MinimumFileMiB ?? "";
            MaxFileSizeEntry.Text = settings.MaximumFileMiB ?? "";
            SnapshotModePicker.SelectedIndex = SnapshotModeToIndex(settings.SnapshotMode);
            ClearAndRecreateSnapshotsCheckBox.IsChecked = settings.ClearSnapshotsBeforeAndCreateAfter;
            ExcludeSviSwitch.IsToggled = settings.ExcludeSystemVolumeInformation;
            AlignVssSwitch.IsToggled = settings.AlignToVssBlockSize;
            SnapshotMaxFragmentEntry.Text = ValueOrDefault(settings.SnapshotMaxFragmentMiB, SnapshotPolicy.DefaultMaxFragmentMiB.ToString(CultureInfo.InvariantCulture));
            bool hasCustomSnapshotAdvanced = !settings.ExcludeSystemVolumeInformation || !settings.AlignToVssBlockSize ||
                !string.Equals(SnapshotMaxFragmentEntry.Text, SnapshotPolicy.DefaultMaxFragmentMiB.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            SnapshotAdvancedPanel.IsVisible = hasCustomSnapshotAdvanced;
            SnapshotAdvancedToggle.Text = hasCustomSnapshotAdvanced ? "Hide options" : "Advanced options";
            UpdateSnapshotModeDescription();

            foreach (var item in settings.SelectedPaths ?? [])
                if (item?.Rule != null) _fileRules.Add(new(item.Rule, item.Directory));
            foreach (var item in settings.Exclusions ?? [])
                if (item?.Rule != null) _exclusionRules.Add(new(item.Rule, item.Directory));
            foreach (var item in settings.CompressionTargets ?? [])
                if (item?.Target?.Rule != null) _compressionRules.Add(new(item.Target, item.Directory));
            _compressionExcludedExtensions.Clear();
            foreach (string extension in settings.CompressionExcludedExtensions ?? CompressionFileTypes.DefaultExcludedExtensions)
                if (!string.IsNullOrWhiteSpace(extension)) _compressionExcludedExtensions.Add(extension);

            var concurrency = _store.Settings;
            ParallelEntry.Text = concurrency.MaxConcurrentVolumes.ToString(CultureInfo.InvariantCulture);
            SharedSwitch.IsToggled = concurrency.AllowParallelOnSharedStorage;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to restore desktop settings: {exception}");
        }
        finally
        {
            _restoringSettings = false;
        }
        RenderRuleList(FileRulesList, _fileRules, false);
        RenderRuleList(ExclusionRulesList, _exclusionRules, true);
        RenderCompressionRuleList();
        RenderCompressionExtensionList();
        bool hasCompressionRules = _compressionRules.Count > 0;
        CompressionSettingsPanel.IsVisible = hasCompressionRules;
        CompressionSettingsToggle.Text = hasCompressionRules ? "Hide options" : "Show options";
        RefreshScopeSummary();
    }
    private void SaveDesktopSettings()
    {
        if (!_settingsLoaded || _restoringSettings || numericInputs.Any(entry => !entry.IsInputValid)) return;
        try
        {
            _store.SaveDesktopSettings(new()
            {
                SelectedOperation = _selectedPolicy.Operation,
                ResourcePresetIndex = ResourcePreset.SelectedIndex,
                AdvancedControlsVisible = AdvancedPanel.IsVisible,
                SelectedPaths = _fileRules.Select(item => new DesktopPathRule(item.Rule, item.Directory)).ToArray(),
                Exclusions = _exclusionRules.Select(item => new DesktopPathRule(item.Rule, item.Directory)).ToArray(),
                CompressionTargets = _compressionRules.Select(item => new DesktopCompressionTarget(item.Target, item.Directory)).ToArray(),
                CompressionExcludedExtensions = _compressionExcludedExtensions.ToArray(),
                CpuPercent = (int)CpuSlider.Value,
                CompressionWorkers = CompressionWorkersEntry.Text ?? "0",
                ScanWorkers = ScanWorkersEntry.Text ?? "0",
                PlanningWorkers = PlanningWorkersEntry.Text ?? "0",
                MoveQueueDepth = MoveQueueEntry.Text ?? "16",
                VerifyMoves = VerifyMovesSwitch.IsToggled,
                MemoryMiB = MemoryEntry.Text ?? "0",
                IoMiBPerSecond = IoEntry.Text ?? "0",
                IdleOnly = IdleSwitch.IsToggled,
                AcOnly = AcSwitch.IsToggled,
                Background = BackgroundSwitch.IsToggled,
                AffinityMask = AffinityEntry.Text ?? "",
                MaxMoveMiB = BudgetEntry.Text ?? "0",
                MaxMinutes = MinutesEntry.Text ?? "0",
                ShrinkBoundaryMiB = BoundaryEntry.Text ?? "",
                MinimumFragments = MinFragmentsEntry.Text ?? "20",
                MinimumFileMiB = MinFileSizeEntry.Text ?? "",
                MaximumFileMiB = MaxFileSizeEntry.Text ?? "",
                SnapshotMode = SelectedSnapshotMode(),
                ExcludeSystemVolumeInformation = ExcludeSviSwitch.IsToggled,
                AlignToVssBlockSize = AlignVssSwitch.IsToggled,
                SnapshotMaxFragmentMiB = SnapshotMaxFragmentEntry.Text ?? SnapshotPolicy.DefaultMaxFragmentMiB.ToString(CultureInfo.InvariantCulture),
                ClearSnapshotsBeforeAndCreateAfter = ClearAndRecreateSnapshotsCheckBox.IsChecked
            });
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to save desktop settings: {exception}");
        }
    }
    private static string ValueOrDefault(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private void OnSettingsValueChanged(object? sender, EventArgs e) => SaveDesktopSettings();
    private void OnSnapshotSettingsChanged(object? sender, EventArgs e)
    {
        if (_restoringSettings) return;
        UpdateSnapshotModeDescription();
        UpdateVolumeActions();
        RefreshScopeSummary();
        SaveDesktopSettings();
    }
    private void OnToggleClearAndRecreateSnapshots(object? sender, EventArgs e)
    {
        if (ClearAndRecreateSnapshotsCheckBox == null || !ClearAndRecreateSnapshotsCheckBox.IsEnabled) return;
        ClearAndRecreateSnapshotsCheckBox.IsChecked = !ClearAndRecreateSnapshotsCheckBox.IsChecked;
    }
    private async void OnCreateSnapshot(object? sender, EventArgs e)
    {
        if (_managingSnapshots || _submitting || _volume is not { } volume) return;
        var session = SessionFor(volume);
        if (HasActiveJob(session)) return;
        _managingSnapshots = true;
        UpdateVolumeActions();
        SnapshotVolumeStatus.Text = $"{volume.Root}: Creating Volume Shadow Copy…";
        FooterStatus.Text = $"●  {volume.Root} · Creating Volume Shadow Copy…";
        try
        {
            var result = await _client.CreateVolumeSnapshotAsync(volume.Root);
            session.ObservedSnapshots = result.Snapshots;
            UpdateSnapshotStatusDisplay(_volume, CurrentSession);
            RenderRecommendation(CurrentSession?.LayoutSnapshot);
            FooterStatus.Text = $"●  {result.Message}";
            await DisplayAlertAsync("Snapshot created", result.Message, "OK");
        }
        catch (Exception ex)
        {
            UpdateSnapshotStatusDisplay(_volume, CurrentSession);
            FooterStatus.Text = $"●  Snapshot creation failed · {ex.Message}";
            await DisplayAlertAsync("Could not create snapshot", ex.Message, "Close");
        }
        finally
        {
            _managingSnapshots = false;
            UpdateVolumeActions();
        }
    }
    private async void OnClearSnapshots(object? sender, EventArgs e)
    {
        if (_managingSnapshots || _submitting || _volume is not { } volume) return;
        var session = SessionFor(volume);
        if (HasActiveJob(session)) return;
        var current = EffectiveSnapshots(volume, session);
        string statusLine = current is { HasSnapshots: true }
            ? $"Current status: {SnapshotPolicy.Describe(current)}.\n\n"
            : "";
        bool confirmed = await DisplayAlertAsync(
            $"Clear snapshots on {volume.Root}?",
            $"{statusLine}This permanently deletes all Volume Shadow Copies (including System Restore points and Previous Versions) on {volume.Root}. This cannot be undone.",
            "Clear snapshots",
            "Cancel");
        if (!confirmed) return;

        _managingSnapshots = true;
        UpdateVolumeActions();
        SnapshotVolumeStatus.Text = $"{volume.Root}: Clearing Volume Shadow Copies…";
        FooterStatus.Text = $"●  {volume.Root} · Clearing Volume Shadow Copies…";
        try
        {
            var result = await _client.ClearVolumeSnapshotsAsync(volume.Root);
            session.ObservedSnapshots = result.Snapshots;
            UpdateSnapshotStatusDisplay(_volume, CurrentSession);
            RenderRecommendation(CurrentSession?.LayoutSnapshot);
            FooterStatus.Text = $"●  {result.Message}";
            await DisplayAlertAsync("Snapshots cleared", result.Message, "OK");
        }
        catch (Exception ex)
        {
            UpdateSnapshotStatusDisplay(_volume, CurrentSession);
            FooterStatus.Text = $"●  Clearing snapshots failed · {ex.Message}";
            await DisplayAlertAsync("Could not clear snapshots", ex.Message, "Close");
        }
        finally
        {
            _managingSnapshots = false;
            UpdateVolumeActions();
        }
    }
    private async void OnOpenWindowsSnapshotManager(object? sender, EventArgs e)
    {
        try
        {
            VolumeSnapshotManager.OpenWindowsManager();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Windows snapshots manager", ex.Message, "Close");
        }
    }
    private async Task TryRefreshSnapshotsFromRunningBroker(VolumeInfo volume)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var info = await _client.QueryVolumeSnapshotsAsync(volume.Root, startBroker: false, token: timeout.Token);
            if (info == null) return;
            var session = SessionFor(volume);
            session.ObservedSnapshots = info;
            if (Equals(_volume?.Id, volume.Id))
            {
                UpdateSnapshotStatusDisplay(_volume, session);
                RenderRecommendation(session.LayoutSnapshot);
                UpdateVolumeActions();
            }
        }
        catch
        {
            // Broker is not running yet; keep the current status without prompting for elevation.
        }
    }
    private SnapshotHandlingMode SelectedSnapshotMode() => SnapshotModePicker?.SelectedIndex switch
    {
        1 => SnapshotHandlingMode.Block,
        2 => SnapshotHandlingMode.Allow,
        _ => SnapshotHandlingMode.Protect
    };
    private static int SnapshotModeToIndex(SnapshotHandlingMode mode) => mode switch
    {
        SnapshotHandlingMode.Block => 1,
        SnapshotHandlingMode.Allow => 2,
        _ => 0
    };
    private SnapshotPolicy CurrentSnapshotPolicy()
    {
        var mode = SelectedSnapshotMode();
        return new()
        {
            Mode = mode,
            ExcludeSystemVolumeInformation = ExcludeSviSwitch?.IsToggled ?? true,
            AlignToVssBlockSize = AlignVssSwitch?.IsToggled ?? true,
            MaxFragmentBytes = SnapshotMaxFragmentEntry != null && SnapshotMaxFragmentEntry.IsInputValid
                ? InputBytes(SnapshotMaxFragmentEntry)
                : SnapshotPolicy.DefaultMaxFragmentMiB * 1024L * 1024,
            ClearBeforeAndCreateAfter = mode != SnapshotHandlingMode.Block && (ClearAndRecreateSnapshotsCheckBox?.IsChecked ?? false)
        };
    }
    private void UpdateSnapshotModeDescription()
    {
        if (SnapshotModeDescription == null) return;
        SnapshotModeDescription.Text = SelectedSnapshotMode() switch
        {
            SnapshotHandlingMode.Block => "Blocks disk-modifying operations when shadow copies exist. Analysis and previews stay available.",
            SnapshotHandlingMode.Allow => "Allows all operations when shadow copies exist, with warnings before and during runs.",
            _ => "Safeguards shadow copies during targeted defragmentation and blocks high-churn operations while snapshots exist."
        };
    }
    private static VolumeSnapshotInfo? EffectiveSnapshots(VolumeInfo? volume, VolumeSession? session) =>
        session?.ObservedSnapshots is { State: not SnapshotDetectionState.Unknown } observed
            ? observed
            : volume?.Snapshots is { State: not SnapshotDetectionState.Unknown } discovered
            ? discovered
            : session?.ObservedSnapshots ?? volume?.Snapshots;
    private static VolumeInfo EffectiveVolumeWithSnapshots(VolumeInfo volume, VolumeSession? session) =>
        EffectiveSnapshots(volume, session) is { } snapshots && !Equals(snapshots, volume.Snapshots)
            ? volume with { Snapshots = snapshots }
            : volume;
    private void UpdateSnapshotStatusDisplay(VolumeInfo? volume, VolumeSession? session)
    {
        if (SnapshotVolumeStatus == null) return;
        if (volume == null)
        {
            SnapshotVolumeStatus.Text = "Select a volume to inspect Volume Shadow Copy status.";
            return;
        }
        var info = EffectiveSnapshots(volume, session);
        SnapshotVolumeStatus.Text = $"{volume.Root}: {SnapshotPolicy.Describe(info)}";
    }
    private async void OnZoomIn(object? sender, EventArgs e) => await ZoomAt(_map.StartCluster + _map.ClusterCount / 2, true);
    private async void OnZoomOut(object? sender, EventArgs e) => await ZoomAt(_map.StartCluster + _map.ClusterCount / 2, false);
    private void OnResetZoom(object? sender, EventArgs e) => ResetMapView();
    private void ResetMapView()
    {
        _regionRequest++;
        CancelMapInteraction();
        if (CurrentSession is not { } session) return;
        long total = session.LayoutSnapshot?.TotalClusters > 0
            ? session.LayoutSnapshot.TotalClusters
            : session.Cells.Sum(cell => cell.Clusters);
        if (total > 0) ApplyBaseMap(session, total);
    }
    private void ApplyBaseMap(VolumeSession session, long total)
    {
        _map.Reset(session.Cells, total);
        _overview.Cells = session.Cells; _overview.TotalClusters = total;
        _overview.StartCluster = 0; _overview.ClusterCount = total;
        if (_selectedMapFile != null) _map.SetHighlight(_selectedMapFile.Ranges);
        RedrawMap(); RedrawOverview(); UpdateRange();
        if (_selectedMapFileId.HasValue) _ = LoadRegion(0, total);
    }
    private void UpdateRange(long? previewStart = null)
    {
        long start = previewStart ?? _map.StartCluster, count = _map.ClusterCount, total = _map.TotalClusters;
        MapRange.Text = UiTextFormatter.FormatMapRange(start, count, total, _volume?.BytesPerCluster ?? 0, _map.IsSampled);
        bool available = total > 0 && _map.Cells.Length > 0;
        RegionSelectButton.IsEnabled = available;
        ZoomInButton.IsEnabled = available && count > 1;
        ZoomOutButton.IsEnabled = available && count < total;
        ResetMapButton.IsEnabled = available && (count < total || _selectingRegion);
        MapNavigationHint.Text = _selectingRegion ? "Drag across the map to zoom into a region" : count < total
            ? "Drag map or bar to pan · Ctrl+Scroll to zoom"
            : "Click any area for files · Ctrl+Scroll to zoom";
    }
    private async Task ZoomAt(long anchor, bool inward)
    {
        if (_map.TotalClusters <= 0 || _map.ClusterCount <= 0) return;
        var range = MapNavigation.Zoom(_map.TotalClusters, _map.StartCluster, _map.ClusterCount, anchor, inward);
        if (range.Length != _map.ClusterCount) await LoadRegion(range.Start, range.Length);
    }
    private async Task LoadRegion(long start, long length)
    {
        var session = CurrentSession;
        if (session == null || _map.TotalClusters <= 0) return;
        int request = ++_regionRequest;
        Guid jobId = session.JobId;
        long total = _map.TotalClusters;
        start = Math.Clamp(start, 0, total - 1); length = Math.Clamp(length, 1, total - start);
        bool full = start == 0 && length == total;
        if (full) ApplyBaseMapWithoutRefresh(session, total);
        else
        {
            ApplySampledRegion(session, start, length);
        }
        if (jobId == Guid.Empty || session.Snapshot?.ObservedAt == null || session.UnavailableLayoutJobId == jobId) return;
        try
        {
            // Directory scanners use snapshot-local keys; track paths across rescans.
            bool trackPath = FileSystemCapabilities.Find(_volume?.FileSystem ?? "")?.UsesDirectoryScan == true;
            var reply = await _client.Send(new("explore", Id: jobId, StartCluster: start, ClusterCount: length,
                MapCells: full ? 0 : (int)Math.Min(length, Math.Max(256, session.Cells.Length)), FileId: trackPath ? null : _selectedMapFileId,
                Path: trackPath ? _selectedMapPath : null, Stream: _selectedMapStream));
            if (request != _regionRequest || !ReferenceEquals(session, CurrentSession) || session.JobId != jobId || reply.Region == null) return;
            var region = reply.Region;
            if (!full) _map.SetRegion(region.StartCluster, region.ClusterCount, region.TotalClusters, region.Cells);
            _overview.StartCluster = region.StartCluster; _overview.ClusterCount = region.ClusterCount;
            ApplyFileSelection(region.Selection);
            RedrawMap(); RedrawOverview(); UpdateRange();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException)
        {
            if (exception.Message == BrokerProtocol.LayoutUnavailableMessage && session.Snapshot is { IsTerminal: true })
                session.UnavailableLayoutJobId = jobId;
            if (request == _regionRequest && ReferenceEquals(session, CurrentSession))
                FooterStatus.Text = _map.IsSampled ? "●  Showing preview zoom · analyze again for detailed zoom" : $"●  {exception.Message}";
        }
    }
    private void ApplyBaseMapWithoutRefresh(VolumeSession session, long total)
    {
        _map.Reset(session.Cells, total); _overview.Cells = session.Cells; _overview.TotalClusters = total;
        _overview.StartCluster = 0; _overview.ClusterCount = total;
        if (_selectedMapFile != null) _map.SetHighlight(_selectedMapFile.Ranges);
        RedrawMap(); RedrawOverview(); UpdateRange();
    }
    private void ApplySampledRegion(VolumeSession session, long start, long length)
    {
        long total = _map.TotalClusters;
        var cells = MapNavigation.Project(session.Cells, total, start, length, Math.Max(256, session.Cells.Length));
        _map.SetRegion(start, length, total, cells, sampled: true);
        if (_selectedMapFile != null) _map.SetHighlight(_selectedMapFile.Ranges);
        _overview.StartCluster = start; _overview.ClusterCount = length;
        RedrawMap(); RedrawOverview(); UpdateRange();
    }
    private void OnSelectRegion(object? sender, EventArgs e)
    {
        if (!RegionSelectButton.IsEnabled) return;
        _selectingRegion = !_selectingRegion; _map.ClearSelection();
        RegionSelectButton.Text = _selectingRegion ? "Drag region…" : "Select";
        RegionSelectButton.SetDynamicResource(Button.BackgroundColorProperty, _selectingRegion ? "NavSelected" : "ButtonSurface");
        RedrawMap(); UpdateRange();
    }
    private void StartMapInteraction(float x, float y)
    {
        _regionRequest++;
        _mapGestureStart = _mapGestureCurrent = _map.Hit(x, y);
        _mapGestureViewportStart = _pendingPanStart = _map.StartCluster; _mapDragged = false;
        if (_selectingRegion && _mapGestureStart >= 0) { _map.SetSelection(_mapGestureStart, _mapGestureStart); RedrawMap(); }
    }
    private void DragMapInteraction(float x, float y)
    {
        if (_mapGestureStart < 0) return;
        int current = _map.Hit(Math.Clamp(x, 0, (float)DiskMap.Width - 0.01f), Math.Clamp(y, 0, (float)DiskMap.Height - 0.01f));
        if (current < 0) return;
        _mapGestureCurrent = current; _mapDragged |= current != _mapGestureStart;
        if (_selectingRegion)
        {
            _map.SetSelection(_mapGestureStart, current); RedrawMap(); return;
        }
        long step = Math.Max(1, _map.CellRange(0).Length);
        _pendingPanStart = Math.Clamp(_mapGestureViewportStart + (long)(_mapGestureStart - current) * step,
            0, Math.Max(0, _map.TotalClusters - _map.ClusterCount));
        if (_pendingPanStart != _map.StartCluster && CurrentSession is { } session)
            ApplySampledRegion(session, _pendingPanStart, _map.ClusterCount);
    }
    private async Task EndMapInteraction()
    {
        if (_mapGestureStart < 0) return;
        int start = _mapGestureStart, end = _mapGestureCurrent;
        _mapGestureStart = _mapGestureCurrent = -1;
        if (_selectingRegion)
        {
            _map.ClearSelection(); _selectingRegion = false; RegionSelectButton.Text = "Select";
            RegionSelectButton.SetDynamicResource(Button.BackgroundColorProperty, "ButtonSurface"); RedrawMap();
            var first = _map.CellRange(Math.Min(start, end)); var last = _map.CellRange(Math.Max(start, end));
            if (first.Length > 0 && last.Length > 0) await LoadRegion(first.Start, last.End - first.Start);
            return;
        }
        if (_mapDragged) { await LoadRegion(_pendingPanStart, _map.ClusterCount); return; }
        ClearFileHighlight();
        var range = _map.CellRange(start); if (range.Length > 0) await ShowClusterFiles(range);
    }
    private void HoverMap(float x, float y)
    {
        int index = _map.Hit(x, y);
        _map.SetHover(index, x, y);
        _scheduler.Wake();
        _hoveredMapCell = index;
    }
    private void LeaveMap()
    {
        _hoveredMapCell = -1;
        _map.ClearHover();
        _scheduler.Wake();
    }
    private void PreviewOverview(float x)
    {
        long center = _overview.ClusterAt(x);
        _pendingPanStart = Math.Clamp(center - _map.ClusterCount / 2, 0, Math.Max(0, _map.TotalClusters - _map.ClusterCount));
        if (_pendingPanStart != _map.StartCluster && CurrentSession is { } session)
            ApplySampledRegion(session, _pendingPanStart, _map.ClusterCount);
    }
    private void OnDiskMapNativeCanvasChanged(object? sender, Microsoft.Graphics.Canvas.UI.Xaml.CanvasControl? view)
    {
        if (_diskMapNativeCanvas != null)
            _diskMapNativeCanvas.EffectiveViewportChanged -= OnDiskMapEffectiveViewportChanged;
        _diskMapNativeCanvas = view;
        if (_diskMapNativeCanvas != null)
            _diskMapNativeCanvas.EffectiveViewportChanged += OnDiskMapEffectiveViewportChanged;

        _mapInput?.Dispose(); _mapInput = null;
        if (view != null)
            _mapInput = new(view, StartMapInteraction, DragMapInteraction, EndMapInteraction, CancelMapInteraction, HoverMap, ZoomMapAtPointer, LeaveMap);
    }

    private void OnDiskMapEffectiveViewportChanged(Microsoft.UI.Xaml.FrameworkElement sender, Microsoft.UI.Xaml.EffectiveViewportChangedEventArgs args)
        => InvalidateMapEffectsOverlayIfNeeded();
    private void OnMapOverviewNativeCanvasChanged(object? sender, Microsoft.Graphics.Canvas.UI.Xaml.CanvasControl? view)
    {
        _overviewInput?.Dispose(); _overviewInput = null;
        if (view != null)
            _overviewInput = new(view, (x, _) => { _regionRequest++; PreviewOverview(x); }, (x, _) => PreviewOverview(x),
                () => LoadRegion(_pendingPanStart, _map.ClusterCount), CancelMapInteraction,
                zoom: (x, _, inward) => ZoomAt(_overview.ClusterAt(x), inward));
    }
    private Task ZoomMapAtPointer(float x, float y, bool inward)
    {
        long cluster = _map.ClusterAt(x, y);
        return cluster >= 0 ? ZoomAt(cluster, inward) : Task.CompletedTask;
    }
    private void CancelMapInteraction()
    {
        _mapGestureStart = _mapGestureCurrent = -1;
        _selectingRegion = false;
        RegionSelectButton.Text = "Select";
        RegionSelectButton.SetDynamicResource(Button.BackgroundColorProperty, "ButtonSurface");
        _map.ClearSelection();
        _overview.StartCluster = _map.StartCluster; _overview.ClusterCount = _map.ClusterCount;
        RedrawMap(); RedrawOverview(); UpdateRange();
    }
    private void OnResourceChanged(object? sender, ValueChangedEventArgs e)
    { if (CpuValue == null || CpuSlider == null) return; CpuValue.Text = $"{(int)CpuSlider.Value}%"; SaveDesktopSettings(); }
    private void OnPresetChanged(object? sender, EventArgs e)
    {
        if (_restoringSettings || ResourcePreset.SelectedIndex < 0 || CpuSlider == null) return;
        var p = ResourcePreset.SelectedIndex switch { 0 => ResourcePolicy.Quiet, 2 => ResourcePolicy.Performance, _ => ResourcePolicy.Balanced };
        CpuSlider.Value = p.CpuPercent; MemoryEntry.Text = p.MemoryMiB.ToString(CultureInfo.InvariantCulture); IoEntry.Text = p.IoMiBPerSecond.ToString(CultureInfo.InvariantCulture); IdleSwitch.IsToggled = p.IdleOnly; AcSwitch.IsToggled = p.AcOnly; BackgroundSwitch.IsToggled = p.Background;
        CompressionWorkersEntry.Text = p.CompressionWorkers.ToString(CultureInfo.InvariantCulture);
        ScanWorkersEntry.Text = p.ScanWorkers.ToString(CultureInfo.InvariantCulture);
        PlanningWorkersEntry.Text = p.PlanningWorkers.ToString(CultureInfo.InvariantCulture);
        MoveQueueEntry.Text = p.MoveQueueDepth.ToString(CultureInfo.InvariantCulture);
        VerifyMovesSwitch.IsToggled = p.VerifyMoves;
        SaveDesktopSettings();
    }
    private void OnToggleAdvanced(object? sender, EventArgs e)
    { AdvancedPanel.IsVisible = !AdvancedPanel.IsVisible; AdvancedToggle.Text = AdvancedPanel.IsVisible ? "Hide controls" : "Show controls"; SaveDesktopSettings(); }
    private void OnScopeChanged(object? sender, TextChangedEventArgs e)
    {
        RefreshScopeSummary();
        SaveDesktopSettings();
    }
    private void RefreshScopeSummary()
    {
        if (ScopeSummary == null) return;
        int exclusions = _exclusionRules.Count;
        string fragments = string.IsNullOrWhiteSpace(MinFragmentsEntry?.Text) ? "20" : MinFragmentsEntry.Text;
        bool sizeFiltered = (MinFileSizeEntry?.Value ?? 0) > 0 || (MaxFileSizeEntry?.Value ?? 0) > 0;
        var details = new List<string>(5);
        if (exclusions > 0) details.Add($"{exclusions:N0} {(exclusions == 1 ? "exclusion" : "exclusions")}");
        if (_compressionRules.Count > 0) details.Add($"{_compressionRules.Count:N0} compression {(_compressionRules.Count == 1 ? "rule" : "rules")}");
        if (SelectedSnapshotMode() is var snapshotMode && snapshotMode != SnapshotHandlingMode.Protect)
            details.Add(snapshotMode == SnapshotHandlingMode.Block ? "snapshots blocked" : "snapshots warn-only");
        if (CurrentSnapshotPolicy().ClearBeforeAndCreateAfter)
            details.Add("clear + recreate snapshots");
        details.Add($"{fragments}+ fragments");
        if (sizeFiltered) details.Add("size-filtered");
        ScopeSummary.Text = string.Join(" · ", details);
        EffectiveFileScope.Text = _fileRules.Count == 0
            ? "Entire volume"
            : $"Included files only · {_fileRules.Count:N0} {(_fileRules.Count == 1 ? "rule" : "rules")}";
        SettingsFileScope.Text = _fileRules.Count == 0
            ? "Entire volume · exclusions and file-size limits apply."
            : $"Included files only · {_fileRules.Count:N0} {(_fileRules.Count == 1 ? "rule" : "rules")}. Other files will not be moved.";
        WholeVolumeButton.IsVisible = _fileRules.Count > 0;
        RenderRecommendation(CurrentSession?.LayoutSnapshot);
        UpdateVolumeActions();
    }
    private void OnUseEntireVolume(object? sender, EventArgs e)
    {
        _fileRules.Clear();
        CancelRuleEdit(false);
        RenderRuleList(FileRulesList, _fileRules, false);
        RefreshScopeSummary();
        SaveDesktopSettings();
    }
    private async void OnAddFileRule(object? sender, EventArgs e) => await AddRule(_fileRules, FileRulesList,
        FileRulePattern, FileRuleKind, FileRuleCommitButton, FileRuleCancelButton, _editingFileRule,
        value => _editingFileRule = value, false, "Files to include");
    private async void OnAddExclusionRule(object? sender, EventArgs e) => await AddRule(_exclusionRules, ExclusionRulesList,
        ExclusionRulePattern, ExclusionRuleKind, ExclusionRuleCommitButton, ExclusionRuleCancelButton, _editingExclusionRule,
        value => _editingExclusionRule = value, true, "Exclusions");
    private async void OnAddCompressionRule(object? sender, EventArgs e)
    {
        try
        {
            if (_volume == null) throw new InvalidOperationException("Select a volume before adding a compression target.");
            var rule = new PathRule(CompressionRulePattern.Text?.Trim() ?? "", RuleKind(CompressionRuleKind));
            PathRules.Validate(rule);
            ValidatePathSelection(rule, CompressionRuleKind);
            int index = CompressionModePicker.SelectedIndex;
            if (index < 0 || index >= CompressionModes.Supported.Count) throw new ArgumentException("Select a compression type.");
            var target = new CompressionTarget(rule, CompressionModes.Supported[index]);
            if (_compressionRules.Any(item => !ReferenceEquals(item, _editingCompressionRule) && item.Target.Rule == rule))
                throw new ArgumentException("An identical compression rule already exists.");
            var replacement = new CompressionEditorItem(target, IsDirectorySelection(CompressionRuleKind));
            int editIndex = _editingCompressionRule == null ? -1 : _compressionRules.IndexOf(_editingCompressionRule);
            if (editIndex >= 0) _compressionRules[editIndex] = replacement;
            else _compressionRules.Add(replacement);
            EndCompressionRuleEdit();
            RenderCompressionRuleList();
            RefreshScopeSummary();
            SaveDesktopSettings();
            if (!_volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                await DisplayAlertAsync("Compression target saved",
                    $"{_volume.Root} uses {_volume.FileSystem}. This target will be skipped for jobs on that volume; analysis and supported maintenance remain available.", "Close");
        }
        catch (Exception exception) { await DisplayAlertAsync("Compression", exception.Message, "Close"); }
    }
    private async Task AddRule(ObservableCollection<RuleEditorItem> rules, VerticalStackLayout list, Entry patternEntry,
        Picker kindPicker, Button commitButton, Button cancelButton, RuleEditorItem? editing,
        Action<RuleEditorItem?> setEditing, bool exclusions, string title)
    {
        try
        {
            var rule = new PathRule(patternEntry.Text?.Trim() ?? "", RuleKind(kindPicker));
            PathRules.Validate(rule);
            ValidatePathSelection(rule, kindPicker);
            if (rules.Any(item => !ReferenceEquals(item, editing) && item.Rule == rule))
                throw new ArgumentException("An identical rule already exists.");
            var replacement = new RuleEditorItem(rule, IsDirectorySelection(kindPicker));
            int editIndex = editing == null ? -1 : rules.IndexOf(editing);
            if (editIndex >= 0) rules[editIndex] = replacement;
            else rules.Add(replacement);
            EndRuleEdit(patternEntry, commitButton, cancelButton, setEditing);
            RenderRuleList(list, rules, exclusions);
            RefreshScopeSummary();
            SaveDesktopSettings();
        }
        catch (Exception exception) { await DisplayAlertAsync(title, exception.Message, "Close"); }
    }
    private static PathRuleKind RuleKind(Picker picker) => picker.SelectedIndex switch
    {
        2 => PathRuleKind.Wildcard,
        3 => PathRuleKind.Glob,
        4 => PathRuleKind.Regex,
        _ => PathRuleKind.Path
    };
    private static bool IsDirectorySelection(Picker picker) => picker.SelectedIndex == 1;
    private static void ValidatePathSelection(PathRule rule, Picker picker)
    {
        if (rule.Kind != PathRuleKind.Path) return;
        if (IsDirectorySelection(picker) && File.Exists(rule.Pattern))
            throw new ArgumentException("The selected path is a file. Select the File match type.");
        if (!IsDirectorySelection(picker) && Directory.Exists(rule.Pattern))
            throw new ArgumentException("The selected path is a folder. Select the Folder match type.");
    }
    private static int RulePickerIndex(PathRuleKind kind, bool directory) => kind switch
    {
        PathRuleKind.Path => directory ? 1 : 0,
        PathRuleKind.Wildcard => 2,
        PathRuleKind.Glob => 3,
        PathRuleKind.Regex => 4,
        _ => 0
    };
    private void OnRuleKindChanged(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, FileRuleKind)) UpdateRuleEditor(FileRuleKind, FileRulePattern, FileRuleBrowseButton);
        else if (ReferenceEquals(sender, ExclusionRuleKind)) UpdateRuleEditor(ExclusionRuleKind, ExclusionRulePattern, ExclusionRuleBrowseButton);
        else if (ReferenceEquals(sender, CompressionRuleKind)) UpdateRuleEditor(CompressionRuleKind, CompressionRulePattern, CompressionRuleBrowseButton);
    }
    private static void UpdateRuleEditor(Picker picker, Entry entry, Button browse)
    {
        browse.IsVisible = picker.SelectedIndex is 0 or 1;
        browse.Text = picker.SelectedIndex == 1 ? "Choose folder" : "Choose file";
        entry.Placeholder = picker.SelectedIndex switch
        {
            0 => "Select or enter a file",
            1 => "Select or enter a folder",
            2 => "Enter a full-path wildcard",
            3 => "Enter a full-path glob",
            4 => "Enter a full-path regular expression",
            _ => "Enter a file rule"
        };
    }
    private async void OnBrowseFileRule(object? sender, EventArgs e) => await BrowseRule(FileRuleKind, FileRulePattern, "Files to include");
    private async void OnBrowseExclusionRule(object? sender, EventArgs e) => await BrowseRule(ExclusionRuleKind, ExclusionRulePattern, "Exclusions");
    private async void OnBrowseCompressionRule(object? sender, EventArgs e) => await BrowseRule(CompressionRuleKind, CompressionRulePattern, "Compression");
    private async Task BrowseRule(Picker picker, Entry entry, string title)
    {
        try
        {
            string? path = IsDirectorySelection(picker)
                ? WindowsFilePicker.PickFolder(Window?.Handler?.PlatformView as WinUIWindow, $"Choose a folder for {title}")
                : WindowsFilePicker.Pick(Window?.Handler?.PlatformView as WinUIWindow, $"Choose a file for {title}");
            if (path != null) entry.Text = path;
        }
        catch (Exception exception) { await DisplayAlertAsync(title, exception.Message, "Close"); }
    }
    private void OnCancelFileRuleEdit(object? sender, EventArgs e) => CancelRuleEdit(false);
    private void OnCancelExclusionRuleEdit(object? sender, EventArgs e) => CancelRuleEdit(true);
    private void OnCancelCompressionRuleEdit(object? sender, EventArgs e) => EndCompressionRuleEdit();
    private void CancelRuleEdit(bool exclusions)
    {
        if (exclusions) EndRuleEdit(ExclusionRulePattern, ExclusionRuleCommitButton, ExclusionRuleCancelButton, value => _editingExclusionRule = value);
        else EndRuleEdit(FileRulePattern, FileRuleCommitButton, FileRuleCancelButton, value => _editingFileRule = value);
    }
    private static void EndRuleEdit(Entry entry, Button commit, Button cancel, Action<RuleEditorItem?> setEditing)
    {
        setEditing(null); entry.Text = ""; commit.Text = "Add"; cancel.IsVisible = false;
    }
    private void BeginRuleEdit(RuleEditorItem item, bool exclusions)
    {
        Picker picker = exclusions ? ExclusionRuleKind : FileRuleKind;
        Entry entry = exclusions ? ExclusionRulePattern : FileRulePattern;
        Button commit = exclusions ? ExclusionRuleCommitButton : FileRuleCommitButton;
        Button cancel = exclusions ? ExclusionRuleCancelButton : FileRuleCancelButton;
        if (exclusions) _editingExclusionRule = item;
        else _editingFileRule = item;
        picker.SelectedIndex = RulePickerIndex(item.Rule.Kind, item.Directory);
        entry.Text = item.Rule.Pattern; commit.Text = "Save"; cancel.IsVisible = true; entry.Focus();
    }
    private void RenderRuleList(VerticalStackLayout list, ObservableCollection<RuleEditorItem> rules, bool exclusions)
    {
        list.Children.Clear();
        foreach (var item in rules)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = 118 });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Add(new Label { Text = RuleKindLabel(item.Rule.Kind, item.Directory), FontSize = 10, TextColor = Colors.Gray, VerticalOptions = LayoutOptions.Center }, 0);
            row.Add(new Label { Text = item.Rule.Pattern, FontSize = 11, LineBreakMode = LineBreakMode.MiddleTruncation, VerticalOptions = LayoutOptions.Center }, 1);
            var edit = new Button { Text = "Edit", Padding = new Thickness(10, 5) };
            edit.Clicked += (_, _) => BeginRuleEdit(item, exclusions);
            row.Add(edit, 2);
            var remove = new Button { Text = "Remove", Padding = new Thickness(10, 5) };
            remove.Clicked += (_, _) =>
            {
                RuleEditorItem? editing = exclusions ? _editingExclusionRule : _editingFileRule;
                if (ReferenceEquals(editing, item)) CancelRuleEdit(exclusions);
                rules.Remove(item); RenderRuleList(list, rules, exclusions); RefreshScopeSummary(); SaveDesktopSettings();
            };
            row.Add(remove, 3);
            list.Children.Add(row);
        }
    }
    private static string RuleKindLabel(PathRuleKind kind, bool directory) => kind switch
    {
        PathRuleKind.Wildcard => "Wildcard",
        PathRuleKind.Glob => "Glob",
        PathRuleKind.Regex => "Regular expression",
        _ => directory ? "Folder" : "File"
    };
    private void BeginCompressionRuleEdit(CompressionEditorItem item)
    {
        _editingCompressionRule = item;
        CompressionRuleKind.SelectedIndex = RulePickerIndex(item.Target.Rule.Kind, item.Directory);
        CompressionRulePattern.Text = item.Target.Rule.Pattern;
        CompressionModePicker.SelectedIndex = CompressionModes.Supported.Select((mode, index) => (mode, index))
            .First(pair => pair.mode == item.Target.Mode).index;
        CompressionRuleCommitButton.Text = "Save"; CompressionRuleCancelButton.IsVisible = true; CompressionRulePattern.Focus();
    }
    private void EndCompressionRuleEdit()
    {
        _editingCompressionRule = null; CompressionRulePattern.Text = "";
        CompressionRuleCommitButton.Text = "Add"; CompressionRuleCancelButton.IsVisible = false;
    }
    private async void OnAddCompressionExtensions(object? sender, EventArgs e)
    {
        try
        {
            string[] extensions = CompressionFileTypes.ParseList(CompressionExtensionEntry.Text ?? "");
            if (extensions.Length == 0) throw new ArgumentException("Enter one or more file extensions.");
            foreach (string extension in extensions)
                if (!_compressionExcludedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                    _compressionExcludedExtensions.Add(extension);
            CompressionExtensionEntry.Text = ""; RenderCompressionExtensionList(); RefreshScopeSummary(); SaveDesktopSettings();
        }
        catch (ArgumentException exception) { await DisplayAlertAsync("Compression file types", exception.Message, "Close"); }
    }
    private void OnResetCompressionExtensions(object? sender, EventArgs e)
    {
        _compressionExcludedExtensions.Clear();
        foreach (string extension in CompressionFileTypes.DefaultExcludedExtensions) _compressionExcludedExtensions.Add(extension);
        RenderCompressionExtensionList(); RefreshScopeSummary(); SaveDesktopSettings();
    }
    private void RenderCompressionExtensionList()
    {
        CompressionExtensionsList.Children.Clear();
        foreach (string extension in _compressionExcludedExtensions.Order(StringComparer.OrdinalIgnoreCase))
        {
            var remove = new Button { Text = extension + "  ×", FontSize = 10, Padding = new Thickness(9, 4), Margin = new Thickness(0, 0, 6, 6) };
            remove.SetDynamicResource(Button.BackgroundColorProperty, "ButtonSurface");
            remove.Clicked += (_, _) =>
            {
                _compressionExcludedExtensions.Remove(extension); RenderCompressionExtensionList(); RefreshScopeSummary(); SaveDesktopSettings();
            };
            CompressionExtensionsList.Children.Add(remove);
        }
        CompressionExtensionsSummary.Text = _compressionExcludedExtensions.Count == 0
            ? "No file types are excluded."
            : $"{_compressionExcludedExtensions.Count:N0} extensions are ignored by compression targets. Select an extension below to remove it.";
    }
    private void RenderCompressionRuleList()
    {
        CompressionRulesList.Children.Clear();
        foreach (var item in _compressionRules)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = 118 });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = 170 });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Add(new Label { Text = RuleKindLabel(item.Target.Rule.Kind, item.Directory), FontSize = 10, TextColor = Colors.Gray, VerticalOptions = LayoutOptions.Center }, 0);
            row.Add(new Label { Text = item.Target.Rule.Pattern, FontSize = 11, LineBreakMode = LineBreakMode.MiddleTruncation, VerticalOptions = LayoutOptions.Center }, 1);
            row.Add(new Label { Text = CompressionModes.DisplayName(item.Target.Mode), FontSize = 10, TextColor = Colors.Gray, VerticalOptions = LayoutOptions.Center }, 2);
            var edit = new Button { Text = "Edit", Padding = new Thickness(10, 5) };
            edit.Clicked += (_, _) => BeginCompressionRuleEdit(item);
            row.Add(edit, 3);
            var remove = new Button { Text = "Remove", Padding = new Thickness(10, 5) };
            remove.Clicked += (_, _) =>
            {
                if (ReferenceEquals(_editingCompressionRule, item)) EndCompressionRuleEdit();
                _compressionRules.Remove(item); RenderCompressionRuleList(); RefreshScopeSummary(); SaveDesktopSettings();
            };
            row.Add(remove, 4);
            CompressionRulesList.Children.Add(row);
        }
    }
    private void OnFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not FileRow row) return;
        var rule = new PathRule(row.Path);
        if (!_fileRules.Any(item => item.Rule == rule))
        {
            _fileRules.Add(new(rule, false));
            RenderRuleList(FileRulesList, _fileRules, false);
            RefreshScopeSummary();
            SaveDesktopSettings();
        }
        MapNotice.Text = $"Added to include scope: {row.Path}";
        MapNotice.IsVisible = true;
        FileList.SelectedItem = null;
    }
    private async Task ShowClusterFiles(ClusterRange range)
    {
        var session = CurrentSession; if (session == null || session.JobId == Guid.Empty) return;
        if (_clusterLookupInProgress) return;
        if (session.Snapshot?.ObservedAt == null)
        {
            MapNotice.Text = "File details become available once analysis completes.";
            MapNotice.IsVisible = true;
            return;
        }
        MapNotice.IsVisible = false;
        _clusterLookupInProgress = true;
        _selectedClusterHit = null;
        _clusterFilesAreLive = false;
        HighlightClusterFileButton.IsEnabled = false;
        ClusterFilesList.ItemsSource = Array.Empty<ClusterHitRow>();
        ClusterFilesList.IsVisible = false;
        ClusterLookupSpinner.IsVisible = ClusterLookupSpinner.IsRunning = true;
        ClusterTitle.Text = UiTextFormatter.FormatAreaTitle(range.Start, range.Length, _map.TotalClusters, _volume?.BytesPerCluster ?? 0);
        ClusterSubtitle.Text = "Finding files in this area…";
        ClusterOverlay.IsVisible = true;
        try
        {
            var region = await _client.LookupClusterFiles(session.JobId, range.Start, range.Length);
            if (!ReferenceEquals(session, CurrentSession) || !ClusterOverlay.IsVisible) return;
            if (region == null) throw new InvalidOperationException("No file details were returned for this area.");
            _clusterFilesAreLive = region.IsLive;
            ClusterSubtitle.Text = region.FileCount > region.Files.Length
                ? $"{region.FileCount:N0} files in this area (showing first {region.Files.Length:N0})."
                : region.FileCount == 1 ? "1 file in this area." : $"{region.FileCount:N0} files in this area.";
            if (region.IsLive) ClusterSubtitle.Text += " Showing current disk contents; analyze again to highlight on the map.";
            var rows = region.Files.OrderByDescending(file => file.ClustersInRegion)
                .Select(file => new ClusterHitRow(file)).ToArray();
            ClusterFilesList.ItemsSource = rows;
            ClusterFilesList.SelectedItem = rows.FirstOrDefault(row =>
                row.File.FileId == _selectedMapFileId && row.File.Stream == _selectedMapStream &&
                string.Equals(row.File.Path, _selectedMapPath, StringComparison.OrdinalIgnoreCase));
            _selectedClusterHit = ClusterFilesList.SelectedItem as ClusterHitRow;
            HighlightClusterFileButton.IsEnabled = _selectedClusterHit != null && !_clusterFilesAreLive;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(session, CurrentSession) && ClusterOverlay.IsVisible)
            {
                ClusterOverlay.IsVisible = false;
                await DisplayAlertAsync("Area details unavailable", exception.Message, "Close");
            }
        }
        finally
        {
            _clusterLookupInProgress = false;
            ClusterLookupSpinner.IsVisible = ClusterLookupSpinner.IsRunning = false;
            ClusterFilesList.IsVisible = true;
        }
    }
    private bool _clusterLookupInProgress, _clusterFilesAreLive;
    private void OnClusterFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        _selectedClusterHit = e.CurrentSelection.FirstOrDefault() as ClusterHitRow;
        HighlightClusterFileButton.IsEnabled = _selectedClusterHit != null && !_clusterFilesAreLive;
    }
    private async void OnHighlightClusterFile(object? sender, EventArgs e)
    {
        if (_selectedClusterHit == null || _clusterFilesAreLive) return;
        _selectedMapFileId = _selectedClusterHit.File.FileId; _selectedMapPath = _selectedClusterHit.File.Path; _selectedMapStream = _selectedClusterHit.File.Stream;
        ClusterOverlay.IsVisible = false; await LoadRegion(_map.StartCluster, _map.ClusterCount);
    }
    private void OnCloseClusterFiles(object? sender, EventArgs e) => ClusterOverlay.IsVisible = false;
    private async void OnLocateFile(object? sender, EventArgs e)
    {
        var session = CurrentSession; if (session == null || session.JobId == Guid.Empty) return;
        if (!LocateFileButton.IsEnabled) return;
        LocateFileButton.IsEnabled = false;
        try
        {
            string? path = WindowsFilePicker.Pick(Window?.Handler?.PlatformView as WinUIWindow,
                "Locate a file in the allocation map");
            if (path == null) return;
            _regionRequest++;
            var reply = await _client.Send(new("explore", Id: session.JobId, StartCluster: _map.StartCluster,
                ClusterCount: _map.ClusterCount, Path: path));
            if (!ReferenceEquals(session, CurrentSession)) return;
            var selection = reply.Region?.Selection;
            if (selection == null)
            {
                await DisplayAlertAsync("File not found in map", "The selected file is not present in this volume's analyzed layout. Analyze again if it was created after the current observation.", "Close");
                return;
            }
            _selectedMapFileId = selection.FileId; _selectedMapPath = selection.Path; _selectedMapStream = selection.Stream; ApplyFileSelection(selection);
            if (!selection.Ranges.Any(range => RangesOverlap(range.Start, range.End, _map.StartCluster, _map.StartCluster + _map.ClusterCount)))
            {
                var first = selection.Ranges.FirstOrDefault(range => range.Length > 0);
                if (first.Length > 0) await LoadRegion(Math.Clamp(first.Start - _map.ClusterCount / 2, 0,
                    Math.Max(0, _map.TotalClusters - _map.ClusterCount)), _map.ClusterCount);
            }
            RedrawMap(); RedrawOverview();
        }
        catch (Exception exception) { await DisplayAlertAsync("File could not be located", exception.Message, "Close"); }
        finally { LocateFileButton.IsEnabled = true; }
    }
    private void ApplyFileSelection(MapFileSelection? selection)
    {
        _selectedMapFile = selection;
        _overview.HighlightedRanges = selection?.Ranges ?? [];
        if (selection == null)
        {
            _map.SetHighlight([]); HighlightedFileBar.IsVisible = _selectedMapFileId.HasValue;
            HighlightedFile.Text = "Highlighted file is not present in the current layout."; return;
        }
        _map.SetHighlight(selection.Ranges); HighlightedFileBar.IsVisible = true;
        HighlightedFile.Text = $"Highlighted: {UiTextFormatter.FormatHighlightedFile(selection)}";
    }
    private void ClearFileHighlight()
    {
        _regionRequest++;
        _selectedMapFileId = null; _selectedMapPath = null; _selectedMapStream = ""; _selectedMapFile = null;
        _map.SetHighlight([]); _overview.HighlightedRanges = [];
        HighlightedFileBar.IsVisible = false; RedrawMap(); RedrawOverview();
    }
    private static bool RangesOverlap(long a, long b, long c, long d) => a < d && c < b;
    private async void OnExport(object? sender, EventArgs e)
    {
        if (CurrentSession?.Snapshot is not { } snapshot) return;
        await ExportReport(snapshot);
    }
    private async Task ExportReport(JobSnapshot snapshot)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"Tedd-Defrag-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        try
        {
            var report = new JobStore().ReadReport(snapshot.Id) ?? snapshot with { Map = null };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions(JobStore.Json) { WriteIndented = true }));
            await DisplayAlertAsync("Report saved", path, "Close");
        }
        catch (Exception ex) { await DisplayAlertAsync("Export failed", ex.Message, "Close"); }
    }
    private JobSnapshot? _reportSnapshot;
    private readonly MapThumbnailDrawable _reportBeforeMap = new(), _reportAfterMap = new();
    private void ShowCompletionReport(JobSnapshot snapshot, MapCell[]? beforeCells = null, MapCell[]? afterCells = null)
    {
        _reportSnapshot = snapshot;
        bool showLayout = beforeCells is { Length: > 0 } && afterCells is { Length: > 0 };
        ReportLayoutCard.IsVisible = showLayout;
        if (showLayout)
        {
            var palette = Application.Current is App app ? app.ClusterPalette : MapPalette.Dark;
            _reportBeforeMap.Palette = _reportAfterMap.Palette = palette;
            _reportBeforeMap.Cells = beforeCells!; _reportAfterMap.Cells = afterCells!;
            ReportMapBefore.Drawable = _reportBeforeMap; ReportMapAfter.Drawable = _reportAfterMap;
            ReportMapBefore.Invalidate(); ReportMapAfter.Invalidate();
        }
        (string badgeSurface, string badgeLine, string badgeText) = snapshot.State switch
        {
            JobState.Completed => ("NoticeSurface", "NoticeLine", "Accent"),
            JobState.Failed or JobState.Interrupted => ("DangerSurface", "DangerText", "DangerText"),
            _ => ("BadgeSurface", "BadgeLine", "BadgeText"),
        };
        ReportStateBadge.SetDynamicResource(Border.BackgroundProperty, badgeSurface);
        ReportStateBadge.SetDynamicResource(Border.StrokeProperty, badgeLine);
        ReportStateText.SetDynamicResource(Label.TextColorProperty, badgeText);
        ReportStateText.Text = UiTextFormatter.StateLabel(snapshot.State).ToUpperInvariant();
        string operation = UiTextFormatter.OperationName(snapshot.Operation);
        ReportTitle.Text = $"{operation} · {snapshot.Volume}";
        ReportMessage.Text = snapshot.Message;
        ReportMessage.IsVisible = !string.IsNullOrWhiteSpace(snapshot.Message);
        ReportSnapshots.Text = snapshot.Snapshots == null ? "" : $"Drive snapshots: {SnapshotPolicy.Describe(snapshot.Snapshots)}";
        ReportSnapshots.IsVisible = snapshot.Snapshots != null;
        ReportElapsed.Text = TimeSpan.FromMilliseconds(snapshot.ElapsedMilliseconds).ToString(@"hh\:mm\:ss");

        int before = snapshot.InitialFragmentedFiles, after = snapshot.FragmentedFiles;
        ReportFragmented.Text = snapshot.Operation == Operation.Analyze ? $"{after:N0}" : $"{before:N0} → {after:N0}";
        ReportFragmentedDelta.Text = snapshot.Operation == Operation.Analyze
            ? (snapshot.TotalFiles > 0 ? $"{(double)after / snapshot.TotalFiles:P1} of {snapshot.TotalFiles:N0} files" : "Observed")
            : after < before ? $"{before - after:N0} fewer ({(before - after) * 100.0 / before:0.#}%)"
            : after > before ? $"{after - before:N0} more" : "Unchanged";
        ReportFragmentedDelta.SetDynamicResource(Label.TextColorProperty,
            snapshot.Operation == Operation.Analyze ? "Muted" : after < before ? "Accent" : after > before ? "DangerText" : "Muted");
        ReportCompletedHero.Text = CompletedMovesLabel(snapshot);
        ReportCompletedSub.Text = snapshot.PlannedMoves > 0 ? $"of {snapshot.PlannedMoves:N0} planned" : "No moves required";
        ReportRelocatedHero.Text = Format.Bytes(snapshot.BytesMoved);

        bool showSaved = snapshot.CompressionFilesChanged > 0 || snapshot.CompressionBytesSaved != 0;
        ReportSavedCard.IsVisible = showSaved;
        ReportHeroGrid.ColumnDefinitions = showSaved ? Columns("*,*,*,*") : Columns("*,*,*");
        ReportSavedHero.Text = Format.StorageDelta(snapshot.CompressionBytesSaved);

        ReportDetailsPanel.IsVisible = false;
        ReportDetailsToggle.Text = "Show details";
        ReportPlanned.Text = snapshot.PlannedMoves.ToString("N0");
        ReportAttempted.Text = snapshot.AttemptedMoves.ToString("N0");
        ReportVerified.Text = snapshot.VerifiedMoves.ToString("N0");
        ReportFailed.Text = snapshot.FailedMoves.ToString("N0");
        ReportFailed.SetDynamicResource(Label.TextColorProperty, snapshot.FailedMoves > 0 ? "DangerText" : "Ink");
        ReportConsidered.Text = snapshot.FilesConsidered.ToString("N0");
        ReportConstrained.Text = snapshot.FilesBlocked.ToString("N0");
        ReportFragmentedBefore.Text = before.ToString("N0");
        ReportFragmentedAfter.Text = after.ToString("N0");

        bool showCompressionDetails = showSaved || snapshot.CompressionFilesSkipped > 0 || snapshot.CompressionFilesFailed > 0 ||
            snapshot.CompressionObservedAt.HasValue || snapshot.CompressedFileCount > 0;
        ReportCompressionCard.IsVisible = showCompressionDetails;
        ReportCompressionChanged.Text = $"{snapshot.CompressionFilesChanged:N0} files";
        ReportCompressionSkipped.Text = $"{snapshot.CompressionFilesSkipped:N0} files";
        ReportCompressionFailed.Text = $"{snapshot.CompressionFilesFailed:N0} files";
        ReportCompressionSaved.Text = Format.StorageDelta(snapshot.CompressionBytesSaved);
        ReportCompressedInventory.Text = snapshot.CompressionObservedAt.HasValue || snapshot.CompressedFileCount > 0
            ? $"{snapshot.CompressedFileCount:N0} compressed files · {Format.Bytes(snapshot.CompressedBytesSaved)} saved"
            : "Not inspected";
        ReportOverlay.IsVisible = true;
    }
    private void OnCloseCompletionReport(object? sender, EventArgs e) { ReportOverlay.IsVisible = false; _reportSnapshot = null; }
    private async void OnExportCompletionReport(object? sender, EventArgs e)
    {
        if (_reportSnapshot is { } snapshot) await ExportReport(snapshot);
    }
    private async void OnSaveConcurrency(object? sender, EventArgs e)
    {
        if (!ParallelEntry.IsInputValid) { ParallelEntry.Focus(); return; }
        try { await _client.Send(new("settings", Settings: new() { MaxConcurrentVolumes = (int)ParallelEntry.Value, AllowParallelOnSharedStorage = SharedSwitch.IsToggled })); SaveDesktopSettings(); FooterStatus.Text = "Concurrency settings saved for subsequent jobs"; }
        catch (Exception ex) { await DisplayAlertAsync("Concurrency settings", ex.Message, "Close"); }
    }
    private async void OnHistory(object? sender, EventArgs e)
    {
        try
        {
            var jobs = (await _client.Send(new("list"))).Jobs ?? [];
            if (jobs.Length == 0) { await DisplayAlertAsync("Activity", "No jobs have been submitted.", "Close"); return; }
            string[] titles = jobs.Take(30).Select(j => UiTextFormatter.FormatHistoryEntry(j.UpdatedAt, j.Volume, j.Operation, j.State)).ToArray();
            string? choice = await DisplayActionSheetAsync("Select a job to inspect", "Close", null, titles);
            int index = Array.IndexOf(titles, choice);
            if (index >= 0)
            {
                var job = jobs[index];
                var volume = _volumes.FirstOrDefault(v => VolumeKey(v.Root).Equals(VolumeKey(job.Volume), StringComparison.OrdinalIgnoreCase));
                if (volume == null)
                {
                    await DisplayAlertAsync("Activity", $"{job.Volume} is not currently available.", "Close");
                    return;
                }
                var session = SessionFor(volume);
                if (HasActiveJob(session) && session.JobId != job.Id)
                {
                    await DisplayAlertAsync("Activity", $"{job.Volume} has an active job. Select that drive to inspect or control it.", "Close");
                    return;
                }
                session.JobId = job.Id;
                session.AttachedExistingJob = true;
                if (session.Snapshot?.Id != session.JobId) session.Snapshot = null;
                SelectVolume(volume);
            }
        }
        catch (Exception ex) { await DisplayAlertAsync("Activity", ex.Message, "Close"); }
    }
    private VolumeSession? CurrentSession => _volume == null ? null : SessionFor(_volume);
    private VolumeSession SessionFor(VolumeInfo volume)
    {
        if (!_volumeSessions.TryGetValue(volume.Id, out var session)) _volumeSessions.Add(volume.Id, session = new());
        return session;
    }
    private static bool HasActiveJob(VolumeSession? session) => session != null && session.JobId != Guid.Empty &&
        (session.Snapshot == null || session.Snapshot.Id != session.JobId || !session.Snapshot.IsTerminal);
    private static string VolumeKey(string volume) => volume.Trim().TrimEnd('\\');
    private static string Limit(long value, Func<long, string> format, string unlimited) => value == 0 ? unlimited : format(value);
    private sealed class VolumeSession
    {
        public Guid JobId { get; set; }
        public Guid UnavailableLayoutJobId { get; set; }
        public Guid AwaitingReport { get; set; }
        public bool AttachedExistingJob { get; set; }
        public JobSnapshot? Snapshot { get; set; }
        public long SnapshotReceivedAt { get; set; }
        public JobSnapshot? LayoutSnapshot { get; set; }
        public bool CaptureReportLayout { get; set; }
        public MapCell[]? ReportBeforeCells { get; set; }
        public MapCell[]? LastReportBeforeCells { get; set; }
        public MapCell[]? LastReportAfterCells { get; set; }
        public JobSnapshot? CompressionSnapshot { get; set; }
        public VolumeSnapshotInfo? ObservedSnapshots { get; set; }
        public MapCell[] Cells { get; set; } = [];
        public FileRow[]? Files { get; set; }
        public CompressedFileRow[]? CompressedFiles { get; set; }
    }
    private sealed record FileRow(string Path, int Extents, string BytesLabel, string Status);
    private sealed record CompressedFileRow(string Path, string Type, string SizeLabel, string SavedLabel, string PercentLabel);
    private sealed record RuleEditorItem(PathRule Rule, bool Directory);
    private sealed record CompressionEditorItem(CompressionTarget Target, bool Directory);
    private sealed record ClusterHitRow(ClusterFile File)
    {
        public string DisplayPath => File.Path + File.Stream;
        public string BytesLabel => File.Bytes < 0 ? "Unavailable" : Format.Bytes(File.Bytes);
        public string FragmentsLabel => UiTextFormatter.FormatFragments(File.Extents);
        public string Status => File.Status;
    }
    private sealed record PolicyOption(string Icon, string Name, string Description, Operation Operation);
}
