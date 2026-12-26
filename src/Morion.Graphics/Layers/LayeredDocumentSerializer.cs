using System.Buffers.Binary;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Layers;

/// <summary>
/// Morion 原生多圖層文件（<c>.mld</c>）NativeAOT 零反射二進位序列化器：
/// 具備 Magic 標頭、版本號、IEEE 802.3 CRC32 校驗與尺寸／巢狀深度安全上限防禦。
/// </summary>
public static class LayeredDocumentSerializer
{
    public const uint FormatMagic = 0x31444C4Du; // "MLD1"
    public const int FormatVersion = 2;
    public const int MaxDimension = 16384;
    public const int MaxLayerCount = 4096;
    public const int MaxGroupDepth = 32;
    public const int MaxPayloadBytes = 256 * 1024 * 1024;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static void Save(LayeredDocument document, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(stream);

        using var payloadMs = new MemoryStream(4096);
        using (var w = new BinaryWriter(payloadMs, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(document.Width);
            w.Write(document.Height);
            WriteColor(w, document.BackgroundColor);
            WriteNodes(w, document.Root.Children, depth: 0);
            WriteSelection(w, document.Selection);
        }

        byte[] payload = payloadMs.ToArray();
        uint crc = ComputeCrc32(payload);

        Span<byte> header = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], FormatMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..16], crc);
        stream.Write(header);
        stream.Write(payload);
    }

    public static LayeredDocument Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = ReadExact(stream, 16, "Truncated MLD header.");
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != FormatMagic)
            throw new InvalidDataException($"Invalid MLD magic: 0x{magic:X8}.");

        int version = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (version is not (1 or 2))
            throw new InvalidDataException($"Unsupported MLD version: {version}.");

        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
        if (payloadLen <= 0 || payloadLen > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid MLD payload length: {payloadLen}.");

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        byte[] payload = ReadExact(stream, payloadLen, "Truncated MLD payload.");
        uint actualCrc = ComputeCrc32(payload);
        if (actualCrc != expectedCrc)
            throw new InvalidDataException($"MLD CRC32 mismatch (expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}).");

        using var ms = new MemoryStream(payload, writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        int width = r.ReadInt32();
        int height = r.ReadInt32();
        if (width <= 0 || width > MaxDimension || height <= 0 || height > MaxDimension)
            throw new InvalidDataException($"Invalid MLD canvas dimensions: {width}x{height}.");

        Color bg = ReadColor(r);
        var doc = new LayeredDocument(width, height, bg);
        int layerCount = 0;
        ReadNodes(r, doc.Root, version, depth: 0, ref layerCount);
        if (version >= 2)
        {
            doc.Selection = ReadSelection(r);
        }
        return doc;
    }

    private static void WriteNodes(BinaryWriter w, IReadOnlyList<LayerNode> nodes, int depth)
    {
        if (depth > MaxGroupDepth)
            throw new InvalidDataException($"Layer group nesting exceeds maximum depth ({MaxGroupDepth}).");
        w.Write(nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            WriteNode(w, nodes[i], depth);
        }
    }

    private static void WriteNode(BinaryWriter w, LayerNode node, int depth)
    {
        w.Write((byte)node.Kind);
        w.Write(node.Id.ToByteArray());
        w.Write(node.Name);
        w.Write(node.Visible);
        w.Write(node.Locked);
        w.Write(node.Opacity);
        w.Write(node.FillOpacity);
        w.Write((byte)node.BlendMode);
        w.Write(node.ClipToBelow);
        WriteTransform(w, node.Transform);
        WriteMask(w, node.Mask);
        WriteEffects(w, node.Effects);
        WriteColorFilter(w, node.ColorFilter);

        switch (node)
        {
            case RasterLayer r:
                w.Write(r.Width);
                w.Write(r.Height);
                w.Write(r.AlphaLocked);
                w.Write(r.Offset.X);
                w.Write(r.Offset.Y);
                byte[] png = ImageCodec.EncodePng(r.Pixels, r.Width, r.Height);
                w.Write(png.Length);
                w.Write(png);
                break;

            case VectorLayer v:
                WriteRectF(w, v.Bounds);
                if (v.Picture is not null)
                {
                    using var picMs = new MemoryStream();
                    v.Picture.Serialize(picMs);
                    byte[] picBytes = picMs.ToArray();
                    w.Write(picBytes.Length);
                    w.Write(picBytes);
                }
                else
                {
                    w.Write(0);
                }
                break;

            case TextLayer t:
                w.Write(t.Text);
                WriteRectF(w, t.Bounds);
                WriteTextStyle(w, t.Style);
                break;

            case FillLayer f:
                WriteColor(w, f.SolidColor);
                if (f.Gradient is { Stops.Length: > 0 } grad)
                {
                    w.Write(true);
                    w.Write(grad.AngleDegrees);
                    w.Write(grad.Stops.Length);
                    for (int s = 0; s < grad.Stops.Length; s++)
                    {
                        w.Write(grad.Stops[s].Offset);
                        WriteColor(w, grad.Stops[s].Color);
                    }
                }
                else
                {
                    w.Write(false);
                }
                break;

            case AdjustmentLayer a:
                WriteAdjustment(w, a.Adjustment);
                WriteColorFilter(w, a.Adjustment.ColorFilter);
                break;

            case GroupLayer g:
                w.Write((byte)g.GroupBlendMode);
                WriteNodes(w, g.Children, depth + 1);
                break;

            default:
                throw new NotSupportedException($"Unsupported layer kind for serialization: {node.Kind}");
        }
    }

    private static void ReadNodes(BinaryReader r, GroupLayer parent, int version, int depth, ref int totalCount)
    {
        if (depth > MaxGroupDepth)
            throw new InvalidDataException($"Layer group nesting exceeds maximum depth ({MaxGroupDepth}).");

        int count = r.ReadInt32();
        if (count < 0 || count > MaxLayerCount)
            throw new InvalidDataException($"Invalid layer count: {count}.");

        for (int i = 0; i < count; i++)
        {
            if (++totalCount > MaxLayerCount)
                throw new InvalidDataException($"Total layer count exceeds limit ({MaxLayerCount}).");
            parent.Add(ReadNode(r, version, depth, ref totalCount));
        }
    }

    private static LayerNode ReadNode(BinaryReader r, int version, int depth, ref int totalCount)
    {
        var kind = ReadEnum<LayerKind>(r, "LayerKind");
        var id = new Guid(ReadBytesChecked(r, 16));
        string name = r.ReadString();
        bool visible = r.ReadBoolean();
        bool locked = r.ReadBoolean();
        float opacity = ReadFiniteSingle(r, "Opacity");
        float fillOpacity = ReadFiniteSingle(r, "FillOpacity");
        var blendMode = ReadEnum<BlendMode>(r, "BlendMode");
        bool clipToBelow = r.ReadBoolean();
        Transform2D transform = ReadTransform(r);
        LayerMask? mask = ReadMask(r);
        LayerEffects? effects = ReadEffects(r);
        Filters.ColorFilter? colorFilter = version >= 2 ? ReadColorFilter(r) : null;

        LayerNode node = kind switch
        {
            LayerKind.Raster => ReadRasterNode(r, id, name),
            LayerKind.Vector => ReadVectorNode(r, id, name),
            LayerKind.Text => ReadTextNode(r, id, name),
            LayerKind.Fill => ReadFillNode(r, id, name),
            LayerKind.Adjustment => ReadAdjustmentNode(r, id, name, version),
            LayerKind.Group => ReadGroupNode(r, id, name, version, depth, ref totalCount),
            _ => throw new InvalidDataException($"Unknown MLD LayerKind: {(byte)kind}.")
        };

        node.Visible = visible;
        node.Locked = locked;
        node.Opacity = opacity;
        node.FillOpacity = fillOpacity;
        node.BlendMode = blendMode;
        node.ClipToBelow = clipToBelow;
        node.Transform = transform;
        node.Mask = mask;
        node.Effects = effects;
        node.ColorFilter = colorFilter;
        return node;
    }

    private static AdjustmentLayer ReadAdjustmentNode(BinaryReader r, Guid id, string name, int version)
    {
        LayerAdjustment adj = ReadAdjustment(r);
        if (version >= 2)
        {
            adj.ColorFilter = ReadColorFilter(r);
        }
        return new AdjustmentLayer(adj, name) { Id = id };
    }

    private static RasterLayer ReadRasterNode(BinaryReader r, Guid id, string name)
    {
        int w = r.ReadInt32();
        int h = r.ReadInt32();
        if (w <= 0 || w > MaxDimension || h <= 0 || h > MaxDimension)
            throw new InvalidDataException($"Invalid raster layer dimensions: {w}x{h}.");
        bool alphaLocked = r.ReadBoolean();
        int ox = r.ReadInt32();
        int oy = r.ReadInt32();
        int pngLen = r.ReadInt32();
        if (pngLen <= 0 || pngLen > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid raster PNG length: {pngLen}.");
        byte[] png = ReadBytesChecked(r, pngLen);
        if (!ImageCodec.TryDecode(png, out RgbaImage? img, out string? err))
            throw new InvalidDataException($"Failed to decode raster layer PNG: {err}");
        if (img.Width != w || img.Height != h || img.Width > MaxDimension || img.Height > MaxDimension)
            throw new InvalidDataException($"Decoded raster PNG dimensions ({img.Width}x{img.Height}) do not match header ({w}x{h}).");
        return new RasterLayer(img.Width, img.Height, name, img.RgbaPixels)
        {
            Id = id,
            AlphaLocked = alphaLocked,
            Offset = new PointI(ox, oy)
        };
    }

    private static VectorLayer ReadVectorNode(BinaryReader r, Guid id, string name)
    {
        RectF bounds = ReadRectF(r);
        int picLen = r.ReadInt32();
        if (picLen < 0 || picLen > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid vector picture length: {picLen}.");
        RecordedPicture? pic = null;
        if (picLen > 0)
        {
            byte[] picBytes = ReadBytesChecked(r, picLen);
            using var picMs = new MemoryStream(picBytes, writable: false);
            pic = RecordedPicture.Deserialize(picMs);
        }
        return new VectorLayer(name, pic, bounds) { Id = id };
    }

    private static TextLayer ReadTextNode(BinaryReader r, Guid id, string name)
    {
        string text = r.ReadString();
        RectF bounds = ReadRectF(r);
        TextStyle style = ReadTextStyle(r);
        return new TextLayer(text, bounds, style, name) { Id = id };
    }

    private static FillLayer ReadFillNode(BinaryReader r, Guid id, string name)
    {
        Color solid = ReadColor(r);
        FillGradientSpec? grad = null;
        if (r.ReadBoolean())
        {
            float angle = ReadFiniteSingle(r, "GradientAngle");
            int stopCount = r.ReadInt32();
            if (stopCount < 0 || stopCount > 256)
                throw new InvalidDataException($"Invalid gradient stop count: {stopCount}.");
            GradientStop[] stops = new GradientStop[stopCount];
            for (int i = 0; i < stopCount; i++)
                stops[i] = new GradientStop(ReadFiniteSingle(r, "GradientStopOffset"), ReadColor(r));
            grad = new FillGradientSpec(angle, stops);
        }
        return new FillLayer(solid, name) { Id = id, Gradient = grad };
    }

    private static GroupLayer ReadGroupNode(BinaryReader r, Guid id, string name, int version, int depth, ref int totalCount)
    {
        var mode = ReadEnum<GroupBlendMode>(r, "GroupBlendMode");
        var group = new GroupLayer(name, mode) { Id = id };
        ReadNodes(r, group, version, depth + 1, ref totalCount);
        return group;
    }

    private static void WriteMask(BinaryWriter w, LayerMask? mask)
    {
        if (mask is null) { w.Write(false); return; }
        w.Write(true);
        w.Write((byte)mask.Mode);
        w.Write(mask.Inverted);
        w.Write(mask.Enabled);
        w.Write(mask.FeatherRadius);
        w.Write(mask.Density);
        w.Write(mask.Offset.X);
        w.Write(mask.Offset.Y);
        if (mask.RasterMask is not null)
        {
            byte[] png = ImageCodec.EncodePng(mask.RasterMask.Pixels, mask.RasterMask.Width, mask.RasterMask.Height);
            w.Write(png.Length);
            w.Write(png);
        }
        else w.Write(0);

        if (mask.VectorMask is { IsEmpty: false } vp)
        {
            w.Write(true);
            w.Write((byte)vp.FillType);
            ReadOnlySpan<PathVerb> verbs = vp.VerbsSpan;
            w.Write(verbs.Length);
            for (int i = 0; i < verbs.Length; i++) w.Write((byte)verbs[i]);
            ReadOnlySpan<PointF> pts = vp.PointsSpan;
            w.Write(pts.Length);
            for (int i = 0; i < pts.Length; i++) { w.Write(pts[i].X); w.Write(pts[i].Y); }
            ReadOnlySpan<float> weights = vp.ConicWeightsSpan;
            w.Write(weights.Length);
            for (int i = 0; i < weights.Length; i++) w.Write(weights[i]);
        }
        else w.Write(false);
    }

    private static LayerMask? ReadMask(BinaryReader r)
    {
        if (!r.ReadBoolean()) return null;
        var mask = new LayerMask
        {
            Mode = ReadEnum<LayerMaskMode>(r, "LayerMaskMode"),
            Inverted = r.ReadBoolean(),
            Enabled = r.ReadBoolean(),
            FeatherRadius = ReadFiniteSingle(r, "FeatherRadius"),
            Density = ReadFiniteSingle(r, "Density"),
            Offset = new PointI(r.ReadInt32(), r.ReadInt32())
        };
        int pngLen = r.ReadInt32();
        if (pngLen < 0 || pngLen > MaxPayloadBytes) throw new InvalidDataException($"Invalid mask PNG length: {pngLen}.");
        if (pngLen > 0)
        {
            byte[] png = ReadBytesChecked(r, pngLen);
            if (!ImageCodec.TryDecode(png, out RgbaImage? img, out string? err))
                throw new InvalidDataException($"Failed to decode mask PNG: {err}");
            if (img.Width <= 0 || img.Width > MaxDimension || img.Height <= 0 || img.Height > MaxDimension)
                throw new InvalidDataException($"Invalid mask PNG dimensions: {img.Width}x{img.Height}.");
            mask.RasterMask = img;
        }
        if (r.ReadBoolean())
        {
            var vp = new VectorPath { FillType = ReadEnum<PathFillType>(r, "PathFillType") };
            int verbCount = r.ReadInt32();
            if (verbCount < 0 || verbCount > 1_000_000) throw new InvalidDataException($"Invalid vector mask verb count: {verbCount}.");
            PathVerb[] verbs = new PathVerb[verbCount];
            for (int i = 0; i < verbCount; i++) verbs[i] = ReadEnum<PathVerb>(r, "PathVerb");
            int ptCount = r.ReadInt32();
            if (ptCount < 0 || ptCount > 4_000_000) throw new InvalidDataException($"Invalid vector mask point count: {ptCount}.");
            PointF[] pts = new PointF[ptCount];
            for (int i = 0; i < ptCount; i++) pts[i] = new PointF(ReadFiniteSingle(r, "PathPointX"), ReadFiniteSingle(r, "PathPointY"));
            int wCount = r.ReadInt32();
            if (wCount < 0 || wCount > 1_000_000) throw new InvalidDataException($"Invalid vector mask weight count: {wCount}.");
            float[] weights = new float[wCount];
            for (int i = 0; i < wCount; i++) weights[i] = ReadFiniteSingle(r, "PathWeight");

            int pi = 0, wi = 0;
            foreach (PathVerb v in verbs)
            {
                switch (v)
                {
                    case PathVerb.MoveTo:
                        if (pi + 1 > ptCount) throw new InvalidDataException("Vector mask MoveTo point index out of bounds.");
                        vp.MoveTo(pts[pi++]);
                        break;
                    case PathVerb.LineTo:
                        if (pi + 1 > ptCount) throw new InvalidDataException("Vector mask LineTo point index out of bounds.");
                        vp.LineTo(pts[pi++]);
                        break;
                    case PathVerb.QuadTo:
                        if (pi + 2 > ptCount) throw new InvalidDataException("Vector mask QuadTo point index out of bounds.");
                        vp.QuadTo(pts[pi++], pts[pi++]);
                        break;
                    case PathVerb.ConicTo:
                        if (pi + 2 > ptCount || wi + 1 > wCount) throw new InvalidDataException("Vector mask ConicTo index out of bounds.");
                        vp.ConicTo(pts[pi++], pts[pi++], weights[wi++]);
                        break;
                    case PathVerb.CubicTo:
                        if (pi + 3 > ptCount) throw new InvalidDataException("Vector mask CubicTo point index out of bounds.");
                        vp.CubicTo(pts[pi++], pts[pi++], pts[pi++]);
                        break;
                    case PathVerb.Close:
                        vp.Close();
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported vector mask PathVerb: {v}.");
                }
            }
            mask.VectorMask = vp;
        }
        return mask;
    }

    private static void WriteEffects(BinaryWriter w, LayerEffects? fx)
    {
        if (fx is null) { w.Write(false); return; }
        w.Write(true);
        w.Write(fx.Enabled);
        WriteBoolAnd(w, fx.DropShadow, s => { w.Write(s.OffsetX); w.Write(s.OffsetY); w.Write(s.BlurRadius); w.Write(s.Spread); WriteColor(w, s.EffectiveColor); w.Write(s.Enabled); });
        WriteBoolAnd(w, fx.OuterGlow, g => { w.Write(g.Radius); w.Write(g.Intensity); WriteColor(w, g.EffectiveColor); w.Write(g.Enabled); });
        WriteBoolAnd(w, fx.InnerGlow, g => { w.Write(g.Radius); w.Write(g.Intensity); WriteColor(w, g.EffectiveColor); w.Write(g.Enabled); });
        WriteBoolAnd(w, fx.Stroke, s => { w.Write(s.Width); WriteColor(w, s.EffectiveColor); w.Write((byte)s.Position); w.Write(s.Enabled); });
        WriteBoolAnd(w, fx.ColorOverlay, c => { WriteColor(w, c.Color); w.Write(c.Opacity); w.Write((byte)c.BlendMode); w.Write(c.Enabled); });
    }

    private static LayerEffects? ReadEffects(BinaryReader r)
    {
        if (!r.ReadBoolean()) return null;
        return new LayerEffects
        {
            Enabled = r.ReadBoolean(),
            DropShadow = r.ReadBoolean() ? new LayerDropShadowEffect(ReadFiniteSingle(r, "DropShadowOffsetX"), ReadFiniteSingle(r, "DropShadowOffsetY"), ReadFiniteSingle(r, "DropShadowBlurRadius"), ReadFiniteSingle(r, "DropShadowSpread"), ReadColor(r), r.ReadBoolean()) : null,
            OuterGlow = r.ReadBoolean() ? new LayerGlowEffect(ReadFiniteSingle(r, "OuterGlowRadius"), ReadFiniteSingle(r, "OuterGlowIntensity"), ReadColor(r), r.ReadBoolean()) : null,
            InnerGlow = r.ReadBoolean() ? new LayerGlowEffect(ReadFiniteSingle(r, "InnerGlowRadius"), ReadFiniteSingle(r, "InnerGlowIntensity"), ReadColor(r), r.ReadBoolean()) : null,
            Stroke = r.ReadBoolean() ? new LayerStrokeEffect(ReadFiniteSingle(r, "StrokeWidth"), ReadColor(r), ReadEnum<LayerStrokePosition>(r, "LayerStrokePosition"), r.ReadBoolean()) : null,
            ColorOverlay = r.ReadBoolean() ? new LayerColorOverlayEffect(ReadColor(r), ReadFiniteSingle(r, "ColorOverlayOpacity"), ReadEnum<BlendMode>(r, "ColorOverlayBlendMode"), r.ReadBoolean()) : null
        };
    }

    private static void WriteColorFilter(BinaryWriter w, Filters.ColorFilter? cf)
    {
        if (cf is null) { w.Write((byte)0); return; }
        if (cf.TryGetColorMatrix(out float[] m) && m.Length == 20)
        {
            w.Write((byte)1);
            for (int i = 0; i < 20; i++) w.Write(m[i]);
            return;
        }
        if (cf.TryGetTables(out byte[]? a, out byte[]? r, out byte[]? g, out byte[]? b))
        {
            w.Write((byte)2);
            WriteOptionalLut256(w, a);
            WriteOptionalLut256(w, r);
            WriteOptionalLut256(w, g);
            WriteOptionalLut256(w, b);
            return;
        }
        var fw = new RecordedPicture.FastBinaryWriter(128);
        try
        {
            Filters.ColorFilter.WriteTo(ref fw, cf);
            ReadOnlySpan<byte> payload = fw.WrittenSpan;
            w.Write((byte)3);
            w.Write(payload.Length);
            w.Write(payload);
        }
        finally
        {
            fw.Dispose();
        }
    }

    private static Filters.ColorFilter? ReadColorFilter(BinaryReader r)
    {
        byte tag = r.ReadByte();
        if (tag == 0) return null;
        if (tag == 1)
        {
            float[] m = new float[20];
            for (int i = 0; i < 20; i++) m[i] = ReadFiniteSingle(r, "ColorMatrix");
            return Filters.ColorFilter.CreateColorMatrix(m);
        }
        if (tag == 2)
        {
            byte[] a = ReadOptionalLut256(r);
            byte[] red = ReadOptionalLut256(r);
            byte[] g = ReadOptionalLut256(r);
            byte[] b = ReadOptionalLut256(r);
            return Filters.ColorFilter.CreateTableArgb(a, red, g, b);
        }
        if (tag == 3)
        {
            int len = r.ReadInt32();
            if (len <= 0 || len > 1_048_576)
                throw new InvalidDataException($"Invalid MLD ColorFilter payload length: {len}.");
            byte[] bytes = ReadBytesChecked(r, len);
            var br = new RecordedPicture.FastBinaryReader(bytes);
            return Filters.ColorFilter.ReadFrom(ref br);
        }
        throw new InvalidDataException($"Unknown MLD ColorFilter tag: {tag}.");
    }

    private static void WriteOptionalLut256(BinaryWriter w, byte[]? lut)
    {
        if (lut is { Length: 256 }) { w.Write(true); w.Write(lut); }
        else { w.Write(false); }
    }

    private static byte[] ReadOptionalLut256(BinaryReader r) => r.ReadBoolean() ? ReadBytesChecked(r, 256) : [];

    private static void WriteSelection(BinaryWriter w, SelectionMask? sel)
    {
        if (sel is null || sel.Width <= 0 || sel.Height <= 0) { w.Write(false); return; }
        w.Write(true);
        w.Write(sel.Width);
        w.Write(sel.Height);
        w.Write(sel.Coverage.Length);
        w.Write(sel.Coverage);
    }

    private static SelectionMask? ReadSelection(BinaryReader r)
    {
        if (!r.ReadBoolean()) return null;
        int sw = r.ReadInt32();
        int sh = r.ReadInt32();
        if (sw <= 0 || sw > MaxDimension || sh <= 0 || sh > MaxDimension)
            throw new InvalidDataException($"Invalid selection dimensions: {sw}x{sh}.");
        long expected = (long)sw * sh;
        int covLen = r.ReadInt32();
        if (covLen != expected || covLen > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid selection coverage length: {covLen} (expected {expected}).");
        byte[] cov = ReadBytesChecked(r, covLen);
        return new SelectionMask(sw, sh, cov);
    }

    private static void WriteAdjustment(BinaryWriter w, LayerAdjustment a)
    {
        w.Write((byte)a.Kind);
        w.Write(a.ParamA); w.Write(a.ParamB); w.Write(a.ParamC);
        w.Write(a.ParamD); w.Write(a.ParamE); w.Write(a.ParamF);
        w.Write(a.ParamG); w.Write(a.ParamH); w.Write(a.ParamI);
    }

    private static LayerAdjustment ReadAdjustment(BinaryReader r) => new()
    {
        Kind = ReadEnum<LayerAdjustmentKind>(r, "LayerAdjustmentKind"),
        ParamA = ReadFiniteSingle(r, "ParamA"), ParamB = ReadFiniteSingle(r, "ParamB"), ParamC = ReadFiniteSingle(r, "ParamC"),
        ParamD = ReadFiniteSingle(r, "ParamD"), ParamE = ReadFiniteSingle(r, "ParamE"), ParamF = ReadFiniteSingle(r, "ParamF"),
        ParamG = ReadFiniteSingle(r, "ParamG"), ParamH = ReadFiniteSingle(r, "ParamH"), ParamI = ReadFiniteSingle(r, "ParamI")
    };

    private static void WriteTextStyle(BinaryWriter w, TextStyle s)
    {
        w.Write(s.FontFamily ?? "Segoe UI");
        w.Write(s.Size); WriteColor(w, s.Color); w.Write(s.Weight);
        w.Write(s.Italic); w.Write(s.Underline); w.Write(s.Strikethrough);
        w.Write((byte)s.Align); w.Write((byte)s.Direction);
        w.Write(s.WordWrap); w.Write(s.Ellipsis);
        w.Write(s.LineHeight); w.Write(s.LetterSpacing); w.Write((int)s.Features);
        WriteColor(w, s.ShadowColor); w.Write(s.ShadowOffsetX); w.Write(s.ShadowOffsetY);
        WriteColor(w, s.OutlineColor); w.Write(s.OutlineWidth);
    }

    private static TextStyle ReadTextStyle(BinaryReader r) => new(
        r.ReadString(), ReadFiniteSingle(r, "FontSize"), ReadColor(r), r.ReadInt32(),
        r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean(),
        ReadEnum<TextAlign>(r, "TextAlign"), ReadEnum<TextDirection>(r, "TextDirection"),
        r.ReadBoolean(), r.ReadBoolean(),
        ReadFiniteSingle(r, "LineHeight"), ReadFiniteSingle(r, "LetterSpacing"), (OpenTypeFeatures)r.ReadInt32(),
        ReadColor(r), ReadFiniteSingle(r, "ShadowOffsetX"), ReadFiniteSingle(r, "ShadowOffsetY"),
        ReadColor(r), ReadFiniteSingle(r, "OutlineWidth"));

    private static void WriteBoolAnd<T>(BinaryWriter w, T? value, Action<T> write) where T : class
    {
        if (value is null) { w.Write(false); return; }
        w.Write(true);
        write(value);
    }

    private static void WriteColor(BinaryWriter w, Color c) { w.Write(c.R); w.Write(c.G); w.Write(c.B); w.Write(c.A); }
    private static Color ReadColor(BinaryReader r) => new(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
    private static void WriteRectF(BinaryWriter w, RectF rect) { w.Write(rect.X); w.Write(rect.Y); w.Write(rect.Width); w.Write(rect.Height); }
    private static RectF ReadRectF(BinaryReader r) => new(ReadFiniteSingle(r, "RectX"), ReadFiniteSingle(r, "RectY"), ReadFiniteSingle(r, "RectW"), ReadFiniteSingle(r, "RectH"));
    private static void WriteTransform(BinaryWriter w, Transform2D t) { w.Write(t.M11); w.Write(t.M12); w.Write(t.M21); w.Write(t.M22); w.Write(t.Tx); w.Write(t.Ty); }
    private static Transform2D ReadTransform(BinaryReader r) => new(
        ReadFiniteSingle(r, "M11"), ReadFiniteSingle(r, "M12"), ReadFiniteSingle(r, "M21"),
        ReadFiniteSingle(r, "M22"), ReadFiniteSingle(r, "Tx"), ReadFiniteSingle(r, "Ty"));

    private static float ReadFiniteSingle(BinaryReader r, string fieldName)
    {
        float v = r.ReadSingle();
        if (!float.IsFinite(v))
            throw new InvalidDataException($"Non-finite float value in MLD field '{fieldName}'.");
        return v;
    }

    private static TEnum ReadEnum<TEnum>(BinaryReader r, string fieldName) where TEnum : struct, Enum
    {
        byte raw = r.ReadByte();
        TEnum val = (TEnum)Enum.ToObject(typeof(TEnum), raw);
        if (!Enum.IsDefined(val))
            throw new InvalidDataException($"Invalid enum value {raw} for MLD field '{fieldName}'.");
        return val;
    }

    private static byte[] ReadBytesChecked(BinaryReader r, int count)
    {
        byte[] data = r.ReadBytes(count);
        if (data.Length != count) throw new InvalidDataException("Unexpected end of MLD payload.");
        return data;
    }

    private static byte[] ReadExact(Stream stream, int count, string errorMessage)
    {
        byte[] buffer = new byte[count];
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n <= 0) throw new InvalidDataException(errorMessage);
            total += n;
        }
        return buffer;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
