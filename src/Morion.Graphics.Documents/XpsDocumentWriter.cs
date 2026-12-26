using System.Globalization;
using System.IO.Compression;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Documents;

/// <summary>純託管 OpenXPS (<c>.xps</c>) 向量封裝寫入器（支援完整幾何、漸層筆刷、裁切／變換／透明度／圖層堆疊、影像與 TrueType 字型子集嵌入）。</summary>
public sealed class XpsDocumentWriter : IGraphicsDocument
{
    private enum ScopeKind : byte
    {
        Transform,
        Opacity,
        Clip,
        Layer
    }

    private readonly Stream _output;
    private readonly DocumentMetadata _meta;
    private readonly bool _leaveOpen;
    private readonly XpsResourceManager _resources;
    [ThreadStatic] private static CommandBuffer? t_pooledBuf;
    [ThreadStatic] private static StringBuilder? t_pooledSb;
    private static readonly DocumentMetadata DefaultMeta = new();
    private readonly Stack<ScopeKind> _scopeStack = new();
    private readonly Stack<Transform2D> _xfStack = new();
    private readonly Action<CommandBuffer> _commitAction;
    private readonly List<(byte[] Utf8Buf, int Utf8Len, HashSet<string>? Resources)> _pages = [];
    private CommandBuffer? _activeBuffer;
    private float _activeW;
    private float _activeH;
    private bool _closed;

    public XpsDocumentWriter(Stream outputStream, DocumentMetadata? metadata = null, bool leaveOpen = true)
        : this(outputStream, metadata, leaveOpen, embeddedFontBytes: null, autoDiscoverSystemFont: true, fontRegistry: null)
    {
    }

    public XpsDocumentWriter(
        Stream outputStream,
        DocumentMetadata? metadata,
        bool leaveOpen,
        byte[]? embeddedFontBytes,
        bool autoDiscoverSystemFont = true,
        FontRegistry? fontRegistry = null)
    {
        _output = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        _meta = metadata ?? DefaultMeta; _commitAction = _ => CommitActivePage();
        _leaveOpen = leaveOpen;
        _resources = new XpsResourceManager(embeddedFontBytes, autoDiscoverSystemFont, fontRegistry);
    }

    public int PageCount => _pages.Count;

