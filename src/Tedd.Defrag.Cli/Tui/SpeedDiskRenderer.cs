using System.Globalization;
using Tedd.Defrag.Core;
using Tedd.Defrag.Update;
using Tedd.TUI;
using Tedd.TUI.Media;

namespace Tedd.Defrag.Cli.Tui;

internal static class SpeedDiskRenderer
{
    public static void Render(VirtualBuffer buffer, SpeedDiskState state)
    {
        int w = buffer.Width;
        int h = buffer.Height;
        if (w <= 0 || h <= 0) return;

        var palette = state.Palette;
        var hit = state.HitMap;
        hit.Clear();

        // Fill classic Norton DOS desktop canvas.
        buffer.FillRect(0, 0, w, h, ' ', palette.PanelValueFg, palette.DesktopBg);

        // Row 0: Classic Norton Light Gray Menu Bar.
        RenderMenuBar(buffer, state, palette, hit, w);

        if (h < 6 || w < 24)
        {
            DrawText(buffer, 1, Math.Min(2, h - 1), "Resize terminal to at least 80x25 for Speed Disk.", palette.PanelTitleFg, palette.DesktopBg, w - 2);
            return;
        }

        // Compute bottom Status & Legend geometry (7 rows tall + 1 row drop shadow above row h-1).
        int bottomBarY = h - 1;
        int panelHeight = h >= 22 ? 7 : 6;
        int shadowRow = h >= 20 ? 1 : 0;
        int panelY = Math.Max(4, bottomBarY - panelHeight - shadowRow);
        int gapAbovePanels = h >= 24 ? 1 : 0;

        // Cluster map area sits between Row 2 and the bottom panels.
        int mapMarginX = w >= 60 ? 2 : 1;
        int mapX = mapMarginX;
        int mapY = 2;
        int mapW = Math.Max(1, w - mapMarginX * 2);
        int mapH = Math.Max(1, panelY - gapAbovePanels - mapY);
        state.UpdateMapDimensions(mapW, mapH);
        hit.MapRect = new(mapX, mapY, mapW, mapH);

        // Row 1: Drive Banner (or live Walk Map telemetry strip).
        RenderDriveBanner(buffer, state, palette, w, mapW, mapH);

        // Rows 2..mapBottom: Disk Cluster Map.
        RenderClusterMap(buffer, state, palette, mapX, mapY, mapW, mapH);

        // Bottom side-by-side Status & Legend boxes with translucent DOS drop shadows.
        RenderBottomPanels(buffer, state, palette, w, panelY, panelHeight, mapW * mapH);

        // Row H-1: Classic Light Gray Function-Key / Status Bar.
        RenderBottomBar(buffer, state, palette, hit, w, bottomBarY);

        // Overlays: Pull-down menu (if open) and Modal Dialog (if open).
        if (state.MenuOpen)
            RenderPullDownMenu(buffer, state, palette, hit, w, h);

        if (state.Dialog != SpeedDiskDialogKind.None)
            RenderDialog(buffer, state, palette, hit, w, h);
    }

    private static void RenderMenuBar(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w)
    {
        buffer.FillRect(0, 0, w, 1, ' ', palette.MenuBarFg, palette.MenuBarBg);
        int x = 2;
        for (int i = 0; i < SpeedDiskState.Menus.Length; i++)
        {
            var menu = SpeedDiskState.Menus[i];
            int itemW = menu.Title.Length + 2;
            if (x + itemW > w) break;

            bool active = state.MenuOpen && state.ActiveMenuIndex == i;
            var bg = active ? palette.MenuSelectedBg : palette.MenuBarBg;
            var fg = active ? palette.MenuSelectedFg : palette.MenuBarFg;
            var hk = active ? palette.MenuSelectedHotkeyFg : palette.MenuBarHotkeyFg;

            buffer.FillRect(x, 0, itemW, 1, ' ', fg, bg);
            DrawAcceleratorText(buffer, x + 1, 0, menu.Title, menu.HotkeyIndex, fg, hk, bg, itemW - 2);
            hit.MenuHeaders[i] = new(x, 0, itemW, 1);
            x += itemW + 1;
        }

        const string helpText = "F1=Help";
        int helpX = w - helpText.Length - 2;
        if (helpX > x + 1)
        {
            DrawText(buffer, helpX, 0, "F1", palette.MenuBarHotkeyFg, palette.MenuBarBg, 2);
            DrawText(buffer, helpX + 2, 0, "=Help", palette.MenuBarFg, palette.MenuBarBg, helpText.Length - 2);
            hit.HelpHeader = new(helpX - 1, 0, helpText.Length + 2, 1);
        }
    }

    private static void RenderDriveBanner(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, int w, int mapW, int mapH)
    {
        var vol = state.Volume;
        var snap = state.Snapshot;

        if (state.WalkMapActive)
        {
            int totalBlocks = Math.Max(1, mapW * mapH);
            int idx = state.WalkY * mapW + state.WalkX;
            long totalClusters = state.EffectiveTotalClusters;
            var (start, count) = SpeedDiskMap.ClusterRangeForBlock(totalClusters, idx, totalBlocks);
            var cell = snap?.Map is { Length: > 0 } map
                ? SpeedDiskMap.AggregateBlock(map, idx, totalBlocks)
                : new MapCell(count, 0, 0, 0, 0, 0, 0);

            string rangeText = totalClusters > 0
                ? $"Cl {start.ToString("N0", CultureInfo.InvariantCulture)}-{Math.Max(start, start + count - 1).ToString("N0", CultureInfo.InvariantCulture)}"
                : "No scan";
            string walkLine = $" WALK MAP  Blk {idx + 1}/{totalBlocks} · {rangeText} · {SpeedDiskMap.DescribeBlock(cell)}";
            buffer.FillRect(0, 1, w, 1, ' ', palette.WalkCursorFg, palette.WalkCursorBg);
            DrawText(buffer, 1, 1, walkLine, palette.WalkCursorFg, palette.WalkCursorBg, w - 2);
            string rightHint = "Enter=Files Esc=Exit ";
            if (w > rightHint.Length + 20)
                DrawText(buffer, w - rightHint.Length, 1, rightHint, palette.DialogTitleBg, palette.WalkCursorBg, rightHint.Length);
            return;
        }

        string label = string.IsNullOrWhiteSpace(vol.Label) ? "" : $" [{vol.Label}]";
        long freeBytes = snap is { FreeBytes: > 0 } ? snap.FreeBytes : vol.FreeBytes;
        long totalBytes = snap is { TotalBytes: > 0 } ? snap.TotalBytes : vol.SizeBytes;
        string left = $"Drive {vol.Root}{label} · {vol.FileSystem} · {SpeedDiskState.MediaLabel(vol)} · {Format.Bytes(freeBytes)} free / {Format.Bytes(totalBytes)}";

        string modeTag = state.HasActiveJob
            ? (state.LastJobWasPreview ? "[PREVIEW]" : "[EXECUTE]")
            : snap?.ObservedAt != null
                ? $"Unfrag: {SpeedDiskState.FormatUnfragmentedPercent(snap)}"
                : "[READY]";

        int margin = w >= 60 ? 2 : 1;
        int rightX = Math.Max(margin + 10, w - margin - modeTag.Length);
        DrawText(buffer, margin, 1, left, palette.BannerFg, palette.DesktopBg, Math.Max(0, rightX - margin - 2));
        DrawText(buffer, rightX, 1, modeTag, palette.BannerAccentFg, palette.DesktopBg, modeTag.Length);
    }

