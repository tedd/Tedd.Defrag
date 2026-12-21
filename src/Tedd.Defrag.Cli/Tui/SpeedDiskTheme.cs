using Tedd.TUI;

namespace Tedd.Defrag.Cli.Tui;

internal enum SpeedDiskPaletteKind
{
    NortonClassic,
    NortonCyan,
    Monochrome
}

/// <summary>
/// Classic IBM VGA 16-color DOS palettes inspired by Norton Utilities Speed Disk (6.0–8.0).
/// </summary>
internal sealed record SpeedDiskPalette(
    string Name,
    TuiColor DesktopBg,
    TuiColor BannerFg,
    TuiColor BannerAccentFg,
    TuiColor MenuBarBg,
    TuiColor MenuBarFg,
    TuiColor MenuBarHotkeyFg,
    TuiColor MenuSelectedBg,
    TuiColor MenuSelectedFg,
    TuiColor MenuSelectedHotkeyFg,
    TuiColor MenuDisabledFg,
    TuiColor PanelBg,
    TuiColor PanelBorderFg,
    TuiColor PanelTitleFg,
    TuiColor PanelLabelFg,
    TuiColor PanelValueFg,
    TuiColor PanelMutedFg,
    TuiColor ProgressFillFg,
    TuiColor ProgressTrackFg,
    TuiColor DialogBg,
    TuiColor DialogBorderFg,
    TuiColor DialogTitleBg,
    TuiColor DialogTitleFg,
    TuiColor DialogTextFg,
    TuiColor DialogMutedFg,
    TuiColor DialogAccentFg,
    TuiColor DialogListSelectedBg,
    TuiColor DialogListSelectedFg,
    TuiColor ButtonBg,
    TuiColor ButtonFg,
    TuiColor ButtonFocusedBg,
    TuiColor ButtonFocusedFg,
    TuiColor ButtonShadowFg,
    TuiColor ShadowBg,
    TuiColor ShadowFg,
    TuiColor StatusBarBg,
    TuiColor StatusBarFg,
    TuiColor StatusBarHotkeyFg,
    TuiColor StatusBarBadgeBg,
    TuiColor StatusBarBadgeFg,
    TuiColor MapBg,
    TuiColor MapUsedFg,
    TuiColor MapFragmentedFg,
    TuiColor MapUnusedFg,
    TuiColor MapMetadataFg,
    TuiColor MapUnmovableFg,
    TuiColor MapReadingFg,
    TuiColor MapReadingBg,
    TuiColor MapWritingFg,
    TuiColor MapWritingBg,
    TuiColor MapScanningFg,
    TuiColor WalkCursorFg,
    TuiColor WalkCursorBg,
    TuiColor WarningFg)
{
    // Standard IBM VGA 16-color DOS RGB values.
    public static readonly TuiColor VgaBlack = new(0, 0, 0);
    public static readonly TuiColor VgaDarkBlue = new(0, 0, 170);
    public static readonly TuiColor VgaDarkGreen = new(0, 170, 0);
    public static readonly TuiColor VgaDarkCyan = new(0, 170, 170);
    public static readonly TuiColor VgaDarkRed = new(170, 0, 0);
    public static readonly TuiColor VgaDarkMagenta = new(170, 0, 170);
    public static readonly TuiColor VgaBrown = new(170, 85, 0);
    public static readonly TuiColor VgaLightGray = new(170, 170, 170);
    public static readonly TuiColor VgaDarkGray = new(85, 85, 85);
    public static readonly TuiColor VgaBrightBlue = new(85, 85, 255);
    public static readonly TuiColor VgaBrightGreen = new(85, 255, 85);
    public static readonly TuiColor VgaBrightCyan = new(85, 255, 255);
    public static readonly TuiColor VgaBrightRed = new(255, 85, 85);
    public static readonly TuiColor VgaBrightMagenta = new(255, 85, 255);
    public static readonly TuiColor VgaYellow = new(255, 255, 85);
    public static readonly TuiColor VgaWhite = new(255, 255, 255);

    public static SpeedDiskPalette NortonClassic { get; } = new(
        Name: "Norton Classic (VGA Blue)",
        DesktopBg: VgaDarkBlue,
        BannerFg: VgaBrightCyan,
        BannerAccentFg: VgaYellow,
        MenuBarBg: VgaLightGray,
        MenuBarFg: VgaBlack,
        MenuBarHotkeyFg: VgaDarkRed,
        MenuSelectedBg: VgaBlack,
        MenuSelectedFg: VgaWhite,
        MenuSelectedHotkeyFg: VgaYellow,
        MenuDisabledFg: VgaDarkGray,
        PanelBg: VgaDarkBlue,
        PanelBorderFg: VgaWhite,
        PanelTitleFg: VgaYellow,
        PanelLabelFg: VgaBrightCyan,
        PanelValueFg: VgaWhite,
        PanelMutedFg: VgaLightGray,
        ProgressFillFg: VgaYellow,
        ProgressTrackFg: VgaDarkCyan,
        DialogBg: VgaLightGray,
        DialogBorderFg: VgaBlack,
        DialogTitleBg: VgaDarkBlue,
        DialogTitleFg: VgaYellow,
        DialogTextFg: VgaBlack,
        DialogMutedFg: VgaDarkGray,
        DialogAccentFg: VgaDarkRed,
        DialogListSelectedBg: VgaDarkBlue,
        DialogListSelectedFg: VgaYellow,
        ButtonBg: VgaDarkCyan,
        ButtonFg: VgaBlack,
        ButtonFocusedBg: VgaDarkBlue,
        ButtonFocusedFg: VgaYellow,
        ButtonShadowFg: VgaBlack,
        ShadowBg: VgaBlack,
        ShadowFg: VgaDarkGray,
        StatusBarBg: VgaLightGray,
        StatusBarFg: VgaBlack,
        StatusBarHotkeyFg: VgaDarkRed,
        StatusBarBadgeBg: VgaDarkBlue,
        StatusBarBadgeFg: VgaYellow,
        MapBg: VgaDarkBlue,
        MapUsedFg: VgaYellow,
        MapFragmentedFg: VgaBrightRed,
        MapUnusedFg: VgaBrightBlue,
        MapMetadataFg: VgaBrightCyan,
        MapUnmovableFg: VgaWhite,
        MapReadingFg: VgaWhite,
        MapReadingBg: VgaDarkGreen,
        MapWritingFg: VgaYellow,
        MapWritingBg: VgaDarkRed,
        MapScanningFg: VgaDarkCyan,
        WalkCursorFg: VgaBlack,
        WalkCursorBg: VgaBrightCyan,
        WarningFg: VgaDarkRed);

    public static SpeedDiskPalette NortonCyan { get; } = NortonClassic with
    {
        Name = "Norton Utilities 8.0 (Cyan Panels)",
        PanelBg = VgaDarkCyan,
        PanelBorderFg = VgaWhite,
        PanelTitleFg = VgaYellow,
        PanelLabelFg = VgaBlack,
        PanelValueFg = VgaWhite,
        PanelMutedFg = VgaBlack,
        ProgressFillFg = VgaYellow,
        ProgressTrackFg = VgaDarkBlue
    };

    public static SpeedDiskPalette Monochrome { get; } = new(
        Name: "Monochrome (/B)",
        DesktopBg: VgaBlack,
        BannerFg: VgaWhite,
        BannerAccentFg: VgaWhite,
        MenuBarBg: VgaLightGray,
        MenuBarFg: VgaBlack,
        MenuBarHotkeyFg: VgaBlack,
        MenuSelectedBg: VgaBlack,
        MenuSelectedFg: VgaWhite,
        MenuSelectedHotkeyFg: VgaWhite,
        MenuDisabledFg: VgaDarkGray,
        PanelBg: VgaBlack,
        PanelBorderFg: VgaWhite,
        PanelTitleFg: VgaWhite,
        PanelLabelFg: VgaLightGray,
        PanelValueFg: VgaWhite,
        PanelMutedFg: VgaDarkGray,
        ProgressFillFg: VgaWhite,
        ProgressTrackFg: VgaDarkGray,
        DialogBg: VgaLightGray,
        DialogBorderFg: VgaBlack,
        DialogTitleBg: VgaBlack,
        DialogTitleFg: VgaWhite,
        DialogTextFg: VgaBlack,
        DialogMutedFg: VgaDarkGray,
        DialogAccentFg: VgaBlack,
        DialogListSelectedBg: VgaBlack,
        DialogListSelectedFg: VgaWhite,
        ButtonBg: VgaLightGray,
        ButtonFg: VgaBlack,
        ButtonFocusedBg: VgaBlack,
        ButtonFocusedFg: VgaWhite,
        ButtonShadowFg: VgaBlack,
        ShadowBg: VgaBlack,
        ShadowFg: VgaDarkGray,
        StatusBarBg: VgaLightGray,
        StatusBarFg: VgaBlack,
        StatusBarHotkeyFg: VgaBlack,
        StatusBarBadgeBg: VgaBlack,
        StatusBarBadgeFg: VgaWhite,
        MapBg: VgaBlack,
        MapUsedFg: VgaWhite,
        MapFragmentedFg: VgaLightGray,
        MapUnusedFg: VgaDarkGray,
        MapMetadataFg: VgaWhite,
        MapUnmovableFg: VgaWhite,
        MapReadingFg: VgaBlack,
        MapReadingBg: VgaWhite,
        MapWritingFg: VgaBlack,
        MapWritingBg: VgaLightGray,
        MapScanningFg: VgaDarkGray,
        WalkCursorFg: VgaBlack,
        WalkCursorBg: VgaWhite,
        WarningFg: VgaBlack);

    public static SpeedDiskPalette FromKind(SpeedDiskPaletteKind kind) => kind switch
    {
        SpeedDiskPaletteKind.NortonCyan => NortonCyan,
        SpeedDiskPaletteKind.Monochrome => Monochrome,
        _ => NortonClassic
    };
}
