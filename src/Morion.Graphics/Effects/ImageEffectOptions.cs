using System;

namespace Morion.Graphics.Effects;

/// <summary>
/// Built-in curated image blending, framing, paper-edge, and shadow presets.
/// </summary>
public enum ImageBlendPreset
{
    /// <summary>No preset effect applied.</summary>
    None = 0,

    /// <summary>Subtle rounded corners with gentle soft-feathered frame along all edges.</summary>
    SoftFrame = 1,

    /// <summary>Smooth vertical alpha fade along the bottom edge.</summary>
    FadeBottom = 2,

    /// <summary>Smooth horizontal alpha fade along the left edge.</summary>
    FadeLeft = 3,

    /// <summary>Smooth horizontal alpha fade along the right edge.</summary>
    FadeRight = 4,

    /// <summary>Smooth vertical alpha fade along the top edge.</summary>
    FadeTop = 5,

    /// <summary>Symmetric alpha fade on both left and right edges.</summary>
    FadeHorizontal = 6,

    /// <summary>Symmetric alpha fade on both top and bottom edges.</summary>
    FadeVertical = 7,

    /// <summary>Radial elliptical vignette fading smoothly toward all corners and borders.</summary>
    FadeVignette = 8,

    /// <summary>Organic fibrous deckled paper edge with subtle drop shadow.</summary>
    DeckledPaper = 9,

    /// <summary>Jagged torn-paper edge silhouette with crisp elevation drop shadow.</summary>
    TornPaper = 10,

    /// <summary>Soft organic watercolor bleed border with edge-only soft focus.</summary>
    WatercolorBleed = 11,

    /// <summary>Dreamy full-frame soft focus combined with radial vignette and gentle translucency.</summary>
    DreamySoft = 12,

    /// <summary>Circular badge crop with anti-aliased edge and subtle drop shadow.</summary>
    CircleBadge = 13,

    /// <summary>Modern Fluent rounded card crop with clean drop shadow.</summary>
    RoundedCard = 14,

    /// <summary>Deep edge feathering with background color halo elimination for seamless page blending.</summary>
    PageBlend = 15
}

/// <summary>
/// Directional alpha-fade gradient applied to image edges.
/// </summary>
public enum ImageEdgeFadeDirection
{
    /// <summary>No directional alpha fade.</summary>
    None = 0,

    /// <summary>Fade smoothly from transparent at the top edge toward opaque downward.</summary>
    Top = 1,

    /// <summary>Fade smoothly toward transparent at the bottom edge.</summary>
    Bottom = 2,

    /// <summary>Fade smoothly from transparent at the left edge toward opaque rightward.</summary>
    Left = 3,

    /// <summary>Fade smoothly toward transparent at the right edge.</summary>
    Right = 4,

    /// <summary>Fade symmetrically on both left and right edges.</summary>
    Horizontal = 5,

    /// <summary>Fade symmetrically on both top and bottom edges.</summary>
    Vertical = 6,

    /// <summary>Fade smoothly along all four edges.</summary>
    AllEdges = 7,

    /// <summary>Radial elliptical vignette fading outward from center.</summary>
    RadialVignette = 8,

    /// <summary>Diagonal fade from opaque top-left toward transparent bottom-right.</summary>
    DiagonalTopLeftToBottomRight = 9,

    /// <summary>Diagonal fade from opaque bottom-left toward transparent top-right.</summary>
    DiagonalBottomLeftToTopRight = 10
}

/// <summary>
/// Procedural deterministic rough-edge mask style driven by multi-octave value noise.
/// </summary>
public enum ImageRoughEdgeStyle
{
    /// <summary>Clean geometric edge without procedural perturbation.</summary>
    None = 0,

    /// <summary>Organic fibrous deckled-paper edge perturbation.</summary>
    Deckled = 1,

    /// <summary>Sharp, high-contrast ridged torn-paper edge perturbation.</summary>
    TornPaper = 2,

    /// <summary>Soft wet-media watercolor edge bleed perturbation.</summary>
    Watercolor = 3,

    /// <summary>Directional dry-brush stroke edge perturbation.</summary>
    BrushStroke = 4
}

/// <summary>
/// Geometric signed-distance shape mask cropped over the image.
/// </summary>
public enum ImageShapeMask
{
    /// <summary>No geometric crop mask.</summary>
    None = 0,

    /// <summary>Rounded rectangle crop controlled by <see cref="ImageEffectOptions.CornerRadiusRatio"/>.</summary>
    RoundedRectangle = 1,

    /// <summary>Inscribed circular crop centered in the image bounds.</summary>
    Circle = 2,

    /// <summary>Full-bounds elliptical crop.</summary>
    Ellipse = 3,

