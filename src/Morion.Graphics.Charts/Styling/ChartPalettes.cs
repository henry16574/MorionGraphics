using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Charts.Styling;

/// <summary>圖表離散系列色票與 8 種連續感知色帶 (Viridis / Plasma / Inferno / Turbo / Coolwarm / Grayscale / Magma / Cividis)。</summary>
public static class ChartPalettes
{
    public static IReadOnlyList<Color> VistaAero { get; } =
    [
        Color.FromHex("#1672C6"),
        Color.FromHex("#0FA568"),
        Color.FromHex("#E06C19"),
        Color.FromHex("#7B4CE2"),
        Color.FromHex("#D1344D"),
        Color.FromHex("#0E9BB5"),
        Color.FromHex("#C28A00")
    ];

    public static IReadOnlyList<Color> ObsidianDark { get; } =
    [
        Color.FromHex("#38BDF8"),
        Color.FromHex("#34D399"),
        Color.FromHex("#FBBF24"),
        Color.FromHex("#A78BFA"),
        Color.FromHex("#FB7185"),
        Color.FromHex("#22D3EE"),
        Color.FromHex("#F97316")
    ];

    public static IReadOnlyList<Color> PublicationLight { get; } =
    [
        Color.FromHex("#1F4E79"),
        Color.FromHex("#2E7D32"),
        Color.FromHex("#C62828"),
        Color.FromHex("#6A1B9A"),
        Color.FromHex("#EF6C00"),
        Color.FromHex("#00838F"),
        Color.FromHex("#455A64")
    ];

    public static IReadOnlyList<Color> Scientific { get; } =
    [
        Color.FromHex("#1F77B4"),
        Color.FromHex("#FF7F0E"),
        Color.FromHex("#2CA02C"),
        Color.FromHex("#D62728"),
        Color.FromHex("#9467BD"),
        Color.FromHex("#8C564B"),
        Color.FromHex("#E377C2"),
        Color.FromHex("#17BECF")
    ];

    public static IReadOnlyList<Color> Pastel { get; } =
    [
        Color.FromHex("#6BAED6"),
        Color.FromHex("#74C476"),
        Color.FromHex("#FD8D3C"),
        Color.FromHex("#9E9AC8"),
        Color.FromHex("#FB6A4A"),
        Color.FromHex("#7BCBC4"),
        Color.FromHex("#FDD06B")
    ];

    public static IReadOnlyList<Color> OkabeItoColorblind { get; } =
    [
        Color.FromHex("#0072B2"),
        Color.FromHex("#E69F00"),
        Color.FromHex("#009E73"),
        Color.FromHex("#D55E00"),
        Color.FromHex("#CC79A7"),
        Color.FromHex("#56B4E9"),
        Color.FromHex("#F0E442")
    ];

    private static readonly Color[] ViridisStops =
    [
        Color.FromHex("#440154"), Color.FromHex("#482878"), Color.FromHex("#3E4989"),
        Color.FromHex("#31688E"), Color.FromHex("#26828E"), Color.FromHex("#1F9E89"),
        Color.FromHex("#35B779"), Color.FromHex("#6DCD59"), Color.FromHex("#B4DE2C"),
        Color.FromHex("#FDE725")
    ];

    private static readonly Color[] PlasmaStops =
    [
        Color.FromHex("#0D0887"), Color.FromHex("#46039F"), Color.FromHex("#7201A8"),
        Color.FromHex("#9C179E"), Color.FromHex("#BD3786"), Color.FromHex("#D8576B"),
        Color.FromHex("#ED7953"), Color.FromHex("#FB9F3A"), Color.FromHex("#FDCA26"),
        Color.FromHex("#F0F921")
    ];

    private static readonly Color[] InfernoStops =
    [
        Color.FromHex("#000004"), Color.FromHex("#1B0C41"), Color.FromHex("#4A0C6B"),
        Color.FromHex("#781C6D"), Color.FromHex("#A52C60"), Color.FromHex("#CF4446"),
        Color.FromHex("#ED6925"), Color.FromHex("#FB9B06"), Color.FromHex("#F7D13D"),
        Color.FromHex("#FCFFA4")
    ];

