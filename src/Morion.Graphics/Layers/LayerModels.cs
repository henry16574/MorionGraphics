using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Layers;

/// <summary>非破壞圖層類型。</summary>
public enum LayerKind : byte
{
    Raster = 0,
    Vector = 1,
    Text = 2,
    Fill = 3,
    Adjustment = 4,
    Group = 5
}

/// <summary>圖層群組混合語意。</summary>
public enum GroupBlendMode : byte
{
    /// <summary>穿透模式：子圖層直接與群組下方畫面逐層混合（支援群組透明度與遮罩）。</summary>
    PassThrough = 0,
    /// <summary>隔離模式：先於獨立離屏緩衝合成所有子圖層，再套用群組混合模式與不透明度。</summary>
    Isolated = 1
}

/// <summary>圖層遮罩取樣來源。</summary>
public enum LayerMaskMode : byte
{
    Alpha = 0,
    Luminance = 1
}

/// <summary>圖層描邊位置。</summary>
public enum LayerStrokePosition : byte
{
    Outside = 0,
    Inside = 1,
    Center = 2
}

/// <summary>調整畫布尺寸時的錨點位置。</summary>
public enum CanvasAnchor : byte
{
    TopLeft = 0,
    TopCenter = 1,
    TopRight = 2,
    MiddleLeft = 3,
    Center = 4,
    MiddleRight = 5,
    BottomLeft = 6,
    BottomCenter = 7,
    BottomRight = 8
}

/// <summary>非破壞調整圖層演算類型。</summary>
public enum LayerAdjustmentKind : byte
{
    BrightnessContrast = 0,
    Exposure = 1,
    HueSaturationLightness = 2,
    Levels = 3,
    Invert = 4,
    Posterize = 5,
    Threshold = 6,
    ColorBalance = 7,
    CustomColorFilter = 8,
    CustomImageFilter = 9,
    AutoWhiteBalance = 10
}

/// <summary>線性漸層填滿描述（供 <see cref="FillLayer"/> 可序列化漸層填滿使用）。</summary>
public sealed record FillGradientSpec(float AngleDegrees, GradientStop[] Stops)
{
    public FillGradientSpec DeepCopy() => new(AngleDegrees, Stops is { Length: > 0 } ? [.. Stops] : []);
}

/// <summary>圖層遮罩：同時支援點陣遮罩、向量路徑遮罩、反轉、羽化、密度與偏移。</summary>
public sealed class LayerMask
{
    public RgbaImage? RasterMask { get; set; }
    public VectorPath? VectorMask { get; set; }
    public LayerMaskMode Mode { get; set; } = LayerMaskMode.Alpha;
    public bool Inverted { get; set; }
    public bool Enabled { get; set; } = true;
    public float FeatherRadius { get; set; }
    public float Density { get; set; } = 1f;
    public PointI Offset { get; set; }

    public LayerMask Clone() => new()
    {
        RasterMask = RasterMask is null ? null : new RgbaImage(RasterMask.Width, RasterMask.Height, (byte[])RasterMask.RgbaPixels.Clone(), RasterMask.HasNonOpaqueAlpha),
        VectorMask = VectorMask?.Clone(),
        Mode = Mode,
        Inverted = Inverted,
        Enabled = Enabled,
        FeatherRadius = FeatherRadius,
        Density = Density,
        Offset = Offset
    };
}

/// <summary>圖層外陰影樣式。</summary>
public sealed record LayerDropShadowEffect(
    float OffsetX = 4f,
    float OffsetY = 4f,
    float BlurRadius = 6f,
    float Spread = 0f,
    Color? Color = null,
    bool Enabled = true)
{
    public Color EffectiveColor => Color ?? Morion.Graphics.Color.Rgba(0, 0, 0, 140);
}