    /// <summary>Architectural arch crop with semicircular top and rectangular base.</summary>
    Arch = 4
}

/// <summary>
/// Declarative configuration for pure-managed RGBA image blending, masking, rough edges,
/// soft focus, halo-free background blending, and DrawingML fallback visual effects.
/// </summary>
public sealed class ImageEffectOptions
{
    private ulong _overrideMask;
    private bool _suppressTracking;

    private ImageEdgeFadeDirection _fadeDirection = ImageEdgeFadeDirection.None;
    private double _fadeDepth;
    private double _fadeSoftness = 1.25;
    private double _softEdgePx;
    private double _softFocusBlurPx;
    private bool _softFocusEdgeOnly;
    private ImageRoughEdgeStyle _roughEdgeStyle = ImageRoughEdgeStyle.None;
    private double _roughEdgeAmplitudePx;
    private double _roughEdgeFrequency = 3.5;
    private int _noiseSeed = 1337;
    private ImageShapeMask _shapeMask = ImageShapeMask.None;
    private double _cornerRadiusRatio;
    private double _opacity = 1.0;
    private string? _tintColorHex;
    private double _tintStrength;
    private string? _blendBackgroundHex;
    private bool _dropShadow;
    private double _shadowOpacity = 0.28;
    private double _shadowBlurPx = 10.0;
    private int _shadowOffsetX;
    private int _shadowOffsetY = 6;
    private string? _glowColorHex;
    private double _glowRadiusPt;
    private ImageGradientOverlayStyle _gradientOverlayStyle = ImageGradientOverlayStyle.None;
    private string? _gradientStartColorHex = "#000000";
    private string? _gradientEndColorHex = "#FFFFFF";
    private double _gradientAngleDegrees = 45.0;
    private double _gradientOpacity;
    private ImageColorTonePreset _colorTonePreset = ImageColorTonePreset.None;
    private double _brightness;
    private double _contrast;
    private double _saturation;

    private const ulong BitFadeDirection = 1UL << 0;
    private const ulong BitFadeDepth = 1UL << 1;
    private const ulong BitFadeSoftness = 1UL << 2;
    private const ulong BitSoftEdgePx = 1UL << 3;
    private const ulong BitSoftFocusBlurPx = 1UL << 4;
    private const ulong BitSoftFocusEdgeOnly = 1UL << 5;
    private const ulong BitRoughEdgeStyle = 1UL << 6;
    private const ulong BitRoughEdgeAmplitudePx = 1UL << 7;
    private const ulong BitRoughEdgeFrequency = 1UL << 8;
    private const ulong BitNoiseSeed = 1UL << 9;
    private const ulong BitShapeMask = 1UL << 10;
    private const ulong BitCornerRadiusRatio = 1UL << 11;
    private const ulong BitOpacity = 1UL << 12;
    private const ulong BitTintColorHex = 1UL << 13;
    private const ulong BitTintStrength = 1UL << 14;
    private const ulong BitBlendBackgroundHex = 1UL << 15;
    private const ulong BitDropShadow = 1UL << 16;
    private const ulong BitShadowOpacity = 1UL << 17;
    private const ulong BitShadowBlurPx = 1UL << 18;
    private const ulong BitShadowOffsetX = 1UL << 19;
    private const ulong BitShadowOffsetY = 1UL << 20;
    private const ulong BitGlowColorHex = 1UL << 21;
    private const ulong BitGlowRadiusPt = 1UL << 22;
    private const ulong BitGradientOverlayStyle = 1UL << 23;
    private const ulong BitGradientStartColorHex = 1UL << 24;
    private const ulong BitGradientEndColorHex = 1UL << 25;
    private const ulong BitGradientAngleDegrees = 1UL << 26;
    private const ulong BitGradientOpacity = 1UL << 27;
    private const ulong BitColorTonePreset = 1UL << 28;
    private const ulong BitBrightness = 1UL << 29;
    private const ulong BitContrast = 1UL << 30;
    private const ulong BitSaturation = 1UL << 31;

    /// <summary>Gets or sets the base preset expanded by <see cref="ResolveEffective"/>.</summary>
    public ImageBlendPreset Preset { get; set; } = ImageBlendPreset.None;

    /// <summary>Gets or sets the directional alpha-fade mode.</summary>
    public ImageEdgeFadeDirection FadeDirection
    {
        get => _fadeDirection;
        set { _fadeDirection = value; MarkSet(BitFadeDirection); }
    }

    /// <summary>Gets or sets the normalized fade depth (<c>0..1</c>) measured inward from faded edges.</summary>
    public double FadeDepth
    {
        get => _fadeDepth;
        set { _fadeDepth = value; MarkSet(BitFadeDepth); }
    }

