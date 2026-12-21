using System.Diagnostics;
using System.Globalization;
using Tedd.Defrag.Client;
using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;

namespace Tedd.Defrag.Cli.Tui;

internal interface ISpeedDiskBackend
{
    VolumeInfo[] ListVolumes();
    Task<Guid> SubmitJobAsync(JobRequest request, CancellationToken token);
    Task<JobSnapshot?> GetSnapshotAsync(Guid id, CancellationToken token);
    Task ControlJobAsync(Guid id, string action, CancellationToken token);
    Task<MapRegion?> LookupClusterFilesAsync(Guid id, long startCluster, long length, CancellationToken token);
    Task<JobSnapshot[]> GetActiveJobSummariesAsync(CancellationToken token);
}

internal sealed class BrokerSpeedDiskBackend(DefragClient client) : ISpeedDiskBackend
{
    public VolumeInfo[] ListVolumes() => VolumeDiscovery.List();

    public async Task<Guid> SubmitJobAsync(JobRequest request, CancellationToken token)
        => (await client.Send(new("submit", Job: request), startBroker: true, token: token)).Id;

    public async Task<JobSnapshot?> GetSnapshotAsync(Guid id, CancellationToken token)
        => (await client.Send(new("get", Id: id), token: token)).Snapshot;

    public async Task ControlJobAsync(Guid id, string action, CancellationToken token)
        => await client.Send(new(action, Id: id), token: token);

    public Task<MapRegion?> LookupClusterFilesAsync(Guid id, long startCluster, long length, CancellationToken token)
        => client.LookupClusterFiles(id, startCluster, length, token);

    public Task<JobSnapshot[]> GetActiveJobSummariesAsync(CancellationToken token)
        => client.GetActiveJobSummaries(token);
}

internal enum SpeedDiskDialogKind
{
    None,
    StartupPrompt,
    ChooseDrive,
    OptimizationMethod,
    ResourcePreset,
    SnapshotMode,
    FragmentThreshold,
    ColorScheme,
    DiskStatistics,
    FragmentationReport,
    Recommendation,
    WalkMapBlockInfo,
    WarningsLog,
    ConfirmExecute,
    ConfirmQuitRunning,
    Help,
    About,
    ErrorNotice
}

internal enum ResourcePresetKind
{
    Performance,
    Balanced,
    Quiet
}

internal readonly record struct SpeedDiskRect(int X, int Y, int Width, int Height)
{
    public bool Contains(int px, int py) => px >= X && px < X + Width && py >= Y && py < Y + Height;
}

internal sealed class SpeedDiskHitMap
{
    public SpeedDiskRect[] MenuHeaders { get; } = new SpeedDiskRect[4];
    public SpeedDiskRect HelpHeader { get; set; }
    public SpeedDiskRect DropdownRect { get; set; }
    public List<(SpeedDiskRect Rect, int Index)> DropdownItems { get; } = [];
    public SpeedDiskRect MapRect { get; set; }
    public SpeedDiskRect DialogRect { get; set; }
    public List<(SpeedDiskRect Rect, int Index)> DialogListItems { get; } = [];
    public List<(SpeedDiskRect Rect, int Index)> DialogButtons { get; } = [];
    public List<(SpeedDiskRect Rect, string Command)> FooterActions { get; } = [];

    public void Clear()
    {
        Array.Clear(MenuHeaders);
        HelpHeader = default;
        DropdownRect = default;
        DropdownItems.Clear();
        MapRect = default;
        DialogRect = default;
        DialogListItems.Clear();
        DialogButtons.Clear();
        FooterActions.Clear();
    }
}

internal sealed record SpeedDiskMenuItemDef(
    string Label,
    int HotkeyIndex,
    string Shortcut,
    string CommandId,
    bool IsSeparator = false);

internal sealed record SpeedDiskMenuDef(
    string Title,
    int HotkeyIndex,
    SpeedDiskMenuItemDef[] Items);

internal sealed record MethodOption(Operation Operation, string DosTitle, string Detail, bool Supported);

internal sealed class SpeedDiskState
{
    public static readonly int[] FragmentThresholds = [2, 5, 10, 20, 50];

    public static readonly SpeedDiskMenuDef[] Menus =
    [
        new("Optimize", 0,
        [
            new("Analyze Drive", 0, "A", "analyze"),
            new("Preview Optimization", 0, "D", "preview"),
            new("Begin Optimization...", 0, "F5", "execute"),
            new("", -1, "", "", IsSeparator: true),
            new("Drive...", 0, "V", "drive"),
            new("Optimization Method...", 0, "M", "method"),
            new("", -1, "", "", IsSeparator: true),
            new("Pause / Resume", 0, "Space", "pause"),
            new("Cancel Job", 0, "X", "cancel")
        ]),
        new("Configure", 0,
        [
            new("Resource Preset...", 0, "", "preset"),
            new("Snapshot Protection...", 0, "", "snapshots"),
            new("Fragment Threshold...", 0, "", "threshold"),
            new("Read-after-Write Verify", 0, "", "toggle-verify"),
            new("Allow SSD Relocation", 6, "", "toggle-ssd"),
            new("", -1, "", "", IsSeparator: true),
            new("Display Colors...", 8, "", "colors")
        ]),
        new("Information", 0,
        [
            new("Disk Statistics...", 0, "S", "stats"),
            new("Fragmentation Report...", 0, "F", "frag-report"),
            new("Walk Map", 0, "W", "walk-map"),
            new("Recommendation...", 0, "R", "recommendation"),
            new("Warnings & Notices...", 0, "L", "warnings"),
            new("", -1, "", "", IsSeparator: true),
            new("About Speed Disk...", 0, "", "about")
        ]),
        new("Quit", 0,
        [
            new("Quit Speed Disk", 0, "Alt+X", "quit")
        ])
    ];

    private readonly ISpeedDiskBackend _backend;
    private readonly Action _invalidate;
    private readonly Action _requestExit;
    private readonly object _sync = new();
    private readonly Stopwatch _localJobClock = new();

    private VolumeInfo _volume;
    private VolumeInfo[] _volumes;
    private JobSnapshot? _snapshot;
    private Guid _jobId;
    private bool _lastJobWasPreview = true;
    private bool _busy;
    private string _notice = "";
    private string _errorMessage = "";

    private Operation _selectedMethod;
    private ResourcePresetKind _preset = ResourcePresetKind.Performance;
    private bool _verifyMoves = true;
    private bool _allowSsdRelocation;
    private SnapshotHandlingMode _snapshotMode = SnapshotHandlingMode.Protect;
    private int _minimumFragments = 20;
    private SpeedDiskPaletteKind _paletteKind = SpeedDiskPaletteKind.NortonClassic;

    private bool _menuOpen;
    private int _activeMenuIndex;
    private int _activeMenuItemIndex;

