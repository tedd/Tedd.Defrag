using System.Text;
using Tedd.Defrag.Cli.Tui;
using Tedd.Defrag.Core;
using Tedd.TUI;
using Tedd.TUI.Media;
using Xunit;
using Xunit.Abstractions;

namespace Tedd.Defrag.Tests;

public sealed class SpeedDiskTuiTests(ITestOutputHelper output)
{
    private sealed class FakeBackend : ISpeedDiskBackend
    {
        public VolumeInfo[] AvailableVolumes { get; set; } = [CreateSampleVolume()];
        public List<JobRequest> Submitted { get; } = [];
        public List<(Guid Id, string Action)> Controls { get; } = [];
        public List<(Guid Id, long Start, long Length)> Lookups { get; } = [];
        public JobSnapshot? ActiveSnapshot { get; set; }
        public JobSnapshot[] ActiveJobSummaries { get; set; } = [];
        public MapRegion? LookupResult { get; set; }

        public VolumeInfo[] ListVolumes() => AvailableVolumes;

        public Task<Guid> SubmitJobAsync(JobRequest request, CancellationToken token)
        {
            Submitted.Add(request);
            return Task.FromResult(request.Id);
        }

        public Task<JobSnapshot?> GetSnapshotAsync(Guid id, CancellationToken token)
            => Task.FromResult(ActiveSnapshot);

        public Task ControlJobAsync(Guid id, string action, CancellationToken token)
        {
            Controls.Add((id, action));
            return Task.CompletedTask;
        }

        public Task<MapRegion?> LookupClusterFilesAsync(Guid id, long startCluster, long length, CancellationToken token)
        {
            Lookups.Add((id, startCluster, length));
            return Task.FromResult(LookupResult);
        }

        public Task<JobSnapshot[]> GetActiveJobSummariesAsync(CancellationToken token)
            => Task.FromResult(ActiveJobSummaries);
    }

    private static VolumeInfo CreateSampleVolume(string root = "C:\\", string fs = "NTFS", bool? seekPenalty = true)
        => new(
            Id: @"\\?\Volume{00000000-0000-0000-0000-000000000001}\",
            Root: root,
            Label: "SYSTEM",
            FileSystem: fs,
            SizeBytes: 512L * 1024 * 1024 * 1024,
            FreeBytes: 210L * 1024 * 1024 * 1024,
            BytesPerCluster: 4096,
            SeekPenalty: seekPenalty,
            TrimEnabled: true,
            Resources: ["disk:0"],
            TopologyConfidence: "OS disk extents",
            Snapshots: new VolumeSnapshotInfo(SnapshotDetectionState.Present, Count: 2, DiffUsedBytes: 128L * 1024 * 1024, DiffMaxBytes: 10L * 1024 * 1024 * 1024));

    private static JobSnapshot CreateRunningSnapshot(Guid id)
    {
        var cells = new MapCell[1024];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = i switch
            {
                < 40 => new(1000, 1000, 0, 500, 0, 0, 0),      // Metadata
                < 260 => new(1000, 1000, 0, 0, 0, 0, 0),       // Used (contiguous)
                260 => new(1000, 1000, 0, 0, 0, 1000, 0),      // Reading
                261 => new(1000, 1000, 0, 0, 0, 0, 1000),      // Writing
                < 340 => new(1000, 1000, 600, 0, 0, 0, 0),     // Fragmented
                < 360 => new(1000, 1000, 0, 0, 900, 0, 0),     // Unmovable
                < 900 => new(1000, 0, 0, 0, 0, 0, 0),          // Unused
                _ => new(1000, 0, 0, 0, 0, 0, 0, Unknown: 1000) // Scanning
            };
        }