    /// <summary>Gets or sets the fade exponent shaping curve (<c>0.5..3.0</c>, default <c>1.25</c>).</summary>
    public double FadeSoftness
    {
        get => _fadeSoftness;
        set { _fadeSoftness = value; MarkSet(BitFadeSoftness); }
    }

    /// <summary>Gets or sets the separable edge-feather radius in pixels (<c>0..120</c>).</summary>
    public double SoftEdgePx
    {
        get => _softEdgePx;
        set { _softEdgePx = value; MarkSet(BitSoftEdgePx); }
    }

    /// <summary>Gets or sets the 3-pass box-blur soft-focus radius in pixels (<c>0..40</c>).</summary>
    public double SoftFocusBlurPx
    {
        get => _softFocusBlurPx;
        set { _softFocusBlurPx = value; MarkSet(BitSoftFocusBlurPx); }
    }

    /// <summary>Gets or sets a value indicating whether soft-focus blur is restricted to perimeter edges.</summary>
    public bool SoftFocusEdgeOnly
    {
        get => _softFocusEdgeOnly;
        set { _softFocusEdgeOnly = value; MarkSet(BitSoftFocusEdgeOnly); }
    }

    /// <summary>Gets or sets the procedural rough-edge perturbation style.</summary>
    public ImageRoughEdgeStyle RoughEdgeStyle
    {
        get => _roughEdgeStyle;
        set { _roughEdgeStyle = value; MarkSet(BitRoughEdgeStyle); }
    }

    /// <summary>Gets or sets the rough-edge perturbation amplitude in pixels (<c>0..80</c>).</summary>
    public double RoughEdgeAmplitudePx
    {
        get => _roughEdgeAmplitudePx;
        set { _roughEdgeAmplitudePx = value; MarkSet(BitRoughEdgeAmplitudePx); }
    }

    /// <summary>Gets or sets the rough-edge noise frequency multiplier (<c>0.5..12.0</c>, default <c>3.5</c>).</summary>
    public double RoughEdgeFrequency
    {
        get => _roughEdgeFrequency;
        set { _roughEdgeFrequency = value; MarkSet(BitRoughEdgeFrequency); }
    }

    /// <summary>Gets or sets the deterministic integer seed for procedural edge noise (default <c>1337</c>).</summary>
    public int NoiseSeed
    {
        get => _noiseSeed;
        set { _noiseSeed = value; MarkSet(BitNoiseSeed); }
    }

    /// <summary>Gets or sets the geometric SDF crop mask applied to the image.</summary>
    public ImageShapeMask ShapeMask
    {
        get => _shapeMask;
        set { _shapeMask = value; MarkSet(BitShapeMask); }
    }

    /// <summary>Gets or sets the rounded-rectangle corner radius as a fraction of <c>min(width, height)</c> (<c>0..0.5</c>).</summary>
    public double CornerRadiusRatio
    {
        get => _cornerRadiusRatio;
        set { _cornerRadiusRatio = value; MarkSet(BitCornerRadiusRatio); }
    }

    /// <summary>Gets or sets the overall image opacity multiplier (<c>0..1</c>, default <c>1.0</c>).</summary>
    public double Opacity
    {
        get => _opacity;
        set { _opacity = value; MarkSet(BitOpacity); }
    }

    /// <summary>Gets or sets an optional tint hex color (<c>#RRGGBB</c> or <c>RRGGBB</c>) blended into opaque pixels.</summary>
    public string? TintColorHex
    {
        get => _tintColorHex;
        set { _tintColorHex = value; MarkSet(BitTintColorHex); }
    }

    /// <summary>Gets or sets the tint interpolation factor (<c>0..1</c>).</summary>
    public double TintStrength
    {
        get => _tintStrength;
        set { _tintStrength = value; MarkSet(BitTintStrength); }
    }

    /// <summary>
    /// Gets or sets an optional target page/slide background hex color used to pre-blend RGB channels
    /// on translucent pixels (<c>0 &lt; alpha &lt; 255</c>) to eliminate edge color halos.
    /// </summary>
    public string? BlendBackgroundHex
    {
        get => _blendBackgroundHex;
        set { _blendBackgroundHex = value; MarkSet(BitBlendBackgroundHex); }
    }

    /// <summary>Gets or sets a value indicating whether an offset Gaussian-like drop shadow is composited behind the image.</summary>
    public bool DropShadow
    {
        get => _dropShadow;
        set { _dropShadow = value; MarkSet(BitDropShadow); }
    }

    /// <summary>Gets or sets the drop shadow opacity (<c>0..1</c>, default <c>0.28</c>).</summary>
    public double ShadowOpacity
    {
        get => _shadowOpacity;
        set { _shadowOpacity = value; MarkSet(BitShadowOpacity); }
    }