    private static readonly Color[] TurboStops =
    [
        Color.FromHex("#30123B"), Color.FromHex("#4662D7"), Color.FromHex("#35ABF8"),
        Color.FromHex("#1AE4B6"), Color.FromHex("#72FE5E"), Color.FromHex("#C8EF34"),
        Color.FromHex("#FABA39"), Color.FromHex("#F66B19"), Color.FromHex("#CA2A04"),
        Color.FromHex("#7A0403")
    ];

    private static readonly Color[] CoolwarmStops =
    [
        Color.FromHex("#3B4CC0"), Color.FromHex("#6788EE"), Color.FromHex("#9ABBFF"),
        Color.FromHex("#C9D7F0"), Color.FromHex("#DDDDDD"), Color.FromHex("#F2CBB7"),
        Color.FromHex("#F4987A"), Color.FromHex("#DB5E4B"), Color.FromHex("#B40426")
    ];

    private static readonly Color[] MagmaStops =
    [
        Color.FromHex("#000004"), Color.FromHex("#140E36"), Color.FromHex("#3B0F70"),
        Color.FromHex("#641A80"), Color.FromHex("#8C2981"), Color.FromHex("#B5367A"),
        Color.FromHex("#DE4968"), Color.FromHex("#F76F5C"), Color.FromHex("#FE9F6D"),
        Color.FromHex("#FECE91"), Color.FromHex("#FCFDBF")
    ];

    private static readonly Color[] CividisStops =
    [
        Color.FromHex("#00224E"), Color.FromHex("#123570"), Color.FromHex("#3B496C"),
        Color.FromHex("#575D6D"), Color.FromHex("#707173"), Color.FromHex("#8A8678"),
        Color.FromHex("#A59C74"), Color.FromHex("#C3B369"), Color.FromHex("#E1CC55"),
        Color.FromHex("#FEE838")
    ];

    public static Color GetSeriesColor(IReadOnlyList<Color> palette, int index)
    {
        if (palette.Count == 0) return Color.FromHex("#1672C6");
        return palette[Math.Abs(index) % palette.Count];
    }

    /// <summary>從 <see cref="ColorMaps"/> 的 20 種標準 256 階 RVA 偽彩色表中取樣。</summary>
    public static Color SampleStandardColorMap(ColorMapKind kind, double normalized)
    {
        float t = double.IsFinite(normalized) ? (float)Math.Clamp(normalized, 0.0, 1.0) : 0f;
        return ColorMaps.Sample(kind, t);
    }

    public static Color SampleColormap(ColormapKind kind, double normalized)
    {
        double t = double.IsFinite(normalized) ? Math.Clamp(normalized, 0.0, 1.0) : 0.0;
        if (kind == ColormapKind.Grayscale)
        {
            byte v = (byte)Math.Round(t * 255.0);
            return new Color(v, v, v, 255);
        }

        Color[] stops = kind switch
        {
            ColormapKind.Plasma => PlasmaStops,
            ColormapKind.Inferno => InfernoStops,
            ColormapKind.Turbo => TurboStops,
            ColormapKind.Coolwarm => CoolwarmStops,
            ColormapKind.Magma => MagmaStops,
            ColormapKind.Cividis => CividisStops,
            _ => ViridisStops
        };

        double scaled = t * (stops.Length - 1);
        int i0 = Math.Clamp((int)Math.Floor(scaled), 0, stops.Length - 1);
        int i1 = Math.Clamp(i0 + 1, 0, stops.Length - 1);
        double frac = scaled - i0;
        Color c0 = stops[i0];
        Color c1 = stops[i1];
        return new Color(
            (byte)Math.Round(c0.R + ((c1.R - c0.R) * frac)),
            (byte)Math.Round(c0.G + ((c1.G - c0.G) * frac)),
            (byte)Math.Round(c0.B + ((c1.B - c0.B) * frac)),
            255);
    }
}
