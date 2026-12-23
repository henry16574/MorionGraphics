using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Documents;

/// <summary>純託管 PDF 1.7 多頁向量文件寫入器（支援 FlateDecode、TrueType/CFF CJK 子集嵌入與 ToUnicode、原生 ShadingType 2/3 漸層、ExtGState 透明度與影像 XObject）。</summary>
public sealed partial class PdfDocumentWriter : IGraphicsDocument
{
    private const int MaxPooledSbCapacity = 65536;
    private const int MaxPooledMsCapacity = 131072;

    [ThreadStatic] private static CommandBuffer? t_pooledBuffer;
    [ThreadStatic] private static StringBuilder? t_pooledPageSb;
    [ThreadStatic] private static Stack<float>? t_pooledAlphaStack;
    [ThreadStatic] private static MemoryStream? t_pooledDeflateMs;

    private readonly record struct PdfPageEntry(
        float Width,
        float Height,
        byte[] CompressedContent,
        List<(string Name, int ObjId)>? XObjects,
        List<(string Name, int ObjId)>? Shadings,
        List<(string Name, double Alpha)>? ExtGStates);
    private sealed record PdfImageObject(int ObjId, int Width, int Height, byte[] RgbFlate, byte[]? AlphaFlate);

    private readonly Stream _output;
    private readonly DocumentMetadata _meta;
    private readonly bool _leaveOpen;
    private readonly PdfEmbeddedFontManager _embeddedFont;
    private readonly List<PdfPageEntry> _pages = [];
    private readonly List<PdfImageObject> _images = [];
    private readonly List<(int ObjId, string ShadingDict)> _shadings = [];
    private readonly Dictionary<RgbaImage, int> _imageCache = [];
    private int _nextObjectId = 4; // 1=Catalog, 2=Pages, 3=Standard Helvetica Font
    private readonly Action<CommandBuffer> _commitPageAction;
    private CommandBuffer? _activeBuffer;
    private StringBuilder? _pageSb;
    private Stack<float>? _alphaStack;
    private MemoryStream? _deflateMs;
    private bool _pageActive;
    private float _activeW;
    private float _activeH;
    private bool _closed;

    public PdfDocumentWriter(
        Stream outputStream,
        DocumentMetadata? metadata = null,
        bool leaveOpen = true,
        byte[]? embeddedFontBytes = null,
        bool autoDiscoverSystemFont = true)
    {
        _output = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        _meta = metadata ?? new DocumentMetadata();
        _leaveOpen = leaveOpen;
        _embeddedFont = PdfEmbeddedFontManager.Create(embeddedFontBytes, autoDiscoverSystemFont);
        _commitPageAction = _ => CommitActivePage();
    }

    public int PageCount => _pages.Count;