    /// <summary>Gets or sets the drop shadow blur radius in pixels (<c>0..48</c>, default <c>10</c>).</summary>
    public double ShadowBlurPx
    {
        get => _shadowBlurPx;
        set { _shadowBlurPx = value; MarkSet(BitShadowBlurPx); }
    }

    /// <summary>Gets or sets the horizontal drop shadow offset in pixels (default <c>0</c>).</summary>
    public int ShadowOffsetX
    {
        get => _shadowOffsetX;
        set { _shadowOffsetX = value; MarkSet(BitShadowOffsetX); }
    }

    /// <summary>Gets or sets the vertical drop shadow offset in pixels (default <c>6</c>).</summary>
    public int ShadowOffsetY
    {
        get => _shadowOffsetY;
        set { _shadowOffsetY = value; MarkSet(BitShadowOffsetY); }
    }

    /// <summary>Gets or sets an optional DrawingML outer glow color in hex (<c>#RRGGBB</c> or <c>RRGGBB</c>).</summary>
    public string? GlowColorHex
    {
        get => _glowColorHex;
        set { _glowColorHex = value; MarkSet(BitGlowColorHex); }
    }

    /// <summary>Gets or sets the DrawingML outer glow radius in points (<c>0..36</c>, default <c>0</c>).</summary>
    public double GlowRadiusPt
    {
        get => _glowRadiusPt;
        set { _glowRadiusPt = value; MarkSet(BitGlowRadiusPt); }
    }

    /// <summary>Gets or sets the optional 2-color gradient overlay mode (<see cref="ImageGradientOverlayStyle"/>).</summary>
    public ImageGradientOverlayStyle GradientOverlayStyle
    {
        get => _gradientOverlayStyle;
        set { _gradientOverlayStyle = value; MarkSet(BitGradientOverlayStyle); }
    }

    /// <summary>Gets or sets the starting hex color for two-color gradient overlays (default <c>#000000</c>).</summary>
    public string? GradientStartColorHex
    {
        get => _gradientStartColorHex;
        set { _gradientStartColorHex = value; MarkSet(BitGradientStartColorHex); }
    }

    /// <summary>Gets or sets the ending hex color for two-color gradient overlays (default <c>#FFFFFF</c>).</summary>
    public string? GradientEndColorHex
    {
        get => _gradientEndColorHex;
        set { _gradientEndColorHex = value; MarkSet(BitGradientEndColorHex); }
    }

    /// <summary>Gets or sets the linear gradient angle in degrees (<c>-360..360</c>, default <c>45</c>).</summary>
    public double GradientAngleDegrees
    {
        get => _gradientAngleDegrees;
        set { _gradientAngleDegrees = value; MarkSet(BitGradientAngleDegrees); }
    }

    /// <summary>Gets or sets the blend opacity of the color gradient overlay (<c>0..1</c>, default <c>0</c>).</summary>
    public double GradientOpacity
    {
        get => _gradientOpacity;
        set { _gradientOpacity = value; MarkSet(BitGradientOpacity); }
    }

    /// <summary>Gets or sets the built-in artistic color tone filter preset.</summary>
    public ImageColorTonePreset ColorTonePreset
    {
        get => _colorTonePreset;
        set { _colorTonePreset = value; MarkSet(BitColorTonePreset); }
    }

    /// <summary>Gets or sets brightness adjustment (<c>-100..100</c>, default <c>0</c>).</summary>
    public double Brightness
    {
        get => _brightness;
        set { _brightness = value; MarkSet(BitBrightness); }
    }

    /// <summary>Gets or sets contrast adjustment (<c>-100..100</c>, default <c>0</c>).</summary>
    public double Contrast
    {
        get => _contrast;
        set { _contrast = value; MarkSet(BitContrast); }
    }

    /// <summary>Gets or sets saturation adjustment (<c>-100..100</c>, default <c>0</c>).</summary>
    public double Saturation
    {
        get => _saturation;
        set { _saturation = value; MarkSet(BitSaturation); }
    }

    /// <summary>Gets a value indicating whether any visual effect, tone filter, gradient overlay, or blending option is active.</summary>
    public bool HasAnyEffect =>
        Preset != ImageBlendPreset.None ||
        FadeDirection != ImageEdgeFadeDirection.None ||
        SoftEdgePx > 0.0 ||
        SoftFocusBlurPx > 0.0 ||
        RoughEdgeStyle != ImageRoughEdgeStyle.None ||
        ShapeMask != ImageShapeMask.None ||
        CornerRadiusRatio > 0.0 ||
        Opacity < 0.9999 ||
        (!string.IsNullOrWhiteSpace(TintColorHex) && TintStrength > 0.0) ||
        !string.IsNullOrWhiteSpace(BlendBackgroundHex) ||
        DropShadow ||
        (!string.IsNullOrWhiteSpace(GlowColorHex) && GlowRadiusPt > 0.0) ||
        (GradientOverlayStyle != ImageGradientOverlayStyle.None && GradientOpacity > 0.0) ||
        ColorTonePreset != ImageColorTonePreset.None ||
        Math.Abs(Brightness) > 0.01 ||
        Math.Abs(Contrast) > 0.01 ||
        Math.Abs(Saturation) > 0.01;