    private SpeedDiskDialogKind _dialog = SpeedDiskDialogKind.StartupPrompt;
    private int _dialogListIndex;
    private int _dialogScrollOffset;
    private int _dialogButtonIndex;

    private bool _walkMapActive;
    private int _walkX;
    private int _walkY;
    private int _mapCols = 76;
    private int _mapRows = 13;
    private long _walkBlockStart;
    private long _walkBlockLength;
    private MapCell _walkBlockCell;
    private MapRegion? _walkRegion;
    private bool _walkRegionLoading;
    private string? _walkRegionError;

    private Operation[] _recommendedSteps = [];

    public SpeedDiskHitMap HitMap { get; } = new();

    public SpeedDiskState(VolumeInfo initialVolume, ISpeedDiskBackend backend, Action invalidate, Action requestExit)
    {
        _volume = initialVolume;
        _volumes = [initialVolume];
        _backend = backend;
        _invalidate = invalidate;
        _requestExit = requestExit;
        _selectedMethod = FileSystemCapabilities.Get(initialVolume.FileSystem).DefaultDefrag;
    }

    public VolumeInfo Volume { get { lock (_sync) return _volume; } }
    public VolumeInfo[] Volumes { get { lock (_sync) return _volumes; } }
    public JobSnapshot? Snapshot { get { lock (_sync) return _snapshot; } }
    public Guid JobId { get { lock (_sync) return _jobId; } }
    public bool LastJobWasPreview { get { lock (_sync) return _lastJobWasPreview; } }
    public bool IsBusy { get { lock (_sync) return _busy; } }
    public string Notice { get { lock (_sync) return _notice; } }
    public string ErrorMessage { get { lock (_sync) return _errorMessage; } }
    public Operation SelectedMethod { get { lock (_sync) return _selectedMethod; } }
    public ResourcePresetKind Preset { get { lock (_sync) return _preset; } }
    public bool VerifyMoves { get { lock (_sync) return _verifyMoves; } }
    public bool AllowSsdRelocation { get { lock (_sync) return _allowSsdRelocation; } }
    public SnapshotHandlingMode SnapshotMode { get { lock (_sync) return _snapshotMode; } }
    public int MinimumFragments { get { lock (_sync) return _minimumFragments; } }
    public SpeedDiskPaletteKind PaletteKind { get { lock (_sync) return _paletteKind; } }
    public SpeedDiskPalette Palette => SpeedDiskPalette.FromKind(PaletteKind);

    public bool MenuOpen { get { lock (_sync) return _menuOpen; } }
    public int ActiveMenuIndex { get { lock (_sync) return _activeMenuIndex; } }
    public int ActiveMenuItemIndex { get { lock (_sync) return _activeMenuItemIndex; } }

    public SpeedDiskDialogKind Dialog { get { lock (_sync) return _dialog; } }
    public int DialogListIndex { get { lock (_sync) return _dialogListIndex; } }
    public int DialogScrollOffset { get { lock (_sync) return _dialogScrollOffset; } }
    public int DialogButtonIndex { get { lock (_sync) return _dialogButtonIndex; } }

    public bool WalkMapActive { get { lock (_sync) return _walkMapActive; } }
    public int WalkX { get { lock (_sync) return _walkX; } }
    public int WalkY { get { lock (_sync) return _walkY; } }
    public int MapCols { get { lock (_sync) return _mapCols; } }
    public int MapRows { get { lock (_sync) return _mapRows; } }
    public long WalkBlockStart { get { lock (_sync) return _walkBlockStart; } }
    public long WalkBlockLength { get { lock (_sync) return _walkBlockLength; } }
    public MapCell WalkBlockCell { get { lock (_sync) return _walkBlockCell; } }
    public MapRegion? WalkRegion { get { lock (_sync) return _walkRegion; } }
    public bool WalkRegionLoading { get { lock (_sync) return _walkRegionLoading; } }
    public string? WalkRegionError { get { lock (_sync) return _walkRegionError; } }
    public Operation[] RecommendedSteps { get { lock (_sync) return _recommendedSteps; } }

    public bool HasActiveJob
    {
        get
        {
            lock (_sync)
                return _jobId != Guid.Empty && (_snapshot is null || !_snapshot.IsTerminal);
        }
    }

    public long EffectiveTotalClusters
    {
        get
        {
            lock (_sync)
            {
                if (_snapshot is { TotalClusters: > 0 } snap) return snap.TotalClusters;
                if (_volume.BytesPerCluster > 0 && _volume.SizeBytes > 0)
                    return _volume.SizeBytes / _volume.BytesPerCluster;
                return 0;
            }
        }
    }

    public TimeSpan ElapsedTime
    {
        get
        {
            lock (_sync)
            {
                if (_snapshot is { ElapsedMilliseconds: > 0 } snap)
                    return TimeSpan.FromMilliseconds(snap.ElapsedMilliseconds);
                if (_localJobClock.IsRunning) return _localJobClock.Elapsed;
                return TimeSpan.Zero;
            }
        }
    }

    public void UpdateMapDimensions(int cols, int rows)
    {
        lock (_sync)
        {
            _mapCols = Math.Max(1, cols);
            _mapRows = Math.Max(1, rows);
            _walkX = Math.Clamp(_walkX, 0, _mapCols - 1);
            _walkY = Math.Clamp(_walkY, 0, _mapRows - 1);
        }
    }

    public void ApplySnapshot(JobSnapshot? snapshot)
    {
        lock (_sync)
        {
            _snapshot = snapshot;
            if (snapshot is { IsTerminal: true })
                _localJobClock.Stop();
            if (snapshot is { Snapshots: not null } && _volume.Snapshots != snapshot.Snapshots)
                _volume = _volume with { Snapshots = snapshot.Snapshots };
        }
        _invalidate();
    }

    public void SetNotice(string message)
    {
        lock (_sync) _notice = message;
        _invalidate();
    }

    public async Task TryAttachActiveJobAsync(CancellationToken token)
    {
        try
        {
            var active = await _backend.GetActiveJobSummariesAsync(token);
            string root = Volume.Root;
            var match = active.FirstOrDefault(j => string.Equals(j.Volume, root, StringComparison.OrdinalIgnoreCase));
            if (match is null) return;

            var full = await _backend.GetSnapshotAsync(match.Id, token) ?? match;
            lock (_sync)
            {
                if (_jobId != Guid.Empty) return;
                _jobId = match.Id;
                _snapshot = full;
                _lastJobWasPreview = false;
                if (_dialog == SpeedDiskDialogKind.StartupPrompt) _dialog = SpeedDiskDialogKind.None;
                _notice = $"Attached to active {MethodShortName(full.Operation)} job on {root}";
                if (!full.IsTerminal) _localJobClock.Restart();
            }
            _invalidate();
        }
        catch
        {
            // No live worker running; remain cleanly idle without prompting for elevation.
        }
    }