    private static void RenderClusterMap(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, int mapX, int mapY, int mapW, int mapH)
    {
        var snap = state.Snapshot;
        var map = snap?.Map;
        int totalBlocks = mapW * mapH;
        bool walk = state.WalkMapActive;
        int walkX = state.WalkX;
        int walkY = state.WalkY;

        var unusedGlyph = SpeedDiskMap.GlyphFor(SpeedDiskBlockKind.Unused, palette);

        for (int row = 0; row < mapH; row++)
        {
            int py = mapY + row;
            for (int col = 0; col < mapW; col++)
            {
                SpeedDiskGlyph glyph;
                if (map is { Length: > 0 })
                {
                    int blockIdx = row * mapW + col;
                    var cell = SpeedDiskMap.AggregateBlock(map, blockIdx, totalBlocks);
                    var kind = SpeedDiskMap.Classify(cell);
                    glyph = SpeedDiskMap.GlyphFor(kind, palette);
                }
                else
                {
                    glyph = unusedGlyph;
                }

                if (walk && col == walkX && row == walkY)
                    buffer.SetPixel(mapX + col, py, glyph.Symbol, palette.WalkCursorFg, palette.WalkCursorBg);
                else
                    buffer.SetPixel(mapX + col, py, glyph.Symbol, glyph.Foreground, glyph.Background);
            }
        }
    }

    private static void RenderBottomPanels(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, int w, int panelY, int panelH, int totalMapBlocks)
    {
        int margin = w >= 60 ? 2 : 1;
        int gap = w >= 72 ? 3 : 1;
        int available = Math.Max(20, w - margin * 2 - gap - 2); // leave 2 cols on right for Legend drop shadow

        int legendW = Math.Clamp(w >= 96 ? 38 : 34, 24, Math.Max(24, available / 2));
        int statusW = Math.Max(20, available - legendW);

        // If terminal is very narrow, render only Status panel cleanly.
        if (w < 54)
        {
            RenderStatusBox(buffer, state, palette, margin, panelY, Math.Max(18, w - margin * 2 - 2), panelH);
            return;
        }

        int statusX = margin;
        int legendX = statusX + statusW + gap;
        if (legendX + legendW + 2 > w)
            legendW = Math.Max(18, w - legendX - 2);

        RenderStatusBox(buffer, state, palette, statusX, panelY, statusW, panelH);
        RenderLegendBox(buffer, state, palette, legendX, panelY, legendW, panelH, totalMapBlocks);
    }

    private static void RenderStatusBox(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, int x, int y, int w, int h)
    {
        DrawDoubleBox(buffer, x, y, w, h, "Status", palette.PanelBorderFg, palette.PanelBg, palette.PanelTitleFg, palette, drawShadow: true);

        int ix = x + 2;
        int iw = Math.Max(1, w - 4);
        var snap = state.Snapshot;
        var vol = state.Volume;

        double progress = snap is null
            ? 0
            : snap.State is JobState.Completed
                ? 1.0
                : Math.Clamp(snap.TotalProgress ?? snap.Progress, 0, 1);

        // Line 1: Active Cluster / Records counter + Percentage complete.
        string leftTop;
        string rightTop;
        if (snap is null)
        {
            leftTop = $"Drive: {vol.Root} [{vol.FileSystem}]";
            rightTop = "Ready";
        }
        else if (snap.State == JobState.Scanning)
        {
            leftTop = snap.FilesScanned > 0
                ? $"Records: {snap.FilesScanned.ToString("N0", CultureInfo.InvariantCulture)}"
                : $"Cluster: {SpeedDiskMap.EstimateActiveCluster(snap, state.EffectiveTotalClusters).ToString("N0", CultureInfo.InvariantCulture)}";
            rightTop = $"{Math.Round(progress * 100):0}%";
        }
        else if (snap.State == JobState.Paused)
        {
            leftTop = $"Cluster: {SpeedDiskMap.EstimateActiveCluster(snap, state.EffectiveTotalClusters).ToString("N0", CultureInfo.InvariantCulture)}";
            rightTop = "PAUSED";
        }
        else if (snap.IsTerminal)
        {
            leftTop = snap.TotalFiles > 0
                ? $"Files: {snap.TotalFiles.ToString("N0", CultureInfo.InvariantCulture)}  Frag: {snap.FragmentedFiles.ToString("N0", CultureInfo.InvariantCulture)}"
                : $"State: {snap.State}";
            rightTop = snap.State == JobState.Completed ? "100%" : snap.State.ToString();
        }
        else
        {
            leftTop = $"Cluster: {SpeedDiskMap.EstimateActiveCluster(snap, state.EffectiveTotalClusters).ToString("N0", CultureInfo.InvariantCulture)}";
            rightTop = $"{Math.Round(progress * 100):0}%";
        }

        int rTopX = ix + Math.Max(0, iw - rightTop.Length);
        DrawText(buffer, ix, y + 1, leftTop, palette.PanelLabelFg, palette.PanelBg, Math.Max(0, rTopX - ix - 1));
        DrawText(buffer, rTopX, y + 1, rightTop, palette.PanelTitleFg, palette.PanelBg, rightTop.Length);

        // Line 2: Classic Norton Speed Disk Progress Bar.
        DrawProgressBar(buffer, ix, y + 2, iw, progress, palette);

        // Line 3: Elapsed Time + throughput / moved stats.
        string elapsedStr = $"Elapsed Time: {SpeedDiskState.FormatElapsed(state.ElapsedTime)}";
        string rateStr = FormatStatusMetric(snap);
        int rateX = ix + Math.Max(0, iw - rateStr.Length);
        DrawText(buffer, ix, y + 3, elapsedStr, palette.PanelValueFg, palette.PanelBg, Math.Max(0, rateX - ix - 1));
        if (!string.IsNullOrEmpty(rateStr) && rateX > ix + 14)
            DrawText(buffer, rateX, y + 3, rateStr, palette.PanelLabelFg, palette.PanelBg, rateStr.Length);

        // Line 4: Optimization Method / Phase.
        if (h >= 7)
        {
            string opLine = snap is not null
                ? $"{SpeedDiskState.MethodShortName(snap.Operation)}{(state.LastJobWasPreview && snap.Operation != Operation.Analyze ? " (Preview)" : "")}"
                : SpeedDiskState.MethodShortName(state.SelectedMethod);
            DrawText(buffer, ix, y + 4, Truncate(opLine, iw), palette.PanelTitleFg, palette.PanelBg, iw);
        }

        // Line 5: Live current file path / notice / VSS info.
        int msgRow = h >= 7 ? y + 5 : y + 4;
        string bottomLine = BuildStatusBottomLine(state, snap, vol, iw);
        DrawText(buffer, ix, msgRow, bottomLine, palette.PanelMutedFg, palette.PanelBg, iw);
    }