    public FrameCanvas BeginPage(float width, float height)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_pageActive)
            throw new InvalidOperationException("Previous page has not been ended.");
        _activeW = Math.Max(1f, width);
        _activeH = Math.Max(1f, height);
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

        List<(string Name, int ObjId)>? pageXObjects = null;
        List<(string Name, int ObjId)>? pageShadings = null;
        List<(string Name, double Alpha)>? pageExtGs = null;
        StringBuilder sb = _pageSb ??= (t_pooledPageSb ?? new StringBuilder(2048));
        t_pooledPageSb = null;
        sb.Clear();
        float ph = _activeH;
        Stack<float> alphaStack = _alphaStack ??= (t_pooledAlphaStack ?? new Stack<float>(8));
        t_pooledAlphaStack = null;
        alphaStack.Clear();
        alphaStack.Push(1f);
        int qDepth = 0;

        foreach (ref readonly DrawOp op in buf.Ops)
        {
            SerializePdfOp(sb, in op, buf, ph, ref pageXObjects, ref pageShadings, ref pageExtGs, alphaStack, ref qDepth);
        }
        while (qDepth > 0)
        {
            sb.Append("Q\n");
            qDepth--;
        }

        int maxBytes = Encoding.Latin1.GetMaxByteCount(sb.Length);
        byte[] rawBytes = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int actualBytes = 0;
            foreach (ReadOnlyMemory<char> chunk in sb.GetChunks())
            {
                actualBytes += Encoding.Latin1.GetBytes(chunk.Span, rawBytes.AsSpan(actualBytes));
            }
            byte[] compressed = FlateCompress(rawBytes.AsSpan(0, actualBytes));
            _pages.Add(new PdfPageEntry(_activeW, _activeH, compressed, pageXObjects, pageShadings, pageExtGs));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBytes);
            buf.Reset();
        }
    }

    private void SerializePdfOp(
        StringBuilder sb,
        in DrawOp op,
        CommandBuffer buf,
        float ph,
        ref List<(string Name, int ObjId)>? pageXObjects,
        ref List<(string Name, int ObjId)>? pageShadings,
        ref List<(string Name, double Alpha)>? pageExtGs,
        Stack<float> alphaStack,
        ref int qDepth)
    {
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                if (op.Color.A > 0)
                {
                    bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                    AppendRgbFill(sb, op.Color);
                    sb.Append(CultureInfo.InvariantCulture, $"0 0 {_activeW:0.##} {ph:0.##} re f\n");
                    if (pushed) sb.Append("Q\n");
                }
                break;

            case DrawOpKind.PushTransform:
            {
                Transform2D t = op.Transform;
                // Conjugate T by Y-flip F(x, y) = (x, ph - y): e = Tx + ph*M21, f = ph*(1 - M22) - Ty
                float m12 = t.M12 == 0f ? 0f : -t.M12;
                float m21 = t.M21 == 0f ? 0f : -t.M21;
                float e = t.Tx + (ph * t.M21);
                float f = (ph * (1f - t.M22)) - t.Ty;
                sb.Append("q\n");
                sb.Append(CultureInfo.InvariantCulture, $"{t.M11:0.####} {m12:0.####} {m21:0.####} {t.M22:0.####} {e:0.##} {f:0.##} cm\n");
                qDepth++;
                break;
            }

            case DrawOpKind.PopTransform:
                if (qDepth > 0) { sb.Append("Q\n"); qDepth--; }
                break;

            case DrawOpKind.PushClip:
                sb.Append("q\n");
                qDepth++;
                if ((ClipOperation)op.IntParamA == ClipOperation.Difference)
                {
                    sb.Append(CultureInfo.InvariantCulture,
                        $"0 0 {_activeW:0.##} {ph:0.##} re {op.Bounds.X:0.##} {ph - op.Bounds.Bottom:0.##} {op.Bounds.Width:0.##} {op.Bounds.Height:0.##} re W* n\n");
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture,
                        $"{op.Bounds.X:0.##} {ph - op.Bounds.Bottom:0.##} {op.Bounds.Width:0.##} {op.Bounds.Height:0.##} re W n\n");
                }
                break;

            case DrawOpKind.PopClip:
                if (qDepth > 0) { sb.Append("Q\n"); qDepth--; }
                break;

            case DrawOpKind.PushOpacity:
            {
                float nextA = alphaStack.Peek() * Math.Clamp(op.Opacity, 0f, 1f);
                alphaStack.Push(nextA);
                string gsName = RegisterExtGState(ref pageExtGs, nextA);
                sb.Append(CultureInfo.InvariantCulture, $"q /{gsName} gs\n");
                qDepth++;
                break;
            }

            case DrawOpKind.PopOpacity:
                if (alphaStack.Count > 1) alphaStack.Pop();
                if (qDepth > 0) { sb.Append("Q\n"); qDepth--; }
                break;

            case DrawOpKind.FillRect:
            case DrawOpKind.FillRoundRect:
            {
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbFill(sb, op.Color);
                AppendRoundedRectPath(sb, op.Bounds, ph, op.Kind == DrawOpKind.FillRoundRect ? op.CornerRadius : 0f);
                sb.Append("f\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.StrokeRect:
            case DrawOpKind.StrokeRoundRect:
            {
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbStroke(sb, op.Color, op.StrokeWidth);
                AppendRoundedRectPath(sb, op.Bounds, ph, op.Kind == DrawOpKind.StrokeRoundRect ? op.CornerRadius : 0f);
                sb.Append("S\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.FillEllipse:
            {
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbFill(sb, op.Color);
                AppendEllipsePath(sb, op.Bounds, ph);
                sb.Append("f\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.StrokeEllipse:
            {
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbStroke(sb, op.Color, op.StrokeWidth);
                AppendEllipsePath(sb, op.Bounds, ph);
                sb.Append("S\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.DrawLine:
            {
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbStroke(sb, op.Color, op.StrokeWidth);
                sb.Append(CultureInfo.InvariantCulture, $"{op.Bounds.X:0.##} {ph - op.Bounds.Y:0.##} m {op.Bounds.Right:0.##} {ph - op.Bounds.Bottom:0.##} l S\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.DrawPolyline:
            case DrawOpKind.FillPolygon:
            {
                ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length < 2) break;
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                if (op.Kind == DrawOpKind.DrawPolyline) AppendRgbStroke(sb, op.Color, op.StrokeWidth);
                else AppendRgbFill(sb, op.Color);
                sb.Append(CultureInfo.InvariantCulture, $"{pts[0].X:0.##} {ph - pts[0].Y:0.##} m ");
                for (int i = 1; i < pts.Length; i++)
                    sb.Append(CultureInfo.InvariantCulture, $"{pts[i].X:0.##} {ph - pts[i].Y:0.##} l ");
                sb.Append(op.Kind == DrawOpKind.DrawPolyline ? "S\n" : "h f*\n");
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.FillLinearGradient:
            {
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                double rad = op.ScalarA * (Math.PI / 180.0);
                double cx = op.Bounds.MidX, cy = ph - op.Bounds.MidY;
                double halfLen = Math.Max(1.0, (Math.Abs(op.Bounds.Width * Math.Cos(rad)) + Math.Abs(op.Bounds.Height * Math.Sin(rad))) * 0.5);
                double dx = Math.Cos(rad) * halfLen, dy = -Math.Sin(rad) * halfLen;
                string shDict = PdfShadingBuilder.BuildLinearGradientShadingDict(cx - dx, cy - dy, cx + dx, cy + dy, stops);
                int shId = _nextObjectId++;
                _shadings.Add((shId, shDict));
                string shName = $"Sh{shId}";
                (pageShadings ??= []).Add((shName, shId));
                sb.Append("q ");
                AppendRoundedRectPath(sb, op.Bounds, ph, op.CornerRadius);
                sb.Append(CultureInfo.InvariantCulture, $"W n /{shName} sh Q\n");
                break;
            }

            case DrawOpKind.FillRadialGradient:
            {
                ReadOnlySpan<GradientStop> stops = buf.GetStops(op.DataOffset, op.DataLength);
                double cx = op.Bounds.X + (op.Bounds.Width * op.ScalarA);
                double cy = ph - (op.Bounds.Y + (op.Bounds.Height * op.ScalarB));
                double r = Math.Max(1.0, Math.Max(op.Bounds.Width, op.Bounds.Height) * op.ScalarC);
                string shDict = PdfShadingBuilder.BuildRadialGradientShadingDict(cx, cy, 0.0, cx, cy, r, stops);
                int shId = _nextObjectId++;
                _shadings.Add((shId, shDict));
                string shName = $"Sh{shId}";
                (pageShadings ??= []).Add((shName, shId));
                sb.Append("q ");
                AppendRoundedRectPath(sb, op.Bounds, ph, op.CornerRadius);
                sb.Append(CultureInfo.InvariantCulture, $"W n /{shName} sh Q\n");
                break;
            }

            case DrawOpKind.DrawPath:
            {
                VectorPath vp = buf.GetPath(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                EmitPdfPaintedPath(sb, vp, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawText:
            {
                string rawText = buf.GetChars(op.TextOffset, op.TextLength).ToString();
                if (string.IsNullOrEmpty(rawText)) break;
                float fontSize = op.ScalarA > 0f ? op.ScalarA : 14f;
                float baselineY = ph - (op.Bounds.Y + fontSize * 0.85f);
                string shaped = _embeddedFont.HasEmbeddedFont
                    ? ComplexScriptShaper.ShapeThai(ComplexScriptShaper.ShapeDevanagari(rawText))
                    : string.Empty;
                string showOp = _embeddedFont.HasEmbeddedFont
                    ? _embeddedFont.BuildPdfTextShowOperator(shaped)
                    : "<> Tj";
                bool useEmbedded = _embeddedFont.HasEmbeddedFont && showOp != "<> Tj" && _embeddedFont.HasUsedGlyphs;
                bool pushed = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                AppendRgbFill(sb, op.Color);
                if (useEmbedded)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"BT /F2 {fontSize:0.##} Tf {op.Bounds.X:0.##} {baselineY:0.##} Td {showOp} ET\n");
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture, $"BT /F1 {fontSize:0.##} Tf {op.Bounds.X:0.##} {baselineY:0.##} Td (");
                    foreach (char c in rawText)
                    {
                        if (c is '(' or ')' or '\\') sb.Append('\\').Append(c);
                        else if (c is >= ' ' and <= '~') sb.Append(c);
                        else sb.Append('?');
                    }
                    sb.Append(") Tj ET\n");
                }
                if (pushed) sb.Append("Q\n");
                break;
            }

            case DrawOpKind.DrawImage:
            case DrawOpKind.DrawImageSampling:
                EmitPdfDrawImage(sb, in op, buf, ph, ref pageXObjects, ref pageExtGs, alphaStack);
                break;

            default:
                SerializeExtendedPdfOp(sb, in op, buf, ph, ref pageXObjects, ref pageShadings, ref pageExtGs, alphaStack, ref qDepth);
                break;
        }
    }

    private int RegisterPdfImage(RgbaImage img)
    {
        if (_imageCache.TryGetValue(img, out int existing)) return existing;
        long rgbBytesLen = (long)img.Width * img.Height * 3L;
        if (img.Width <= 0 || img.Height <= 0 || rgbBytesLen > int.MaxValue)
            throw new InvalidOperationException("Image dimensions exceed maximum PDF XObject buffer size.");
        int pixelCount = img.Width * img.Height;
        byte[] rgb = new byte[pixelCount * 3];
        byte[] alpha = new byte[pixelCount];
        bool hasAlpha = false;
        for (int i = 0; i < pixelCount; i++)
        {
            rgb[(i * 3)] = img.RgbaPixels[(i * 4)];
            rgb[(i * 3) + 1] = img.RgbaPixels[(i * 4) + 1];
            rgb[(i * 3) + 2] = img.RgbaPixels[(i * 4) + 2];
            byte a = img.RgbaPixels[(i * 4) + 3];
            alpha[i] = a;
            if (a < 255) hasAlpha = true;
        }
        int objId = _nextObjectId++;
        if (hasAlpha) _nextObjectId++; // reserve SMask ID
        _images.Add(new PdfImageObject(objId, img.Width, img.Height, FlateCompress(rgb), hasAlpha ? FlateCompress(alpha) : null));
        _imageCache[img] = objId;
        return objId;
    }

    public void Close()
    {
        if (_closed) return;
        CommitActivePage();
        _closed = true;
        ReturnBuffer(_activeBuffer);
        _activeBuffer = null;
        if (_pageSb is not null)
        {
            _pageSb.Clear();
            if (t_pooledPageSb is null && _pageSb.Capacity <= MaxPooledSbCapacity)
                t_pooledPageSb = _pageSb;
            _pageSb = null;
        }
        if (_alphaStack is not null)
        {
            _alphaStack.Clear();
            if (t_pooledAlphaStack is null && _alphaStack.Count == 0)
                t_pooledAlphaStack = _alphaStack;
            _alphaStack = null;
        }

        var objects = new SortedDictionary<int, byte[]>();
        objects[3] = Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        int embeddedType0Id = -1;
        if (_embeddedFont.HasEmbeddedFont && _embeddedFont.HasUsedGlyphs)
        {
            PdfEmbeddedFontArtifacts art = _embeddedFont.BuildEmbeddedFontArtifacts();
            embeddedType0Id = _nextObjectId++;
            int cidFontId = _nextObjectId++;
            int descId = _nextObjectId++;
            int toUniId = _nextObjectId++;
            int fontFileId = _nextObjectId++;

            objects[embeddedType0Id] = Encoding.ASCII.GetBytes(art.BuildType0FontDict(cidFontId, toUniId));
            objects[cidFontId] = Encoding.ASCII.GetBytes(art.BuildCidFontDict(descId));
            objects[descId] = Encoding.ASCII.GetBytes(art.BuildFontDescriptorDict(fontFileId));
            byte[] toUniFlate = FlateCompress(art.ToUnicodeCMapBytes);
            objects[toUniId] = BuildStreamObject($"<< /Filter /FlateDecode /Length {toUniFlate.Length} >>", toUniFlate);
            objects[fontFileId] = BuildStreamObject(art.BuildFontFile2StreamDict(), art.CompressedFontFile2Bytes);
        }

        foreach ((int shId, string shDict) in _shadings)
            objects[shId] = Encoding.ASCII.GetBytes(shDict);

        var pageIds = new List<int>(_pages.Count);
        foreach (PdfPageEntry page in _pages)
        {
            int contentId = _nextObjectId++;
            int pageId = _nextObjectId++;
            pageIds.Add(pageId);

            objects[contentId] = BuildStreamObject($"<< /Length {page.CompressedContent.Length} /Filter /FlateDecode >>", page.CompressedContent);
            var xObjDict = new StringBuilder();
            if (page.XObjects is { Count: > 0 } xObjs)
            {
                xObjDict.Append(" /XObject << ");
                foreach ((string name, int id) in xObjs)
                    xObjDict.Append(CultureInfo.InvariantCulture, $"/{name} {id} 0 R ");
                xObjDict.Append(">>");
            }
            var shDictStr = new StringBuilder();
            if (page.Shadings is { Count: > 0 } shList)
            {
                shDictStr.Append(" /Shading << ");
                foreach ((string name, int id) in shList)
                    shDictStr.Append(CultureInfo.InvariantCulture, $"/{name} {id} 0 R ");
                shDictStr.Append(">>");
            }
            var gsDictStr = new StringBuilder();
            if (page.ExtGStates is { Count: > 0 } gsList)
            {
                gsDictStr.Append(" /ExtGState << ");
                foreach ((string name, double a) in gsList)
                    gsDictStr.Append(CultureInfo.InvariantCulture, $"/{name} << /Type /ExtGState /ca {a:0.###} /CA {a:0.###} >> ");
                gsDictStr.Append(">>");
            }
            string embFontRef = embeddedType0Id > 0 ? $" /F2 {embeddedType0Id} 0 R" : string.Empty;
            string pageDict = string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {page.Width:0.##} {page.Height:0.##}] /Resources << /Font << /F1 3 0 R{embFontRef} >>{xObjDict}{shDictStr}{gsDictStr} >> /Contents {contentId} 0 R >>");
            objects[pageId] = Encoding.ASCII.GetBytes(pageDict);
        }

        foreach (PdfImageObject img in _images)
        {
            string smaskRef = img.AlphaFlate is not null ? $" /SMask {img.ObjId + 1} 0 R" : string.Empty;
            string imgHeader = string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8{smaskRef} /Length {img.RgbFlate.Length} /Filter /FlateDecode >>");
            objects[img.ObjId] = BuildStreamObject(imgHeader, img.RgbFlate);
            if (img.AlphaFlate is not null)
            {
                string maskHeader = string.Create(CultureInfo.InvariantCulture,
                    $"<< /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace /DeviceGray /BitsPerComponent 8 /Length {img.AlphaFlate.Length} /Filter /FlateDecode >>");
                objects[img.ObjId + 1] = BuildStreamObject(maskHeader, img.AlphaFlate);
            }
        }

        int infoId = _nextObjectId++;
        objects[infoId] = Encoding.ASCII.GetBytes(
            $"<< /Title {FormatPdfTextString(_meta.Title)} /Author {FormatPdfTextString(_meta.Author)} /Subject {FormatPdfTextString(_meta.Subject)} /Creator {FormatPdfTextString(_meta.Creator)} >>");

        var kids = new StringBuilder();
        foreach (int pid in pageIds) kids.Append(CultureInfo.InvariantCulture, $"{pid} 0 R ");
        objects[1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>");
        objects[2] = Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [ {kids}] /Count {pageIds.Count} >>");

        using var ms = new PooledWriteStream(8192);
        ms.Write("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n"u8);
        var offsets = new SortedDictionary<int, long>();
        foreach ((int id, byte[] body) in objects)
        {
            offsets[id] = ms.WrittenLength;
            ms.Write(Encoding.ASCII.GetBytes($"{id} 0 obj\n"));
            ms.Write(body);
            ms.Write("\nendobj\n"u8);
        }

        long xrefPos = ms.WrittenLength;
        int maxId = objects.Keys.Max();
        ms.Write(Encoding.ASCII.GetBytes($"xref\n0 {maxId + 1}\n0000000000 65535 f \n"));
        for (int id = 1; id <= maxId; id++)
        {
            if (offsets.TryGetValue(id, out long off))
                ms.Write(Encoding.ASCII.GetBytes($"{off:D10} 00000 n \n"));
            else
                ms.Write("0000000000 65535 f \n"u8);
        }
        ms.Write(Encoding.ASCII.GetBytes($"trailer\n<< /Size {maxId + 1} /Root 1 0 R /Info {infoId} 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n"));
        _output.Write(ms.WrittenSpan);
        if (_deflateMs is not null)
        {
            _deflateMs.SetLength(0);
            if (t_pooledDeflateMs is null && _deflateMs.Capacity <= MaxPooledMsCapacity)
                t_pooledDeflateMs = _deflateMs;
            else
                _deflateMs.Dispose();
            _deflateMs = null;
        }
        if (!_leaveOpen) _output.Dispose();
    }

    public void Dispose() => Close();

    private static bool BeginColorAlpha(
        StringBuilder sb,
        byte colorAlpha,
        Stack<float> alphaStack,
        ref List<(string Name, double Alpha)>? pageExtGs)
    {
        if (colorAlpha >= 255) return false;
        float effective = alphaStack.Peek() * (colorAlpha / 255f);
        string gsName = RegisterExtGState(ref pageExtGs, effective);
        sb.Append(CultureInfo.InvariantCulture, $"q /{gsName} gs\n");
        return true;
    }

    private static string RegisterExtGState(ref List<(string Name, double Alpha)>? list, float alpha)
    {
        list ??= [];
        double clamped = Math.Clamp(Math.Round(alpha, 3), 0.0, 1.0);
        string name = string.Create(CultureInfo.InvariantCulture, $"GS_{(int)Math.Round(clamped * 1000)}");
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Name == name) return name;
        }
        list.Add((name, clamped));
        return name;
    }

    private byte[] FlateCompress(ReadOnlySpan<byte> raw)
    {
        MemoryStream ms = _deflateMs ??= (t_pooledDeflateMs ?? new MemoryStream(Math.Max(512, raw.Length / 2)));
        t_pooledDeflateMs = null;
        ms.SetLength(0);
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zs.Write(raw);
        return ms.ToArray();
    }

    private static byte[] BuildStreamObject(string dictHeader, byte[] data)
    {
        byte[] prefix = Encoding.ASCII.GetBytes(dictHeader + "\nstream\n");
        byte[] suffix = Encoding.ASCII.GetBytes("\nendstream");
        byte[] res = new byte[prefix.Length + data.Length + suffix.Length];
        prefix.CopyTo(res, 0);
        data.CopyTo(res, prefix.Length);
        suffix.CopyTo(res, prefix.Length + data.Length);
        return res;
    }

    private static string EscapePdfString(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal)
         .Replace("(", "\\(", StringComparison.Ordinal)
         .Replace(")", "\\)", StringComparison.Ordinal)
         .Replace("\r", "\\r", StringComparison.Ordinal)
         .Replace("\n", "\\n", StringComparison.Ordinal);

    private static void AppendRgbFill(StringBuilder sb, Color c) =>
        sb.Append(CultureInfo.InvariantCulture, $"{c.R / 255f:0.###} {c.G / 255f:0.###} {c.B / 255f:0.###} rg\n");

    private static void AppendRgbStroke(StringBuilder sb, Color c, float w) =>
        sb.Append(CultureInfo.InvariantCulture, $"{w:0.##} w {c.R / 255f:0.###} {c.G / 255f:0.###} {c.B / 255f:0.###} RG\n");

    private static void AppendRoundedRectPath(StringBuilder sb, RectF r, float ph, float radius)
    {
        if (radius <= 0.1f)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{r.X:0.##} {ph - r.Bottom:0.##} {r.Width:0.##} {r.Height:0.##} re ");
            return;
        }
        float cr = Math.Clamp(radius, 0f, MathF.Min(r.Width, r.Height) * 0.5f);
        float k = cr * 0.55228475f;
        float x0 = r.X, x1 = r.Right, y0 = r.Y, y1 = r.Bottom;
        sb.Append(CultureInfo.InvariantCulture,
            $"{x0 + cr:0.##} {ph - y0:0.##} m " +
            $"{x1 - cr:0.##} {ph - y0:0.##} l " +
            $"{x1 - cr + k:0.##} {ph - y0:0.##} {x1:0.##} {ph - (y0 + cr - k):0.##} {x1:0.##} {ph - (y0 + cr):0.##} c " +
            $"{x1:0.##} {ph - (y1 - cr):0.##} l " +
            $"{x1:0.##} {ph - (y1 - cr + k):0.##} {x1 - cr + k:0.##} {ph - y1:0.##} {x1 - cr:0.##} {ph - y1:0.##} c " +
            $"{x0 + cr:0.##} {ph - y1:0.##} l " +
            $"{x0 + cr - k:0.##} {ph - y1:0.##} {x0:0.##} {ph - (y1 - cr + k):0.##} {x0:0.##} {ph - (y1 - cr):0.##} c " +
            $"{x0:0.##} {ph - (y0 + cr):0.##} l " +
            $"{x0:0.##} {ph - (y0 + cr - k):0.##} {x0 + cr - k:0.##} {ph - y0:0.##} {x0 + cr:0.##} {ph - y0:0.##} c h ");
    }

    private static void AppendEllipsePath(StringBuilder sb, RectF r, float ph)
    {
        float cx = r.MidX, cy = r.MidY;
        float rx = r.Width * 0.5f, ry = r.Height * 0.5f;
        float kx = rx * 0.55228475f, ky = ry * 0.55228475f;
        sb.Append(CultureInfo.InvariantCulture,
            $"{cx + rx:0.##} {ph - cy:0.##} m " +
            $"{cx + rx:0.##} {ph - (cy + ky):0.##} {cx + kx:0.##} {ph - (cy + ry):0.##} {cx:0.##} {ph - (cy + ry):0.##} c " +
            $"{cx - kx:0.##} {ph - (cy + ry):0.##} {cx - rx:0.##} {ph - (cy + ky):0.##} {cx - rx:0.##} {ph - cy:0.##} c " +
            $"{cx - rx:0.##} {ph - (cy - ky):0.##} {cx - kx:0.##} {ph - (cy - ry):0.##} {cx:0.##} {ph - (cy - ry):0.##} c " +
            $"{cx + kx:0.##} {ph - (cy - ry):0.##} {cx + rx:0.##} {ph - (cy - ky):0.##} {cx + rx:0.##} {ph - cy:0.##} c h ");
    }

    private static void AppendVectorPathPdf(StringBuilder sb, VectorPath vp, float ph)
    {
        int ptIdx = 0;
        int conicIdx = 0;
        PointF cur = default;
        PointF contourStart = default;
        ReadOnlySpan<PathVerb> verbs = vp.VerbsSpan;
        ReadOnlySpan<PointF> pts = vp.PointsSpan;
        ReadOnlySpan<float> conicWeights = vp.ConicWeightsSpan;
        for (int vi = 0; vi < verbs.Length; vi++)
        {
            switch (verbs[vi])
            {
                case PathVerb.MoveTo:
                    if (ptIdx >= pts.Length) return;
                    cur = pts[ptIdx++];
                    contourStart = cur;
                    sb.Append(CultureInfo.InvariantCulture, $"{cur.X:0.##} {ph - cur.Y:0.##} m ");
                    break;
                case PathVerb.LineTo:
                    if (ptIdx >= pts.Length) return;
                    cur = pts[ptIdx++];
                    sb.Append(CultureInfo.InvariantCulture, $"{cur.X:0.##} {ph - cur.Y:0.##} l ");
                    break;
                case PathVerb.QuadTo:
                {
                    if (ptIdx + 1 >= pts.Length) return;
                    PointF p0 = cur;
                    PointF ctrl = pts[ptIdx++];
                    PointF end = pts[ptIdx++];
                    PointF c1 = new(p0.X + ((ctrl.X - p0.X) * (2f / 3f)), p0.Y + ((ctrl.Y - p0.Y) * (2f / 3f)));
                    PointF c2 = new(end.X + ((ctrl.X - end.X) * (2f / 3f)), end.Y + ((ctrl.Y - end.Y) * (2f / 3f)));
                    sb.Append(CultureInfo.InvariantCulture, $"{c1.X:0.##} {ph - c1.Y:0.##} {c2.X:0.##} {ph - c2.Y:0.##} {end.X:0.##} {ph - end.Y:0.##} c ");
                    cur = end;
                    break;
                }
                case PathVerb.ConicTo:
                {
                    if (ptIdx + 1 >= pts.Length) return;
                    PointF p0 = cur;
                    PointF cc = pts[ptIdx++];
                    PointF ce = pts[ptIdx++];
                    float w = conicIdx < conicWeights.Length ? conicWeights[conicIdx++] : 0.70710678f;
                    float k = (4f * w) / (3f * (1f + w));
                    PointF c1 = new(p0.X + ((cc.X - p0.X) * k), p0.Y + ((cc.Y - p0.Y) * k));
                    PointF c2 = new(ce.X + ((cc.X - ce.X) * k), ce.Y + ((cc.Y - ce.Y) * k));
                    sb.Append(CultureInfo.InvariantCulture, $"{c1.X:0.##} {ph - c1.Y:0.##} {c2.X:0.##} {ph - c2.Y:0.##} {ce.X:0.##} {ph - ce.Y:0.##} c ");
                    cur = ce;
                    break;
                }
                case PathVerb.CubicTo:
                    if (ptIdx + 2 >= pts.Length) return;
                    PointF cb1 = pts[ptIdx++];
                    PointF cb2 = pts[ptIdx++];
                    PointF cbe = pts[ptIdx++];
                    sb.Append(CultureInfo.InvariantCulture, $"{cb1.X:0.##} {ph - cb1.Y:0.##} {cb2.X:0.##} {ph - cb2.Y:0.##} {cbe.X:0.##} {ph - cbe.Y:0.##} c ");
                    cur = cbe;
                    break;
                case PathVerb.Close:
                    sb.Append("h ");
                    cur = contourStart;
                    break;
            }
        }
    }
}
