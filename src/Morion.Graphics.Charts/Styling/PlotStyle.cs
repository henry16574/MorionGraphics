namespace Morion.Graphics.Charts.Styling;

/// <summary>圖表完整配色與框線組態（支援透明背景與隱藏外框以嵌入 Aero Glass 卡片）。</summary>
public sealed record PlotStyleColors(
    Color FigureBackground,
    Color DataBackground,
    Color DataBorder,
    Color MajorGrid,
    Color MinorGrid,
    Color AxisLine,
    Color TickText,
    Color TitleText,
    Color LegendBackground,
    Color LegendBorder,
    Color CrosshairLine,
    Color SelectionBoxFill,
    Color SelectionBoxBorder,
    bool TransparentBackground = false,
    bool ShowFrame = true);

/// <summary>依 <see cref="PlotThemeKind"/> 解析靜態預配之圖表配色單例（熱路徑零配置）。</summary>
public static class PlotStyleResolver
{
    public static PlotStyleColors ObsidianDark { get; } = new(
        FigureBackground: new Color(11, 15, 23, 246),
        DataBackground: new Color(15, 21, 32, 248),
        DataBorder: new Color(64, 88, 122, 200),
        MajorGrid: new Color(56, 78, 108, 130),
        MinorGrid: new Color(36, 52, 74, 86),
        AxisLine: new Color(138, 166, 202, 225),
        TickText: new Color(206, 222, 242, 255),
        TitleText: new Color(242, 247, 255, 255),
        LegendBackground: new Color(17, 24, 38, 228),
        LegendBorder: new Color(72, 102, 140, 195),
        CrosshairLine: new Color(56, 189, 248, 215),
        SelectionBoxFill: new Color(56, 189, 248, 52),
        SelectionBoxBorder: new Color(56, 189, 248, 230));

    public static PlotStyleColors ScientificDark { get; } = new(
        FigureBackground: new Color(18, 25, 36, 240),
        DataBackground: new Color(12, 18, 27, 252),
        DataBorder: new Color(68, 92, 122, 230),
        MajorGrid: new Color(54, 74, 102, 155),
        MinorGrid: new Color(36, 52, 74, 100),
        AxisLine: new Color(148, 174, 206, 235),
        TickText: new Color(214, 228, 245, 255),
        TitleText: new Color(244, 248, 255, 255),
        LegendBackground: new Color(22, 32, 46, 232),
        LegendBorder: new Color(78, 108, 146, 210),
        CrosshairLine: new Color(125, 211, 252, 210),
        SelectionBoxFill: new Color(56, 189, 248, 56),
        SelectionBoxBorder: new Color(56, 189, 248, 230));

    public static PlotStyleColors PublicationLight { get; } = new(
        FigureBackground: new Color(255, 255, 255, 255),
        DataBackground: new Color(255, 255, 255, 255),
        DataBorder: new Color(45, 55, 72, 255),
        MajorGrid: new Color(226, 232, 240, 220),
        MinorGrid: new Color(241, 245, 249, 180),
        AxisLine: new Color(30, 41, 59, 255),
        TickText: new Color(30, 41, 59, 255),
        TitleText: new Color(15, 23, 42, 255),
        LegendBackground: new Color(255, 255, 255, 242),
        LegendBorder: new Color(148, 163, 184, 230),
        CrosshairLine: new Color(37, 99, 235, 190),
        SelectionBoxFill: new Color(37, 99, 235, 42),
        SelectionBoxBorder: new Color(37, 99, 235, 220));

    public static PlotStyleColors WinUI3Fluent { get; } = new(
        FigureBackground: new Color(249, 251, 254, 246),
        DataBackground: new Color(255, 255, 255, 252),
        DataBorder: new Color(186, 198, 214, 235),
        MajorGrid: new Color(222, 230, 240, 210),
        MinorGrid: new Color(238, 243, 249, 160),
        AxisLine: new Color(72, 86, 106, 235),
        TickText: new Color(44, 54, 68, 255),
        TitleText: new Color(18, 26, 38, 255),
        LegendBackground: new Color(248, 251, 255, 238),
        LegendBorder: new Color(168, 184, 204, 220),
        CrosshairLine: new Color(0, 103, 192, 200),
        SelectionBoxFill: new Color(0, 103, 192, 46),
        SelectionBoxBorder: new Color(0, 103, 192, 230));

    public static PlotStyleColors VistaGlass { get; } = new(
        FigureBackground: new Color(232, 243, 253, 232),
        DataBackground: new Color(252, 254, 255, 248),
        DataBorder: new Color(118, 156, 196, 235),
        MajorGrid: new Color(206, 222, 239, 215),
        MinorGrid: new Color(232, 241, 250, 175),
        AxisLine: new Color(64, 96, 132, 240),
        TickText: new Color(22, 44, 72, 255),
        TitleText: new Color(14, 34, 62, 255),
        LegendBackground: new Color(242, 249, 255, 236),
        LegendBorder: new Color(126, 168, 212, 225),
        CrosshairLine: new Color(14, 116, 204, 210),
        SelectionBoxFill: new Color(42, 168, 244, 52),
        SelectionBoxBorder: new Color(24, 132, 224, 235));

    public static PlotStyleColors Resolve(PlotThemeKind themeKind, bool isDarkHost = false)
    {
        PlotThemeKind effective = themeKind;
        if (effective == PlotThemeKind.Auto)
        {
            effective = isDarkHost ? PlotThemeKind.ObsidianDark : PlotThemeKind.VistaGlass;
        }

        return effective switch
        {
            PlotThemeKind.ObsidianDark => ObsidianDark,
            PlotThemeKind.ScientificDark => ScientificDark,
            PlotThemeKind.PublicationLight => PublicationLight,
            PlotThemeKind.WinUI3Fluent => WinUI3Fluent,
            _ => VistaGlass
        };
    }

    public static PlotStyleColors WithTransparentCard(this PlotStyleColors source, bool showFrame = false)
        => source with { TransparentBackground = true, ShowFrame = showFrame };
}