    /// <summary>
    /// Creates a new <see cref="ImageEffectOptions"/> populated with curated defaults for <paramref name="preset"/>.
    /// </summary>
    /// <param name="preset">The visual blend/frame preset to apply.</param>
    /// <param name="blendBackgroundHex">Optional page or slide background hex color for halo-free blending.</param>
    public static ImageEffectOptions FromPreset(ImageBlendPreset preset, string? blendBackgroundHex = null)
    {
        if (!Enum.IsDefined(preset))
        {
            throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported image blend preset.");
        }

        var opts = new ImageEffectOptions { _suppressTracking = true, Preset = preset };
        switch (preset)
        {
            case ImageBlendPreset.None:
                break;
            case ImageBlendPreset.SoftFrame:
                opts.ShapeMask = ImageShapeMask.RoundedRectangle;
                opts.CornerRadiusRatio = 0.04;
                opts.FadeDirection = ImageEdgeFadeDirection.AllEdges;
                opts.FadeDepth = 0.14;
                opts.FadeSoftness = 1.4;
                opts.SoftEdgePx = 14.0;
                break;
            case ImageBlendPreset.FadeBottom:
                opts.FadeDirection = ImageEdgeFadeDirection.Bottom;
                opts.FadeDepth = 0.42;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 4.0;
                break;
            case ImageBlendPreset.FadeLeft:
                opts.FadeDirection = ImageEdgeFadeDirection.Left;
                opts.FadeDepth = 0.42;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 4.0;
                break;
            case ImageBlendPreset.FadeRight:
                opts.FadeDirection = ImageEdgeFadeDirection.Right;
                opts.FadeDepth = 0.42;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 4.0;
                break;
            case ImageBlendPreset.FadeTop:
                opts.FadeDirection = ImageEdgeFadeDirection.Top;
                opts.FadeDepth = 0.42;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 4.0;
                break;
            case ImageBlendPreset.FadeHorizontal:
                opts.FadeDirection = ImageEdgeFadeDirection.Horizontal;
                opts.FadeDepth = 0.30;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 6.0;
                break;
            case ImageBlendPreset.FadeVertical:
                opts.FadeDirection = ImageEdgeFadeDirection.Vertical;
                opts.FadeDepth = 0.30;
                opts.FadeSoftness = 1.35;
                opts.SoftEdgePx = 6.0;
                break;
            case ImageBlendPreset.FadeVignette:
                opts.FadeDirection = ImageEdgeFadeDirection.RadialVignette;
                opts.FadeDepth = 0.45;
                opts.FadeSoftness = 1.45;
                opts.SoftEdgePx = 8.0;
                break;
            case ImageBlendPreset.DeckledPaper:
                opts.RoughEdgeStyle = ImageRoughEdgeStyle.Deckled;
                opts.RoughEdgeAmplitudePx = 12.0;
                opts.RoughEdgeFrequency = 4.5;
                opts.SoftEdgePx = 3.0;
                opts.DropShadow = true;
                opts.ShadowOpacity = 0.20;
                opts.ShadowBlurPx = 8.0;
                opts.ShadowOffsetX = 0;
                opts.ShadowOffsetY = 4;
                break;
            case ImageBlendPreset.TornPaper:
                opts.RoughEdgeStyle = ImageRoughEdgeStyle.TornPaper;
                opts.RoughEdgeAmplitudePx = 18.0;
                opts.RoughEdgeFrequency = 2.8;
                opts.SoftEdgePx = 2.0;
                opts.DropShadow = true;
                opts.ShadowOpacity = 0.26;
                opts.ShadowBlurPx = 10.0;
                opts.ShadowOffsetX = 0;
                opts.ShadowOffsetY = 5;
                break;
            case ImageBlendPreset.WatercolorBleed:
                opts.RoughEdgeStyle = ImageRoughEdgeStyle.Watercolor;
                opts.RoughEdgeAmplitudePx = 16.0;
                opts.RoughEdgeFrequency = 3.0;
                opts.FadeDirection = ImageEdgeFadeDirection.AllEdges;
                opts.FadeDepth = 0.16;
                opts.FadeSoftness = 1.5;
                opts.SoftEdgePx = 10.0;
                opts.SoftFocusBlurPx = 3.0;
                opts.SoftFocusEdgeOnly = true;
                break;
            case ImageBlendPreset.DreamySoft:
                opts.FadeDirection = ImageEdgeFadeDirection.RadialVignette;
                opts.FadeDepth = 0.32;
                opts.FadeSoftness = 1.6;
                opts.SoftEdgePx = 12.0;
                opts.SoftFocusBlurPx = 4.0;
                opts.SoftFocusEdgeOnly = false;
                opts.Opacity = 0.96;
                break;
            case ImageBlendPreset.CircleBadge:
                opts.ShapeMask = ImageShapeMask.Circle;
                opts.SoftEdgePx = 1.5;
                opts.DropShadow = true;
                opts.ShadowOpacity = 0.24;
                opts.ShadowBlurPx = 8.0;
                opts.ShadowOffsetX = 0;
                opts.ShadowOffsetY = 4;
                break;
            case ImageBlendPreset.RoundedCard:
                opts.ShapeMask = ImageShapeMask.RoundedRectangle;
                opts.CornerRadiusRatio = 0.10;
                opts.SoftEdgePx = 1.5;
                opts.DropShadow = true;
                opts.ShadowOpacity = 0.22;
                opts.ShadowBlurPx = 10.0;
                opts.ShadowOffsetX = 0;
                opts.ShadowOffsetY = 5;
                break;
            case ImageBlendPreset.PageBlend:
                opts.FadeDirection = ImageEdgeFadeDirection.AllEdges;
                opts.FadeDepth = 0.24;
                opts.FadeSoftness = 1.4;
                opts.SoftEdgePx = 16.0;
                break;
        }

        if (!string.IsNullOrWhiteSpace(blendBackgroundHex))
        {
            opts.BlendBackgroundHex = blendBackgroundHex;
        }

        opts._overrideMask = 0;
        opts._suppressTracking = false;
        return opts;
    }

