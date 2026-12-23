using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Documents;

/// <summary>純託管 SVG 1.1 向量文件寫入器（對應 Skia <c>SKSvgCanvas</c>），支援完整圖形、漸層、裁切、變換與 Base64 PNG 影像。</summary>
public sealed class SvgDocumentWriter : IGraphicsDocument
{
    private const int MaxPooledSbCapacity = 65536;

    [ThreadStatic] private static CommandBuffer? t_pooledBuffer;
    [ThreadStatic] private static StringBuilder? t_pooledBody;
    [ThreadStatic] private static StringBuilder? t_pooledDefs;
    [ThreadStatic] private static StringBuilder? t_pooledHeader;

    private readonly Stream _output;
    private readonly DocumentMetadata _meta;
    private readonly bool _leaveOpen;
    private StringBuilder _body;
    private StringBuilder _defs;
    private readonly Action<CommandBuffer> _commitPageAction;
    private float _width = 800f;
    private float _height = 600f;
    private float _totalWidth;
    private float _totalHeight;
    private float _pageOffsetY;
    private int _gradSeq = 1;
    private int _clipSeq = 1;
    private int _groupDepth;
    private CommandBuffer? _activeBuffer;
    private bool _pageActive;
    private bool _closed;

    public SvgDocumentWriter(Stream outputStream, DocumentMetadata? metadata = null, bool leaveOpen = true)
    {
        _output = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        _meta = metadata ?? new DocumentMetadata();
        _leaveOpen = leaveOpen;
        _body = RentSb(ref t_pooledBody, 2048);
        _defs = RentSb(ref t_pooledDefs, 512);
        _commitPageAction = _ => CommitActivePage();
    }

    private static StringBuilder RentSb(ref StringBuilder? slot, int defaultCap)
    {
        StringBuilder? sb = slot;
        if (sb is not null)
        {
            slot = null;
            sb.Clear();
            return sb;
        }
        return new StringBuilder(defaultCap);
    }

    private static void ReturnSb(ref StringBuilder? slot, StringBuilder? sb)
    {
        if (sb is null) return;
        sb.Clear();
        if (slot is null && sb.Capacity <= MaxPooledSbCapacity)
        {
            slot = sb;
        }
    }

    public int PageCount { get; private set; }