        return new JobSnapshot(
            Id: id,
            Volume: "C:\\",
            Operation: Operation.PackAndDefrag,
            State: JobState.Running,
            Message: @"C:\Users\Tedd\Videos\capture_2026_raw.mkv",
            Progress: 0.42,
            BytesMoved: 184L * 1024 * 1024,
            FilesScanned: 215_430,
            FragmentedFiles: 142,
            TotalFiles: 215_430,
            UpdatedAt: DateTimeOffset.UtcNow,
            ObservedAt: DateTimeOffset.UtcNow,
            Map: cells,
            Files:
            [
                new(@"C:\Users\Tedd\Videos\capture_2026_raw.mkv", "", 487, 4L * 1024 * 1024 * 1024, "Eligible"),
                new(@"C:\ProgramData\Cache\index.db", "", 112, 256L * 1024 * 1024, "Eligible"),
                new(@"C:\pagefile.sys", "", 34, 16L * 1024 * 1024 * 1024, "Excluded")
            ],
            Warnings: ["Snapshot protection active: System Volume Information excluded."],
            PlannedBytes: 420L * 1024 * 1024,
            TotalBytes: 512L * 1024 * 1024 * 1024,
            FreeBytes: 210L * 1024 * 1024 * 1024,
            PlannedMoves: 800,
            AttemptedMoves: 340,
            VerifiedMoves: 336,
            FailedMoves: 0,
            ElapsedMilliseconds: 83_000,
            WorkerBuild: "0.1.0-test",
            Diagnostics: new JobDiagnostics(
                Scan: null,
                Planning: null,
                Execution: new WorkProgress("Relocating", 336, 800, "moves", BytesProcessed: 184L * 1024 * 1024, ElapsedMilliseconds: 4_000),
                LogicalProcessors: 16,
                ProcessThreads: 12,
                PrivateBytes: 64L * 1024 * 1024,
                CpuMilliseconds: 1200,
                MapAcceleration: "SIMD"),
            FragmentationThreshold: 20,
            StreamsAtOrAboveThreshold: 3,
            EligibleStreamsAtOrAboveThreshold: 2,
            MftExtents: 3,
            FragmentedDirectoryIndexes: 2,
            TotalClusters: 134_217_728);
    }

    private static string DumpBuffer(VirtualBuffer buffer)
    {
        var sb = new StringBuilder((buffer.Width + 2) * buffer.Height);
        for (int y = 0; y < buffer.Height; y++)
        {
            for (int x = 0; x < buffer.Width; x++)
                sb.Append(buffer.GetPixel(x, y).Character);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string RowText(VirtualBuffer buffer, int y)
    {
        var chars = new char[buffer.Width];
        for (int x = 0; x < buffer.Width; x++)
            chars[x] = buffer.GetPixel(x, y).Character;
        return new string(chars);
    }

    [Fact]
    public void Classic80x25_RendersAuthenticNortonSpeedDiskChromeAndMap()
    {
        var backend = new FakeBackend();
        var state = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => { });
        state.HandleKey(ConsoleKey.Escape, '\0', 0); // Dismiss startup prompt to inspect main screen.
        state.ApplySnapshot(CreateRunningSnapshot(Guid.NewGuid()));

        var buffer = new VirtualBuffer(80, 25);
        SpeedDiskRenderer.Render(buffer, state);

        string menuRow = RowText(buffer, 0);
        Assert.Contains("Optimize", menuRow);
        Assert.Contains("Configure", menuRow);
        Assert.Contains("Information", menuRow);
        Assert.Contains("Quit", menuRow);
        Assert.Contains("F1=Help", menuRow);

        // Verify classic Norton Light Gray menu bar & Red hotkey letter 'O' in Optimize.
        int optIdx = menuRow.IndexOf("Optimize", StringComparison.Ordinal);
        Assert.True(optIdx >= 0);
        var oCell = buffer.GetPixel(optIdx, 0);
        Assert.Equal(SpeedDiskPalette.VgaDarkRed, oCell.Foreground);
        Assert.Equal(SpeedDiskPalette.VgaLightGray, oCell.Background);

        // Verify deep blue DOS desktop canvas & all CP437 Speed Disk block glyphs rendered on map.
        string screen = DumpBuffer(buffer);
        Assert.Contains("Status", screen);
        Assert.Contains("Legend", screen);
        Assert.Contains("Elapsed Time: 00:01:23", screen);
        Assert.Contains("42%", screen);
        Assert.Contains("1 block =", screen);
        Assert.Contains(SpeedDiskMap.UsedChar, screen);
        Assert.Contains(SpeedDiskMap.FragmentedChar, screen);
        Assert.Contains(SpeedDiskMap.UnusedChar, screen);
        Assert.Contains(SpeedDiskMap.MetadataChar, screen);
        Assert.Contains(SpeedDiskMap.UnmovableChar, screen);
        Assert.Contains(SpeedDiskMap.ReadingChar, screen);
        Assert.Contains(SpeedDiskMap.WritingChar, screen);
        Assert.Contains(SpeedDiskMap.ScanningChar, screen);

        // Verify classic Norton Speed Disk bottom status bar fits every hint including Quit at 80 cols.
        string bottomRow = RowText(buffer, 24);
        Assert.Contains("Speed Disk", bottomRow);
        Assert.Contains("F10=Menu", bottomRow);
        Assert.Contains("Q=Quit", bottomRow);

        // Verify translucent black drop shadow beneath Status box (row 23).
        var shadowCell = buffer.GetPixel(6, 23);
        Assert.Equal(SpeedDiskPalette.VgaBlack, shadowCell.Background);

        output.WriteLine("=== 80x25 MAIN RUNNING SCREEN ===");
        output.WriteLine(screen);

        // Also dump Startup prompt, Optimize menu, and Disk Statistics at 80x25 for visual audit.
        var startupState = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => { });
        SpeedDiskRenderer.Render(buffer, startupState);
        string startupDump = DumpBuffer(buffer);
        Assert.Contains("Analyze", startupDump);
        Assert.Contains("Optimize...", startupDump);
        Assert.Contains("Configure", startupDump);
        Assert.Contains("Dismiss", startupDump);
        output.WriteLine("=== 80x25 STARTUP PROMPT ===");
        output.WriteLine(startupDump);

        state.HandleKey(ConsoleKey.F10, '\0', 0);
        SpeedDiskRenderer.Render(buffer, state);
        output.WriteLine("=== 80x25 OPTIMIZE MENU ===");
        output.WriteLine(DumpBuffer(buffer));

        state.HandleKey(ConsoleKey.Escape, '\0', 0);
        state.ExecuteCommand("stats");
        SpeedDiskRenderer.Render(buffer, state);
        string statsDump = DumpBuffer(buffer);
        Assert.Contains("Dir indexes: 2", statsDump);
        Assert.Contains("Fail 0", statsDump);
        output.WriteLine("=== 80x25 DISK STATISTICS ===");
        output.WriteLine(statsDump);
    }

    [Fact]
    public void MapClassification_MapsAllStatesToDistinctSpeedDiskGlyphs()
    {
        var palette = SpeedDiskPalette.NortonClassic;
        Assert.Equal(SpeedDiskBlockKind.Unused, SpeedDiskMap.Classify(new(100, 0, 0, 0, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Unused, SpeedDiskMap.Classify(new(100, 10, 0, 0, 10, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Used, SpeedDiskMap.Classify(new(100, 100, 0, 0, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Used, SpeedDiskMap.Classify(new(100, 50, 0, 0, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Fragmented, SpeedDiskMap.Classify(new(100, 100, 20, 0, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Metadata, SpeedDiskMap.Classify(new(100, 100, 0, 50, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Metadata, SpeedDiskMap.Classify(new(100, 25, 0, 25, 0, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Unmovable, SpeedDiskMap.Classify(new(100, 100, 0, 0, 80, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Unmovable, SpeedDiskMap.Classify(new(100, 60, 0, 0, 30, 0, 0)));
        Assert.Equal(SpeedDiskBlockKind.Reading, SpeedDiskMap.Classify(new(100, 100, 0, 0, 0, 10, 0)));
        Assert.Equal(SpeedDiskBlockKind.Writing, SpeedDiskMap.Classify(new(100, 100, 0, 0, 0, 0, 10)));
        Assert.Equal(SpeedDiskBlockKind.Scanning, SpeedDiskMap.Classify(new(100, 0, 0, 0, 0, 0, 0, Unknown: 100)));

        // Every block kind gets a unique symbol so even monochrome/colorblind displays remain distinct.
        var symbols = Enum.GetValues<SpeedDiskBlockKind>()
            .Select(k => SpeedDiskMap.GlyphFor(k, palette).Symbol)
            .ToHashSet();
        Assert.Equal(Enum.GetValues<SpeedDiskBlockKind>().Length, symbols.Count);
    }

    [Fact]
    public async Task Startup_DoesNotSubmitWorkAutomatically_AndAttachesWhenActiveJobExists()
    {
        var backend = new FakeBackend();
        var state = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => { });

        Assert.Equal(SpeedDiskDialogKind.StartupPrompt, state.Dialog);
        Assert.Empty(backend.Submitted);

        // Simulate an already-running job on C:\.
        var running = CreateRunningSnapshot(Guid.NewGuid());
        backend.ActiveJobSummaries = [running];
        backend.ActiveSnapshot = running;

        await state.TryAttachActiveJobAsync(CancellationToken.None);
        Assert.Equal(running.Id, state.JobId);
        Assert.Equal(SpeedDiskDialogKind.None, state.Dialog);
        Assert.Empty(backend.Submitted);
    }

    [Fact]
    public async Task KeyboardWorkflow_MenusAnalyzePreviewExecuteAndPauseWorkEndToEnd()
    {
        var backend = new FakeBackend();
        bool exited = false;
        var state = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => exited = true);

        // Dismiss startup dialog.
        state.HandleKey(ConsoleKey.Escape, '\0', 0);
        Assert.Equal(SpeedDiskDialogKind.None, state.Dialog);

        // Open Optimize menu with F10, move to Configure with RightArrow, close with Escape.
        state.HandleKey(ConsoleKey.F10, '\0', 0);
        Assert.True(state.MenuOpen);
        Assert.Equal(0, state.ActiveMenuIndex);

        state.HandleKey(ConsoleKey.RightArrow, '\0', 0);
        Assert.Equal(1, state.ActiveMenuIndex);

        // Render with open menu to ensure dropdown renders cleanly.
        var buf = new VirtualBuffer(80, 25);
        SpeedDiskRenderer.Render(buf, state);
        Assert.Contains("Read-after-Write Verify", DumpBuffer(buf));

        state.HandleKey(ConsoleKey.Escape, '\0', 0);
        Assert.False(state.MenuOpen);

        // Press A to Analyze (read-only).
        state.HandleKey(ConsoleKey.A, 'a', 0);
        await WaitUntilAsync(() => backend.Submitted.Count == 1);
        Assert.Equal(Operation.Analyze, backend.Submitted[0].Operation);
        Assert.True(backend.Submitted[0].Preview);

        // Press F5 -> opens ConfirmExecute (never silently writes!).
        state.HandleKey(ConsoleKey.F5, '\0', 0);
        Assert.Equal(SpeedDiskDialogKind.ConfirmExecute, state.Dialog);
        Assert.Single(backend.Submitted);

        // Confirm Begin Writes (button 0).
        state.HandleKey(ConsoleKey.Enter, '\r', 0);
        await WaitUntilAsync(() => backend.Submitted.Count == 2);
        Assert.Equal(state.SelectedMethod, backend.Submitted[1].Operation);
        Assert.False(backend.Submitted[1].Preview);

        // Pause running job with Space.
        state.ApplySnapshot(CreateRunningSnapshot(backend.Submitted[1].Id));
        state.HandleKey(ConsoleKey.Spacebar, ' ', 0);
        await WaitUntilAsync(() => backend.Controls.Count == 1);
        Assert.Equal("pause", backend.Controls[0].Action);

        // Quitting while running asks for confirmation instead of silently dropping out.
        state.HandleKey(ConsoleKey.Q, 'q', 0);
        Assert.Equal(SpeedDiskDialogKind.ConfirmQuitRunning, state.Dialog);
        Assert.False(exited);

        // Confirm Detach & Quit (button 0).
        state.HandleKey(ConsoleKey.Enter, '\r', 0);
        Assert.True(exited);
    }

    [Fact]
    public async Task WalkMap_NavigatesClusterGridAndInspectsFiles()
    {
        var backend = new FakeBackend
        {
            LookupResult = new MapRegion(
                StartCluster: 1000,
                ClusterCount: 500,
                TotalClusters: 134_217_728,
                Cells: [],
                Files: [new(42, @"C:\Data\archive.bin", "", 64L * 1024 * 1024, 16384, 500, 12, "Eligible")],
                FileCount: 1)
        };

        var state = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => { });
        state.HandleKey(ConsoleKey.Escape, '\0', 0);

        // Simulate attached analyzed job so LookupClusterFilesAsync is called.
        var snap = CreateRunningSnapshot(Guid.NewGuid());
        backend.ActiveJobSummaries = [snap];
        backend.ActiveSnapshot = snap;
        await state.TryAttachActiveJobAsync(CancellationToken.None);

        var buf = new VirtualBuffer(80, 25);
        SpeedDiskRenderer.Render(buf, state);

        // Enter Walk Map with W and move cursor.
        state.HandleKey(ConsoleKey.W, 'w', 0);
        Assert.True(state.WalkMapActive);
        state.HandleKey(ConsoleKey.RightArrow, '\0', 0);
        state.HandleKey(ConsoleKey.DownArrow, '\0', 0);
        Assert.Equal(1, state.WalkX);
        Assert.Equal(1, state.WalkY);

        SpeedDiskRenderer.Render(buf, state);
        Assert.Contains("WALK MAP", RowText(buf, 1));

        // Press Enter to inspect block files.
        state.HandleKey(ConsoleKey.Enter, '\r', 0);
        Assert.Equal(SpeedDiskDialogKind.WalkMapBlockInfo, state.Dialog);
        await WaitUntilAsync(() => !state.WalkRegionLoading && state.WalkRegion != null);

        SpeedDiskRenderer.Render(buf, state);
        string dialogDump = DumpBuffer(buf);
        Assert.Contains("Block Information (Walk Map)", dialogDump);
        Assert.Contains("archive.bin", dialogDump);
    }

    [Fact]
    public void MouseInteraction_OpensMenusClicksMapAndSwitchesPalettes()
    {
        var backend = new FakeBackend();
        var state = new SpeedDiskState(CreateSampleVolume(), backend, () => { }, () => { });
        state.HandleKey(ConsoleKey.Escape, '\0', 0);
        state.ApplySnapshot(CreateRunningSnapshot(Guid.NewGuid()));

        var buf = new VirtualBuffer(96, 30);
        SpeedDiskRenderer.Render(buf, state);

        // Click "Configure" header in top menu bar.
        var cfgRect = state.HitMap.MenuHeaders[1];
        state.HandleMouseDown(cfgRect.X + 1, cfgRect.Y);
        Assert.True(state.MenuOpen);
        Assert.Equal(1, state.ActiveMenuIndex);

        SpeedDiskRenderer.Render(buf, state);
        // Click "Display Colors..." item (last item in Configure menu).
        var colorItem = state.HitMap.DropdownItems[^1];
        state.HandleMouseDown(colorItem.Rect.X + 2, colorItem.Rect.Y);
        Assert.Equal(SpeedDiskDialogKind.ColorScheme, state.Dialog);

        // Select Norton Cyan (index 1) and confirm.
        state.HandleKey(ConsoleKey.DownArrow, '\0', 0);
        state.HandleKey(ConsoleKey.Enter, '\r', 0);
        Assert.Equal(SpeedDiskPaletteKind.NortonCyan, state.PaletteKind);
        Assert.Equal(SpeedDiskDialogKind.None, state.Dialog);

        // Click inside the cluster map to activate Walk Map at clicked cell.
        SpeedDiskRenderer.Render(buf, state);
        var mapRect = state.HitMap.MapRect;
        state.HandleMouseDown(mapRect.X + 5, mapRect.Y + 3);
        Assert.True(state.WalkMapActive);
        Assert.Equal(5, state.WalkX);
        Assert.Equal(3, state.WalkY);
    }

    [Theory]
    [InlineData(40, 12)]
    [InlineData(60, 18)]
    [InlineData(80, 25)]
    [InlineData(120, 36)]
    public void AllDialogsAndPalettes_RenderSafelyAcrossTerminalSizes(int width, int height)
    {
        var backend = new FakeBackend();
        var state = new SpeedDiskState(CreateSampleVolume(seekPenalty: false), backend, () => { }, () => { });
        state.ApplySnapshot(CreateRunningSnapshot(Guid.NewGuid()));

        var buf = new VirtualBuffer(width, height);
        foreach (var cmd in new[] { "stats", "frag-report", "recommendation", "warnings", "method", "drive", "preset", "snapshots", "threshold", "colors", "execute", "help", "about" })
        {
            state.HandleKey(ConsoleKey.Escape, '\0', 0);
            state.ExecuteCommand(cmd);
            SpeedDiskRenderer.Render(buf, state);
            Assert.Equal(width, buf.Width);
            Assert.Equal(height, buf.Height);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.True(predicate(), "Timed out waiting for async UI action.");
    }
}