    /// <summary>
    /// Validates all enum values, numeric bounds, and hex color strings.
    /// </summary>
    /// <param name="violation">Receives a descriptive message when validation fails; otherwise <see langword="null"/>.</param>
    public bool IsValid(out string? violation)
    {
        if (!Enum.IsDefined(Preset)) { violation = $"Unsupported preset '{Preset}'."; return false; }
        if (!Enum.IsDefined(FadeDirection)) { violation = $"Unsupported fade direction '{FadeDirection}'."; return false; }
        if (!Enum.IsDefined(RoughEdgeStyle)) { violation = $"Unsupported rough edge style '{RoughEdgeStyle}'."; return false; }
        if (!Enum.IsDefined(ShapeMask)) { violation = $"Unsupported shape mask '{ShapeMask}'."; return false; }
        if (!Enum.IsDefined(GradientOverlayStyle)) { violation = $"Unsupported gradient overlay style '{GradientOverlayStyle}'."; return false; }
        if (!Enum.IsDefined(ColorTonePreset)) { violation = $"Unsupported color tone preset '{ColorTonePreset}'."; return false; }

        if (!IsInRange(FadeDepth, 0.0, 1.0)) { violation = "FadeDepth must be between 0 and 1."; return false; }
        if (!IsInRange(FadeSoftness, 0.5, 3.0)) { violation = "FadeSoftness must be between 0.5 and 3.0."; return false; }
        if (!IsInRange(SoftEdgePx, 0.0, 120.0)) { violation = "SoftEdgePx must be between 0 and 120."; return false; }
        if (!IsInRange(SoftFocusBlurPx, 0.0, 40.0)) { violation = "SoftFocusBlurPx must be between 0 and 40."; return false; }
        if (!IsInRange(RoughEdgeAmplitudePx, 0.0, 80.0)) { violation = "RoughEdgeAmplitudePx must be between 0 and 80."; return false; }
        if (!IsInRange(RoughEdgeFrequency, 0.5, 12.0)) { violation = "RoughEdgeFrequency must be between 0.5 and 12.0."; return false; }
        if (!IsInRange(CornerRadiusRatio, 0.0, 0.5)) { violation = "CornerRadiusRatio must be between 0 and 0.5."; return false; }
        if (!IsInRange(Opacity, 0.0, 1.0)) { violation = "Opacity must be between 0 and 1."; return false; }
        if (!IsInRange(TintStrength, 0.0, 1.0)) { violation = "TintStrength must be between 0 and 1."; return false; }
        if (!IsInRange(ShadowOpacity, 0.0, 1.0)) { violation = "ShadowOpacity must be between 0 and 1."; return false; }
        if (!IsInRange(ShadowBlurPx, 0.0, 48.0)) { violation = "ShadowBlurPx must be between 0 and 48."; return false; }
        if (ShadowOffsetX is < -144 or > 144) { violation = "ShadowOffsetX must be between -144 and 144."; return false; }
        if (ShadowOffsetY is < -144 or > 144) { violation = "ShadowOffsetY must be between -144 and 144."; return false; }
        if (!IsInRange(GlowRadiusPt, 0.0, 36.0)) { violation = "GlowRadiusPt must be between 0 and 36."; return false; }
        if (!IsInRange(GradientAngleDegrees, -360.0, 360.0)) { violation = "GradientAngleDegrees must be between -360 and 360."; return false; }
        if (!IsInRange(GradientOpacity, 0.0, 1.0)) { violation = "GradientOpacity must be between 0 and 1."; return false; }
        if (!IsInRange(Brightness, -100.0, 100.0)) { violation = "Brightness must be between -100 and 100."; return false; }
        if (!IsInRange(Contrast, -100.0, 100.0)) { violation = "Contrast must be between -100 and 100."; return false; }
        if (!IsInRange(Saturation, -100.0, 100.0)) { violation = "Saturation must be between -100 and 100."; return false; }

        if (!IsValidOptionalHex(TintColorHex, out string? hexErr)) { violation = $"TintColorHex: {hexErr}"; return false; }
        if (!IsValidOptionalHex(BlendBackgroundHex, out hexErr)) { violation = $"BlendBackgroundHex: {hexErr}"; return false; }
        if (!IsValidOptionalHex(GlowColorHex, out hexErr)) { violation = $"GlowColorHex: {hexErr}"; return false; }
        if (!IsValidOptionalHex(GradientStartColorHex, out hexErr)) { violation = $"GradientStartColorHex: {hexErr}"; return false; }
        if (!IsValidOptionalHex(GradientEndColorHex, out hexErr)) { violation = $"GradientEndColorHex: {hexErr}"; return false; }

        violation = null;
        return true;
    }