    public async Task PollOnceAsync(CancellationToken token)
    {
        Guid jobId;
        lock (_sync) jobId = _jobId;
        if (jobId == Guid.Empty) return;

        var snapshot = await _backend.GetSnapshotAsync(jobId, token);
        if (snapshot is not null) ApplySnapshot(snapshot);
    }

    public MethodOption[] GetMethodOptions()
    {
        var fs = Volume.FileSystem;
        (Operation Op, string DosTitle, string Detail)[] catalog =
        [
            (Operation.MinimumWrite, "Unfragment Files Only (Min Write)", "Defragments fragmented files with minimal writes"),
            (Operation.FilesOnly, "Unfragment Files Only (All)", "Defragments all eligible fragmented files"),
            (Operation.PackAndDefrag, "Full Optimization (Pack + Defrag)", "Defragments files and packs free space to end"),
            (Operation.Pack, "Unfragment Free Space (Pack)", "Consolidates free space toward end of drive"),
            (Operation.Alphabetical, "Full with File Sort: By Name", "Packs and orders files alphabetically"),
            (Operation.Size, "Full with File Sort: By Size", "Packs and orders files by file size"),
            (Operation.Extension, "Full with File Sort: By Extension", "Packs and orders files by extension"),
            (Operation.Modified, "Full with File Sort: By Date/Time", "Packs and orders files by modification time"),
            (Operation.DirectoryLocality, "Directory Locality Optimization", "Groups files near their parent directories"),
            (Operation.OptimizeMft, "Optimize MFT (NTFS)", "Defragments movable Master File Table extents"),
            (Operation.DirectoryIndexes, "Optimize Directory Indexes (NTFS)", "Defragments NTFS directory index allocations"),
            (Operation.ReTrim, "ReTRIM Free Space", "Issues Windows TRIM/UNMAP on free space"),
            (Operation.Automatic, "Windows Automatic Maintenance", "Delegates to Windows storage optimizer"),
            (Operation.WindowsDefrag, "Windows Whole-Volume Defrag", "Runs Windows defrag across entire volume"),
            (Operation.SlabConsolidate, "Slab Consolidation (ReFS/NTFS)", "Consolidates storage slabs via Windows")
        ];

        var options = new MethodOption[catalog.Length];
        for (int i = 0; i < catalog.Length; i++)
        {
            var (op, title, detail) = catalog[i];
            options[i] = new(op, title, detail, FileSystemCapabilities.Supports(fs, op));
        }
        return options;
    }

    public string GetMenuItemDisplayText(int menuIndex, int itemIndex)
    {
        var item = Menus[menuIndex].Items[itemIndex];
        return item.CommandId switch
        {
            "preset" => $"{item.Label,-24} {PresetShortName(Preset),6}",
            "snapshots" => $"{item.Label,-23} {SnapshotMode,7}",
            "threshold" => $"{item.Label,-24} {$">={MinimumFragments}",6}",
            "toggle-verify" => $"{item.Label,-26} {(VerifyMoves ? "[✓]" : "[ ]")}",
            "toggle-ssd" => $"{item.Label,-26} {(AllowSsdRelocation ? "[✓]" : "[ ]")}",
            "walk-map" => $"{item.Label,-22} {(WalkMapActive ? "[ON]" : "   W")}",
            _ => string.IsNullOrEmpty(item.Shortcut) ? item.Label : $"{item.Label,-24} {item.Shortcut,6}"
        };
    }

    public bool IsMenuItemEnabled(int menuIndex, int itemIndex)
    {
        var item = Menus[menuIndex].Items[itemIndex];
        if (item.IsSeparator) return false;
        return item.CommandId switch
        {
            "pause" or "cancel" => HasActiveJob,
            _ => true
        };
    }

