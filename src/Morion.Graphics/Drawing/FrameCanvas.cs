using System.Runtime.CompilerServices;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

/// <summary>
/// 現代化、零 Heap 配置的單幀繪圖上下文（<c>ref struct</c>），搭配 <c>using</c> RAII 狀態作用域自動還原裁切、變換、透明度與離屏圖層。
/// </summary>
public ref partial struct FrameCanvas : IDisposable
{
    private readonly CommandBuffer _buffer;
    private readonly Action<CommandBuffer>? _onCommit;
    private bool _committed;

    public FrameCanvas(CommandBuffer buffer, Action<CommandBuffer>? onCommit = null)
    {
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        _onCommit = onCommit;
        _committed = false;
    }

    internal CommandBuffer UnderlyingBuffer => _buffer;

    /// <summary>此幀畫布是否已提交至後端。</summary>
    public bool IsCommitted => _committed;

    /// <summary>目前 <see cref="Save"/> 狀態堆疊深度（初始為 1，對標 <c>SKCanvas.SaveCount</c>）。</summary>
    public int SaveCount => _buffer.SaveCount;

    /// <summary>建立一個狀態檢查點並回傳壓入前的 <see cref="SaveCount"/>（可與 RAII <c>using</c> 混用）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Save() => _buffer.PushSaveCheckpoint();

    /// <summary>還原至最近一次 <see cref="Save"/> 檢查點，依逆序彈出該檢查點後尚未關閉之裁切、變換、透明度與圖層。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Restore() => _buffer.RestoreSaveCheckpoint();

    /// <summary>連續還原直到 <see cref="SaveCount"/> 等於（或不大於）<paramref name="saveCount"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RestoreToCount(int saveCount) => _buffer.RestoreToSaveCount(saveCount);

    public readonly ref struct ClipScope
    {
        private readonly CommandBuffer? _buffer;
        private readonly int _token;
        internal ClipScope(CommandBuffer buffer, int token)
        {
            _buffer = buffer;
            _token = token;
        }
        public void Dispose() => _buffer?.PopStateByToken(_token, CommandBuffer.StatePushKind.Clip);
    }

    public readonly ref struct TransformScope
    {
        private readonly CommandBuffer? _buffer;
        private readonly int _token;
        internal TransformScope(CommandBuffer buffer, int token)
        {
            _buffer = buffer;
            _token = token;
        }
        public void Dispose() => _buffer?.PopStateByToken(_token, CommandBuffer.StatePushKind.Transform);
    }

    public readonly ref struct OpacityScope
    {
        private readonly CommandBuffer? _buffer;
        private readonly int _token;
        internal OpacityScope(CommandBuffer buffer, int token)
        {
            _buffer = buffer;
            _token = token;
        }
        public void Dispose() => _buffer?.PopStateByToken(_token, CommandBuffer.StatePushKind.Opacity);
    }

    public readonly ref struct LayerScope
    {
        private readonly CommandBuffer? _buffer;
        private readonly int _token;
        internal LayerScope(CommandBuffer buffer, int token)
        {
            _buffer = buffer;
            _token = token;
        }
        public void Dispose() => _buffer?.PopStateByToken(_token, CommandBuffer.StatePushKind.Layer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear(Color color)
    {
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.Clear,
            Color = color,
            Opacity = 1f
        });
    }

    public ClipScope Clip(RectF rect, ClipOperation op = ClipOperation.Intersect, bool antialias = true)
    {
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.PushClip,
            Bounds = rect,
            IntParamA = (int)op,
            FlagA = antialias
        });
        return new ClipScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Clip));
    }

    public ClipScope ClipRoundRect(in RoundRect rrect, ClipOperation op = ClipOperation.Intersect, bool antialias = true)
    {
        int idx = _buffer.RegisterRoundRectPair(rrect);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.PushClipRoundRect,
            ResourceIndex = idx,
            IntParamA = (int)op,
            FlagA = antialias
        });
        return new ClipScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Clip));
    }

    public ClipScope ClipPath(VectorPath path, ClipOperation op = ClipOperation.Intersect, bool antialias = true)
    {
        int idx = _buffer.RegisterPath(path);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.PushClipPath,
            ResourceIndex = idx,
            IntParamA = (int)op,
            FlagA = antialias
        });
        return new ClipScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Clip));
    }

    public ClipScope ClipRegion(Region region, ClipOperation op = ClipOperation.Intersect)
    {
        int idx = _buffer.RegisterRegion(region);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.PushClipRegion,
            ResourceIndex = idx,
            IntParamA = (int)op
        });
        return new ClipScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Clip));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TransformScope Transform(Transform2D matrix)
    {
        _buffer.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = matrix });
        return new TransformScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Transform));
    }

    public TransformScope Transform(in Matrix3x3 matrix)
    {
        if (matrix.TryToTransform2D(out Transform2D affine))
        {
            return Transform(affine);
        }
        int idx = _buffer.RegisterMatrix3x3(in matrix);
        _buffer.AddOp(new DrawOp { Kind = DrawOpKind.PushPerspectiveMatrix, ResourceIndex = idx });
        return new TransformScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Transform));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TransformScope Translate(float dx, float dy) =>
        Transform(Transform2D.CreateTranslation(dx, dy));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TransformScope Scale(float sx, float sy, float cx = 0f, float cy = 0f) =>
        Transform(Transform2D.CreateScale(sx, sy, cx, cy));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TransformScope Skew(float kx, float ky, float cx = 0f, float cy = 0f) =>
        Transform(Transform2D.CreateSkew(kx, ky, cx, cy));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TransformScope RotateDegrees(float degrees, float cx = 0f, float cy = 0f) =>
        Transform(Transform2D.CreateRotationDegrees(degrees, cx, cy));

    public OpacityScope Opacity(float alpha)
    {
        _buffer.AddOp(new DrawOp { Kind = DrawOpKind.PushOpacity, Opacity = Math.Clamp(alpha, 0f, 1f) });
        return new OpacityScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Opacity));
    }

    public LayerScope SaveLayer(RectF? bounds = null, LayerPaint? paint = null)
    {
        int idx = _buffer.RegisterLayerPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.SaveLayer,
            Bounds = bounds ?? RectF.Empty,
            FlagA = bounds.HasValue,
            ResourceIndex = idx,
            Opacity = paint is not null ? Math.Clamp(paint.Opacity, 0f, 1f) : 1f
        });
        return new LayerScope(_buffer, _buffer.RecordStatePush(CommandBuffer.StatePushKind.Layer));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FillRect(RectF rect, Brush brush)
    {
        if (brush.Kind == BrushKind.None) return;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillRect,
            Bounds = rect,
            Color = brush.SolidColor,
            BrushKind = brush.Kind,
            ScalarA = brush.GradientAngleDegrees,
            ScalarB = brush.RadialCenterOffset.X,
            ScalarC = brush.RadialCenterOffset.Y,
            ScalarD = brush.RadialRadius,
            Opacity = 1f
        });
    }

    public void StrokeRect(RectF rect, Stroke stroke)
    {
        if (stroke.Width <= 0f || stroke.Color.A == 0) return;
        if (stroke.DashPattern is { Length: > 0 })
        {
            var p = new VectorPath();
            p.AddRect(rect);
            DrawPath(p, CreatePaintFromStroke(in stroke));
            return;
        }
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.StrokeRect,
            Bounds = rect,
            Color = stroke.Color,
            StrokeWidth = stroke.Width,
            StrokeCap = stroke.Cap,
            StrokeJoin = stroke.Join,
            FlagA = stroke.IsDashed,
            ScalarA = stroke.DashLength,
            ScalarB = stroke.GapLength,
            ScalarC = stroke.DashPhase,
            ScalarD = stroke.MiterLimit,
            Opacity = 1f
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FillRoundRect(RectF rect, float radius, Brush brush, Shadow? shadow = null)
    {
        Shadow s = shadow ?? default;
        if (brush.Kind == BrushKind.None && s.Color.A == 0) return;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillRoundRect,
            Bounds = rect,
            CornerRadius = Math.Max(0f, radius),
            Color = brush.SolidColor,
            BrushKind = brush.Kind,
            ShadowColor = s.Color,
            ScalarA = s.OffsetX,
            ScalarB = s.OffsetY,
            ScalarC = s.BlurRadius,
            ScalarD = s.Spread,
            Opacity = 1f
        });
    }

    public void StrokeRoundRect(RectF rect, float radius, Stroke stroke)
    {
        if (stroke.Width <= 0f || stroke.Color.A == 0) return;
        if (stroke.DashPattern is { Length: > 0 })
        {
            var p = new VectorPath();
            p.AddRoundRect(rect, Math.Max(0f, radius));
            DrawPath(p, CreatePaintFromStroke(in stroke));
            return;
        }
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.StrokeRoundRect,
            Bounds = rect,
            CornerRadius = Math.Max(0f, radius),
            Color = stroke.Color,
            StrokeWidth = stroke.Width,
            StrokeCap = stroke.Cap,
            StrokeJoin = stroke.Join,
            FlagA = stroke.IsDashed,
            ScalarA = stroke.DashLength,
            ScalarB = stroke.GapLength,
            ScalarC = stroke.DashPhase,
            ScalarD = stroke.MiterLimit,
            Opacity = 1f
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FillEllipse(RectF bounds, Brush brush)
    {
        if (brush.Kind == BrushKind.None) return;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillEllipse,
            Bounds = bounds,
            Color = brush.SolidColor,
            BrushKind = brush.Kind,
            ScalarA = brush.GradientAngleDegrees,
            ScalarB = brush.RadialCenterOffset.X,
            ScalarC = brush.RadialCenterOffset.Y,
            ScalarD = brush.RadialRadius,
            Opacity = 1f
        });
    }

    public void StrokeEllipse(RectF bounds, Stroke stroke)
    {
        if (stroke.Width <= 0f || stroke.Color.A == 0) return;
        if (stroke.DashPattern is { Length: > 0 })
        {
            var p = new VectorPath();
            p.AddOval(bounds);
            DrawPath(p, CreatePaintFromStroke(in stroke));
            return;
        }
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.StrokeEllipse,
            Bounds = bounds,
            Color = stroke.Color,
            StrokeWidth = stroke.Width,
            StrokeCap = stroke.Cap,
            StrokeJoin = stroke.Join,
            FlagA = stroke.IsDashed,
            ScalarA = stroke.DashLength,
            ScalarB = stroke.GapLength,
            ScalarC = stroke.DashPhase,
            Opacity = 1f
        });
    }

    public void DrawLine(PointF a, PointF b, Stroke stroke)
    {
        if (stroke.Width <= 0f || stroke.Color.A == 0) return;
        if (stroke.DashPattern is { Length: > 0 })
        {
            var p = new VectorPath();
            p.MoveTo(a);
            p.LineTo(b);
            DrawPath(p, CreatePaintFromStroke(in stroke));
            return;
        }
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawLine,
            Bounds = new RectF(a.X, a.Y, b.X - a.X, b.Y - a.Y),
            Color = stroke.Color,
            StrokeWidth = stroke.Width,
            StrokeCap = stroke.Cap,
            StrokeJoin = stroke.Join,
            FlagA = stroke.IsDashed,
            ScalarA = stroke.DashLength,
            ScalarB = stroke.GapLength,
            ScalarC = stroke.DashPhase,
            Opacity = 1f
        });
    }

    public void DrawPolyline(Stroke stroke, params ReadOnlySpan<PointF> points)
    {
        if (points.Length < 2 || stroke.Width <= 0f || stroke.Color.A == 0) return;
        if (stroke.DashPattern is { Length: > 0 })
        {
            var p = new VectorPath();
            p.AddPolygon(points, close: false);
            DrawPath(p, CreatePaintFromStroke(in stroke));
            return;
        }
        (int off, int len) = _buffer.AppendPoints(points);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawPolyline,
            Color = stroke.Color,
            StrokeWidth = stroke.Width,
            StrokeCap = stroke.Cap,
            StrokeJoin = stroke.Join,
            FlagA = stroke.IsDashed,
            ScalarA = stroke.DashLength,
            ScalarB = stroke.GapLength,
            ScalarC = stroke.DashPhase,
            ScalarD = stroke.MiterLimit,
            DataOffset = off,
            DataLength = len,
            Opacity = 1f
        });
    }

    private static Paint CreatePaintFromStroke(in Stroke stroke) => new()
    {
        Color = stroke.Color,
        IsStroke = true,
        StrokeWidth = stroke.Width,
        StrokeCap = stroke.Cap,
        StrokeJoin = stroke.Join,
        MiterLimit = stroke.MiterLimit > 0f ? stroke.MiterLimit : 4f,
        PathEffect = stroke.DashPattern is { Length: > 0 }
            ? new Vectors.DashPathEffect(stroke.DashPattern, stroke.DashPhase)
            : (stroke.IsDashed ? new Vectors.DashPathEffect([MathF.Max(0.5f, stroke.DashLength), MathF.Max(0.5f, stroke.GapLength)], stroke.DashPhase) : null),
        Antialias = true
    };

    public void FillPolygon(Brush brush, params ReadOnlySpan<PointF> points)
    {
        if (brush.Kind == BrushKind.None) return;
        if (points.Length < 3 || (brush.Kind == BrushKind.Solid && brush.SolidColor.A == 0)) return;
        (int off, int len) = _buffer.AppendPoints(points);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillPolygon,
            Color = brush.SolidColor,
            BrushKind = brush.Kind,
            DataOffset = off,
            DataLength = len,
            Opacity = 1f
        });
    }

    public void FillLinearGradient(RectF bounds, float angleDegrees, float cornerRadius, params ReadOnlySpan<GradientStop> stops)
    {
        if (stops.IsEmpty) return;
        (int off, int len) = _buffer.AppendStops(stops);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillLinearGradient,
            Bounds = bounds,
            CornerRadius = Math.Max(0f, cornerRadius),
            ScalarA = angleDegrees,
            DataOffset = off,
            DataLength = len,
            Opacity = 1f
        });
    }

    public void FillRadialGradient(RectF bounds, PointF centerNormalized, float radiusNormalized, float cornerRadius, params ReadOnlySpan<GradientStop> stops)
    {
        if (stops.IsEmpty) return;
        (int off, int len) = _buffer.AppendStops(stops);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillRadialGradient,
            Bounds = bounds,
            CornerRadius = Math.Max(0f, cornerRadius),
            ScalarA = centerNormalized.X,
            ScalarB = centerNormalized.Y,
            ScalarC = Math.Max(0.05f, radiusNormalized),
            DataOffset = off,
            DataLength = len,
            Opacity = 1f
        });
    }

    public void FillGlass(RectF bounds, float radius, in GlassStyle style)
    {
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.FillGlass,
            Bounds = bounds,
            CornerRadius = Math.Max(0f, radius),
            Color = style.TintTop,
            SecondaryColor = style.TintBottom,
            BorderOuter = style.BorderOuter,
            BorderInner = style.BorderInner,
            ScalarA = style.BlurRadius,
            ScalarB = style.GlossIntensity,
            ScalarC = style.GlossSplit,
            Opacity = 1f
        });
    }

    public void DrawSvgPath(ReadOnlySpan<char> pathData, RectF bounds, float viewBoxWidth, float viewBoxHeight, Color color, float strokeWidth = 0f)
    {
        if (pathData.IsEmpty) return;
        (int off, int len) = _buffer.AppendChars(pathData);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawSvgPath,
            Bounds = bounds,
            Color = color,
            ScalarA = Math.Max(1f, viewBoxWidth),
            ScalarB = Math.Max(1f, viewBoxHeight),
            StrokeWidth = strokeWidth > 0f ? strokeWidth : 2f,
            FlagA = strokeWidth > 0f,
            TextOffset = off,
            TextLength = len,
            Opacity = 1f
        });
    }

    public void DrawImage(RgbaImage image, RectF destRect, RectF? sourceRect = null, float opacity = 1f, bool flipHorizontal = false, bool flipVertical = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        int idx = _buffer.RegisterImage(image);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawImage,
            Bounds = destRect,
            SecondaryBounds = sourceRect ?? new RectF(0f, 0f, image.Width, image.Height),
            ResourceIndex = idx,
            Opacity = Math.Clamp(opacity, 0f, 1f),
            FlagA = flipHorizontal,
            FlagB = flipVertical
        });
    }

    public void DrawText(ReadOnlySpan<char> text, PointF origin, in TextStyle style, float maxWidth = 0f) =>
        DrawText(text, new RectF(origin.X, origin.Y, maxWidth > 0f ? maxWidth : 4096f, Math.Max(style.Size * 1.4f, 16f)), style);

    public void DrawText(ReadOnlySpan<char> text, RectF bounds, in TextStyle style)
    {
        if (text.IsEmpty) return;
        (int off, int len) = _buffer.AppendChars(text);
        int packedFlags =
            ((int)style.Direction & 0x07) |
            (style.Italic ? 0x08 : 0) |
            (style.Underline ? 0x10 : 0) |
            (style.Strikethrough ? 0x20 : 0) |
            (((int)style.Features & 0xFF) << 8);

        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawText,
            Bounds = bounds,
            SecondaryBounds = new RectF(style.ShadowOffsetX, style.ShadowOffsetY, 0f, 0f),
            Color = style.Color,
            SecondaryColor = style.OutlineColor,
            ShadowColor = style.ShadowColor,
            StrokeWidth = style.OutlineWidth,
            FontFamily = style.FontFamily,
            ScalarA = style.Size > 0f ? style.Size : 14f,
            ScalarB = style.LineHeight > 0.5f ? style.LineHeight : 1.3f,
            ScalarC = style.LetterSpacing,
            IntParamA = style.Weight > 0 ? style.Weight : 400,
            IntParamB = packedFlags,
            TextAlign = style.Align,
            FlagA = style.WordWrap,
            FlagB = style.Ellipsis,
            TextOffset = off,
            TextLength = len,
            Opacity = 1f
        });
    }

    public void DrawQrCode(QrCodeMatrix matrix, RectF bounds, Color darkColor, Color lightColor, int quietZoneModules = 2)
    {
        int idx = _buffer.RegisterQrCode(matrix);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawQrCode,
            Bounds = bounds,
            Color = darkColor,
            SecondaryColor = lightColor,
            IntParamA = Math.Max(0, quietZoneModules),
            ResourceIndex = idx,
            Opacity = 1f
        });
    }

    /// <summary>繪製獨立四邊框線（支援 <see cref="BoxBorderStyle"/> 單線、虛線、點線、雙線）。</summary>
    public void DrawBoxBorders(RectF rect, in BoxBorders borders, float scale = 1f)
    {
        if (!borders.HasAnyBorder) return;
        DrawBorderEdge(rect.Left, rect.Top, rect.Right, rect.Top, borders.Top, scale, horizontal: true, inwardSign: 1f);
        DrawBorderEdge(rect.Right, rect.Top, rect.Right, rect.Bottom, borders.Right, scale, horizontal: false, inwardSign: -1f);
        DrawBorderEdge(rect.Left, rect.Bottom, rect.Right, rect.Bottom, borders.Bottom, scale, horizontal: true, inwardSign: -1f);
        DrawBorderEdge(rect.Left, rect.Top, rect.Left, rect.Bottom, borders.Left, scale, horizontal: false, inwardSign: 1f);
    }

    private void DrawBorderEdge(float x1, float y1, float x2, float y2, BoxBorderEdge edge, float scale, bool horizontal, float inwardSign)
    {
        if (!edge.HasVisibleBorder) return;
        float w = Math.Max(0.75f, edge.WidthPt * scale);

        if (edge.Style == BoxBorderStyle.Double)
        {
            float lineW = Math.Max(0.75f, w / 3f);
            float inset = lineW * 2f * inwardSign;
            DrawLine(new PointF(x1, y1), new PointF(x2, y2), new Stroke(edge.Color, lineW));
            if (horizontal)
            {
                DrawLine(new PointF(x1, y1 + inset), new PointF(x2, y2 + inset), new Stroke(edge.Color, lineW));
            }
            else
            {
                DrawLine(new PointF(x1 + inset, y1), new PointF(x2 + inset, y2), new Stroke(edge.Color, lineW));
            }
            return;
        }

        bool dashed = edge.Style is BoxBorderStyle.Dashed or BoxBorderStyle.Dotted;
        float dashLen = edge.Style == BoxBorderStyle.Dotted ? w : Math.Max(3f, w * 3f);
        float gapLen = edge.Style == BoxBorderStyle.Dotted ? Math.Max(2f, w * 1.6f) : Math.Max(2f, w * 2f);
        DrawLine(new PointF(x1, y1), new PointF(x2, y2), new Stroke(edge.Color, w, IsDashed: dashed, DashLength: dashLen, GapLength: gapLen));
    }

    /// <summary>顯式提交目前幀指令至後端（冪等；與 <see cref="Dispose"/> 行為一致）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Commit()
    {
        if (!_committed)
        {
            _committed = true;
            _onCommit?.Invoke(_buffer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() => Commit();
}