/// <summary>圖層發光樣式（可用於外發光或內發光）。</summary>
public sealed record LayerGlowEffect(
    float Radius = 6f,
    float Intensity = 0.8f,
    Color? Color = null,
    bool Enabled = true)
{
    public Color EffectiveColor => Color ?? Morion.Graphics.Color.Rgba(56, 189, 248, 220);
}

/// <summary>圖層描邊樣式。</summary>
public sealed record LayerStrokeEffect(
    float Width = 2f,
    Color? Color = null,
    LayerStrokePosition Position = LayerStrokePosition.Outside,
    bool Enabled = true)
{
    public Color EffectiveColor => Color ?? Morion.Graphics.Color.White;
}

/// <summary>圖層色彩覆蓋樣式。</summary>
public sealed record LayerColorOverlayEffect(
    Color Color,
    float Opacity = 1f,
    BlendMode BlendMode = BlendMode.SrcOver,
    bool Enabled = true);

/// <summary>圖層樣式集合（支援外陰影、外發光、內發光、描邊與色彩覆蓋）。</summary>
public sealed class LayerEffects
{
    public bool Enabled { get; set; } = true;
    public LayerDropShadowEffect? DropShadow { get; set; }
    public LayerGlowEffect? OuterGlow { get; set; }
    public LayerGlowEffect? InnerGlow { get; set; }
    public LayerStrokeEffect? Stroke { get; set; }
    public LayerColorOverlayEffect? ColorOverlay { get; set; }

    public bool HasAnyActiveEffect =>
        Enabled &&
        ((DropShadow is { Enabled: true }) ||
         (OuterGlow is { Enabled: true, Radius: > 0f, Intensity: > 0f }) ||
         (InnerGlow is { Enabled: true, Radius: > 0f, Intensity: > 0f }) ||
         (Stroke is { Enabled: true, Width: > 0f }) ||
         (ColorOverlay is { Enabled: true, Opacity: > 0f }));

    public LayerEffects Clone() => new()
    {
        Enabled = Enabled,
        DropShadow = DropShadow is null ? null : DropShadow with { },
        OuterGlow = OuterGlow is null ? null : OuterGlow with { },
        InnerGlow = InnerGlow is null ? null : InnerGlow with { },
        Stroke = Stroke is null ? null : Stroke with { },
        ColorOverlay = ColorOverlay is null ? null : ColorOverlay with { }
    };
}

/// <summary>非破壞調整圖層強型別參數。</summary>
public sealed class LayerAdjustment
{
    public LayerAdjustmentKind Kind { get; set; }
    public float ParamA { get; set; }
    public float ParamB { get; set; }
    public float ParamC { get; set; }
    public float ParamD { get; set; } = 1f;
    public float ParamE { get; set; } = 1f;
    public float ParamF { get; set; }
    public float ParamG { get; set; }
    public float ParamH { get; set; }
    public float ParamI { get; set; }
    public ColorFilter? ColorFilter { get; set; }
    public ImageFilter? ImageFilter { get; set; }

    public static LayerAdjustment CreateBrightnessContrast(float brightness, float contrast) =>
        new() { Kind = LayerAdjustmentKind.BrightnessContrast, ParamA = brightness, ParamB = contrast };

    public static LayerAdjustment CreateExposure(float ev) =>
        new() { Kind = LayerAdjustmentKind.Exposure, ParamA = ev };

    public static LayerAdjustment CreateHsl(float hueDegrees, float saturationDelta, float lightnessDelta) =>
        new() { Kind = LayerAdjustmentKind.HueSaturationLightness, ParamA = hueDegrees, ParamB = saturationDelta, ParamC = lightnessDelta };

    public static LayerAdjustment CreateLevels(
        float inputBlack = 0f, float gamma = 1f, float inputWhite = 1f,
        float outputBlack = 0f, float outputWhite = 1f) =>
        new()
        {
            Kind = LayerAdjustmentKind.Levels,
            ParamA = inputBlack,
            ParamB = Math.Max(0.05f, gamma),
            ParamC = inputWhite,
            ParamD = outputBlack,
            ParamE = outputWhite
        };

