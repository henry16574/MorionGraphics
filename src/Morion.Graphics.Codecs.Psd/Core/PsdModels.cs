using Morion.Graphics.Imaging;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

/// <summary>Adobe Photoshop (PSD / PSB) 色彩模式。</summary>
public enum PsdColorMode : ushort
{
    Bitmap = 0,
    Grayscale = 1,
    Indexed = 2,
    Rgb = 3,
    Cmyk = 4,
    Multichannel = 7,
    Duotone = 8,
    Lab = 9
}

/// <summary>Adobe Photoshop (PSD / PSB) 平面通道壓縮演算法。</summary>
public enum PsdCompression : ushort
{
    Raw = 0,
    RlePackBits = 1,
    ZipNoPrediction = 2,
    ZipPrediction = 3
}

/// <summary>Adobe Photoshop 圖層混合模式。</summary>
public enum PsdBlendMode : byte
{
    Normal = 0,
    PassThrough = 1,
    Darken = 2,
    Multiply = 3,
    ColorBurn = 4,
    LinearBurn = 5,
    Lighten = 6,
    Screen = 7,
    ColorDodge = 8,
    LinearDodge = 9,
    Overlay = 10,
    SoftLight = 11,
    HardLight = 12,
    Difference = 13,
    Exclusion = 14
}

/// <summary>PSD / PSB 單一圖層中繼資訊快照（零像素解碼即可取得）。</summary>
public readonly record struct PsdLayerInfo(
    int Index,
    string Name,
    RectI Bounds,
    byte Opacity,
    PsdBlendMode BlendMode,
    string BlendModeKey,
    bool IsVisible,
    bool IsClipping,
    bool IsGroupStart,
    bool IsGroupEnd,
    int ChannelCount,
    bool HasTransparencyChannel,
    bool HasLayerMask);

/// <summary>PSD / PSB 文件結構與所有圖層中繼資訊。</summary>
public sealed class PsdDocumentInfo
{
    public PsdDocumentInfo(
        bool isPsb,
        int width,
        int height,
        int channels,
        int bitsPerChannel,
        PsdColorMode colorMode,
        ColorSpace colorSpace,
        float horizontalDpi,
        float verticalDpi,
        bool hasMergedAlpha,
        IReadOnlyList<PsdLayerInfo> layers)
    {
        IsPsb = isPsb;
        Width = width;
        Height = height;
        Channels = channels;
        BitsPerChannel = bitsPerChannel;
        ColorMode = colorMode;
        ColorSpace = colorSpace;
        HorizontalDpi = horizontalDpi;
        VerticalDpi = verticalDpi;
        HasMergedAlpha = hasMergedAlpha;
        Layers = layers;
    }

    public bool IsPsb { get; }
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public int BitsPerChannel { get; }
    public PsdColorMode ColorMode { get; }
    public ColorSpace ColorSpace { get; }
    public float HorizontalDpi { get; }
    public float VerticalDpi { get; }
    public bool HasMergedAlpha { get; }
    public IReadOnlyList<PsdLayerInfo> Layers { get; }
}

/// <summary>多圖層 PSD / PSB 編碼輸入圖層描述。</summary>
public readonly record struct PsdLayerInput(
    string Name,
    Pixmap Pixmap,
    int Left = 0,
    int Top = 0,
    byte Opacity = 255,
    PsdBlendMode BlendMode = PsdBlendMode.Normal,
    bool IsVisible = true);

/// <summary>PSD / PSB 編碼選項。</summary>
public readonly record struct PsdEncodeOptions
{
    private readonly bool _skipIccProfile;
    private readonly float _dpi;

    public PsdEncodeOptions(
        PsdCompression? Compression = null,
        bool IsPsb = false,
        bool WriteIccProfile = true,
        float Dpi = 72f)
    {
        this.Compression = Compression;
        this.IsPsb = IsPsb;
        _skipIccProfile = !WriteIccProfile;
        _dpi = Dpi;
    }

    public PsdCompression? Compression { get; init; }
    public bool IsPsb { get; init; }
    public bool WriteIccProfile { get => !_skipIccProfile; init => _skipIccProfile = !value; }
    public float Dpi { get => _dpi > 0f ? _dpi : 72f; init => _dpi = value; }

    public static PsdEncodeOptions Default => new(null, false, true, 72f);
}

internal readonly record struct PsdChannelRecord(short ChannelId, long DataOffset, long DataLength);

internal sealed class PsdParsedLayer
{
    public required PsdLayerInfo Info { get; init; }
    public required RectI MaskBounds { get; init; }
    public required byte MaskDefaultColor { get; init; }
    public required bool MaskDisabled { get; init; }
    public bool MaskRelativeToLayer { get; init; }
    public bool MaskInverted { get; init; }
    public required PsdChannelRecord[] Channels { get; init; }
}

internal sealed class PsdParsedContainer
{
    public required bool IsPsb { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Channels { get; init; }
    public required int BitsPerChannel { get; init; }
    public required PsdColorMode ColorMode { get; init; }
    public required ColorSpace ColorSpace { get; init; }
    public required float HorizontalDpi { get; init; }
    public required float VerticalDpi { get; init; }
    public required int TransparencyPaletteIndex { get; init; }
    public required bool HasNegativeLayerCountAlpha { get; init; }
    public required int ColorModeDataOffset { get; init; }
    public required int ColorModeDataLength { get; init; }
    public required int MergedImageOffset { get; init; }
    public required int MergedImageLength { get; init; }
    public required PsdParsedLayer[] Layers { get; init; }

    public bool HasEffectiveAlpha =>
        HasNegativeLayerCountAlpha ||
        (ColorMode == PsdColorMode.Rgb && Channels >= 4) ||
        (ColorMode == PsdColorMode.Lab && Channels >= 4) ||
        (ColorMode is PsdColorMode.Grayscale or PsdColorMode.Duotone && Channels >= 2) ||
        (ColorMode == PsdColorMode.Cmyk && Channels >= 5) ||
        (ColorMode == PsdColorMode.Indexed && TransparencyPaletteIndex >= 0);

    public PixelFormat RecommendedFormat
    {
        get
        {
            if (BitsPerChannel == 32) return PixelFormat.RgbaF32;
            if (BitsPerChannel == 16)
                return (ColorMode is PsdColorMode.Grayscale or PsdColorMode.Duotone && !HasEffectiveAlpha)
                    ? PixelFormat.Gray16
                    : PixelFormat.Rgba16161616;
            if (ColorMode is PsdColorMode.Grayscale or PsdColorMode.Duotone or PsdColorMode.Bitmap && !HasEffectiveAlpha)
                return PixelFormat.Gray8;
            return PixelFormat.Rgba8888;
        }
    }
}