    public FrameCanvas BeginPage(float width, float height)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_activeBuffer is not null)
            throw new InvalidOperationException("Previous XPS page has not been ended.");
        if (!float.IsFinite(width) || width <= 0f)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Page width must be a finite positive number.");
        if (!float.IsFinite(height) || height <= 0f)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Page height must be a finite positive number.");

        _activeW = width;
        _activeH = height;
        _activeBuffer = t_pooledBuf ?? new(128); t_pooledBuf = null; _activeBuffer.Reset();
        return new FrameCanvas(_activeBuffer, _commitAction);
    }

    public void EndPage() => CommitActivePage();

    public void Close()
    {
        if (_closed) return;
        try
        {
            CommitActivePage();
            _closed = true;
            using var zip = new ZipArchive(_output, ZipArchiveMode.Create, leaveOpen: _leaveOpen);
            _resources.WritePackage(zip, _meta, _pages);
        }
        finally
        {
            _closed = true;
            for (int i = 0; i < _pages.Count; i++)
            {
                if (_pages[i].Utf8Buf.Length > 0)
                    System.Buffers.ArrayPool<byte>.Shared.Return(_pages[i].Utf8Buf);
                _pages[i] = ([], 0, null);
            }
        }
    }

    public void Dispose() => Close();

    private void CommitActivePage()
    {
        if (_activeBuffer is null) return;
        CommandBuffer buf = _activeBuffer;
        _activeBuffer = null;

        var pageResources = new HashSet<string>(StringComparer.Ordinal);
        var scopeStack = _scopeStack; scopeStack.Clear();
        var transformStack = _xfStack; transformStack.Clear();
        transformStack.Push(Transform2D.Identity);
        var sb = t_pooledSb ?? new StringBuilder(2048); t_pooledSb = null; sb.Clear();
        sb.Append(CultureInfo.InvariantCulture, 
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<FixedPage Width=\"{_activeW:0.###}\" Height=\"{_activeH:0.###}\" xmlns=\"http://schemas.microsoft.com/xps/2005/06\" xml:lang=\"en-US\">\n");

        foreach (ref readonly DrawOp op in buf.Ops)
        {
            SerializeXpsOp(sb, in op, buf, scopeStack, transformStack, pageResources);
        }

        while (scopeStack.Count > 0)
        {
            scopeStack.Pop();
            sb.Append(Indent(scopeStack.Count + 1)).Append("</Canvas>\n");
        }

        sb.Append("</FixedPage>\n");
        int maxB = Encoding.UTF8.GetMaxByteCount(sb.Length);
        byte[] uBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(maxB);
        bool adopted = false;
        try
        {
            Encoder utf8Enc = Encoding.UTF8.GetEncoder();
            int uLen = 0;
            ReadOnlyMemory<char> prevChunk = default;
            bool hasPrev = false;
            foreach (ReadOnlyMemory<char> ch in sb.GetChunks())
            {
                if (hasPrev)
                {
                    utf8Enc.Convert(prevChunk.Span, uBuf.AsSpan(uLen), flush: false, out _, out int bytesUsed, out _);
                    uLen += bytesUsed;
                }
                prevChunk = ch;
                hasPrev = true;
            }
            if (hasPrev)
            {
                utf8Enc.Convert(prevChunk.Span, uBuf.AsSpan(uLen), flush: true, out _, out int bytesUsed, out _);
                uLen += bytesUsed;
            }
            _pages.Add((uBuf, uLen, pageResources.Count > 0 ? pageResources : null));
            adopted = true;
        }
        finally
        {
            if (!adopted) System.Buffers.ArrayPool<byte>.Shared.Return(uBuf);
            if (sb.Capacity <= 65536) { sb.Clear(); t_pooledSb ??= sb; }
            if (buf.OpCapacity <= 4096) { buf.Reset(); t_pooledBuf ??= buf; }
            else buf.Dispose();
        }
    }

    private void SerializeXpsOp(
        StringBuilder sb,
        in DrawOp op,
        CommandBuffer buf,
        Stack<ScopeKind> scopeStack,
        Stack<Transform2D> transformStack,
        HashSet<string> pageResources)
    {
        string indent = Indent(scopeStack.Count + 1);
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                if (op.Color.A > 0)
                {
                    string data = XpsGeometryFormatter.FormatRect(new RectF(0f, 0f, _activeW, _activeH));
                    sb.Append(CultureInfo.InvariantCulture,
                        $"{indent}<Path Data=\"{data}\" Fill=\"{XpsGeometryFormatter.FormatColor(op.Color)}\"/>\n");
                }
                break;

            case DrawOpKind.PushTransform:
                sb.Append(CultureInfo.InvariantCulture,
                    $"{indent}<Canvas RenderTransform=\"{XpsGeometryFormatter.FormatMatrix(op.Transform)}\">\n");
                scopeStack.Push(ScopeKind.Transform);
                transformStack.Push(Transform2D.Multiply(op.Transform, transformStack.Peek()));
                break;

            case DrawOpKind.PushPerspectiveMatrix:
            {
                Matrix3x3 m = buf.GetMatrix3x3(op.ResourceIndex);
                float invW = MathF.Abs(m.Persp2) > 1e-6f ? 1f / m.Persp2 : 1f;
                Transform2D approx = m.TryToTransform2D(out Transform2D affine)
                    ? affine
                    : new Transform2D(m.ScaleX * invW, m.SkewY * invW, m.SkewX * invW, m.ScaleY * invW, m.TransX * invW, m.TransY * invW);
                sb.Append(CultureInfo.InvariantCulture,
                    $"{indent}<Canvas RenderTransform=\"{XpsGeometryFormatter.FormatMatrix(approx)}\">\n");
                scopeStack.Push(ScopeKind.Transform);
                transformStack.Push(Transform2D.Multiply(approx, transformStack.Peek()));
                break;
            }

            case DrawOpKind.PopTransform:
                PopMatchingScope(sb, scopeStack, transformStack, ScopeKind.Transform);
                break;

            case DrawOpKind.PushOpacity:
                sb.Append(CultureInfo.InvariantCulture, $"{indent}<Canvas Opacity=\"{Math.Clamp(op.Opacity, 0f, 1f):0.###}\">\n");
                scopeStack.Push(ScopeKind.Opacity);
                break;

            case DrawOpKind.PopOpacity:
                PopMatchingScope(sb, scopeStack, transformStack, ScopeKind.Opacity);
                break;

            case DrawOpKind.PushClip:
                EmitClipCanvas(sb, scopeStack, transformStack, indent, XpsGeometryFormatter.FormatRect(op.Bounds), (ClipOperation)op.IntParamA);
                break;

            case DrawOpKind.PushClipRoundRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                EmitClipCanvas(sb, scopeStack, transformStack, indent, XpsGeometryFormatter.FormatRoundRect(in outer), (ClipOperation)op.IntParamA);
                break;
            }

            case DrawOpKind.PushClipPath:
            {
                VectorPath clipPath = buf.GetPath(op.ResourceIndex);
                EmitClipCanvas(sb, scopeStack, transformStack, indent, XpsGeometryFormatter.FormatVectorPath(clipPath), (ClipOperation)op.IntParamA);
                break;
            }

            case DrawOpKind.PushClipRegion:
            {
                Region region = buf.GetRegion(op.ResourceIndex);
                EmitClipCanvas(sb, scopeStack, transformStack, indent, XpsGeometryFormatter.FormatRegion(region), (ClipOperation)op.IntParamA);
                break;
            }

            case DrawOpKind.PopClip:
                PopMatchingScope(sb, scopeStack, transformStack, ScopeKind.Clip);
                break;

            case DrawOpKind.SaveLayer:
            {
                string clipAttr = op.FlagA
                    ? $" Clip=\"{XpsGeometryFormatter.FormatRect(op.Bounds)}\""
                    : string.Empty;
                string opacityAttr = op.Opacity < 0.999f
                    ? string.Create(CultureInfo.InvariantCulture, $" Opacity=\"{Math.Clamp(op.Opacity, 0f, 1f):0.###}\"")
                    : string.Empty;
                sb.Append(CultureInfo.InvariantCulture, $"{indent}<Canvas{opacityAttr}{clipAttr}>\n");
                scopeStack.Push(ScopeKind.Layer);
                break;
            }

            case DrawOpKind.RestoreLayer:
                PopMatchingScope(sb, scopeStack, transformStack, ScopeKind.Layer);
                break;

            case DrawOpKind.FillRect:
                EmitDirectRoundRect(sb, indent, op.Bounds, 0f, op.Color);
                break;

            case DrawOpKind.FillRoundRect:
                EmitDirectRoundRect(sb, indent, op.Bounds, op.CornerRadius, op.Color);
                break;

            case DrawOpKind.StrokeRect:
                EmitSimpleStrokePath(sb, indent, XpsGeometryFormatter.FormatRect(op.Bounds), in op);
                break;

            case DrawOpKind.StrokeRoundRect:
                EmitSimpleStrokePath(sb, indent, XpsGeometryFormatter.FormatRoundRect(new RoundRect(op.Bounds, op.CornerRadius)), in op);
                break;

            case DrawOpKind.DrawRoundRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatRoundRect(in outer), paint, outer.Rect, pageResources);
                break;
            }

            case DrawOpKind.DrawDRRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                RoundRect inner = pair.Inner;
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatDRRect(in outer, in inner), paint, outer.Rect, pageResources);
                break;
            }

            case DrawOpKind.FillEllipse:
                EmitSolidFillPath(sb, indent, XpsGeometryFormatter.FormatEllipse(op.Bounds), op.Color);
                break;

            case DrawOpKind.StrokeEllipse:
                EmitSimpleStrokePath(sb, indent, XpsGeometryFormatter.FormatEllipse(op.Bounds), in op);
                break;

            case DrawOpKind.DrawArc:
            {
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                string arcData = XpsGeometryFormatter.FormatArc(op.Bounds, op.ScalarA, op.ScalarB, op.FlagA);
                EmitPaintedPath(sb, indent, arcData, paint, op.Bounds, pageResources);
                break;
            }

            case DrawOpKind.DrawLine:
            {
                string data = XpsGeometryFormatter.FormatLine(
                    new PointF(op.Bounds.X, op.Bounds.Y),
                    new PointF(op.Bounds.Right, op.Bounds.Bottom));
                EmitSimpleStrokePath(sb, indent, data, in op);
                break;
            }

            case DrawOpKind.DrawPolyline:
            {
                ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length >= 2)
                    EmitSimpleStrokePath(sb, indent, XpsGeometryFormatter.FormatPolygon(pts, close: false), in op);
                break;
            }

            case DrawOpKind.FillPolygon:
            {
                ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length >= 3)
                    EmitSolidFillPath(sb, indent, XpsGeometryFormatter.FormatPolygon(pts, close: true), op.Color);
                break;
            }

            case DrawOpKind.DrawPoints:
                SerializeDrawPoints(sb, indent, in op, buf, pageResources);
                break;

            case DrawOpKind.FillLinearGradient:
            {
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                if (stops.IsEmpty) break;
                string data = op.CornerRadius > 0f
                    ? XpsGeometryFormatter.FormatRoundRect(new RoundRect(op.Bounds, op.CornerRadius))
                    : XpsGeometryFormatter.FormatRect(op.Bounds);
                (PointF start, PointF end) = XpsGeometryFormatter.GetLinearGradientEndpoints(op.Bounds, op.ScalarA);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}<Path Data=\"{data}\">\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Fill>\n");
                EmitLinearGradientBrush(sb, indent + "    ", start, end, stops, TileMode.Clamp);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Fill>\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
                break;
            }

            case DrawOpKind.FillRadialGradient:
            {
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                if (stops.IsEmpty) break;
                string data = op.CornerRadius > 0f
                    ? XpsGeometryFormatter.FormatRoundRect(new RoundRect(op.Bounds, op.CornerRadius))
                    : XpsGeometryFormatter.FormatRect(op.Bounds);
                (PointF center, float radius) = XpsGeometryFormatter.GetRadialGradientGeometry(
                    op.Bounds, new PointF(op.ScalarA, op.ScalarB), op.ScalarC);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}<Path Data=\"{data}\">\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Fill>\n");
                EmitRadialGradientBrush(sb, indent + "    ", center, center, radius, radius, stops, TileMode.Clamp);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Fill>\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
                break;
            }

            case DrawOpKind.FillGlass:
            {
                string data = XpsGeometryFormatter.FormatRoundRect(new RoundRect(op.Bounds, op.CornerRadius));
                ReadOnlySpan<GradientStop> stops = [new(0f, op.Color), new(1f, op.SecondaryColor)];
                (PointF start, PointF end) = XpsGeometryFormatter.GetLinearGradientEndpoints(op.Bounds, 90f);
                sb.Append(CultureInfo.InvariantCulture,
                    $"{indent}<Path Data=\"{data}\" Stroke=\"{XpsGeometryFormatter.FormatColor(op.BorderOuter)}\" StrokeThickness=\"1\">\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Fill>\n");
                EmitLinearGradientBrush(sb, indent + "    ", start, end, stops, TileMode.Clamp);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Fill>\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
                break;
            }

            case DrawOpKind.DrawPath:
            {
                VectorPath vp = buf.GetPath(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                if (!paint.IsStroke && paint.Shader is null) EmitDirectPath(sb, indent, vp, paint.Color); else EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatVectorPath(vp), paint, vp.ComputeBounds(), pageResources);
                break;
            }

            case DrawOpKind.DrawSvgPath:
            {
                ReadOnlySpan<char> pathData = buf.GetChars(op.TextOffset, op.TextLength);
                float sx = op.Bounds.Width / MathF.Max(1f, op.ScalarA);
                float sy = op.Bounds.Height / MathF.Max(1f, op.ScalarB);
                VectorPath parsed = SvgPathParser.ParsePath(pathData, sx, sy, op.Bounds.X, op.Bounds.Y);
                if (parsed.IsEmpty) break;
                string xpsData = XpsGeometryFormatter.FormatVectorPath(parsed);
                if (op.FlagA)
                {
                    sb.Append(CultureInfo.InvariantCulture, 
                        $"{indent}<Path Data=\"{xpsData}\" Stroke=\"{XpsGeometryFormatter.FormatColor(op.Color)}\" StrokeThickness=\"{op.StrokeWidth:0.###}\"/>\n");
                }
                else
                {
                    EmitSolidFillPath(sb, indent, xpsData, op.Color);
                }
                break;
            }

            case DrawOpKind.DrawRegion:
            {
                Region region = buf.GetRegion(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                RectI b = region.Bounds;
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatRegion(region), paint, new RectF(b.X, b.Y, b.Width, b.Height), pageResources);
                break;
            }

            case DrawOpKind.DrawImage:
            case DrawOpKind.DrawImageSampling:
                SerializeDrawImage(sb, indent, in op, buf, pageResources);
                break;

            case DrawOpKind.DrawQrCode:
            {
                QrCodeMatrix matrix = buf.GetQrCode(op.ResourceIndex);
                if (op.SecondaryColor.A > 0)
                    EmitSolidFillPath(sb, indent, XpsGeometryFormatter.FormatRect(op.Bounds), op.SecondaryColor);
                string qrData = XpsGeometryFormatter.FormatQrCode(matrix, op.Bounds, op.IntParamA);
                EmitSolidFillPath(sb, indent, qrData, op.Color);
                break;
            }

            case DrawOpKind.DrawText:
                SerializeDrawText(sb, indent, in op, buf, pageResources);
                break;

            case DrawOpKind.DrawTextBlob:
                SerializeDrawTextBlob(sb, indent, in op, buf, pageResources);
                break;
        }
    }

    private void SerializeDrawPoints(
        StringBuilder sb,
        string indent,
        in DrawOp op,
        CommandBuffer buf,
        HashSet<string> pageResources)
    {
        ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
        if (pts.IsEmpty) return;
        Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
        PointMode mode = (PointMode)op.IntParamA;

        switch (mode)
        {
            case PointMode.Lines:
            {
                var linePath = new VectorPath();
                for (int i = 0; i + 1 < pts.Length; i += 2)
                {
                    linePath.MoveTo(pts[i]);
                    linePath.LineTo(pts[i + 1]);
                }
                Paint strokePaint = paint.Clone();
                strokePaint.IsStroke = true;
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatVectorPath(linePath, includeFillRule: false), strokePaint, linePath.ComputeBounds(), pageResources);
                break;
            }

            case PointMode.Polygon:
            {
                Paint strokePaint = paint.Clone();
                strokePaint.IsStroke = true;
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatPolygon(pts, close: false), strokePaint, RectF.Empty, pageResources);
                break;
            }

            default:
            {
                float r = MathF.Max(0.5f, paint.StrokeWidth * 0.5f);
                var dotPath = new VectorPath();
                foreach (PointF p in pts)
                {
                    dotPath.AddOval(new RectF(p.X - r, p.Y - r, r * 2f, r * 2f));
                }
                Paint fillPaint = paint.Clone();
                fillPaint.IsStroke = false;
                EmitPaintedPath(sb, indent, XpsGeometryFormatter.FormatVectorPath(dotPath, includeFillRule: false), fillPaint, dotPath.ComputeBounds(), pageResources);
                break;
            }
        }
    }

    private void SerializeDrawImage(
        StringBuilder sb,
        string indent,
        in DrawOp op,
        CommandBuffer buf,
        HashSet<string> pageResources)
    {
        RgbaImage img = buf.GetImage(op.ResourceIndex);
        string uri = _resources.RegisterImage(img, pageResources);
        RectF dst = op.Bounds;
        if (dst.IsEmpty || img.Width <= 0 || img.Height <= 0) return;
        RectF src = op.SecondaryBounds;
        if (src.IsEmpty) src = new RectF(0f, 0f, img.Width, img.Height);

        float opacity = op.Opacity;
        if (op.Kind == DrawOpKind.DrawImageSampling && op.SecondaryResourceIndex >= 0)
        {
            Paint p = buf.GetPaint(op.SecondaryResourceIndex);
            opacity *= p.Color.A / 255f;
        }

        string data = XpsGeometryFormatter.FormatRect(dst);
        string opacityAttr = opacity < 0.999f ? string.Create(CultureInfo.InvariantCulture, $" Opacity=\"{Math.Clamp(opacity, 0f, 1f):0.###}\"") : string.Empty;
        string transformAttr = string.Empty;
        if (op.FlagA || op.FlagB)
        {
            float sx = op.FlagA ? -1f : 1f;
            float sy = op.FlagB ? -1f : 1f;
            float tx = op.FlagA ? dst.Left + dst.Right : 0f;
            float ty = op.FlagB ? dst.Top + dst.Bottom : 0f;
            transformAttr = $" RenderTransform=\"{XpsGeometryFormatter.FormatMatrix(new Transform2D(sx, 0f, 0f, sy, tx, ty))}\"";
        }

        sb.Append(CultureInfo.InvariantCulture, $"{indent}<Path Data=\"{data}\"{opacityAttr}{transformAttr}>\n");
        sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Fill>\n");
        sb.Append(CultureInfo.InvariantCulture, 
            $"{indent}    <ImageBrush ImageSource=\"{uri}\" Viewbox=\"{src.X:0.###},{src.Y:0.###},{src.Width:0.###},{src.Height:0.###}\" Viewport=\"{dst.X:0.###},{dst.Y:0.###},{dst.Width:0.###},{dst.Height:0.###}\" ViewboxUnits=\"Absolute\" ViewportUnits=\"Absolute\" TileMode=\"None\"/>\n");
        sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Fill>\n");
        sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
    }

    private void SerializeDrawText(
        StringBuilder sb,
        string indent,
        in DrawOp op,
        CommandBuffer buf,
        HashSet<string> pageResources)
    {
        string rawText = buf.GetChars(op.TextOffset, op.TextLength).ToString();
        if (string.IsNullOrEmpty(rawText)) return;

        float fontSize = op.ScalarA > 0f ? op.ScalarA : 14f;
        int weight = op.IntParamA > 0 ? op.IntParamA : 400;
        bool italic = (op.IntParamB & 0x08) != 0;
        XpsResourceManager.XpsFontEntry? fontEntry = _resources.TryAcquireFontForText(op.FontFamily, weight, italic, pageResources);

        float baselineY = fontEntry is not null
            ? op.Bounds.Y + ((fontEntry.Font.Ascent1000 / 1000f) * fontSize)
            : op.Bounds.Y + (fontSize * 0.85f);

        string cleanText = XpsResourceManager.StripInvalidXmlChars(rawText);
        if (string.IsNullOrEmpty(cleanText)) return;
        string xamlText = cleanText.StartsWith('{') ? "{}" + cleanText : cleanText;
        string escapedText = XpsResourceManager.EscapeXml(xamlText);
        if (fontEntry is not null)
        {
            string indices = fontEntry.BuildIndicesForText(cleanText);
            sb.Append(CultureInfo.InvariantCulture,
                $"{indent}<Glyphs OriginX=\"{op.Bounds.X:0.###}\" OriginY=\"{baselineY:0.###}\" FontUri=\"{fontEntry.Uri}\" FontRenderingEmSize=\"{fontSize:0.###}\" Indices=\"{indices}\" Fill=\"{XpsGeometryFormatter.FormatColor(op.Color)}\" UnicodeString=\"{escapedText}\"/>\n");
        }
        else
        {
            // 無可用嵌入／系統字型時保留不含 FontUri 的 <Glyphs> 回退元素（既有契約：保留 UnicodeString 與大括號跳脫）
            sb.Append(CultureInfo.InvariantCulture,
                $"{indent}<Glyphs OriginX=\"{op.Bounds.X:0.###}\" OriginY=\"{baselineY:0.###}\" FontRenderingEmSize=\"{fontSize:0.###}\" Fill=\"{XpsGeometryFormatter.FormatColor(op.Color)}\" UnicodeString=\"{escapedText}\"/>\n");
        }
    }

    private void SerializeDrawTextBlob(
        StringBuilder sb,
        string indent,
        in DrawOp op,
        CommandBuffer buf,
        HashSet<string> pageResources)
    {
        TextBlob blob = buf.GetTextBlob(op.ResourceIndex);
        Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
        string fill = XpsGeometryFormatter.FormatColor(paint.Color);

        foreach (TextBlobRun run in blob.Runs)
        {
            if (run.GlyphIds.Length == 0 || run.Face?.Font is null) continue;
            float originX = op.Bounds.X + run.Positions[0].X;
            float originY = op.Bounds.Y + run.Positions[0].Y;
            XpsResourceManager.XpsFontEntry? fontEntry = _resources.TryAcquireFontForBlobRun(run.Face.Font, pageResources);
            if (fontEntry is not null)
            {
                string indices = fontEntry.BuildIndicesForBlobRun(run);
                sb.Append(CultureInfo.InvariantCulture,
                    $"{indent}<Glyphs OriginX=\"{originX:0.###}\" OriginY=\"{originY:0.###}\" FontUri=\"{fontEntry.Uri}\" FontRenderingEmSize=\"{run.FontSize:0.###}\" Indices=\"{indices}\" Fill=\"{fill}\"/>\n");
            }
        }
    }

    private void EmitClipCanvas(StringBuilder sb, Stack<ScopeKind> scopeStack, Stack<Transform2D> transformStack, string indent, string geometry, ClipOperation op)
    {
        Transform2D activeXf = transformStack.Peek();
        string clip = XpsGeometryFormatter.FormatClipGeometry(geometry, _activeW, _activeH, op, activeXf);
        if (string.IsNullOrEmpty(clip))
            sb.Append(CultureInfo.InvariantCulture, $"{indent}<Canvas>\n");
        else
            sb.Append(CultureInfo.InvariantCulture, $"{indent}<Canvas Clip=\"{clip}\">\n");
        scopeStack.Push(ScopeKind.Clip);
    }

    private static void EmitDirectRoundRect(StringBuilder sb, string indent, RectF b, float r, Color c)
    {
        if (b.IsEmpty || c.A == 0) return;
        const char Q = '"', NL = '\n';
        sb.Append(indent).Append("<Path Data=").Append(Q);
        XpsGeometryFormatter.AppendRoundRect(sb, new RoundRect(b, r));
        sb.Append(Q).Append(" Fill=").Append(Q);
        XpsGeometryFormatter.AppendColor(sb, c);
        sb.Append(Q).Append("/>").Append(NL);
    }

    private static void EmitDirectPath(StringBuilder sb, string indent, VectorPath vp, Color c)
    {
        if (vp.IsEmpty || c.A == 0) return;
        const char Q = '"', NL = '\n';
        sb.Append(indent).Append("<Path Data=").Append(Q);
        XpsGeometryFormatter.AppendVectorPath(sb, vp);
        sb.Append(Q).Append(" Fill=").Append(Q);
        XpsGeometryFormatter.AppendColor(sb, c);
        sb.Append(Q).Append("/>").Append(NL);
    }

    private void EmitSolidFillPath(StringBuilder sb, string indent, string data, Color color)
    {
        if (string.IsNullOrEmpty(data) || color.A == 0) return;
        sb.Append(CultureInfo.InvariantCulture,
            $"{indent}<Path Data=\"{data}\" Fill=\"{XpsGeometryFormatter.FormatColor(color)}\"/>\n");
    }

    private void EmitSimpleStrokePath(StringBuilder sb, string indent, string data, in DrawOp op)
    {
        if (string.IsNullOrEmpty(data) || op.StrokeWidth <= 0f || op.Color.A == 0) return;
        string cap = XpsGeometryFormatter.FormatLineCap(op.StrokeCap);
        string join = XpsGeometryFormatter.FormatLineJoin(op.StrokeJoin);
        float miter = op.ScalarD > 0f ? op.ScalarD : 4f;
        string? dash = XpsGeometryFormatter.FormatSimpleDashArray(op.FlagA, op.ScalarA, op.ScalarB, op.StrokeWidth);
        string dashAttr = dash is not null ? $" StrokeDashArray=\"{dash}\"" : string.Empty;
        sb.Append(CultureInfo.InvariantCulture, 
            $"{indent}<Path Data=\"{data}\" Stroke=\"{XpsGeometryFormatter.FormatColor(op.Color)}\" StrokeThickness=\"{op.StrokeWidth:0.###}\" StrokeStartLineCap=\"{cap}\" StrokeEndLineCap=\"{cap}\" StrokeDashCap=\"{cap}\" StrokeLineJoin=\"{join}\" StrokeMiterLimit=\"{miter:0.###}\"{dashAttr}/>\n");
    }

    private void EmitPaintedPath(
        StringBuilder sb,
        string indent,
        string data,
        Paint paint,
        RectF bounds,
        HashSet<string> pageResources)
    {
        if (string.IsNullOrEmpty(data)) return;

        bool hasShaderBrush = paint.Shader is LinearGradientShader or RadialGradientShader or TwoPointConicalGradientShader or ImagePatternShader;
        if (paint.IsStroke)
        {
            string cap = XpsGeometryFormatter.FormatLineCap(paint.StrokeCap);
            string join = XpsGeometryFormatter.FormatLineJoin(paint.StrokeJoin);
            string? dash = null;
            string dashOffsetAttr = string.Empty;
            if (paint.PathEffect is DashPathEffect dashFx)
            {
                dash = XpsGeometryFormatter.FormatDashArray(dashFx.Intervals, paint.StrokeWidth);
                if (MathF.Abs(dashFx.Phase) > 1e-4f)
                {
                    float offset = dashFx.Phase / MathF.Max(0.01f, paint.StrokeWidth);
                    dashOffsetAttr = string.Create(CultureInfo.InvariantCulture, $" StrokeDashOffset=\"{offset:0.###}\"");
                }
            }
            string dashAttr = dash is not null ? $" StrokeDashArray=\"{dash}\"{dashOffsetAttr}" : string.Empty;
            string strokeAttrs = string.Create(CultureInfo.InvariantCulture, 
                $"StrokeThickness=\"{paint.StrokeWidth:0.###}\" StrokeStartLineCap=\"{cap}\" StrokeEndLineCap=\"{cap}\" StrokeDashCap=\"{cap}\" StrokeLineJoin=\"{join}\" StrokeMiterLimit=\"{paint.MiterLimit:0.###}\"{dashAttr}");

            if (hasShaderBrush)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{indent}<Path Data=\"{data}\" {strokeAttrs}>\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Stroke>\n");
                EmitShaderBrush(sb, indent + "    ", paint.Shader!, bounds, pageResources);
                sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Stroke>\n");
                sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"{indent}<Path Data=\"{data}\" Stroke=\"{XpsGeometryFormatter.FormatColor(paint.Color)}\" {strokeAttrs}/>\n");
            }
            return;
        }

        if (hasShaderBrush)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{indent}<Path Data=\"{data}\">\n");
            sb.Append(CultureInfo.InvariantCulture, $"{indent}  <Path.Fill>\n");
            EmitShaderBrush(sb, indent + "    ", paint.Shader!, bounds, pageResources);
            sb.Append(CultureInfo.InvariantCulture, $"{indent}  </Path.Fill>\n");
            sb.Append(CultureInfo.InvariantCulture, $"{indent}</Path>\n");
        }
        else
        {
            EmitSolidFillPath(sb, indent, data, paint.Color);
        }
    }

    private void EmitShaderBrush(
        StringBuilder sb,
        string indent,
        Shader shader,
        RectF bounds,
        HashSet<string> pageResources)
    {
        switch (shader)
        {
            case LinearGradientShader linear:
                EmitLinearGradientBrush(sb, indent, linear.Start, linear.End, [.. linear.Stops], linear.TileMode);
                break;

            case RadialGradientShader radial:
                EmitRadialGradientBrush(sb, indent, radial.Center, radial.Center, radial.Radius, radial.Radius, [.. radial.Stops], radial.TileMode);
                break;

            case TwoPointConicalGradientShader conical:
                EmitRadialGradientBrush(sb, indent, conical.End, conical.Start, conical.EndRadius, conical.EndRadius, [.. conical.Stops], conical.TileMode);
                break;

            case ImagePatternShader pattern:
            {
                string uri = _resources.RegisterImage(pattern.Image, pageResources);
                string tile = pattern.TileX == TileMode.Mirror || pattern.TileY == TileMode.Mirror
                    ? "FlipXY"
                    : (pattern.TileX == TileMode.Repeat || pattern.TileY == TileMode.Repeat ? "Tile" : "None");
                RectF view = tile == "None" && !bounds.IsEmpty
                    ? bounds
                    : new RectF(0f, 0f, pattern.Image.Width, pattern.Image.Height);
                sb.Append(CultureInfo.InvariantCulture, 
                    $"{indent}<ImageBrush ImageSource=\"{uri}\" Viewbox=\"0,0,{pattern.Image.Width},{pattern.Image.Height}\" Viewport=\"{view.X:0.###},{view.Y:0.###},{view.Width:0.###},{view.Height:0.###}\" ViewboxUnits=\"Absolute\" ViewportUnits=\"Absolute\" TileMode=\"{tile}\"/>\n");
                break;
            }
        }
    }

    private static void EmitLinearGradientBrush(
        StringBuilder sb,
        string indent,
        PointF start,
        PointF end,
        ReadOnlySpan<GradientStop> stops,
        TileMode tileMode)
    {
        string spread = XpsGeometryFormatter.FormatSpreadMethod(tileMode);
        sb.Append(CultureInfo.InvariantCulture, 
            $"{indent}<LinearGradientBrush StartPoint=\"{start.X:0.###},{start.Y:0.###}\" EndPoint=\"{end.X:0.###},{end.Y:0.###}\" MappingMode=\"Absolute\" SpreadMethod=\"{spread}\">\n");
        EmitGradientStops(sb, indent + "  ", "LinearGradientBrush.GradientStops", stops);
        sb.Append(CultureInfo.InvariantCulture, $"{indent}</LinearGradientBrush>\n");
    }

    private static void EmitRadialGradientBrush(
        StringBuilder sb,
        string indent,
        PointF center,
        PointF origin,
        float radiusX,
        float radiusY,
        ReadOnlySpan<GradientStop> stops,
        TileMode tileMode)
    {
        string spread = XpsGeometryFormatter.FormatSpreadMethod(tileMode);
        sb.Append(CultureInfo.InvariantCulture, 
            $"{indent}<RadialGradientBrush Center=\"{center.X:0.###},{center.Y:0.###}\" GradientOrigin=\"{origin.X:0.###},{origin.Y:0.###}\" RadiusX=\"{MathF.Max(0.1f, radiusX):0.###}\" RadiusY=\"{MathF.Max(0.1f, radiusY):0.###}\" MappingMode=\"Absolute\" SpreadMethod=\"{spread}\">\n");
        EmitGradientStops(sb, indent + "  ", "RadialGradientBrush.GradientStops", stops);
        sb.Append(CultureInfo.InvariantCulture, $"{indent}</RadialGradientBrush>\n");
    }

    private static void EmitGradientStops(
        StringBuilder sb,
        string indent,
        string wrapperElement,
        ReadOnlySpan<GradientStop> stops)
    {
        sb.Append(CultureInfo.InvariantCulture, $"{indent}<{wrapperElement}>\n");
        foreach (GradientStop stop in stops)
        {
            sb.Append(CultureInfo.InvariantCulture, 
                $"{indent}  <GradientStop Color=\"{XpsGeometryFormatter.FormatColor(stop.Color)}\" Offset=\"{stop.Offset:0.####}\"/>\n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"{indent}</{wrapperElement}>\n");
    }

    private static void PopMatchingScope(StringBuilder sb, Stack<ScopeKind> scopeStack, Stack<Transform2D> transformStack, ScopeKind expected)
    {
        if (scopeStack.Count == 0 || !scopeStack.Contains(expected)) return;
        while (scopeStack.Count > 0)
        {
            ScopeKind popped = scopeStack.Pop();
            if (popped == ScopeKind.Transform && transformStack.Count > 1)
                transformStack.Pop();
            sb.Append(Indent(scopeStack.Count + 1)).Append("</Canvas>\n");
            if (popped == expected) break;
        }
    }

    private static readonly string[] Indents = ["", "  ", "    ", "      ", "        ", "          ", "            "];

    private static string Indent(int level) => (uint)level < (uint)Indents.Length ? Indents[level] : new(' ', level * 2);
}