    private static void RenderLegendBox(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, int x, int y, int w, int h, int totalMapBlocks)
    {
        DrawDoubleBox(buffer, x, y, w, h, "Legend", palette.PanelBorderFg, palette.PanelBg, palette.PanelTitleFg, palette, drawShadow: true);

        int ix = x + 2;
        int iw = Math.Max(1, w - 4);
        int col2Offset = Math.Max(14, iw / 2);

        DrawLegendEntry(buffer, ix, y + 1, SpeedDiskBlockKind.Used, "Used", palette, col2Offset - 1);
        DrawLegendEntry(buffer, ix + col2Offset, y + 1, SpeedDiskBlockKind.Fragmented, "Fragmented", palette, iw - col2Offset);

        DrawLegendEntry(buffer, ix, y + 2, SpeedDiskBlockKind.Unused, "Unused", palette, col2Offset - 1);
        DrawLegendEntry(buffer, ix + col2Offset, y + 2, SpeedDiskBlockKind.Metadata, "Metadata", palette, iw - col2Offset);

        DrawLegendEntry(buffer, ix, y + 3, SpeedDiskBlockKind.Reading, "Reading", palette, col2Offset - 1);
        DrawLegendEntry(buffer, ix + col2Offset, y + 3, SpeedDiskBlockKind.Writing, "Writing", palette, iw - col2Offset);

        DrawLegendEntry(buffer, ix, y + 4, SpeedDiskBlockKind.Unmovable, "Unmovable", palette, col2Offset - 1);
        DrawLegendEntry(buffer, ix + col2Offset, y + 4, SpeedDiskBlockKind.Scanning, "Scanning", palette, iw - col2Offset);

        if (h >= 7)
        {
            string scale = SpeedDiskMap.FormatBlockScale(state.EffectiveTotalClusters, state.Volume.BytesPerCluster, totalMapBlocks, iw);
            DrawText(buffer, ix, y + 5, scale, palette.PanelLabelFg, palette.PanelBg, iw);
        }
    }

    private static void DrawLegendEntry(VirtualBuffer buffer, int x, int y, SpeedDiskBlockKind kind, string label, SpeedDiskPalette palette, int maxWidth)
    {
        if (maxWidth < 3) return;
        var glyph = SpeedDiskMap.GlyphFor(kind, palette);
        buffer.SetPixel(x, y, glyph.Symbol, glyph.Foreground, glyph.Background);
        DrawText(buffer, x + 2, y, label, palette.PanelValueFg, palette.PanelBg, maxWidth - 2);
    }

    private static void RenderBottomBar(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int y)
    {
        buffer.FillRect(0, y, w, 1, ' ', palette.StatusBarFg, palette.StatusBarBg);

        const string badge = " Speed Disk ";
        DrawText(buffer, 0, y, badge, palette.StatusBarBadgeFg, palette.StatusBarBadgeBg, Math.Min(w, badge.Length));
        int x = badge.Length + 1;

        (string Key, string Label, string Cmd)[] hints;
        if (state.Dialog != SpeedDiskDialogKind.None)
        {
            hints =
            [
                ("Arrows/Tab", "Move", ""),
                ("Enter", "Select", ""),
                ("Esc", "Close", "")
            ];
        }
        else if (state.MenuOpen)
        {
            hints =
            [
                ("Arrows", "Navigate", ""),
                ("Enter", "Execute", ""),
                ("Esc", "Close Menu", "")
            ];
        }
        else if (state.WalkMapActive)
        {
            hints =
            [
                ("Arrows", "Walk", ""),
                ("Enter", "Inspect Files", ""),
                ("Esc", "Exit Walk", "walk-map"),
                ("F10", "Menu", "menu")
            ];
        }
        else
        {
            hints =
            [
                ("F10", "Menu", "menu"),
                ("A", "Analyze", "analyze"),
                ("D", "Preview", "preview"),
                ("F5", "Run", "execute"),
                ("W", "Walk", "walk-map"),
                ("Spc", "Pause", "pause"),
                ("Q", "Quit", "quit")
            ];
        }

        int totalHintW = 0;
        for (int i = 0; i < hints.Length; i++)
            totalHintW += hints[i].Key.Length + 1 + hints[i].Label.Length + (i > 0 ? 2 : 0);
        int spacing = x + totalHintW <= w ? 2 : 1;

        foreach (var (key, label, cmd) in hints)
        {
            int entryW = key.Length + 1 + label.Length;
            if (x + entryW > w) break;
            DrawText(buffer, x, y, key, palette.StatusBarHotkeyFg, palette.StatusBarBg, key.Length);
            DrawText(buffer, x + key.Length, y, "=" + label, palette.StatusBarFg, palette.StatusBarBg, label.Length + 1);
            if (!string.IsNullOrEmpty(cmd))
                hit.FooterActions.Add((new(x, y, entryW, 1), cmd));
            x += entryW + spacing;
        }
    }

    private static void RenderPullDownMenu(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        int menuIdx = state.ActiveMenuIndex;
        var menu = SpeedDiskState.Menus[menuIdx];
        var headerRect = hit.MenuHeaders[menuIdx];

        int innerW = 32;
        for (int i = 0; i < menu.Items.Length; i++)
        {
            if (!menu.Items[i].IsSeparator)
                innerW = Math.Max(innerW, state.GetMenuItemDisplayText(menuIdx, i).Length + 2);
        }

        int boxW = Math.Min(innerW + 2, Math.Max(16, w - 2));
        int boxH = Math.Min(menu.Items.Length + 2, Math.Max(3, h - 2));
        int boxX = Math.Clamp(headerRect.X, 0, Math.Max(0, w - boxW - 2));
        int boxY = 1;

        hit.DropdownRect = new(boxX, boxY, boxW, boxH);
        DrawSingleBox(buffer, boxX, boxY, boxW, boxH, palette.DialogBorderFg, palette.MenuBarBg, palette, drawShadow: true);

        int maxItems = Math.Min(menu.Items.Length, boxH - 2);
        for (int i = 0; i < maxItems; i++)
        {
            int rowY = boxY + 1 + i;
            var item = menu.Items[i];
            if (item.IsSeparator)
            {
                buffer.SetPixel(boxX, rowY, '├', palette.DialogBorderFg, palette.MenuBarBg);
                buffer.DrawHLine(boxX + 1, rowY, boxW - 2, '─', palette.DialogBorderFg, palette.MenuBarBg);
                buffer.SetPixel(boxX + boxW - 1, rowY, '┤', palette.DialogBorderFg, palette.MenuBarBg);
                continue;
            }

            bool enabled = state.IsMenuItemEnabled(menuIdx, i);
            bool selected = i == state.ActiveMenuItemIndex;
            var bg = selected && enabled ? palette.MenuSelectedBg : palette.MenuBarBg;
            var fg = !enabled ? palette.MenuDisabledFg : selected ? palette.MenuSelectedFg : palette.MenuBarFg;
            var hk = !enabled ? palette.MenuDisabledFg : selected ? palette.MenuSelectedHotkeyFg : palette.MenuBarHotkeyFg;

            buffer.FillRect(boxX + 1, rowY, boxW - 2, 1, ' ', fg, bg);
            string display = state.GetMenuItemDisplayText(menuIdx, i);
            DrawAcceleratorText(buffer, boxX + 2, rowY, display, item.HotkeyIndex, fg, hk, bg, boxW - 4);
            hit.DropdownItems.Add((new(boxX + 1, rowY, boxW - 2, 1), i));
        }
    }

