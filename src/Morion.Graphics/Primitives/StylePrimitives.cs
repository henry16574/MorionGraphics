using Morion.Graphics.Typography;

namespace Morion.Graphics;

public readonly record struct GradientStop(float Offset, Color Color);

public enum BrushKind : byte
{
    None = 0,
    Solid = 1,
    LinearGradient = 2,
    RadialGradient = 3
}

/// <summary>零配置的畫筆值型別（支援純色或線性／徑向漸層描述）。</summary>
public readonly record struct Brush(
    BrushKind Kind,
    Color SolidColor,
    float GradientAngleDegrees = 0f,
    PointF RadialCenterOffset = default,
    float RadialRadius = 0.7f)
{
    public static Brush Empty => new(BrushKind.None, Color.Transparent);
    public static Brush Solid(Color color) => new(BrushKind.Solid, color);
}

public enum StrokeCap : byte
{
    Butt = 0,
    Round = 1,
    Square = 2
}

public enum StrokeJoin : byte
{
    Miter = 0,
    Round = 1,
    Bevel = 2
}

public readonly record struct Stroke(
    Color Color,
    float Width = 1f,
    StrokeCap Cap = StrokeCap.Butt,
    StrokeJoin Join = StrokeJoin.Miter,
    bool IsDashed = false,
    float DashLength = 4f,
    float GapLength = 4f,
    float MiterLimit = 4f,
    float DashPhase = 0f,
    float[]? DashPattern = null);

public readonly record struct Shadow(
    float OffsetX,
    float OffsetY,
    float BlurRadius,
    Color Color,
    float Spread = 0f);

public enum TextAlign : byte
{
    Left = 0,
    Center = 1,
    Right = 2,
    Justify = 3
}

public readonly record struct TextStyle(
    string FontFamily,
    float Size,
    Color Color,
    int Weight = 400,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    TextAlign Align = TextAlign.Left,
    TextDirection Direction = TextDirection.Auto,
    bool WordWrap = false,
    bool Ellipsis = false,
    float LineHeight = 1.3f,
    float LetterSpacing = 0f,
    OpenTypeFeatures Features = OpenTypeFeatures.None,
    Color ShadowColor = default,
    float ShadowOffsetX = 0f,
    float ShadowOffsetY = 1f,
    Color OutlineColor = default,
    float OutlineWidth = 0f)
{
    public static TextStyle Default => new("Segoe UI", 14f, Color.White);
}

public readonly record struct GlassStyle(
    Color TintTop,
    Color TintBottom,
    Color BorderOuter,
    Color BorderInner,
    float BlurRadius = 12f,
    float GlossIntensity = 0.5f,
    float GlossSplit = 0.48f)
{
    public static GlassStyle VistaDefault => new(
        Color.Rgba(34, 58, 92, 185),
        Color.Rgba(16, 30, 52, 205),
        Color.Rgba(190, 224, 255, 195),
        Color.Rgba(255, 255, 255, 85),
        BlurRadius: 14f,
        GlossIntensity: 0.65f,
        GlossSplit: 0.48f);

    public static GlassStyle FluentAcrylic => new(
        Color.Rgba(40, 44, 52, 205),
        Color.Rgba(30, 34, 42, 220),
        Color.Rgba(255, 255, 255, 48),
        Color.Rgba(255, 255, 255, 20),
        BlurRadius: 16f,
        GlossIntensity: 0f,
        GlossSplit: 0.5f);
}

public enum BoxBorderStyle : byte
{
    None = 0,
    Single = 1,
    Dashed = 2,
    Dotted = 3,
    Double = 4
}

public readonly record struct BoxBorderEdge(
    BoxBorderStyle Style,
    float WidthPt,
    Color Color)
{
    public bool HasVisibleBorder => Style != BoxBorderStyle.None && WidthPt > 0f && Color.A > 0;
}

public readonly record struct BoxBorders(
    BoxBorderEdge Top,
    BoxBorderEdge Right,
    BoxBorderEdge Bottom,
    BoxBorderEdge Left)
{
    public static BoxBorders None => default;

    public static BoxBorders Uniform(BoxBorderStyle style, float widthPt, Color color)
    {
        var edge = new BoxBorderEdge(style, widthPt, color);
        return new(edge, edge, edge, edge);
    }

    public bool HasAnyBorder =>
        Top.HasVisibleBorder || Right.HasVisibleBorder || Bottom.HasVisibleBorder || Left.HasVisibleBorder;
}
