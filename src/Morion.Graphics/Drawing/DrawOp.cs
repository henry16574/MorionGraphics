namespace Morion.Graphics.Drawing;

public enum DrawOpKind : byte
{
    Clear = 0,
    PushClip = 1,
    PopClip = 2,
    PushTransform = 3,
    PopTransform = 4,
    PushOpacity = 5,
    PopOpacity = 6,
    FillRect = 7,
    StrokeRect = 8,
    FillRoundRect = 9,
    StrokeRoundRect = 10,
    FillEllipse = 11,
    StrokeEllipse = 12,
    DrawLine = 13,
    DrawPolyline = 14,
    FillPolygon = 15,
    FillLinearGradient = 16,
    FillRadialGradient = 17,
    DrawSvgPath = 18,
    FillGlass = 19,
    DrawImage = 20,
    DrawText = 21,
    DrawQrCode = 22,
    SaveLayer = 23,
    RestoreLayer = 24,
    PushClipRoundRect = 25,
    PushClipPath = 26,
    PushClipRegion = 27,
    PushPerspectiveMatrix = 28,
    DrawPath = 29,
    DrawRoundRect = 30,
    DrawDRRect = 31,
    DrawArc = 32,
    DrawPoints = 33,
    DrawVertices = 34,
    DrawPatch = 35,
    DrawAtlas = 36,
    DrawImageLattice = 37,
    DrawRegion = 38,
    DrawImageSampling = 39,
    DrawTextBlob = 40
}

/// <summary>緊湊的值型別繪圖指令，儲存於可重用 <see cref="CommandBuffer"/> 中，實現穩態零 GC。</summary>
public readonly struct DrawOp
{
    public DrawOpKind Kind { get; init; }
    public RectF Bounds { get; init; }
    public RectF SecondaryBounds { get; init; }
    public Transform2D Transform { get; init; }
    public Color Color { get; init; }
    public Color SecondaryColor { get; init; }
    public Color BorderOuter { get; init; }
    public Color BorderInner { get; init; }
    public Color ShadowColor { get; init; }
    public float CornerRadius { get; init; }
    public float StrokeWidth { get; init; }
    public float ScalarA { get; init; }
    public float ScalarB { get; init; }
    public float ScalarC { get; init; }
    public float ScalarD { get; init; }
    public float Opacity { get; init; }
    public StrokeCap StrokeCap { get; init; }
    public StrokeJoin StrokeJoin { get; init; }
    public BrushKind BrushKind { get; init; }
    public TextAlign TextAlign { get; init; }
    public bool FlagA { get; init; }
    public bool FlagB { get; init; }
    public int IntParamA { get; init; }
    public int IntParamB { get; init; }
    public int DataOffset { get; init; }
    public int DataLength { get; init; }
    public int TextOffset { get; init; }
    public int TextLength { get; init; }
    public int ResourceIndex { get; init; }
    public int SecondaryResourceIndex { get; init; }
    public string? FontFamily { get; init; }
}