    private static void RenderDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        switch (state.Dialog)
        {
            case SpeedDiskDialogKind.StartupPrompt:
                RenderStartupPromptDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.ChooseDrive:
                RenderChooseDriveDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.OptimizationMethod:
                RenderOptimizationMethodDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.ResourcePreset:
                RenderRadioDialog(buffer, state, palette, hit, w, h, "Configure Resource Preset",
                    [
                        ("Performance (Default)", "100% CPU, automatic workers, move queue 16"),
                        ("Balanced", "25% CPU, background mode, AC power, queue 1"),
                        ("Quiet", "10% CPU, 512 MiB cap, 8 MiB/s I/O, idle only")
                    ]);
                break;
            case SpeedDiskDialogKind.SnapshotMode:
                RenderSnapshotModeDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.FragmentThreshold:
                RenderRadioDialog(buffer, state, palette, hit, w, h, "Fragmentation Threshold",
                    [
                        ("2 fragments", "Include every fragmented file"),
                        ("5 fragments", "Light fragmentation filter"),
                        ("10 fragments", "Moderate fragmentation filter"),
                        ("20 fragments (Default)", "Target heavily fragmented files"),
                        ("50 fragments", "Only severely fragmented files")
                    ]);
                break;
            case SpeedDiskDialogKind.ColorScheme:
                RenderRadioDialog(buffer, state, palette, hit, w, h, "Display Colors",
                    [
                        ("Norton Classic (VGA Blue)", "Classic NU 6/7/8 deep blue canvas and panels"),
                        ("Norton Utilities 8.0 (Cyan)", "Deep blue map with cyan Status & Legend panels"),
                        ("Monochrome (/B)", "High-contrast black-and-white DOS display")
                    ]);
                break;
            case SpeedDiskDialogKind.DiskStatistics:
                RenderDiskStatisticsDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.FragmentationReport:
                RenderFragmentationReportDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.Recommendation:
                RenderRecommendationDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.WalkMapBlockInfo:
                RenderWalkMapBlockInfoDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.WarningsLog:
                RenderWarningsLogDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.ConfirmExecute:
                RenderConfirmExecuteDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.ConfirmQuitRunning:
                RenderConfirmQuitDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.Help:
                RenderHelpDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.About:
                RenderAboutDialog(buffer, state, palette, hit, w, h);
                break;
            case SpeedDiskDialogKind.ErrorNotice:
                RenderErrorDialog(buffer, state, palette, hit, w, h);
                break;
        }
    }

    private static (int X, int Y, int W, int H) BeginDialog(VirtualBuffer buffer, SpeedDiskPalette palette, SpeedDiskHitMap hit,
        int screenW, int screenH, int desiredW, int desiredH, string title)
    {
        int dw = Math.Clamp(desiredW, Math.Min(36, screenW - 2), Math.Max(20, screenW - 4));
        int dh = Math.Clamp(desiredH, Math.Min(9, screenH - 2), Math.Max(8, screenH - 3));
        int dx = Math.Max(0, (screenW - dw) / 2);
        int dy = Math.Max(1, (screenH - dh) / 2);

        hit.DialogRect = new(dx, dy, dw, dh);
        DrawDoubleBox(buffer, dx, dy, dw, dh, title, palette.DialogBorderFg, palette.DialogBg, palette.DialogTitleFg, palette, drawShadow: true, titleBg: palette.DialogTitleBg);
        return (dx, dy, dw, dh);
    }

    private static void RenderDialogButtons(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit,
        int dx, int dy, int dw, int dh)
    {
        var buttons = state.GetDialogButtons();
        int focused = Math.Clamp(state.DialogButtonIndex, 0, Math.Max(0, buttons.Length - 1));
        int innerW = Math.Max(1, dw - 4);

        // Prefer classic wide Norton buttons ("◄  Label  ►"); compact to ("◄ Label ►") when tighter.
        int pad = 2;
        int gap = 2;
        int Measure(int p, int g)
        {
            int sum = 0;
            for (int i = 0; i < buttons.Length; i++)
                sum += buttons[i].Length + 2 + p * 2 + (i > 0 ? g : 0);
            return sum;
        }

        int totalW = Measure(pad, gap);
        if (totalW > innerW - 1)
        {
            pad = 1;
            totalW = Measure(pad, gap);
        }
        if (totalW > innerW - 1)
        {
            gap = 1;
            totalW = Measure(pad, gap);
        }

        int bx = dx + Math.Max(2, (dw - totalW) / 2);
        int by = dy + dh - 3;

        for (int i = 0; i < buttons.Length; i++)
        {
            string label = buttons[i];
            int bw = label.Length + 2 + pad * 2;
            if (bx + bw > dx + dw - 1) break;
            DrawDosButton(buffer, bx, by, label, i == focused, pad, palette);
            hit.DialogButtons.Add((new(bx, by, bw, 1), i));
            bx += bw + gap;
        }
    }

    private static void RenderStartupPromptDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var vol = state.Volume;
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 66, 13, "Tedd Speed Disk");
        int ix = dx + 3, iw = dw - 6;

        string label = string.IsNullOrWhiteSpace(vol.Label) ? "" : $" ({vol.Label})";
        DrawText(buffer, ix, dy + 2, $"Drive {vol.Root}{label} is ready for inspection.", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 3, $"Filesystem: {vol.FileSystem}  ·  Media: {SpeedDiskState.MediaLabel(vol)}  ·  Cluster: {Format.Bytes(vol.BytesPerCluster)}", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 4, $"Capacity: {Format.Bytes(vol.SizeBytes)}  ·  Free: {Format.Bytes(vol.FreeBytes)}", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 5, $"Snapshots: {SnapshotPolicy.DescribeShort(vol.Snapshots)}  ·  Policy: {state.SnapshotMode}", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 7, "Opening Speed Disk does not start a job. Analyze reads the", palette.DialogMutedFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 8, "volume layout; press F10 at any time for the top menu bar.", palette.DialogMutedFg, palette.DialogBg, iw);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderChooseDriveDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var vols = state.Volumes;
        int desiredH = Math.Clamp(vols.Length + 8, 12, Math.Max(12, h - 4));
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 68, desiredH, "Choose Drive");
        int ix = dx + 3, iw = dw - 6;

        DrawText(buffer, ix, dy + 1, "Select a local volume to inspect or optimize:", palette.DialogTextFg, palette.DialogBg, iw);

        int listY = dy + 3;
        int visible = Math.Max(1, dh - 7);
        state.EnsureScrollVisible(visible);
        int scroll = state.DialogScrollOffset;

        for (int i = 0; i < visible && scroll + i < vols.Length; i++)
        {
            int idx = scroll + i;
            var v = vols[idx];
            bool selected = idx == state.DialogListIndex;
            bool supported = FileSystemCapabilities.IsSupported(v.FileSystem);
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = !supported && !selected ? palette.DialogMutedFg : selected ? palette.DialogListSelectedFg : palette.DialogTextFg;

            buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);
            string marker = string.Equals(v.Root, state.Volume.Root, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
            string line = $"{marker} {v.Root,-4} {Truncate(v.Label, 14),-14} {v.FileSystem,-6} {Format.Bytes(v.SizeBytes),9}  {Format.Bytes(v.FreeBytes),9} free  {SpeedDiskState.MediaLabel(v)}";
            if (!supported) line += " [Unsupported]";
            DrawText(buffer, ix + 1, listY + i, line, fg, bg, iw - 2);
            hit.DialogListItems.Add((new(ix, listY + i, iw, 1), idx));
        }

        if (vols.Length > visible)
            DrawScrollbar(buffer, dx + dw - 2, listY, visible, scroll, vols.Length, palette);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderOptimizationMethodDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var methods = state.GetMethodOptions();
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 70, Math.Min(21, h - 3), "Select Optimization Method");
        int ix = dx + 3, iw = dw - 6;

        DrawText(buffer, ix, dy + 1, $"Volume {state.Volume.Root} ({state.Volume.FileSystem}) — Preview runs read-only:", palette.DialogTextFg, palette.DialogBg, iw);

        int listY = dy + 3;
        int visible = Math.Max(1, dh - 9);
        state.EnsureScrollVisible(visible);
        int scroll = state.DialogScrollOffset;

        for (int i = 0; i < visible && scroll + i < methods.Length; i++)
        {
            int idx = scroll + i;
            var m = methods[idx];
            bool selected = idx == state.DialogListIndex;
            bool isCurrent = m.Operation == state.SelectedMethod;
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = !m.Supported && !selected ? palette.DialogMutedFg : selected ? palette.DialogListSelectedFg : palette.DialogTextFg;

            buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);
            string radio = isCurrent ? "(•)" : "( )";
            string suffix = m.Supported ? "" : $"  [Requires NTFS]";
            DrawText(buffer, ix + 1, listY + i, $"{radio} {m.DosTitle}{suffix}", fg, bg, iw - 2);
            hit.DialogListItems.Add((new(ix, listY + i, iw, 1), idx));
        }

        if (methods.Length > visible)
            DrawScrollbar(buffer, dx + dw - 2, listY, visible, scroll, methods.Length, palette);

        int selIdx = Math.Clamp(state.DialogListIndex, 0, methods.Length - 1);
        DrawText(buffer, ix, dy + dh - 5, methods[selIdx].Detail, palette.DialogAccentFg, palette.DialogBg, iw);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderSnapshotModeDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 68, 14, "Volume Shadow Copy Protection");
        int ix = dx + 3, iw = dw - 6;

        DrawText(buffer, ix, dy + 1, $"Current drive: {SnapshotPolicy.Describe(state.Volume.Snapshots)}", palette.DialogAccentFg, palette.DialogBg, iw);

        (string Title, string Desc)[] items =
        [
            ("Protect (Recommended)", "Allows targeted defrag; blocks high-churn packs/sorts"),
            ("Block Writes", "Refuses all mutating jobs while snapshots exist"),
            ("Allow", "Permits all operations with snapshot diff-area warnings")
        ];

        int listY = dy + 3;
        for (int i = 0; i < items.Length; i++)
        {
            bool selected = i == state.DialogListIndex;
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
            buffer.FillRect(ix, listY + i * 2, iw, 1, ' ', fg, bg);
            DrawText(buffer, ix + 1, listY + i * 2, $"{(selected ? "(•)" : "( )")} {items[i].Title}", fg, bg, iw - 2);
            DrawText(buffer, ix + 5, listY + i * 2 + 1, items[i].Desc, palette.DialogMutedFg, palette.DialogBg, iw - 5);
            hit.DialogListItems.Add((new(ix, listY + i * 2, iw, 2), i));
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderRadioDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h,
        string title, (string Name, string Detail)[] items)
    {
        int desiredH = Math.Min(items.Length * 2 + 7, h - 3);
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 64, desiredH, title);
        int ix = dx + 3, iw = dw - 6;

        int listY = dy + 2;
        bool compact = dh < items.Length * 2 + 6;
        int stride = compact ? 1 : 2;
        for (int i = 0; i < items.Length && listY + i * stride < dy + dh - 4; i++)
        {
            bool selected = i == state.DialogListIndex;
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
            buffer.FillRect(ix, listY + i * stride, iw, 1, ' ', fg, bg);
            string line = compact
                ? $"{(selected ? "(•)" : "( )")} {items[i].Name} — {items[i].Detail}"
                : $"{(selected ? "(•)" : "( )")} {items[i].Name}";
            DrawText(buffer, ix + 1, listY + i * stride, line, fg, bg, iw - 2);
            if (!compact)
                DrawText(buffer, ix + 5, listY + i * stride + 1, items[i].Detail, palette.DialogMutedFg, palette.DialogBg, iw - 5);
            hit.DialogListItems.Add((new(ix, listY + i * stride, iw, stride), i));
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderDiskStatisticsDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var vol = state.Volume;
        var snap = state.Snapshot;
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 72, Math.Min(18, h - 3), $"Disk Statistics — {vol.Root}");
        int ix = dx + 3, iw = dw - 6;

        long totalBytes = snap is { TotalBytes: > 0 } ? snap.TotalBytes : vol.SizeBytes;
        long freeBytes = snap is { FreeBytes: > 0 } ? snap.FreeBytes : vol.FreeBytes;
        long usedBytes = Math.Max(0, totalBytes - freeBytes);

        (string Label, string Value)[] rows =
        [
            ("Volume / Label", $"{vol.Root}  {(string.IsNullOrWhiteSpace(vol.Label) ? "(no label)" : vol.Label)}"),
            ("Filesystem / Media", $"{vol.FileSystem}  ·  {SpeedDiskState.MediaLabel(vol)}"),
            ("Total Capacity", $"{Format.Bytes(totalBytes)}  ({state.EffectiveTotalClusters.ToString("N0", CultureInfo.InvariantCulture)} clusters)"),
            ("Used / Free Space", $"{Format.Bytes(usedBytes)} used  ·  {Format.Bytes(freeBytes)} free"),
            ("Cluster Size", Format.Bytes(vol.BytesPerCluster)),
            ("Streams / Frag", snap?.ObservedAt != null
                ? $"{snap.TotalFiles.ToString("N0", CultureInfo.InvariantCulture)} total  ·  {snap.FragmentedFiles.ToString("N0", CultureInfo.InvariantCulture)} fragmented"
                : "Not yet analyzed (press A)"),
            ("Unfragmented", SpeedDiskState.FormatUnfragmentedPercent(snap)),
            ("NTFS Metadata", snap?.ObservedAt != null
                ? $"MFT extents: {snap.MftExtents:N0} · Dir indexes: {snap.FragmentedDirectoryIndexes:N0}"
                : "--"),
            ("Relocation Moves", snap != null
                ? $"Plan {snap.PlannedMoves:N0} · Done {(snap.CompletedMoves ?? snap.VerifiedMoves):N0} · Fail {snap.FailedMoves:N0}"
                : "--"),
            ("Moved / Elapsed", $"{Format.Bytes(snap?.BytesMoved ?? 0)}  ·  {SpeedDiskState.FormatElapsed(state.ElapsedTime)}"),
            ("VSS Snapshots", SnapshotPolicy.Describe(snap?.Snapshots ?? vol.Snapshots)),
            ("Worker Build", snap?.WorkerBuild ?? "Idle")
        ];

        int maxRows = Math.Min(rows.Length, Math.Max(1, dh - 6));
        int labelW = Math.Min(19, iw / 2);
        int valueW = Math.Max(1, iw - labelW - 1);
        for (int i = 0; i < maxRows; i++)
        {
            DrawText(buffer, ix, dy + 2 + i, rows[i].Label + ":", palette.DialogAccentFg, palette.DialogBg, labelW);
            DrawText(buffer, ix + labelW + 1, dy + 2 + i, Truncate(rows[i].Value, valueW), palette.DialogTextFg, palette.DialogBg, valueW);
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderFragmentationReportDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var files = state.Snapshot?.Files ?? [];
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, Math.Min(76, w - 4), Math.Min(21, h - 3), "Fragmentation Report");
        int ix = dx + 2, iw = dw - 4;

        if (files.Length == 0)
        {
            string msg = state.Snapshot?.ObservedAt == null
                ? "No analysis data yet. Press A to analyze this volume."
                : "No fragmented files reported on this volume.";
            DrawText(buffer, ix + 1, dy + 3, msg, palette.DialogTextFg, palette.DialogBg, iw - 2);
            RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
            return;
        }

        int extW = 7, sizeW = 10, statusW = 11;
        int pathW = Math.Max(12, iw - extW - sizeW - statusW - 4);
        string header = $"{"File",-1}".PadRight(pathW) + $" {"Frags",6} {"Size",9} {"Status",-10}";
        DrawText(buffer, ix, dy + 1, header, palette.DialogAccentFg, palette.DialogBg, iw);
        buffer.DrawHLine(ix, dy + 2, iw, '─', palette.DialogBorderFg, palette.DialogBg);

        int listY = dy + 3;
        int visible = Math.Max(1, dh - 7);
        state.EnsureScrollVisible(visible);
        int scroll = state.DialogScrollOffset;

        for (int i = 0; i < visible && scroll + i < files.Length; i++)
        {
            int idx = scroll + i;
            var f = files[idx];
            bool selected = idx == state.DialogListIndex;
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
            buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);

            string full = string.IsNullOrEmpty(f.Stream) ? f.Path : f.Path + f.Stream;
            string line = $"{ShortenPath(full, pathW).PadRight(pathW)} {f.Extents,6:N0} {Format.Bytes(f.Bytes),9} {Truncate(f.Status, 10),-10}";
            DrawText(buffer, ix, listY + i, line, fg, bg, iw);
            hit.DialogListItems.Add((new(ix, listY + i, iw, 1), idx));
        }

        if (files.Length > visible)
            DrawScrollbar(buffer, dx + dw - 2, listY, visible, scroll, files.Length, palette);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderRecommendationDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var snap = state.Snapshot;
        var steps = state.RecommendedSteps;
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 66, 15, "Speed Disk Recommendation");
        int ix = dx + 3, iw = dw - 6;

        if (snap?.ObservedAt == null)
        {
            DrawText(buffer, ix, dy + 2, $"Drive {state.Volume.Root} has not been analyzed yet.", palette.DialogTextFg, palette.DialogBg, iw);
            DrawText(buffer, ix, dy + 4, "Analyze the drive first so Speed Disk can inspect", palette.DialogTextFg, palette.DialogBg, iw);
            DrawText(buffer, ix, dy + 5, "fragmentation, MFT extents, and directory indexes.", palette.DialogTextFg, palette.DialogBg, iw);
            RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
            return;
        }

        DrawText(buffer, ix, dy + 2, $"Observed {snap.FragmentedFiles:N0} fragmented streams ({SpeedDiskState.FormatUnfragmentedPercent(snap)} unfragmented).", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 3, $"MFT extents: {snap.MftExtents:N0} · Frag dir indexes: {snap.FragmentedDirectoryIndexes:N0} · Threshold: >= {snap.FragmentationThreshold}", palette.DialogMutedFg, palette.DialogBg, iw);

        if (steps.Length == 0)
        {
            DrawText(buffer, ix, dy + 5, "No optimization steps are currently recommended for this volume.", palette.DialogAccentFg, palette.DialogBg, iw);
        }
        else
        {
            DrawText(buffer, ix, dy + 5, "Recommended steps (select one to preview or execute):", palette.DialogAccentFg, palette.DialogBg, iw);
            int listY = dy + 6;
            for (int i = 0; i < steps.Length && listY + i < dy + dh - 4; i++)
            {
                bool selected = i == state.DialogListIndex;
                var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
                var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
                buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);
                DrawText(buffer, ix + 1, listY + i, $"{i + 1}. {SpeedDiskState.MethodShortName(steps[i])}", fg, bg, iw - 2);
                hit.DialogListItems.Add((new(ix, listY + i, iw, 1), i));
            }
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderWalkMapBlockInfoDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, Math.Min(74, w - 4), Math.Min(19, h - 3), "Block Information (Walk Map)");
        int ix = dx + 3, iw = dw - 6;

        long start = state.WalkBlockStart;
        long count = state.WalkBlockLength;
        long end = Math.Max(start, start + count - 1);
        long bytes = state.Volume.BytesPerCluster > 0 && count <= long.MaxValue / state.Volume.BytesPerCluster
            ? count * state.Volume.BytesPerCluster
            : 0;

        DrawText(buffer, ix, dy + 1, $"Clusters: {start:N0} - {end:N0} ({count:N0} clusters · {Format.Bytes(bytes)})", palette.DialogAccentFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 2, $"Contents: {SpeedDiskMap.DescribeBlock(state.WalkBlockCell)}", palette.DialogTextFg, palette.DialogBg, iw);
        buffer.DrawHLine(ix, dy + 3, iw, '─', palette.DialogBorderFg, palette.DialogBg);

        if (state.WalkRegionLoading)
        {
            DrawText(buffer, ix, dy + 5, "Reading cluster allocation from worker...", palette.DialogTextFg, palette.DialogBg, iw);
        }
        else if (!string.IsNullOrEmpty(state.WalkRegionError))
        {
            DrawText(buffer, ix, dy + 5, state.WalkRegionError, palette.WarningFg, palette.DialogBg, iw);
        }
        else if (state.WalkRegion is { Files: { Length: > 0 } files })
        {
            int listY = dy + 4;
            int visible = Math.Max(1, dh - 8);
            state.EnsureScrollVisible(visible);
            int scroll = state.DialogScrollOffset;
            int pathW = Math.Max(12, iw - 19);

            for (int i = 0; i < visible && scroll + i < files.Length; i++)
            {
                int idx = scroll + i;
                var f = files[idx];
                bool selected = idx == state.DialogListIndex;
                var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
                var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
                buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);

                string full = string.IsNullOrEmpty(f.Stream) ? f.Path : f.Path + f.Stream;
                string line = $"{ShortenPath(full, pathW).PadRight(pathW)} {f.Extents,4}f {Format.Bytes(f.Bytes),9}";
                DrawText(buffer, ix, listY + i, line, fg, bg, iw);
                hit.DialogListItems.Add((new(ix, listY + i, iw, 1), idx));
            }
            if (files.Length > visible)
                DrawScrollbar(buffer, dx + dw - 2, listY, visible, scroll, files.Length, palette);
        }
        else
        {
            DrawText(buffer, ix, dy + 5, "No user files observed in this cluster range (free or unindexed).", palette.DialogMutedFg, palette.DialogBg, iw);
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderWarningsLogDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var warnings = state.Snapshot?.Warnings ?? [];
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, Math.Min(74, w - 4), Math.Min(18, h - 3), "Warnings & Notices");
        int ix = dx + 3, iw = dw - 6;

        if (warnings.Length == 0)
        {
            DrawText(buffer, ix, dy + 3, "No warnings or notices recorded for the current job.", palette.DialogTextFg, palette.DialogBg, iw);
            if (!string.IsNullOrWhiteSpace(state.Notice))
                DrawText(buffer, ix, dy + 5, "Last status: " + state.Notice, palette.DialogMutedFg, palette.DialogBg, iw);
            RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
            return;
        }

        int listY = dy + 2;
        int visible = Math.Max(1, dh - 6);
        state.EnsureScrollVisible(visible);
        int scroll = state.DialogScrollOffset;

        for (int i = 0; i < visible && scroll + i < warnings.Length; i++)
        {
            int idx = scroll + i;
            bool selected = idx == state.DialogListIndex;
            var bg = selected ? palette.DialogListSelectedBg : palette.DialogBg;
            var fg = selected ? palette.DialogListSelectedFg : palette.DialogTextFg;
            buffer.FillRect(ix, listY + i, iw, 1, ' ', fg, bg);
            DrawText(buffer, ix, listY + i, Truncate($"{idx + 1}. {warnings[idx]}", iw), fg, bg, iw);
            hit.DialogListItems.Add((new(ix, listY + i, iw, 1), idx));
        }

        if (warnings.Length > visible)
            DrawScrollbar(buffer, dx + dw - 2, listY, visible, scroll, warnings.Length, palette);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderConfirmExecuteDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var vol = state.Volume;
        bool needsSsd = state.NeedsSsdOptInWarning();
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 66, needsSsd ? 15 : 13, "Confirm Disk Optimization");
        int ix = dx + 3, iw = dw - 6;

        DrawText(buffer, ix, dy + 2, $"Begin live optimization writes on {vol.Root} ({vol.FileSystem})?", palette.DialogAccentFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 4, $"Method:    {SpeedDiskState.MethodShortName(state.SelectedMethod)}", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 5, $"Preset:    {state.Preset}  ·  Read-after-Write Verify: {(state.VerifyMoves ? "On" : "Off")}", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 6, $"Snapshots: {state.SnapshotMode} ({SnapshotPolicy.DescribeShort(vol.Snapshots)})", palette.DialogTextFg, palette.DialogBg, iw);

        if (needsSsd)
        {
            DrawText(buffer, ix, dy + 8, $"Notice: {vol.Root} is detected as {SpeedDiskState.MediaLabel(vol)}.", palette.WarningFg, palette.DialogBg, iw);
            DrawText(buffer, ix, dy + 9, "Relocation on SSD/unknown media requires explicit opt-in.", palette.WarningFg, palette.DialogBg, iw);
        }

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderConfirmQuitDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 62, 11, "Job Still Running");
        int ix = dx + 3, iw = dw - 6;

        DrawText(buffer, ix, dy + 2, $"A job is currently active on {state.Volume.Root}.", palette.DialogAccentFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 4, "Detaching closes Speed Disk while the worker finishes.", palette.DialogTextFg, palette.DialogBg, iw);
        DrawText(buffer, ix, dy + 5, "You can reattach later by running 'tui' again.", palette.DialogMutedFg, palette.DialogBg, iw);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderHelpDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 66, Math.Min(20, h - 3), "Speed Disk Help");
        int ix = dx + 3, iw = dw - 6;

        string[] lines =
        [
            "F10 / Alt+O,C,I,Q   Open top pull-down menus",
            "A                   Analyze selected volume (read-only)",
            "D                   Preview optimization plan (no writes)",
            "F5 / B              Begin live optimization (with confirm)",
            "M / O               Select optimization method",
            "V                   Choose local drive / volume",
            "W                   Walk Map (arrows move, Enter inspects)",
            "S / F / R / L       Stats / Frag Report / Recommend / Warnings",
            "Space / P           Pause or resume running job",
            "X                   Cancel running job",
            "Q / Alt+X           Quit Speed Disk (detaches active job)",
            "Mouse               Click menus, dialogs, footer, or map blocks"
        ];

        int maxLines = Math.Min(lines.Length, Math.Max(1, dh - 6));
        for (int i = 0; i < maxLines; i++)
            DrawText(buffer, ix, dy + 2 + i, lines[i], palette.DialogTextFg, palette.DialogBg, iw);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderAboutDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 58, 13, "About Tedd Speed Disk");
        int ix = dx + 3, iw = dw - 6;

        DrawCentered(buffer, dx + 1, dy + 2, dw - 2, $"Tedd.Defrag Speed Disk TUI  v{ReleaseUpdater.DisplayVersion}", palette.DialogAccentFg, palette.DialogBg);
        DrawCentered(buffer, dx + 1, dy + 4, dw - 2, "Classic Norton Utilities DOS-inspired interface", palette.DialogTextFg, palette.DialogBg);
        DrawCentered(buffer, dx + 1, dy + 5, dw - 2, "Powered by Tedd.TUI and isolated .NET 11 workers", palette.DialogTextFg, palette.DialogBg);
        DrawCentered(buffer, dx + 1, dy + 7, dw - 2, $"Worker: {state.Snapshot?.WorkerBuild ?? BrokerProtocol.BuildVersion}", palette.DialogMutedFg, palette.DialogBg);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void RenderErrorDialog(VirtualBuffer buffer, SpeedDiskState state, SpeedDiskPalette palette, SpeedDiskHitMap hit, int w, int h)
    {
        var (dx, dy, dw, dh) = BeginDialog(buffer, palette, hit, w, h, 62, 11, "Speed Disk Notice");
        int ix = dx + 3, iw = dw - 6;

        var wrapped = WrapText(state.ErrorMessage, iw, Math.Max(1, dh - 6));
        for (int i = 0; i < wrapped.Count; i++)
            DrawText(buffer, ix, dy + 2 + i, wrapped[i], palette.WarningFg, palette.DialogBg, iw);

        RenderDialogButtons(buffer, state, palette, hit, dx, dy, dw, dh);
    }

    private static void DrawProgressBar(VirtualBuffer buffer, int x, int y, int width, double progress, SpeedDiskPalette palette)
    {
        if (width <= 0) return;
        int filled = (int)Math.Round(Math.Clamp(progress, 0, 1) * width);
        for (int i = 0; i < width; i++)
        {
            if (i < filled)
                buffer.SetPixel(x + i, y, '█', palette.ProgressFillFg, palette.PanelBg);
            else
                buffer.SetPixel(x + i, y, '░', palette.ProgressTrackFg, palette.PanelBg);
        }
    }

    private static void DrawDosButton(VirtualBuffer buffer, int x, int y, string label, bool focused, int pad, SpeedDiskPalette palette)
    {
        var bg = focused ? palette.ButtonFocusedBg : palette.ButtonBg;
        var fg = focused ? palette.ButtonFocusedFg : palette.ButtonFg;
        string spaces = pad >= 2 ? "  " : " ";
        string text = focused ? $"◄{spaces}{label}{spaces}►" : $" {spaces}{label}{spaces} ";
        DrawText(buffer, x, y, text, fg, bg, text.Length);

        // Classic DOS 3D drop shadow under and to the right of button.
        int bw = text.Length;
        if (x + bw < buffer.Width)
            buffer.SetPixel(x + bw, y, '▄', palette.ButtonShadowFg, palette.DialogBg);
        if (y + 1 < buffer.Height)
        {
            for (int i = 1; i <= bw && x + i < buffer.Width; i++)
                buffer.SetPixel(x + i, y + 1, '▀', palette.ButtonShadowFg, palette.DialogBg);
        }
    }

    private static void DrawDoubleBox(VirtualBuffer buffer, int x, int y, int w, int h, string? title,
        TuiColor borderFg, TuiColor bg, TuiColor titleFg, SpeedDiskPalette palette, bool drawShadow, TuiColor? titleBg = null)
    {
        if (w < 2 || h < 2) return;
        buffer.FillRect(x, y, w, h, ' ', borderFg, bg);

        buffer.SetPixel(x, y, '╔', borderFg, bg);
        buffer.DrawHLine(x + 1, y, w - 2, '═', borderFg, bg);
        buffer.SetPixel(x + w - 1, y, '╗', borderFg, bg);

        buffer.SetPixel(x, y + h - 1, '╚', borderFg, bg);
        buffer.DrawHLine(x + 1, y + h - 1, w - 2, '═', borderFg, bg);
        buffer.SetPixel(x + w - 1, y + h - 1, '╝', borderFg, bg);

        buffer.DrawVLine(x, y + 1, h - 2, '║', borderFg, bg);
        buffer.DrawVLine(x + w - 1, y + 1, h - 2, '║', borderFg, bg);

        if (!string.IsNullOrEmpty(title) && w > 6)
        {
            string header = $" {Truncate(title, w - 6)} ";
            int tx = x + (w - header.Length) / 2;
            DrawText(buffer, tx, y, header, titleFg, titleBg ?? bg, header.Length);
        }

        if (drawShadow) DrawDropShadow(buffer, x, y, w, h, palette);
    }

    private static void DrawSingleBox(VirtualBuffer buffer, int x, int y, int w, int h,
        TuiColor borderFg, TuiColor bg, SpeedDiskPalette palette, bool drawShadow)
    {
        if (w < 2 || h < 2) return;
        buffer.FillRect(x, y, w, h, ' ', borderFg, bg);

        buffer.SetPixel(x, y, '┌', borderFg, bg);
        buffer.DrawHLine(x + 1, y, w - 2, '─', borderFg, bg);
        buffer.SetPixel(x + w - 1, y, '┐', borderFg, bg);

        buffer.SetPixel(x, y + h - 1, '└', borderFg, bg);
        buffer.DrawHLine(x + 1, y + h - 1, w - 2, '─', borderFg, bg);
        buffer.SetPixel(x + w - 1, y + h - 1, '┘', borderFg, bg);

        buffer.DrawVLine(x, y + 1, h - 2, '│', borderFg, bg);
        buffer.DrawVLine(x + w - 1, y + 1, h - 2, '│', borderFg, bg);

        if (drawShadow) DrawDropShadow(buffer, x, y, w, h, palette);
    }

    /// <summary>
    /// Authentic Norton Utilities DOS attribute-masked translucent shadow (2 columns right, 1 row below).
    /// Underlying map glyphs remain visible in darkened gray-on-black!
    /// </summary>
    private static void DrawDropShadow(VirtualBuffer buffer, int x, int y, int w, int h, SpeedDiskPalette palette)
    {
        int bw = buffer.Width;
        int bh = buffer.Height;

        // Right 2-column shadow strip (skip row 0 and bottom status bar row bh - 1).
        for (int sy = y + 1; sy <= y + h && sy < bh - 1; sy++)
        {
            for (int dx = 0; dx < 2; dx++)
            {
                int sx = x + w + dx;
                if (sx >= 0 && sx < bw)
                {
                    var existing = buffer.GetPixel(sx, sy);
                    buffer.SetPixel(sx, sy, existing.Character, palette.ShadowFg, palette.ShadowBg);
                }
            }
        }

        // Bottom 1-row shadow strip.
        int bottomY = y + h;
        if (bottomY >= 0 && bottomY < bh - 1)
        {
            for (int sx = x + 2; sx < x + w && sx < bw; sx++)
            {
                var existing = buffer.GetPixel(sx, bottomY);
                buffer.SetPixel(sx, bottomY, existing.Character, palette.ShadowFg, palette.ShadowBg);
            }
        }
    }

    private static void DrawScrollbar(VirtualBuffer buffer, int x, int y, int height, int offset, int total, SpeedDiskPalette palette)
    {
        if (height <= 0 || total <= height) return;
        for (int i = 0; i < height; i++)
            buffer.SetPixel(x, y + i, '░', palette.DialogBorderFg, palette.DialogBg);
        buffer.SetPixel(x, y, '▲', palette.DialogBorderFg, palette.DialogBg);
        buffer.SetPixel(x, y + height - 1, '▼', palette.DialogBorderFg, palette.DialogBg);
        if (height > 2)
        {
            int track = height - 2;
            int thumbPos = Math.Clamp((int)Math.Round((double)offset / Math.Max(1, total - height) * (track - 1)), 0, track - 1);
            buffer.SetPixel(x, y + 1 + thumbPos, '█', palette.DialogTitleBg, palette.DialogBg);
        }
    }

    private static void DrawAcceleratorText(VirtualBuffer buffer, int x, int y, string text, int accelIndex,
        TuiColor fg, TuiColor accelFg, TuiColor bg, int maxWidth)
    {
        if (y < 0 || y >= buffer.Height || maxWidth <= 0) return;
        int len = Math.Min(text.Length, Math.Min(maxWidth, buffer.Width - x));
        for (int i = 0; i < len; i++)
            buffer.SetPixel(x + i, y, text[i], i == accelIndex ? accelFg : fg, bg);
    }

    private static void DrawText(VirtualBuffer buffer, int x, int y, string text, TuiColor fg, TuiColor bg, int maxWidth)
    {
        if (y < 0 || y >= buffer.Height || x < 0 || x >= buffer.Width || maxWidth <= 0 || string.IsNullOrEmpty(text)) return;
        int len = Math.Min(text.Length, Math.Min(maxWidth, buffer.Width - x));
        if (len > 0)
            buffer.DrawString(x, y, text.AsSpan(0, len), fg, bg);
    }

    private static void DrawCentered(VirtualBuffer buffer, int x, int y, int width, string text, TuiColor fg, TuiColor bg)
    {
        string clipped = Truncate(text, width);
        int cx = x + Math.Max(0, (width - clipped.Length) / 2);
        DrawText(buffer, cx, y, clipped, fg, bg, width);
    }

    private static string FormatStatusMetric(JobSnapshot? snap)
    {
        if (snap is null) return "";
        WorkProgress? progress = snap.State switch
        {
            JobState.Running => snap.Diagnostics?.Execution,
            JobState.Scanning => snap.Diagnostics?.Scan,
            JobState.Planning => snap.Diagnostics?.Planning,
            _ => null
        };
        if (progress is { ElapsedMilliseconds: > 0, BytesProcessed: > 0 })
            return $"{Format.Bytes((long)(progress.BytesProcessed * 1000d / progress.ElapsedMilliseconds))}/s";
        if (snap.BytesMoved > 0)
            return $"{Format.Bytes(snap.BytesMoved)} moved";
        if (snap.PlannedBytes > 0)
            return $"{Format.Bytes(snap.PlannedBytes)} planned";
        return "";
    }

    private static string BuildStatusBottomLine(SpeedDiskState state, JobSnapshot? snap, VolumeInfo vol, int maxWidth)
    {
        if (snap is null)
        {
            if (!string.IsNullOrWhiteSpace(state.Notice)) return Truncate(state.Notice, maxWidth);
            var snaps = vol.Snapshots;
            return snaps is { HasSnapshots: true }
                ? Truncate($"VSS: {SnapshotPolicy.DescribeShort(snaps)} · Press A to analyze", maxWidth)
                : Truncate("Press A to analyze or F10 for Menu", maxWidth);
        }

        if (!string.IsNullOrWhiteSpace(snap.Message))
        {
            string msg = snap.Message.Trim();
            if (msg.Length >= 3 && char.IsLetter(msg[0]) && msg[1] == ':' && (msg[2] == '\\' || msg[2] == '/'))
                return ShortenPath(msg, maxWidth);
            return Truncate(msg, maxWidth);
        }

        if (snap.Snapshots is { HasSnapshots: true } activeSnaps)
            return Truncate($"VSS: {SnapshotPolicy.DescribeShort(activeSnaps)}", maxWidth);

        return Truncate(snap.State.ToString(), maxWidth);
    }

    private static string Truncate(string? text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
        if (text.Length <= maxWidth) return text;
        return maxWidth <= 1 ? text[..maxWidth] : text[..(maxWidth - 1)] + "…";
    }

    private static string ShortenPath(string path, int maxLength)
    {
        if (maxLength <= 0) return "";
        if (path.Length <= maxLength) return path;
        if (maxLength < 10) return Truncate(path, maxLength);
        int rootEnd = path.IndexOf('\\');
        if (rootEnd is > 0 and < 6)
        {
            int tailLen = Math.Max(4, maxLength - rootEnd - 2);
            if (tailLen < path.Length)
                return path[..(rootEnd + 1)] + "…" + path[^tailLen..];
        }
        return "…" + path[^(maxLength - 1)..];
    }

    private static List<string> WrapText(string text, int maxWidth, int maxLines)
    {
        var result = new List<string>(maxLines);
        if (maxWidth <= 0 || maxLines <= 0) return result;
        string remaining = text.ReplaceLineEndings(" ").Trim();
        while (remaining.Length > 0 && result.Count < maxLines)
        {
            if (remaining.Length <= maxWidth)
            {
                result.Add(remaining);
                break;
            }
            int split = remaining.LastIndexOf(' ', Math.Min(maxWidth, remaining.Length - 1));
            if (split <= 0) split = maxWidth;
            result.Add(remaining[..split].TrimEnd());
            remaining = remaining[split..].TrimStart();
        }
        return result;
    }
}