    /// <summary>
    /// Expands <see cref="Preset"/> defaults while preserving any explicit property overrides set on this instance.
    /// </summary>
    public ImageEffectOptions ResolveEffective()
    {
        if (!IsValid(out string? violation))
        {
            throw new ArgumentException(violation, nameof(Preset));
        }

        ImageEffectOptions resolved = Preset == ImageBlendPreset.None
            ? new ImageEffectOptions { _suppressTracking = true }
            : FromPreset(Preset, BlendBackgroundHex);

        resolved._suppressTracking = true;
        if (Preset == ImageBlendPreset.None || HasBit(BitFadeDirection)) resolved.FadeDirection = FadeDirection;
        if (Preset == ImageBlendPreset.None || HasBit(BitFadeDepth)) resolved.FadeDepth = FadeDepth;
        if (Preset == ImageBlendPreset.None || HasBit(BitFadeSoftness)) resolved.FadeSoftness = FadeSoftness;
        if (Preset == ImageBlendPreset.None || HasBit(BitSoftEdgePx)) resolved.SoftEdgePx = SoftEdgePx;
        if (Preset == ImageBlendPreset.None || HasBit(BitSoftFocusBlurPx)) resolved.SoftFocusBlurPx = SoftFocusBlurPx;
        if (Preset == ImageBlendPreset.None || HasBit(BitSoftFocusEdgeOnly)) resolved.SoftFocusEdgeOnly = SoftFocusEdgeOnly;
        if (Preset == ImageBlendPreset.None || HasBit(BitRoughEdgeStyle)) resolved.RoughEdgeStyle = RoughEdgeStyle;
        if (Preset == ImageBlendPreset.None || HasBit(BitRoughEdgeAmplitudePx)) resolved.RoughEdgeAmplitudePx = RoughEdgeAmplitudePx;
        if (Preset == ImageBlendPreset.None || HasBit(BitRoughEdgeFrequency)) resolved.RoughEdgeFrequency = RoughEdgeFrequency;
        if (Preset == ImageBlendPreset.None || HasBit(BitNoiseSeed)) resolved.NoiseSeed = NoiseSeed;
        if (Preset == ImageBlendPreset.None || HasBit(BitShapeMask)) resolved.ShapeMask = ShapeMask;
        if (Preset == ImageBlendPreset.None || HasBit(BitCornerRadiusRatio)) resolved.CornerRadiusRatio = CornerRadiusRatio;
        if (Preset == ImageBlendPreset.None || HasBit(BitOpacity)) resolved.Opacity = Opacity;
        if (Preset == ImageBlendPreset.None || HasBit(BitTintColorHex)) resolved.TintColorHex = TintColorHex;
        if (Preset == ImageBlendPreset.None || HasBit(BitTintStrength)) resolved.TintStrength = TintStrength;
        if (Preset == ImageBlendPreset.None || HasBit(BitBlendBackgroundHex)) resolved.BlendBackgroundHex = BlendBackgroundHex;
        if (Preset == ImageBlendPreset.None || HasBit(BitDropShadow)) resolved.DropShadow = DropShadow;
        if (Preset == ImageBlendPreset.None || HasBit(BitShadowOpacity)) resolved.ShadowOpacity = ShadowOpacity;
        if (Preset == ImageBlendPreset.None || HasBit(BitShadowBlurPx)) resolved.ShadowBlurPx = ShadowBlurPx;
        if (Preset == ImageBlendPreset.None || HasBit(BitShadowOffsetX)) resolved.ShadowOffsetX = ShadowOffsetX;
        if (Preset == ImageBlendPreset.None || HasBit(BitShadowOffsetY)) resolved.ShadowOffsetY = ShadowOffsetY;
        if (Preset == ImageBlendPreset.None || HasBit(BitGlowColorHex)) resolved.GlowColorHex = GlowColorHex;
        if (Preset == ImageBlendPreset.None || HasBit(BitGlowRadiusPt)) resolved.GlowRadiusPt = GlowRadiusPt;
        if (Preset == ImageBlendPreset.None || HasBit(BitGradientOverlayStyle)) resolved.GradientOverlayStyle = GradientOverlayStyle;
        if (Preset == ImageBlendPreset.None || HasBit(BitGradientStartColorHex)) resolved.GradientStartColorHex = GradientStartColorHex;
        if (Preset == ImageBlendPreset.None || HasBit(BitGradientEndColorHex)) resolved.GradientEndColorHex = GradientEndColorHex;
        if (Preset == ImageBlendPreset.None || HasBit(BitGradientAngleDegrees)) resolved.GradientAngleDegrees = GradientAngleDegrees;
        if (Preset == ImageBlendPreset.None || HasBit(BitGradientOpacity)) resolved.GradientOpacity = GradientOpacity;
        if (Preset == ImageBlendPreset.None || HasBit(BitColorTonePreset)) resolved.ColorTonePreset = ColorTonePreset;
        if (Preset == ImageBlendPreset.None || HasBit(BitBrightness)) resolved.Brightness = Brightness;
        if (Preset == ImageBlendPreset.None || HasBit(BitContrast)) resolved.Contrast = Contrast;
        if (Preset == ImageBlendPreset.None || HasBit(BitSaturation)) resolved.Saturation = Saturation;

        if (resolved.GradientOverlayStyle != ImageGradientOverlayStyle.None && resolved.GradientOpacity <= 0.0 && !HasBit(BitGradientOpacity))
        {
            resolved.GradientOpacity = 0.35;
        }

        if (resolved.CornerRadiusRatio > 0.0 && resolved.ShapeMask == ImageShapeMask.None)
        {
            resolved.ShapeMask = ImageShapeMask.RoundedRectangle;
        }

        if (resolved.FadeDirection != ImageEdgeFadeDirection.None && resolved.FadeDepth <= 0.0)
        {
            resolved.FadeDepth = 0.35;
        }

        if (resolved.RoughEdgeStyle != ImageRoughEdgeStyle.None && resolved.RoughEdgeAmplitudePx <= 0.0)
        {
            resolved.RoughEdgeAmplitudePx = 12.0;
        }

        resolved._overrideMask = 0;
        resolved._suppressTracking = false;
        return resolved;
    }

    internal ImageEffectOptions WithFallbackBlendBackground(string? fallbackHex)
    {
        if (!string.IsNullOrWhiteSpace(BlendBackgroundHex) || string.IsNullOrWhiteSpace(fallbackHex))
        {
            return this;
        }

        ImageEffectOptions copy = ResolveEffective();
        if (string.IsNullOrWhiteSpace(copy.BlendBackgroundHex))
        {
            copy._suppressTracking = true;
            copy.BlendBackgroundHex = fallbackHex;
            copy._suppressTracking = false;
        }

        return copy;
    }

    private void MarkSet(ulong bit)
    {
        if (!_suppressTracking)
        {
            _overrideMask |= bit;
        }
    }

    private bool HasBit(ulong bit) => (_overrideMask & bit) != 0;

    private static bool IsInRange(double value, double min, double max) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value >= min && value <= max;

    private static bool IsValidOptionalHex(string? hex, out string? error)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            error = null;
            return true;
        }

        if (Morion.Graphics.Color.TryParseHex(hex, out _))
        {
            error = null;
            return true;
        }

        error = $"Invalid hex color '{hex}'.";
        return false;
    }
}