    public static LayerAdjustment CreateInvert() => new() { Kind = LayerAdjustmentKind.Invert };

    public static LayerAdjustment CreatePosterize(int levels) =>
        new() { Kind = LayerAdjustmentKind.Posterize, ParamA = Math.Clamp(levels, 2, 255) };

    public static LayerAdjustment CreateThreshold(float threshold01 = 0.5f) =>
        new() { Kind = LayerAdjustmentKind.Threshold, ParamA = Math.Clamp(threshold01, 0f, 1f) };

    public static LayerAdjustment CreateColorBalance(
        float shadowR = 0f, float shadowG = 0f, float shadowB = 0f,
        float midR = 0f, float midG = 0f, float midB = 0f,
        float highR = 0f, float highG = 0f, float highB = 0f) =>
        new()
        {
            Kind = LayerAdjustmentKind.ColorBalance,
            ParamA = shadowR, ParamB = shadowG, ParamC = shadowB,
            ParamD = midR, ParamE = midG, ParamF = midB,
            ParamG = highR, ParamH = highG, ParamI = highB
        };

    public static LayerAdjustment CreateColorFilter(ColorFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new() { Kind = LayerAdjustmentKind.CustomColorFilter, ColorFilter = filter };
    }

    public static LayerAdjustment CreateImageFilter(ImageFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new() { Kind = LayerAdjustmentKind.CustomImageFilter, ImageFilter = filter };
    }

    public static LayerAdjustment CreateAutoWhiteBalance(
        Effects.AutoWhiteBalanceMode mode = Effects.AutoWhiteBalanceMode.Simple,
        float parameter = 1f) =>
        new()
        {
            Kind = LayerAdjustmentKind.AutoWhiteBalance,
            ParamA = (float)(int)mode,
            ParamB = parameter
        };

    public LayerAdjustment Clone() => new()
    {
        Kind = Kind,
        ParamA = ParamA, ParamB = ParamB, ParamC = ParamC,
        ParamD = ParamD, ParamE = ParamE, ParamF = ParamF,
        ParamG = ParamG, ParamH = ParamH, ParamI = ParamI,
        ColorFilter = ColorFilter,
        ImageFilter = ImageFilter
    };
}

