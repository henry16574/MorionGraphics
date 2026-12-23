using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public ref partial struct FrameCanvas
{
    /// <summary>填滿圓形（便捷重載，內部委派至 <see cref="FillEllipse"/>）。</summary>
    public void FillCircle(PointF center, float radius, Brush brush) =>
        FillCircle(center.X, center.Y, radius, brush);

    /// <summary>填滿圓形（便捷重載，半徑小於等於 0 時忽略）。</summary>
    public void FillCircle(float cx, float cy, float radius, Brush brush)
    {
        if (radius <= 0f) return;
        float d = radius * 2f;
        FillEllipse(new RectF(cx - radius, cy - radius, d, d), brush);
    }

    /// <summary>描邊圓形（便捷重載，內部委派至 <see cref="StrokeEllipse"/>）。</summary>
    public void StrokeCircle(PointF center, float radius, Stroke stroke) =>
        StrokeCircle(center.X, center.Y, radius, stroke);

    /// <summary>描邊圓形（便捷重載，半徑小於等於 0 時忽略）。</summary>
    public void StrokeCircle(float cx, float cy, float radius, Stroke stroke)
    {
        if (radius <= 0f) return;
        float d = radius * 2f;
        StrokeEllipse(new RectF(cx - radius, cy - radius, d, d), stroke);
    }

    /// <summary>使用完整 <see cref="Paint"/> 繪製圓形（支援著色器、混合模式與濾鏡）。</summary>
    public void DrawCircle(PointF center, float radius, Paint paint) =>
        DrawCircle(center.X, center.Y, radius, paint);

    /// <summary>使用完整 <see cref="Paint"/> 繪製圓形（半徑小於等於 0 時忽略）。</summary>
    public void DrawCircle(float cx, float cy, float radius, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        if (radius <= 0f) return;
        float d = radius * 2f;
        DrawOval(new RectF(cx - radius, cy - radius, d, d), paint);
    }

    /// <summary>使用完整 <see cref="Paint"/> 繪製線段（強制以描邊模式繪製，完整支援 <c>Shader</c>、<c>PathEffect</c> 與濾鏡）。</summary>
    public void DrawLine(PointF a, PointF b, Paint paint) =>
        DrawLine(a.X, a.Y, b.X, b.Y, paint);

    /// <summary>使用完整 <see cref="Paint"/> 繪製線段。</summary>
    public void DrawLine(float x0, float y0, float x1, float y1, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        var path = new VectorPath();
        path.MoveTo(x0, y0);
        path.LineTo(x1, y1);
        Paint strokePaint = paint.IsStroke ? paint : CloneAsStroke(paint);
        DrawPath(path, strokePaint);
    }

    /// <summary>使用完整 <see cref="Paint"/> 與座標/寬高繪製矩形。</summary>
    public void DrawRect(float x, float y, float width, float height, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        DrawRect(new RectF(x, y, width, height), paint);
    }

    /// <summary>使用完整 <see cref="Paint"/> 繪製具獨立 X/Y 圓角半徑之圓角矩形（對標 <c>SKCanvas.DrawRoundRect</c>）。</summary>
    public void DrawRoundRect(RectF rect, float rx, float ry, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        DrawRoundRect(new RoundRect(rect, MathF.Max(0f, rx), MathF.Max(0f, ry)), paint);
    }

    /// <summary>以原始尺寸在指定左上角座標繪製影像。</summary>
    public void DrawImage(RgbaImage image, float x, float y, float opacity = 1f)
    {
        ArgumentNullException.ThrowIfNull(image);
        DrawImage(image, new RectF(x, y, image.Width, image.Height), null, opacity);
    }

    /// <summary>以原始尺寸在指定原點繪製影像。</summary>
    public void DrawImage(RgbaImage image, PointF origin, float opacity = 1f) =>
        DrawImage(image, origin.X, origin.Y, opacity);

    private static Paint CloneAsStroke(Paint source)
    {
        Paint copy = source.Clone();
        copy.IsStroke = true;
        return copy;
    }
}
