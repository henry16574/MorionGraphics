using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics;

public enum ClipOperation : byte
{
    Intersect = 0,
    Difference = 1
}

public enum VertexMode : byte
{
    Triangles = 0,
    TriangleStrip = 1,
    TriangleFan = 2
}

public enum PointMode : byte
{
    Points = 0,
    Lines = 1,
    Polygon = 2
}

/// <summary>9-patch / N×M 格線縮放描述（對應 Skia <c>SKLattice</c>）。</summary>
public readonly record struct ImageLattice(int[] XDivs, int[] YDivs);

/// <summary>精靈圖集單一元素變換與著色（對應 Skia <c>DrawAtlas</c>）。</summary>
public readonly record struct AtlasSprite(RectF SourceRect, Transform2D Transform, Color Tint);

/// <summary>完整繪圖畫筆樣式（對標 Skia <c>SKPaint</c>）：支援著色器、混合模式、色彩/影像/遮罩濾鏡、路徑特效與線性色彩混合。</summary>
public sealed class Paint
{
    public Color Color { get; set; } = Color.Black;
    public ColorF? ColorF { get; set; }
    public Shader? Shader { get; set; }
    public BlendMode BlendMode { get; set; } = BlendMode.SrcOver;
    public IBlender? Blender { get; set; }
    public ColorFilter? ColorFilter { get; set; }
    public ImageFilter? ImageFilter { get; set; }
    public MaskFilter? MaskFilter { get; set; }
    public PathEffect? PathEffect { get; set; }
    public bool IsStroke { get; set; }
    public float StrokeWidth { get; set; } = 1f;
    public StrokeCap StrokeCap { get; set; } = StrokeCap.Butt;
    public StrokeJoin StrokeJoin { get; set; } = StrokeJoin.Miter;
    public float MiterLimit { get; set; } = 4f;
    public bool Antialias { get; set; } = true;
    public ColorSpace? ColorSpace { get; set; }

    public Paint Clone()
    {
        var copy = new Paint();
        copy.CopyFrom(this);
        return copy;
    }

    /// <summary>將另一支畫筆的所有屬性原地複製至此實例，供跨幀指令緩衝區重用快照槽位。</summary>
    internal void CopyFrom(Paint source)
    {
        Color = source.Color;
        ColorF = source.ColorF;
        Shader = source.Shader;
        BlendMode = source.BlendMode;
        Blender = source.Blender;
        ColorFilter = source.ColorFilter;
        ImageFilter = source.ImageFilter;
        MaskFilter = source.MaskFilter;
        PathEffect = source.PathEffect;
        IsStroke = source.IsStroke;
        StrokeWidth = source.StrokeWidth;
        StrokeCap = source.StrokeCap;
        StrokeJoin = source.StrokeJoin;
        MiterLimit = source.MiterLimit;
        Antialias = source.Antialias;
        ColorSpace = source.ColorSpace;
    }

    /// <summary>釋放畫筆所持有之參考型別屬性，避免跨幀重用槽位時釘住大型資源物件。</summary>
    internal void ClearReferences()
    {
        Shader = null;
        Blender = null;
        ColorFilter = null;
        ImageFilter = null;
        MaskFilter = null;
        PathEffect = null;
        ColorSpace = null;
    }

    public Stroke ToStroke() => new(Color, StrokeWidth, StrokeCap, StrokeJoin, MiterLimit: MiterLimit);
}

/// <summary>圖層遮罩取樣通道。</summary>
public enum LayerMaskChannel : byte
{
    Alpha = 0,
    Luminance = 1
}

/// <summary>離屏圖層合成樣式（對標 Skia <c>SKCanvas.SaveLayer</c> 參數，支援 BackdropFilter 背景濾鏡、像素遮罩與剪裁遮罩）。</summary>
public sealed class LayerPaint
{
    public float Opacity { get; set; } = 1f;
    public BlendMode BlendMode { get; set; } = BlendMode.SrcOver;
    public IBlender? Blender { get; set; }
    public ColorFilter? ColorFilter { get; set; }
    public ImageFilter? ImageFilter { get; set; }
    public ImageFilter? BackdropFilter { get; set; }
    public RgbaImage? Mask { get; set; }
    public LayerMaskChannel MaskChannel { get; set; } = LayerMaskChannel.Alpha;
    public bool InvertMask { get; set; }
    public RectF? MaskBounds { get; set; }
    public bool ClipToDestinationAlpha { get; set; }
}