    public FrameCanvas BeginPage(float width, float height)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_pageActive) throw new InvalidOperationException("Previous SVG page has not been ended.");
        _width = Math.Max(1f, width);
        _height = Math.Max(1f, height);
        _activeBuffer ??= RentBuffer();
        _activeBuffer.Reset();
        _pageActive = true;
        return new FrameCanvas(_activeBuffer, _commitPageAction);
    }

    private static CommandBuffer RentBuffer()
    {
        CommandBuffer? cached = t_pooledBuffer;
        if (cached is not null)
        {
            t_pooledBuffer = null;
            cached.Reset();
            return cached;
        }
        return new CommandBuffer(128);
    }

    private static void ReturnBuffer(CommandBuffer? buf)
    {
        if (buf is null) return;
        if (t_pooledBuffer is null && buf.OpCapacity <= 4096)
        {
            buf.Reset();
            t_pooledBuffer = buf;
        }
        else
        {
            buf.Dispose();
        }
    }

    public void EndPage() => CommitActivePage();

    private void CommitActivePage()
    {
        if (!_pageActive || _activeBuffer is null) return;
        _pageActive = false;
        CommandBuffer buf = _activeBuffer;
        bool isMultiPage = PageCount > 0;
        if (isMultiPage)
        {
            _body.Append(CultureInfo.InvariantCulture, $"  <g transform=\"translate(0 {_pageOffsetY:0.##})\">\n");
            _groupDepth++;
        }
        PageCount++;

        foreach (ref readonly DrawOp op in buf.Ops)
        {
            SerializeSvgOp(in op, buf);
        }
        while (_groupDepth > 0)
        {
            _body.Append("  </g>\n");
            _groupDepth--;
        }
        _totalWidth = MathF.Max(_totalWidth, _width);
        _pageOffsetY += _height;
        _totalHeight = _pageOffsetY;
        buf.Reset();
    }

    private void SerializeSvgOp(in DrawOp op, CommandBuffer buf)
    {
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                if (op.Color.A > 0)
                {
                    _body.Append(CultureInfo.InvariantCulture, $"  <rect width=\"{_width:0.##}\" height=\"{_height:0.##}\" fill=\"");
                    AppendHexRgb(_body, op.Color);
                    _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{op.Color.A / 255f:0.###}\"/>\n");
                }
                break;

            case DrawOpKind.PushTransform:
                Transform2D t = op.Transform;
                _body.Append(CultureInfo.InvariantCulture, $"  <g transform=\"matrix({t.M11:0.####} {t.M12:0.####} {t.M21:0.####} {t.M22:0.####} {t.Tx:0.##} {t.Ty:0.##})\">\n");
                _groupDepth++;
                break;

            case DrawOpKind.PushPerspectiveMatrix:
            {
                Matrix3x3 m = buf.GetMatrix3x3(op.ResourceIndex);
                float invW = MathF.Abs(m.Persp2) > 1e-6f ? 1f / m.Persp2 : 1f;
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <g transform=\"matrix({m.ScaleX * invW:0.####} {m.SkewY * invW:0.####} {m.SkewX * invW:0.####} {m.ScaleY * invW:0.####} {m.TransX * invW:0.##} {m.TransY * invW:0.##})\">\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.PopTransform:
            case DrawOpKind.PopOpacity:
            case DrawOpKind.PopClip:
            case DrawOpKind.RestoreLayer:
                if (_groupDepth > 0)
                {
                    _body.Append("  </g>\n");
                    _groupDepth--;
                }
                break;

            case DrawOpKind.PushOpacity:
                _body.Append(CultureInfo.InvariantCulture, $"  <g opacity=\"{Math.Clamp(op.Opacity, 0f, 1f):0.###}\">\n");
                _groupDepth++;
                break;

            case DrawOpKind.SaveLayer:
            {
                string opAttr = op.Opacity < 0.999f ? string.Create(CultureInfo.InvariantCulture, $" opacity=\"{Math.Clamp(op.Opacity, 0f, 1f):0.###}\"") : string.Empty;
                string clipAttr = string.Empty;
                if (op.FlagA && !op.Bounds.IsEmpty)
                {
                    int id = _clipSeq++;
                    _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\"><rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\"/></clipPath>\n");
                    clipAttr = $" clip-path=\"url(#clip_{id})\"";
                }
                _body.Append(CultureInfo.InvariantCulture, $"  <g{opAttr}{clipAttr}>\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.PushClip:
            {
                int id = _clipSeq++;
                _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\"><rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\"/></clipPath>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <g clip-path=\"url(#clip_{id})\">\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.PushClipRoundRect:
            {
                int id = _clipSeq++;
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                var p = new VectorPath();
                p.AddRoundRect(in outer);
                _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\"><path d=\"{XpsResourceManager.EscapeXml(p.ToSvgPathData())}\"/></clipPath>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <g clip-path=\"url(#clip_{id})\">\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.PushClipPath:
            {
                int id = _clipSeq++;
                VectorPath p = buf.GetPath(op.ResourceIndex);
                string rule = p.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? " clip-rule=\"evenodd\"" : string.Empty;
                _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\"><path d=\"{XpsResourceManager.EscapeXml(p.ToSvgPathData())}\"{rule}/></clipPath>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <g clip-path=\"url(#clip_{id})\">\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.PushClipRegion:
            {
                int id = _clipSeq++;
                Region region = buf.GetRegion(op.ResourceIndex);
                _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\">");
                foreach (RectI ri in region.Rects)
                {
                    if (!ri.IsEmpty)
                        _defs.Append(CultureInfo.InvariantCulture, $"<rect x=\"{ri.Left}\" y=\"{ri.Top}\" width=\"{ri.Width}\" height=\"{ri.Height}\"/>");
                }
                _defs.Append("</clipPath>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <g clip-path=\"url(#clip_{id})\">\n");
                _groupDepth++;
                break;
            }

            case DrawOpKind.FillRect:
            case DrawOpKind.FillRoundRect:
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\" rx=\"{(op.Kind == DrawOpKind.FillRoundRect ? op.CornerRadius : 0f):0.##}\" fill=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{op.Color.A / 255f:0.###}\"/>\n");
                break;

            case DrawOpKind.StrokeRect:
            case DrawOpKind.StrokeRoundRect:
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\" rx=\"{(op.Kind == DrawOpKind.StrokeRoundRect ? op.CornerRadius : 0f):0.##}\" fill=\"none\" stroke=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" stroke-opacity=\"{op.Color.A / 255f:0.###}\" stroke-width=\"{op.StrokeWidth:0.##}\"/>\n");
                break;

            case DrawOpKind.FillEllipse:
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <ellipse cx=\"{op.Bounds.MidX:0.##}\" cy=\"{op.Bounds.MidY:0.##}\" rx=\"{op.Bounds.Width * 0.5f:0.##}\" ry=\"{op.Bounds.Height * 0.5f:0.##}\" fill=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{op.Color.A / 255f:0.###}\"/>\n");
                break;

            case DrawOpKind.StrokeEllipse:
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <ellipse cx=\"{op.Bounds.MidX:0.##}\" cy=\"{op.Bounds.MidY:0.##}\" rx=\"{op.Bounds.Width * 0.5f:0.##}\" ry=\"{op.Bounds.Height * 0.5f:0.##}\" fill=\"none\" stroke=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" stroke-opacity=\"{op.Color.A / 255f:0.###}\" stroke-width=\"{op.StrokeWidth:0.##}\"/>\n");
                break;

            case DrawOpKind.DrawLine:
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <line x1=\"{op.Bounds.X:0.##}\" y1=\"{op.Bounds.Y:0.##}\" x2=\"{op.Bounds.Right:0.##}\" y2=\"{op.Bounds.Bottom:0.##}\" stroke=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" stroke-opacity=\"{op.Color.A / 255f:0.###}\" stroke-width=\"{op.StrokeWidth:0.##}\"/>\n");
                break;

            case DrawOpKind.DrawPolyline:
            case DrawOpKind.FillPolygon:
            {
                ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length < 2) break;
                string tag = op.Kind == DrawOpKind.DrawPolyline ? "polyline" : "polygon";
                _body.Append("  <").Append(tag).Append(" points=\"");
                for (int i = 0; i < pts.Length; i++)
                {
                    if (i > 0) _body.Append(' ');
                    _body.Append(CultureInfo.InvariantCulture, $"{pts[i].X:0.##},{pts[i].Y:0.##}");
                }
                if (op.Kind == DrawOpKind.DrawPolyline)
                {
                    _body.Append("\" fill=\"none\" stroke=\"");
                    AppendHexRgb(_body, op.Color);
                    _body.Append(CultureInfo.InvariantCulture, $"\" stroke-opacity=\"{op.Color.A / 255f:0.###}\" stroke-width=\"{op.StrokeWidth:0.##}\"/>\n");
                }
                else
                {
                    _body.Append("\" fill=\"");
                    AppendHexRgb(_body, op.Color);
                    _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{op.Color.A / 255f:0.###}\"/>\n");
                }
                break;
            }

            case DrawOpKind.FillLinearGradient:
            {
                int gid = _gradSeq++;
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                double rad = op.ScalarA * (Math.PI / 180.0);
                double dx = Math.Cos(rad) * 50.0;
                double dy = Math.Sin(rad) * 50.0;
                _defs.Append(CultureInfo.InvariantCulture,
                    $"    <linearGradient id=\"lg_{gid}\" x1=\"{50.0 - dx:0.##}%\" y1=\"{50.0 - dy:0.##}%\" x2=\"{50.0 + dx:0.##}%\" y2=\"{50.0 + dy:0.##}%\">\n");
                foreach (GradientStop s in stops)
                {
                    _defs.Append(CultureInfo.InvariantCulture, $"      <stop offset=\"{s.Offset * 100f:0.#}%\" stop-color=\"");
                    AppendHexRgb(_defs, s.Color);
                    _defs.Append(CultureInfo.InvariantCulture, $"\" stop-opacity=\"{s.Color.A / 255f:0.###}\"/>\n");
                }
                _defs.Append("    </linearGradient>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\" rx=\"{op.CornerRadius:0.##}\" fill=\"url(#lg_{gid})\"/>\n");
                break;
            }

            case DrawOpKind.FillRadialGradient:
            {
                int gid = _gradSeq++;
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                _defs.Append(CultureInfo.InvariantCulture, $"    <radialGradient id=\"rg_{gid}\" cx=\"{op.ScalarA * 100f:0.#}%\" cy=\"{op.ScalarB * 100f:0.#}%\" r=\"{op.ScalarC * 100f:0.#}%\">\n");
                foreach (GradientStop s in stops)
                {
                    _defs.Append(CultureInfo.InvariantCulture, $"      <stop offset=\"{s.Offset * 100f:0.#}%\" stop-color=\"");
                    AppendHexRgb(_defs, s.Color);
                    _defs.Append(CultureInfo.InvariantCulture, $"\" stop-opacity=\"{s.Color.A / 255f:0.###}\"/>\n");
                }
                _defs.Append("    </radialGradient>\n");
                _body.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y:0.##}\" width=\"{op.Bounds.Width:0.##}\" height=\"{op.Bounds.Height:0.##}\" rx=\"{op.CornerRadius:0.##}\" fill=\"url(#rg_{gid})\"/>\n");
                break;
            }

            case DrawOpKind.DrawPath:
            {
                VectorPath vp = buf.GetPath(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                string d = vp.ToSvgPathData();
                string fillRule = vp.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? "evenodd" : "nonzero";
                _body.Append("  <path d=\"").Append(XpsResourceManager.EscapeXml(d)).Append("\" ");
                if (paint.IsStroke)
                {
                    _body.Append("fill=\"none\" stroke=\"");
                    AppendHexRgb(_body, paint.Color);
                    string cap = paint.StrokeCap switch
                    {
                        StrokeCap.Round => "round",
                        StrokeCap.Square => "square",
                        _ => "butt"
                    };
                    string join = paint.StrokeJoin switch
                    {
                        StrokeJoin.Round => "round",
                        StrokeJoin.Bevel => "bevel",
                        _ => "miter"
                    };
                    _body.Append(CultureInfo.InvariantCulture, $"\" stroke-opacity=\"{paint.Color.A / 255f:0.###}\" stroke-width=\"{paint.StrokeWidth:0.##}\" stroke-linecap=\"{cap}\" stroke-linejoin=\"{join}\"/>\n");
                }
                else
                {
                    _body.Append("fill=\"");
                    AppendHexRgb(_body, paint.Color);
                    _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{paint.Color.A / 255f:0.###}\" fill-rule=\"{fillRule}\"/>\n");
                }
                break;
            }

            case DrawOpKind.DrawText:
            {
                string text = XpsResourceManager.EscapeXml(buf.GetChars(op.TextOffset, op.TextLength).ToString());
                float fontSize = op.ScalarA > 0f ? op.ScalarA : 14f;
                string ff = XpsResourceManager.EscapeXml(op.FontFamily ?? "sans-serif");
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <text x=\"{op.Bounds.X:0.##}\" y=\"{op.Bounds.Y + fontSize:0.##}\" font-family=\"{ff}\" font-size=\"{fontSize:0.##}\" fill=\"");
                AppendHexRgb(_body, op.Color);
                _body.Append(CultureInfo.InvariantCulture, $"\" fill-opacity=\"{op.Color.A / 255f:0.###}\">{text}</text>\n");
                break;
            }

            case DrawOpKind.DrawImage:
            case DrawOpKind.DrawImageSampling:
            {
                RgbaImage img = buf.GetImage(op.ResourceIndex);
                if (img.Width <= 0 || img.Height <= 0 || op.Bounds.IsEmpty) break;
                string b64 = Convert.ToBase64String(ImageCodec.EncodePng(img.Pixels, img.Width, img.Height));
                float opVal = op.Opacity;
                if (op.Kind == DrawOpKind.DrawImageSampling && op.SecondaryResourceIndex >= 0)
                    opVal *= buf.GetPaint(op.SecondaryResourceIndex).Color.A / 255f;
                string opAttr = opVal < 0.999f ? string.Create(CultureInfo.InvariantCulture, $" opacity=\"{Math.Clamp(opVal, 0f, 1f):0.###}\"") : string.Empty;
                RectF dst = op.Bounds;
                RectF src = op.SecondaryBounds;
                bool hasCrop = !src.IsEmpty && (src.X > 0.01f || src.Y > 0.01f || MathF.Abs(src.Width - img.Width) > 0.01f || MathF.Abs(src.Height - img.Height) > 0.01f);
                if (hasCrop)
                {
                    int id = _clipSeq++;
                    _defs.Append(CultureInfo.InvariantCulture, $"    <clipPath id=\"clip_{id}\"><rect x=\"{dst.X:0.##}\" y=\"{dst.Y:0.##}\" width=\"{dst.Width:0.##}\" height=\"{dst.Height:0.##}\"/></clipPath>\n");
                    _body.Append(CultureInfo.InvariantCulture, $"  <g clip-path=\"url(#clip_{id})\">\n");
                    float sx = dst.Width / MathF.Max(1e-3f, src.Width);
                    float sy = dst.Height / MathF.Max(1e-3f, src.Height);
                    dst = new RectF(dst.X - (src.X * sx), dst.Y - (src.Y * sy), img.Width * sx, img.Height * sy);
                }
                string tfAttr = string.Empty;
                if (op.FlagA || op.FlagB)
                {
                    float fsx = op.FlagA ? -1f : 1f, fsy = op.FlagB ? -1f : 1f;
                    float ftx = op.FlagA ? dst.Left + dst.Right : 0f, fty = op.FlagB ? dst.Top + dst.Bottom : 0f;
                    tfAttr = string.Create(CultureInfo.InvariantCulture, $" transform=\"matrix({fsx:0.##} 0 0 {fsy:0.##} {ftx:0.##} {fty:0.##})\"");
                }
                _body.Append(CultureInfo.InvariantCulture,
                    $"  <image x=\"{dst.X:0.##}\" y=\"{dst.Y:0.##}\" width=\"{dst.Width:0.##}\" height=\"{dst.Height:0.##}\" preserveAspectRatio=\"none\"{opAttr}{tfAttr} href=\"data:image/png;base64,{b64}\"/>\n");
                if (hasCrop) _body.Append("  </g>\n");
                break;
            }
        }
    }

    public void Close()
    {
        if (_closed) return;
        CommitActivePage();
        _closed = true;
        ReturnBuffer(_activeBuffer);
        _activeBuffer = null;

        StringBuilder header = RentSb(ref t_pooledHeader, 256);
        byte[] rented = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            float docW = _totalWidth > 0f ? _totalWidth : _width;
            float docH = _totalHeight > 0f ? _totalHeight : _height;
            header.Append(CultureInfo.InvariantCulture,
                $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{docW:0.##}\" height=\"{docH:0.##}\" viewBox=\"0 0 {docW:0.##} {docH:0.##}\">\n");
            header.Append("  <title>").Append(XpsResourceManager.EscapeXml(_meta.Title)).Append("</title>\n");
            if (_defs.Length > 0) header.Append("  <defs>\n");

            WriteStringBuilderUtf8(header, ref rented);
            if (_defs.Length > 0)
            {
                WriteStringBuilderUtf8(_defs, ref rented);
                _output.Write("  </defs>\n"u8);
            }
            WriteStringBuilderUtf8(_body, ref rented);
            _output.Write("</svg>\n"u8);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            ReturnSb(ref t_pooledHeader, header);
            ReturnSb(ref t_pooledDefs, _defs);
            ReturnSb(ref t_pooledBody, _body);
            _defs = null!;
            _body = null!;
        }

        if (!_leaveOpen) _output.Dispose();
    }

    private void WriteStringBuilderUtf8(StringBuilder sb, ref byte[] scratch)
    {
        Encoder? enc = null;
        foreach (ReadOnlyMemory<char> chunk in sb.GetChunks())
        {
            ReadOnlySpan<char> span = chunk.Span;
            if (span.IsEmpty) continue;
            int maxBytes = Encoding.UTF8.GetMaxByteCount(span.Length);
            if (maxBytes > scratch.Length)
            {
                ArrayPool<byte>.Shared.Return(scratch);
                scratch = ArrayPool<byte>.Shared.Rent(maxBytes);
            }
            if (enc is null && !char.IsHighSurrogate(span[^1]))
            {
                int written = Encoding.UTF8.GetBytes(span, scratch);
                if (written > 0) _output.Write(scratch, 0, written);
            }
            else
            {
                enc ??= Encoding.UTF8.GetEncoder();
                int written = enc.GetBytes(span, scratch, flush: false);
                if (written > 0) _output.Write(scratch, 0, written);
            }
        }
        if (enc is not null)
        {
            int tail = enc.GetBytes([], scratch, flush: true);
            if (tail > 0) _output.Write(scratch, 0, tail);
        }
    }

    public void Dispose() => Close();

    private static void AppendHexRgb(StringBuilder sb, Color c)
    {
        const string Hex = "0123456789ABCDEF";
        sb.Append('#')
          .Append(Hex[c.R >> 4]).Append(Hex[c.R & 0xF])
          .Append(Hex[c.G >> 4]).Append(Hex[c.G & 0xF])
          .Append(Hex[c.B >> 4]).Append(Hex[c.B & 0xF]);
    }
}