/// <summary>選區遮罩（8-bit 覆蓋率 0..255），供點陣繪製、橡皮擦、填色與調整限定區域使用。</summary>
public sealed class SelectionMask
{
    public SelectionMask(int width, int height, byte[]? coverage = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        Width = width;
        Height = height;
        int len = checked(width * height);
        if (coverage is null)
        {
            Coverage = new byte[len];
        }
        else
        {
            if (coverage.Length < len)
                throw new ArgumentException($"Selection coverage length ({coverage.Length}) is smaller than {len}.", nameof(coverage));
            Coverage = coverage.Length == len ? coverage : coverage.AsSpan(0, len).ToArray();
        }
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Coverage { get; }

    public bool IsEmpty
    {
        get
        {
            for (int i = 0; i < Coverage.Length; i++)
                if (Coverage[i] != 0) return false;
            return true;
        }
    }

    public static SelectionMask SelectAll(int width, int height)
    {
        var mask = new SelectionMask(width, height);
        Array.Fill(mask.Coverage, (byte)255);
        return mask;
    }

    public static SelectionMask FromRect(int width, int height, RectI rect)
    {
        var mask = new SelectionMask(width, height);
        RectI clipped = rect.Intersect(new RectI(0, 0, width, height));
        for (int y = clipped.Top; y < clipped.Bottom; y++)
            mask.Coverage.AsSpan((y * width) + clipped.Left, clipped.Width).Fill(255);
        return mask;
    }

    public static SelectionMask FromEllipse(int width, int height, RectF bounds, bool antialias = true)
    {
        var path = new VectorPath();
        path.AddOval(bounds);
        return FromPath(width, height, path, antialias);
    }

    public static SelectionMask FromPath(int width, int height, VectorPath path, bool antialias = true)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            canvas.DrawPath(path, new Paint { Color = Color.White, Antialias = antialias });
        });
        RgbaImage img = surface.Snapshot();
        var cov = new byte[width * height];
        for (int i = 0; i < cov.Length; i++) cov[i] = img.RgbaPixels[(i * 4) + 3];
        return new SelectionMask(width, height, cov);
    }

    public void Invert()
    {
        for (int i = 0; i < Coverage.Length; i++) Coverage[i] = (byte)(255 - Coverage[i]);
    }

    public void Clear() => Array.Clear(Coverage);

    public void Feather(float radius)
    {
        if (radius <= 0f) return;
        byte[] rgba = new byte[Width * Height * 4];
        for (int i = 0; i < Coverage.Length; i++) rgba[(i * 4) + 3] = Coverage[i];
        RgbaImage blurred = ImageFilter.CreateBlur(radius, radius).Process(new RgbaImage(Width, Height, rgba, true));
        for (int i = 0; i < Coverage.Length; i++) Coverage[i] = blurred.RgbaPixels[(i * 4) + 3];
    }

    public void Expand(int px)
    {
        if (px <= 0) return;
        Morphology(px, dilate: true);
    }

    public void Contract(int px)
    {
        if (px <= 0) return;
        Morphology(px, dilate: false);
    }

    public void Combine(SelectionMask other, RegionOp op)
    {
        ArgumentNullException.ThrowIfNull(other);
        int w = Math.Min(Width, other.Width);
        int h = Math.Min(Height, other.Height);
        for (int y = 0; y < h; y++)
        {
            int dstRow = y * Width;
            int srcRow = y * other.Width;
            for (int x = 0; x < w; x++)
            {
                int a = Coverage[dstRow + x];
                int b = other.Coverage[srcRow + x];
                Coverage[dstRow + x] = (byte)(op switch
                {
                    RegionOp.Union => Math.Max(a, b),
                    RegionOp.Intersect => (a * b + 127) / 255,
                    RegionOp.Difference => (a * (255 - b) + 127) / 255,
                    RegionOp.ReverseDifference => ((255 - a) * b + 127) / 255,
                    RegionOp.Xor => Math.Abs(a - b),
                    RegionOp.Replace => b,
                    _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported RegionOp.")
                });
            }
        }
        bool clearOutside = op is RegionOp.Intersect or RegionOp.ReverseDifference or RegionOp.Replace;
        if (clearOutside && (w < Width || h < Height))
        {
            for (int y = 0; y < Height; y++)
            {
                int dstRow = y * Width;
                if (y >= h)
                {
                    Array.Clear(Coverage, dstRow, Width);
                }
                else if (w < Width)
                {
                    Array.Clear(Coverage, dstRow + w, Width - w);
                }
            }
        }
    }

    public SelectionMask Clone() => new(Width, Height, (byte[])Coverage.Clone());

    private void Morphology(int radius, bool dilate)
    {
        byte[] src = (byte[])Coverage.Clone();
        for (int y = 0; y < Height; y++)
        {
            int y0 = Math.Max(0, y - radius);
            int y1 = Math.Min(Height - 1, y + radius);
            for (int x = 0; x < Width; x++)
            {
                int x0 = Math.Max(0, x - radius);
                int x1 = Math.Min(Width - 1, x + radius);
                byte best = dilate ? (byte)0 : (byte)255;
                for (int ky = y0; ky <= y1; ky++)
                {
                    int row = ky * Width;
                    for (int kx = x0; kx <= x1; kx++)
                    {
                        byte v = src[row + kx];
                        if (dilate) { if (v > best) best = v; }
                        else { if (v < best) best = v; }
                    }
                }
                Coverage[(y * Width) + x] = best;
            }
        }
    }
}