    public void HandleKey(ConsoleKey key, char keyChar, ConsoleModifiers modifiers)
    {
        bool alt = (modifiers & ConsoleModifiers.Alt) != 0;

        // Global Alt+X quick exit (Norton Utilities classic).
        if (alt && key == ConsoleKey.X)
        {
            RequestQuit();
            return;
        }

        // Global F1 Help (unless already showing Help, in which case Esc/Enter/F1 closes it).
        if (key == ConsoleKey.F1)
        {
            lock (_sync)
            {
                if (_dialog == SpeedDiskDialogKind.Help)
                    _dialog = SpeedDiskDialogKind.None;
                else
                {
                    _menuOpen = false;
                    OpenDialogLocked(SpeedDiskDialogKind.Help);
                }
            }
            _invalidate();
            return;
        }

        // Active modal dialog consumes input first.
        if (Dialog != SpeedDiskDialogKind.None)
        {
            HandleDialogKey(key, keyChar);
            return;
        }

        // Alt+Menu hotkeys work anywhere when no modal dialog is open.
        if (alt)
        {
            int menuIdx = key switch
            {
                ConsoleKey.O => 0,
                ConsoleKey.C => 1,
                ConsoleKey.I => 2,
                ConsoleKey.Q => 3,
                _ => -1
            };
            if (menuIdx >= 0)
            {
                OpenMenu(menuIdx);
                return;
            }
        }

        // F10 toggles menu bar.
        if (key == ConsoleKey.F10)
        {
            lock (_sync)
            {
                _menuOpen = !_menuOpen;
                if (_menuOpen)
                {
                    _activeMenuIndex = 0;
                    _activeMenuItemIndex = FirstSelectableMenuItem(0);
                }
            }
            _invalidate();
            return;
        }

        // Open pull-down menu handling.
        if (MenuOpen)
        {
            HandleMenuKey(key, keyChar);
            return;
        }

        // Walk Map navigation mode.
        if (WalkMapActive)
        {
            if (HandleWalkMapKey(key)) return;
        }

        // Main screen classic Norton Speed Disk shortcuts.
        switch (key)
        {
            case ConsoleKey.A:
                ExecuteCommand("analyze");
                break;
            case ConsoleKey.D:
                ExecuteCommand("preview");
                break;
            case ConsoleKey.F5:
            case ConsoleKey.B:
                ExecuteCommand("execute");
                break;
            case ConsoleKey.M:
            case ConsoleKey.O:
                ExecuteCommand("method");
                break;
            case ConsoleKey.V:
                ExecuteCommand("drive");
                break;
            case ConsoleKey.W:
                ExecuteCommand("walk-map");
                break;
            case ConsoleKey.S:
                ExecuteCommand("stats");
                break;
            case ConsoleKey.F:
                ExecuteCommand("frag-report");
                break;
            case ConsoleKey.R:
                ExecuteCommand("recommendation");
                break;
            case ConsoleKey.L:
                ExecuteCommand("warnings");
                break;
            case ConsoleKey.Spacebar:
            case ConsoleKey.P:
                ExecuteCommand("pause");
                break;
            case ConsoleKey.X:
                ExecuteCommand("cancel");
                break;
            case ConsoleKey.Escape:
                if (HasActiveJob)
                {
                    lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.ConfirmQuitRunning);
                    _invalidate();
                }
                else
                {
                    OpenMenu(0);
                }
                break;
            case ConsoleKey.Q:
                RequestQuit();
                break;
            case ConsoleKey.Enter:
                ExecuteCommand("analyze");
                break;
        }
    }

    public void HandleMouseDown(int x, int y)
    {
        // 1. Active dialog handles clicks first.
        if (Dialog != SpeedDiskDialogKind.None)
        {
            foreach (var (rect, btnIdx) in HitMap.DialogButtons)
            {
                if (rect.Contains(x, y))
                {
                    lock (_sync) _dialogButtonIndex = btnIdx;
                    ActivateDialogButton(btnIdx);
                    return;
                }
            }

            foreach (var (rect, rowIdx) in HitMap.DialogListItems)
            {
                if (rect.Contains(x, y))
                {
                    bool alreadySelected;
                    lock (_sync)
                    {
                        alreadySelected = _dialogListIndex == rowIdx;
                        _dialogListIndex = rowIdx;
                    }
                    _invalidate();
                    if (alreadySelected) ActivateDialogPrimaryAction();
                    return;
                }
            }

            if (!HitMap.DialogRect.Contains(x, y))
            {
                CloseDialog();
            }
            return;
        }

        // 2. Top menu bar clicks (row 0).
        if (HitMap.HelpHeader.Contains(x, y))
        {
            lock (_sync)
            {
                _menuOpen = false;
                OpenDialogLocked(SpeedDiskDialogKind.Help);
            }
            _invalidate();
            return;
        }

        for (int i = 0; i < HitMap.MenuHeaders.Length; i++)
        {
            if (HitMap.MenuHeaders[i].Contains(x, y))
            {
                bool toggleOff;
                lock (_sync)
                {
                    toggleOff = _menuOpen && _activeMenuIndex == i;
                    _menuOpen = !toggleOff;
                    if (_menuOpen)
                    {
                        _activeMenuIndex = i;
                        _activeMenuItemIndex = FirstSelectableMenuItem(i);
                    }
                }
                _invalidate();
                return;
            }
        }

        // 3. Open dropdown clicks.
        if (MenuOpen)
        {
            foreach (var (rect, itemIdx) in HitMap.DropdownItems)
            {
                if (rect.Contains(x, y))
                {
                    int menuIdx = ActiveMenuIndex;
                    if (IsMenuItemEnabled(menuIdx, itemIdx))
                    {
                        string cmd = Menus[menuIdx].Items[itemIdx].CommandId;
                        lock (_sync) _menuOpen = false;
                        ExecuteCommand(cmd);
                    }
                    return;
                }
            }

            if (!HitMap.DropdownRect.Contains(x, y))
            {
                lock (_sync) _menuOpen = false;
                _invalidate();
            }
            return;
        }

        // 4. Footer bar shortcut clicks.
        foreach (var (rect, cmd) in HitMap.FooterActions)
        {
            if (rect.Contains(x, y))
            {
                ExecuteCommand(cmd);
                return;
            }
        }

        // 5. Disk cluster map click -> Walk Map select / inspect!
        if (HitMap.MapRect.Contains(x, y))
        {
            int mx = x - HitMap.MapRect.X;
            int my = y - HitMap.MapRect.Y;
            bool inspectNow;
            lock (_sync)
            {
                inspectNow = _walkMapActive && _walkX == mx && _walkY == my;
                _walkMapActive = true;
                _walkX = Math.Clamp(mx, 0, Math.Max(0, _mapCols - 1));
                _walkY = Math.Clamp(my, 0, Math.Max(0, _mapRows - 1));
            }
            _invalidate();
            if (inspectNow) InspectCurrentWalkBlock();
        }
    }

    public void HandleMouseMove(int x, int y)
    {
        if (Dialog != SpeedDiskDialogKind.None) return;
        if (!MenuOpen) return;

        for (int i = 0; i < HitMap.MenuHeaders.Length; i++)
        {
            if (HitMap.MenuHeaders[i].Contains(x, y) && ActiveMenuIndex != i)
            {
                lock (_sync)
                {
                    _activeMenuIndex = i;
                    _activeMenuItemIndex = FirstSelectableMenuItem(i);
                }
                _invalidate();
                return;
            }
        }

        foreach (var (rect, itemIdx) in HitMap.DropdownItems)
        {
            if (rect.Contains(x, y) && ActiveMenuItemIndex != itemIdx && IsMenuItemEnabled(ActiveMenuIndex, itemIdx))
            {
                lock (_sync) _activeMenuItemIndex = itemIdx;
                _invalidate();
                return;
            }
        }
    }

    public void HandleMouseWheel(int delta)
    {
        if (Dialog == SpeedDiskDialogKind.None || delta == 0) return;
        int step = delta > 0 ? -1 : 1;
        MoveDialogList(step);
    }

    public void ExecuteCommand(string commandId)
    {
        switch (commandId)
        {
            case "menu":
                OpenMenu(0);
                break;
            case "analyze":
                StartJob(Operation.Analyze, preview: true);
                break;
            case "preview":
                StartJob(SelectedMethod, preview: true);
                break;
            case "execute":
                lock (_sync)
                {
                    _menuOpen = false;
                    OpenDialogLocked(SpeedDiskDialogKind.ConfirmExecute);
                }
                _invalidate();
                break;
            case "drive":
                RefreshVolumesAndOpenDriveDialog();
                break;
            case "method":
                OpenMethodDialog();
                break;
            case "pause":
                TogglePause();
                break;
            case "cancel":
                CancelActiveJob();
                break;
            case "preset":
                lock (_sync)
                {
                    OpenDialogLocked(SpeedDiskDialogKind.ResourcePreset);
                    _dialogListIndex = (int)_preset;
                }
                _invalidate();
                break;
            case "snapshots":
                lock (_sync)
                {
                    OpenDialogLocked(SpeedDiskDialogKind.SnapshotMode);
                    _dialogListIndex = (int)_snapshotMode;
                }
                _invalidate();
                break;
            case "threshold":
                lock (_sync)
                {
                    OpenDialogLocked(SpeedDiskDialogKind.FragmentThreshold);
                    _dialogListIndex = Math.Max(0, Array.IndexOf(FragmentThresholds, _minimumFragments));
                }
                _invalidate();
                break;
            case "toggle-verify":
                lock (_sync)
                {
                    _verifyMoves = !_verifyMoves;
                    _notice = $"Read-after-Write Verify {(_verifyMoves ? "enabled" : "disabled (final scan reconciles)")}";
                }
                _invalidate();
                break;
            case "toggle-ssd":
                lock (_sync)
                {
                    _allowSsdRelocation = !_allowSsdRelocation;
                    _notice = $"Allow SSD Relocation {(_allowSsdRelocation ? "enabled" : "disabled")}";
                }
                _invalidate();
                break;
            case "colors":
                lock (_sync)
                {
                    OpenDialogLocked(SpeedDiskDialogKind.ColorScheme);
                    _dialogListIndex = (int)_paletteKind;
                }
                _invalidate();
                break;
            case "stats":
                lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.DiskStatistics);
                _invalidate();
                break;
            case "frag-report":
                lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.FragmentationReport);
                _invalidate();
                break;
            case "walk-map":
                lock (_sync)
                {
                    _walkMapActive = !_walkMapActive;
                    _notice = _walkMapActive
                        ? "Walk Map active: use Arrow keys to inspect clusters, Enter for files, Esc to exit"
                        : "Exited Walk Map";
                }
                _invalidate();
                break;
            case "recommendation":
                OpenRecommendationDialog();
                break;
            case "warnings":
                lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.WarningsLog);
                _invalidate();
                break;
            case "help":
                lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.Help);
                _invalidate();
                break;
            case "about":
                lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.About);
                _invalidate();
                break;
            case "quit":
                RequestQuit();
                break;
        }
    }

    private void OpenMenu(int index)
    {
        lock (_sync)
        {
            _menuOpen = true;
            _activeMenuIndex = Math.Clamp(index, 0, Menus.Length - 1);
            _activeMenuItemIndex = FirstSelectableMenuItem(_activeMenuIndex);
        }
        _invalidate();
    }

    private int FirstSelectableMenuItem(int menuIndex)
    {
        var items = Menus[menuIndex].Items;
        for (int i = 0; i < items.Length; i++)
            if (IsMenuItemEnabled(menuIndex, i)) return i;
        return 0;
    }

    private void HandleMenuKey(ConsoleKey key, char keyChar)
    {
        int menuIdx = ActiveMenuIndex;
        var items = Menus[menuIdx].Items;

        switch (key)
        {
            case ConsoleKey.Escape:
                lock (_sync) _menuOpen = false;
                _invalidate();
                return;
            case ConsoleKey.LeftArrow:
                OpenMenu((menuIdx - 1 + Menus.Length) % Menus.Length);
                return;
            case ConsoleKey.RightArrow:
                OpenMenu((menuIdx + 1) % Menus.Length);
                return;
            case ConsoleKey.UpArrow:
                StepMenuItem(-1);
                return;
            case ConsoleKey.DownArrow:
                StepMenuItem(1);
                return;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                int chosen = ActiveMenuItemIndex;
                if (IsMenuItemEnabled(menuIdx, chosen))
                {
                    string cmd = items[chosen].CommandId;
                    lock (_sync) _menuOpen = false;
                    ExecuteCommand(cmd);
                }
                return;
        }

        if (char.IsLetter(keyChar))
        {
            char upper = char.ToUpperInvariant(keyChar);
            for (int i = 0; i < items.Length; i++)
            {
                if (!IsMenuItemEnabled(menuIdx, i) || items[i].HotkeyIndex < 0) continue;
                if (char.ToUpperInvariant(items[i].Label[items[i].HotkeyIndex]) == upper)
                {
                    string cmd = items[i].CommandId;
                    lock (_sync) _menuOpen = false;
                    ExecuteCommand(cmd);
                    return;
                }
            }
        }
    }

    private void StepMenuItem(int delta)
    {
        lock (_sync)
        {
            var items = Menus[_activeMenuIndex].Items;
            int idx = _activeMenuItemIndex;
            for (int attempt = 0; attempt < items.Length; attempt++)
            {
                idx = (idx + delta + items.Length) % items.Length;
                if (IsMenuItemEnabled(_activeMenuIndex, idx))
                {
                    _activeMenuItemIndex = idx;
                    break;
                }
            }
        }
        _invalidate();
    }

    private bool HandleWalkMapKey(ConsoleKey key)
    {
        int cols = MapCols, rows = MapRows;
        switch (key)
        {
            case ConsoleKey.Escape:
                lock (_sync)
                {
                    _walkMapActive = false;
                    _notice = "Exited Walk Map";
                }
                _invalidate();
                return true;
            case ConsoleKey.LeftArrow:
                lock (_sync)
                {
                    if (_walkX > 0) _walkX--;
                    else if (_walkY > 0) { _walkY--; _walkX = cols - 1; }
                }
                _invalidate();
                return true;
            case ConsoleKey.RightArrow:
                lock (_sync)
                {
                    if (_walkX < cols - 1) _walkX++;
                    else if (_walkY < rows - 1) { _walkY++; _walkX = 0; }
                }
                _invalidate();
                return true;
            case ConsoleKey.UpArrow:
                lock (_sync) _walkY = Math.Max(0, _walkY - 1);
                _invalidate();
                return true;
            case ConsoleKey.DownArrow:
                lock (_sync) _walkY = Math.Min(rows - 1, _walkY + 1);
                _invalidate();
                return true;
            case ConsoleKey.Home:
                lock (_sync) { _walkX = 0; _walkY = 0; }
                _invalidate();
                return true;
            case ConsoleKey.End:
                lock (_sync) { _walkX = cols - 1; _walkY = rows - 1; }
                _invalidate();
                return true;
            case ConsoleKey.PageUp:
                lock (_sync) _walkY = Math.Max(0, _walkY - Math.Max(1, rows / 2));
                _invalidate();
                return true;
            case ConsoleKey.PageDown:
                lock (_sync) _walkY = Math.Min(rows - 1, _walkY + Math.Max(1, rows / 2));
                _invalidate();
                return true;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                InspectCurrentWalkBlock();
                return true;
            default:
                return false;
        }
    }

    private void InspectCurrentWalkBlock()
    {
        long totalClusters = EffectiveTotalClusters;
        int totalBlocks = Math.Max(1, MapCols * MapRows);
        int blockIdx = WalkY * MapCols + WalkX;
        var (start, count) = SpeedDiskMap.ClusterRangeForBlock(totalClusters, blockIdx, totalBlocks);
        var snap = Snapshot;
        var cell = snap?.Map is { Length: > 0 } map
            ? SpeedDiskMap.AggregateBlock(map, blockIdx, totalBlocks)
            : new MapCell(count, 0, 0, 0, 0, 0, 0);

        Guid jobId = JobId;
        lock (_sync)
        {
            _walkBlockStart = start;
            _walkBlockLength = count;
            _walkBlockCell = cell;
            _walkRegion = null;
            _walkRegionError = jobId == Guid.Empty || snap?.ObservedAt == null
                ? "Analyze the drive first to inspect files in this cluster block."
                : null;
            _walkRegionLoading = _walkRegionError is null;
            OpenDialogLocked(SpeedDiskDialogKind.WalkMapBlockInfo);
        }
        _invalidate();

        if (jobId == Guid.Empty || snap?.ObservedAt == null || count <= 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var region = await _backend.LookupClusterFilesAsync(jobId, start, count, cts.Token);
                lock (_sync)
                {
                    if (_dialog == SpeedDiskDialogKind.WalkMapBlockInfo && _walkBlockStart == start)
                    {
                        _walkRegion = region;
                        _walkRegionLoading = false;
                        if (region is null) _walkRegionError = "No cluster detail returned.";
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (_dialog == SpeedDiskDialogKind.WalkMapBlockInfo && _walkBlockStart == start)
                    {
                        _walkRegionLoading = false;
                        _walkRegionError = ex.Message;
                    }
                }
            }
            finally
            {
                _invalidate();
            }
        });
    }

    private void OpenDialogLocked(SpeedDiskDialogKind kind)
    {
        _dialog = kind;
        _dialogListIndex = 0;
        _dialogScrollOffset = 0;
        _dialogButtonIndex = 0;
    }

    private void CloseDialog()
    {
        lock (_sync) _dialog = SpeedDiskDialogKind.None;
        _invalidate();
    }

    private void RefreshVolumesAndOpenDriveDialog()
    {
        VolumeInfo[] list;
        try
        {
            list = _backend.ListVolumes();
            if (list.Length == 0) list = [Volume];
        }
        catch
        {
            list = [Volume];
        }

        lock (_sync)
        {
            _volumes = list;
            OpenDialogLocked(SpeedDiskDialogKind.ChooseDrive);
            int current = Array.FindIndex(list, v => string.Equals(v.Root, _volume.Root, StringComparison.OrdinalIgnoreCase));
            _dialogListIndex = Math.Max(0, current);
        }
        _invalidate();
    }

    private void OpenMethodDialog()
    {
        var methods = GetMethodOptions();
        lock (_sync)
        {
            OpenDialogLocked(SpeedDiskDialogKind.OptimizationMethod);
            int idx = Array.FindIndex(methods, m => m.Operation == _selectedMethod);
            _dialogListIndex = Math.Max(0, idx);
        }
        _invalidate();
    }

    private void OpenRecommendationDialog()
    {
        var snap = Snapshot;
        var vol = Volume;
        Operation[] steps = snap?.ObservedAt != null
            ? MaintenanceRecommendation.SelectSteps(vol, snap.MftExtents, snap.FragmentedDirectoryIndexes,
                snap.EligibleStreamsAtOrAboveThreshold, snap.StreamsAtOrAboveThreshold)
            : [];
        lock (_sync)
        {
            _recommendedSteps = steps;
            OpenDialogLocked(SpeedDiskDialogKind.Recommendation);
        }
        _invalidate();
    }

    public string[] GetDialogButtons() => Dialog switch
    {
        SpeedDiskDialogKind.StartupPrompt => ["Analyze", "Optimize...", "Configure", "Dismiss"],
        SpeedDiskDialogKind.ChooseDrive => ["Select", "Refresh", "Cancel"],
        SpeedDiskDialogKind.OptimizationMethod => ["Preview", "Execute...", "Set Method", "Cancel"],
        SpeedDiskDialogKind.ResourcePreset => ["OK", "Cancel"],
        SpeedDiskDialogKind.SnapshotMode => ["OK", "Cancel"],
        SpeedDiskDialogKind.FragmentThreshold => ["OK", "Cancel"],
        SpeedDiskDialogKind.ColorScheme => ["OK", "Cancel"],
        SpeedDiskDialogKind.Recommendation => RecommendedSteps.Length > 0
            ? ["Preview Step", "Execute...", "Cancel"]
            : ["Analyze Now", "Close"],
        SpeedDiskDialogKind.ConfirmExecute => NeedsSsdOptInWarning()
            ? ["Enable SSD & Run", "Preview Only", "Cancel"]
            : ["Begin Writes", "Preview Only", "Cancel"],
        SpeedDiskDialogKind.ConfirmQuitRunning => ["Detach & Quit", "Cancel Job & Quit", "Stay"],
        _ => ["OK"]
    };

    public bool NeedsSsdOptInWarning()
    {
        var vol = Volume;
        var op = SelectedMethod;
        return op is not (Operation.Analyze or Operation.ReTrim or Operation.SlabConsolidate or Operation.Automatic or Operation.ZeroFreeSpace)
            && vol.SeekPenalty != true
            && !AllowSsdRelocation;
    }

    private int GetDialogListCount() => Dialog switch
    {
        SpeedDiskDialogKind.ChooseDrive => Volumes.Length,
        SpeedDiskDialogKind.OptimizationMethod => GetMethodOptions().Length,
        SpeedDiskDialogKind.ResourcePreset => 3,
        SpeedDiskDialogKind.SnapshotMode => 3,
        SpeedDiskDialogKind.FragmentThreshold => FragmentThresholds.Length,
        SpeedDiskDialogKind.ColorScheme => 3,
        SpeedDiskDialogKind.FragmentationReport => Snapshot?.Files?.Length ?? 0,
        SpeedDiskDialogKind.Recommendation => RecommendedSteps.Length,
        SpeedDiskDialogKind.WalkMapBlockInfo => WalkRegion?.Files.Length ?? 0,
        SpeedDiskDialogKind.WarningsLog => Snapshot?.Warnings?.Length ?? 0,
        _ => 0
    };

    private void MoveDialogList(int delta)
    {
        int count = GetDialogListCount();
        if (count <= 0) return;
        lock (_sync)
        {
            _dialogListIndex = Math.Clamp(_dialogListIndex + delta, 0, count - 1);
            if (_dialogListIndex < _dialogScrollOffset)
                _dialogScrollOffset = _dialogListIndex;
        }
        _invalidate();
    }

    public void EnsureScrollVisible(int visibleRows)
    {
        if (visibleRows <= 0) return;
        lock (_sync)
        {
            if (_dialogListIndex < _dialogScrollOffset)
                _dialogScrollOffset = _dialogListIndex;
            else if (_dialogListIndex >= _dialogScrollOffset + visibleRows)
                _dialogScrollOffset = _dialogListIndex - visibleRows + 1;
            _dialogScrollOffset = Math.Max(0, _dialogScrollOffset);
        }
    }

    private void HandleDialogKey(ConsoleKey key, char keyChar)
    {
        var buttons = GetDialogButtons();
        int listCount = GetDialogListCount();

        switch (key)
        {
            case ConsoleKey.Escape:
                CloseDialog();
                return;
            case ConsoleKey.Tab:
                lock (_sync) _dialogButtonIndex = (_dialogButtonIndex + 1) % buttons.Length;
                _invalidate();
                return;
            case ConsoleKey.LeftArrow:
                lock (_sync) _dialogButtonIndex = (_dialogButtonIndex - 1 + buttons.Length) % buttons.Length;
                _invalidate();
                return;
            case ConsoleKey.RightArrow:
                lock (_sync) _dialogButtonIndex = (_dialogButtonIndex + 1) % buttons.Length;
                _invalidate();
                return;
            case ConsoleKey.UpArrow when listCount > 0:
                MoveDialogList(-1);
                return;
            case ConsoleKey.DownArrow when listCount > 0:
                MoveDialogList(1);
                return;
            case ConsoleKey.PageUp when listCount > 0:
                MoveDialogList(-8);
                return;
            case ConsoleKey.PageDown when listCount > 0:
                MoveDialogList(8);
                return;
            case ConsoleKey.Home when listCount > 0:
                MoveDialogList(-listCount);
                return;
            case ConsoleKey.End when listCount > 0:
                MoveDialogList(listCount);
                return;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                ActivateDialogButton(DialogButtonIndex);
                return;
        }

        // Quick hotkeys inside StartupPrompt.
        if (Dialog == SpeedDiskDialogKind.StartupPrompt && char.IsLetter(keyChar))
        {
            switch (char.ToUpperInvariant(keyChar))
            {
                case 'A': ActivateDialogButton(0); return;
                case 'O': ActivateDialogButton(1); return;
                case 'C': ActivateDialogButton(2); return;
                case 'D': ActivateDialogButton(3); return;
                case 'Q': CloseDialog(); RequestQuit(); return;
            }
        }
    }

    private void ActivateDialogPrimaryAction() => ActivateDialogButton(0);

    private void ActivateDialogButton(int buttonIndex)
    {
        var dlg = Dialog;
        switch (dlg)
        {
            case SpeedDiskDialogKind.StartupPrompt:
                CloseDialog();
                if (buttonIndex == 0) ExecuteCommand("analyze");
                else if (buttonIndex == 1) ExecuteCommand("method");
                else if (buttonIndex == 2) OpenMenu(1);
                break;

            case SpeedDiskDialogKind.ChooseDrive:
                if (buttonIndex == 0)
                {
                    var vols = Volumes;
                    int idx = Math.Clamp(DialogListIndex, 0, Math.Max(0, vols.Length - 1));
                    if (vols.Length > 0)
                    {
                        var chosen = vols[idx];
                        if (!FileSystemCapabilities.IsSupported(chosen.FileSystem))
                        {
                            ShowError($"{chosen.Root} uses {chosen.FileSystem}, which is not supported. Select an NTFS, ReFS, or FAT volume.");
                            return;
                        }
                        lock (_sync)
                        {
                            _volume = chosen;
                            _snapshot = null;
                            _jobId = Guid.Empty;
                            _localJobClock.Reset();
                            _walkMapActive = false;
                            var support = FileSystemCapabilities.Get(chosen.FileSystem);
                            if (!support.Supports(_selectedMethod)) _selectedMethod = support.DefaultDefrag;
                            _dialog = SpeedDiskDialogKind.None;
                            _notice = $"Selected drive {chosen.Root} ({chosen.FileSystem})";
                        }
                        _invalidate();
                        _ = TryAttachActiveJobAsync(CancellationToken.None);
                    }
                }
                else if (buttonIndex == 1) RefreshVolumesAndOpenDriveDialog();
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.OptimizationMethod:
                if (buttonIndex == 3) { CloseDialog(); return; }
                var methods = GetMethodOptions();
                int mIdx = Math.Clamp(DialogListIndex, 0, methods.Length - 1);
                var selected = methods[mIdx];
                if (!selected.Supported)
                {
                    ShowError($"{selected.DosTitle} is not supported on {Volume.FileSystem}.");
                    return;
                }
                lock (_sync)
                {
                    _selectedMethod = selected.Operation;
                    _dialog = SpeedDiskDialogKind.None;
                    _notice = $"Optimization method: {selected.DosTitle}";
                }
                _invalidate();
                if (buttonIndex == 0) StartJob(selected.Operation, preview: true);
                else if (buttonIndex == 1)
                {
                    lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.ConfirmExecute);
                    _invalidate();
                }
                break;

            case SpeedDiskDialogKind.ResourcePreset:
                if (buttonIndex == 0)
                {
                    lock (_sync)
                    {
                        _preset = (ResourcePresetKind)Math.Clamp(_dialogListIndex, 0, 2);
                        _dialog = SpeedDiskDialogKind.None;
                        _notice = $"Resource preset: {_preset}";
                    }
                    _invalidate();
                }
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.SnapshotMode:
                if (buttonIndex == 0)
                {
                    lock (_sync)
                    {
                        _snapshotMode = (SnapshotHandlingMode)Math.Clamp(_dialogListIndex, 0, 2);
                        _dialog = SpeedDiskDialogKind.None;
                        _notice = $"Snapshot protection: {_snapshotMode}";
                    }
                    _invalidate();
                }
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.FragmentThreshold:
                if (buttonIndex == 0)
                {
                    lock (_sync)
                    {
                        _minimumFragments = FragmentThresholds[Math.Clamp(_dialogListIndex, 0, FragmentThresholds.Length - 1)];
                        _dialog = SpeedDiskDialogKind.None;
                        _notice = $"Minimum fragmentation threshold: {_minimumFragments} fragments";
                    }
                    _invalidate();
                }
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.ColorScheme:
                if (buttonIndex == 0)
                {
                    lock (_sync)
                    {
                        _paletteKind = (SpeedDiskPaletteKind)Math.Clamp(_dialogListIndex, 0, 2);
                        _dialog = SpeedDiskDialogKind.None;
                        _notice = $"Display color scheme: {SpeedDiskPalette.FromKind(_paletteKind).Name}";
                    }
                    _invalidate();
                }
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.Recommendation:
                var steps = RecommendedSteps;
                if (steps.Length == 0)
                {
                    CloseDialog();
                    if (buttonIndex == 0) StartJob(Operation.Analyze, preview: true);
                    return;
                }
                if (buttonIndex == 2) { CloseDialog(); return; }
                var step = steps[Math.Clamp(DialogListIndex, 0, steps.Length - 1)];
                lock (_sync)
                {
                    _selectedMethod = step;
                    _dialog = SpeedDiskDialogKind.None;
                }
                _invalidate();
                if (buttonIndex == 0) StartJob(step, preview: true);
                else if (buttonIndex == 1)
                {
                    lock (_sync) OpenDialogLocked(SpeedDiskDialogKind.ConfirmExecute);
                    _invalidate();
                }
                break;

            case SpeedDiskDialogKind.ConfirmExecute:
                if (buttonIndex == 0)
                {
                    if (NeedsSsdOptInWarning())
                    {
                        lock (_sync) _allowSsdRelocation = true;
                    }
                    CloseDialog();
                    StartJob(SelectedMethod, preview: false);
                }
                else if (buttonIndex == 1)
                {
                    CloseDialog();
                    StartJob(SelectedMethod, preview: true);
                }
                else CloseDialog();
                break;

            case SpeedDiskDialogKind.ConfirmQuitRunning:
                if (buttonIndex == 0)
                {
                    CloseDialog();
                    _requestExit();
                }
                else if (buttonIndex == 1)
                {
                    CloseDialog();
                    CancelAndExit();
                }
                else CloseDialog();
                break;

            default:
                CloseDialog();
                break;
        }
    }

    public JobRequest BuildRequest(Operation operation, bool preview)
    {
        lock (_sync)
        {
            var basePolicy = _preset switch
            {
                ResourcePresetKind.Quiet => ResourcePolicy.Quiet,
                ResourcePresetKind.Balanced => ResourcePolicy.Balanced,
                _ => ResourcePolicy.Performance
            };
            var resources = basePolicy with { VerifyMoves = _verifyMoves };
            var snapshots = SnapshotPolicy.Default with { Mode = _snapshotMode };
            return new JobRequest
            {
                Volume = _volume.Root,
                Operation = operation,
                Preview = preview,
                Resources = resources,
                Snapshots = snapshots,
                MinimumFragments = _minimumFragments,
                AllowSsdRelocation = _allowSsdRelocation
            };
        }
    }

    private void StartJob(Operation operation, bool preview)
    {
        lock (_sync)
        {
            if (_busy) return;
            _busy = true;
            _menuOpen = false;
            _dialog = SpeedDiskDialogKind.None;
            _lastJobWasPreview = preview;
            _notice = preview
                ? $"Submitting {MethodShortName(operation)} (Preview) on {_volume.Root}..."
                : $"Submitting {MethodShortName(operation)} (Execute) on {_volume.Root}...";
        }
        _invalidate();

        var request = BuildRequest(operation, preview);
        _ = Task.Run(async () =>
        {
            try
            {
                FileSystemCapabilities.Validate(Volume.FileSystem, operation);
                request.Validate();
                var id = await _backend.SubmitJobAsync(request, CancellationToken.None);
                lock (_sync)
                {
                    _jobId = id;
                    _snapshot = new JobSnapshot(id, request.Volume, operation, JobState.Queued,
                        preview ? "Queued (Preview — no writes)" : "Queued for optimization",
                        0, 0, 0, 0, 0, DateTimeOffset.UtcNow);
                    _localJobClock.Restart();
                    _notice = preview
                        ? $"{MethodShortName(operation)} preview started on {request.Volume}"
                        : $"{MethodShortName(operation)} started on {request.Volume}";
                }
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            finally
            {
                lock (_sync) _busy = false;
                _invalidate();
            }
        });
    }

    private void TogglePause()
    {
        Guid jobId;
        bool isPaused;
        lock (_sync)
        {
            if (_busy || _jobId == Guid.Empty || (_snapshot?.IsTerminal == true)) return;
            _busy = true;
            jobId = _jobId;
            isPaused = _snapshot?.State == JobState.Paused;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.ControlJobAsync(jobId, isPaused ? "resume" : "pause", CancellationToken.None);
                SetNotice(isPaused ? "Resumed optimization job" : "Paused optimization job");
            }
            catch (Exception ex) { ShowError(ex.Message); }
            finally { lock (_sync) _busy = false; _invalidate(); }
        });
    }

    private void CancelActiveJob()
    {
        Guid jobId;
        lock (_sync)
        {
            if (_busy || _jobId == Guid.Empty || (_snapshot?.IsTerminal == true)) return;
            _busy = true;
            jobId = _jobId;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.ControlJobAsync(jobId, "cancel", CancellationToken.None);
                SetNotice("Cancellation requested");
            }
            catch (Exception ex) { ShowError(ex.Message); }
            finally { lock (_sync) _busy = false; _invalidate(); }
        });
    }

    private void CancelAndExit()
    {
        Guid jobId = JobId;
        if (jobId == Guid.Empty) { _requestExit(); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _backend.ControlJobAsync(jobId, "cancel", cts.Token);
            }
            catch { }
            finally { _requestExit(); }
        });
    }

    private void RequestQuit()
    {
        if (HasActiveJob)
        {
            lock (_sync)
            {
                _menuOpen = false;
                OpenDialogLocked(SpeedDiskDialogKind.ConfirmQuitRunning);
            }
            _invalidate();
            return;
        }
        _requestExit();
    }

    private void ShowError(string message)
    {
        lock (_sync)
        {
            _errorMessage = string.IsNullOrWhiteSpace(message) ? "An unexpected error occurred." : message;
            _notice = _errorMessage;
            OpenDialogLocked(SpeedDiskDialogKind.ErrorNotice);
        }
        _invalidate();
    }

    public static string MethodShortName(Operation op) => op switch
    {
        Operation.Analyze => "Analyze Drive",
        Operation.MinimumWrite => "Unfragment Files (Min Write)",
        Operation.FilesOnly => "Unfragment Files Only",
        Operation.PackAndDefrag => "Full Optimization",
        Operation.Pack => "Unfragment Free Space",
        Operation.Alphabetical => "Full Sort: Name",
        Operation.Size => "Full Sort: Size",
        Operation.Created => "Full Sort: Created",
        Operation.Modified => "Full Sort: Date/Time",
        Operation.Extension => "Full Sort: Extension",
        Operation.DirectoryLocality => "Directory Locality",
        Operation.PrepareShrink => "Prepare Shrink",
        Operation.OptimizeMft => "Optimize MFT",
        Operation.DirectoryIndexes => "Optimize Dir Indexes",
        Operation.ReTrim => "ReTRIM Free Space",
        Operation.SlabConsolidate => "Slab Consolidation",
        Operation.Automatic => "Windows Automatic",
        Operation.WindowsDefrag => "Windows Defrag",
        Operation.ZeroFreeSpace => "Zero Free Space",
        _ => op.ToString()
    };

    public static string PresetShortName(ResourcePresetKind preset) => preset switch
    {
        ResourcePresetKind.Quiet => "Quiet",
        ResourcePresetKind.Balanced => "Bal",
        _ => "Perf"
    };

    public static string MediaLabel(VolumeInfo volume) => volume.SeekPenalty switch
    {
        true when volume.TrimEnabled == true => "HDD/TRIM",
        true => "HDD",
        false when volume.TrimEnabled == true => "SSD/TRIM",
        false => "SSD",
        _ => "Drive"
    };

    public static string FormatElapsed(TimeSpan elapsed)
    {
        int totalHours = (int)elapsed.TotalHours;
        return string.Create(CultureInfo.InvariantCulture, $"{totalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
    }

    public static string FormatUnfragmentedPercent(JobSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.TotalFiles <= 0) return "--";
        double pct = Math.Clamp((double)(snapshot.TotalFiles - snapshot.FragmentedFiles) / snapshot.TotalFiles * 100.0, 0, 100);
        return $"{pct.ToString("0.#", CultureInfo.InvariantCulture)}%";
    }
}
