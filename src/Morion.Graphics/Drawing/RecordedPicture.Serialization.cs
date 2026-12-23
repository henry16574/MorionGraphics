using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private const int MaxSerializedCount = 16_777_216;
    private const int CurrentFormatVersion = 3;

    public void Serialize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var w = new FastBinaryWriter(4096);
        try
        {
            w.WriteUInt32(0x4349504Du); // "MPIC"
            w.WriteInt32(CurrentFormatVersion); // Format version 3 (full resources, DrawOp fields, Paint ColorF, all Shader types + LocalMatrix)
            WriteRectF(ref w, CullRect);

            w.WriteInt32(_stops.Length);
            for (int i = 0; i < _stops.Length; i++)
            {
                w.WriteSingle(_stops[i].Offset);
                WriteColor(ref w, _stops[i].Color);
            }

            w.WriteInt32(_points.Length);
            if (_points.Length > 0)
            {
                if (BitConverter.IsLittleEndian)
                {
                    w.WriteBytes(MemoryMarshal.AsBytes(_points.AsSpan()));
                }
                else
                {
                    for (int i = 0; i < _points.Length; i++) { w.WriteSingle(_points[i].X); w.WriteSingle(_points[i].Y); }
                }
            }

            if (_chars.Length > 0)
            {
                int utfLen = Encoding.UTF8.GetByteCount(_chars);
                w.WriteInt32(utfLen);
                Span<byte> utfDst = w.ReserveSpan(utfLen);
                Encoding.UTF8.GetBytes(_chars, utfDst);
            }
            else
            {
                w.WriteInt32(0);
            }

            w.WriteInt32(_images.Length);
            for (int i = 0; i < _images.Length; i++)
            {
                RgbaImage img = _images[i];
                byte[] png = ImageCodec.EncodePng(img.Pixels, img.Width, img.Height);
                w.WriteInt32(png.Length);
                w.WriteBytes(png);
            }

            w.WriteInt32(_paths.Length);
            for (int i = 0; i < _paths.Length; i++) WritePath(ref w, _paths[i]);

            w.WriteInt32(_roundRects.Length);
            for (int i = 0; i < _roundRects.Length; i++)
            {
                RoundRect outer = _roundRects[i].Outer;
                RoundRect inner = _roundRects[i].Inner;
                WriteRoundRect(ref w, in outer);
                WriteRoundRect(ref w, in inner);
            }

            w.WriteInt32(_matrices.Length);
            for (int i = 0; i < _matrices.Length; i++)
            {
                Matrix3x3 m = _matrices[i];
                w.WriteSingle(m.ScaleX); w.WriteSingle(m.SkewX); w.WriteSingle(m.TransX);
                w.WriteSingle(m.SkewY); w.WriteSingle(m.ScaleY); w.WriteSingle(m.TransY);
                w.WriteSingle(m.Persp0); w.WriteSingle(m.Persp1); w.WriteSingle(m.Persp2);
            }

            w.WriteInt32(_samplings.Length);
            for (int i = 0; i < _samplings.Length; i++)
            {
                SamplingOptions s = _samplings[i];
                w.WriteByte((byte)s.Filter); w.WriteByte((byte)s.Mipmap); w.WriteBool(s.UseCubic);
                w.WriteSingle(s.Cubic.B); w.WriteSingle(s.Cubic.C);
            }

            w.WriteInt32(_paints.Length);
            for (int i = 0; i < _paints.Length; i++) WritePaintV3(ref w, _paints[i]);

            w.WriteInt32(_qrMatrices.Length);
            for (int i = 0; i < _qrMatrices.Length; i++)
            {
                QrCodeMatrix qm = _qrMatrices[i];
                w.WriteInt32(qm.Version); w.WriteInt32(qm.Size);
                int modLen = qm.Modules?.Length ?? 0;
                w.WriteInt32(modLen);
                for (int m = 0; m < modLen; m++) w.WriteBool(qm.Modules![m]);
            }

            w.WriteInt32(_colors.Length);
            for (int i = 0; i < _colors.Length; i++) WriteColor(ref w, _colors[i]);

            w.WriteInt32(_indices.Length);
            if (_indices.Length > 0)
            {
                if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(_indices.AsSpan()));
                else for (int i = 0; i < _indices.Length; i++) w.WriteInt32(_indices[i]);
            }

            w.WriteInt32(_vertexSlices.Length);
            for (int i = 0; i < _vertexSlices.Length; i++)
            {
                CommandBuffer.VerticesSlice vs = _vertexSlices[i];
                w.WriteByte((byte)vs.Mode);
                w.WriteInt32(vs.PosOff); w.WriteInt32(vs.PosLen);
                w.WriteInt32(vs.ColorOff); w.WriteInt32(vs.ColorLen);
                w.WriteInt32(vs.TexOff); w.WriteInt32(vs.TexLen);
                w.WriteInt32(vs.IdxOff); w.WriteInt32(vs.IdxLen);
            }

            w.WriteInt32(_vertices.Length);
            for (int i = 0; i < _vertices.Length; i++)
            {
                CommandBuffer.VerticesPayload vp = _vertices[i];
                w.WriteByte((byte)vp.Mode);
                WritePointsArray(ref w, vp.Positions);
                Color[] vpColors = vp.Colors ?? [];
                w.WriteInt32(vpColors.Length);
                for (int k = 0; k < vpColors.Length; k++) WriteColor(ref w, vpColors[k]);
                WritePointsArray(ref w, vp.TexCoords);
                ushort[] vpIdx = vp.Indices ?? [];
                w.WriteInt32(vpIdx.Length);
                for (int k = 0; k < vpIdx.Length; k++) w.WriteInt32(vpIdx[k]);
            }

            w.WriteInt32(_patches.Length);
            for (int i = 0; i < _patches.Length; i++)
            {
                CommandBuffer.PatchPayload pp = _patches[i];
                WritePointsArray(ref w, pp.Cubics12);
                Color[] ppColors = pp.CornerColors4 ?? [];
                w.WriteInt32(ppColors.Length);
                for (int k = 0; k < ppColors.Length; k++) WriteColor(ref w, ppColors[k]);
                WritePointsArray(ref w, pp.TexCoords4);
            }

            w.WriteInt32(_ops.Length);
            ReadOnlySpan<DrawOp> opsSpan = _ops;
            for (int i = 0; i < opsSpan.Length; i++) WriteOpV3(ref w, in opsSpan[i]);

            w.FlushTo(stream);
        }
        finally
        {
            w.Dispose();
        }
    }

    public static RecordedPicture Deserialize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
        {
            int pos = checked((int)ms.Position);
            int remaining = checked((int)(ms.Length - ms.Position));
            var r = new FastBinaryReader(seg.AsSpan(pos, remaining));
            RecordedPicture pic = DeserializeCore(ref r);
            ms.Position = pos + r.Position;
            return pic;
        }

        byte[] rented;
        int totalRead = 0;
        if (stream.CanSeek)
        {
            long startPos = stream.Position;
            int remaining = checked((int)(stream.Length - startPos));
            rented = ArrayPool<byte>.Shared.Rent(Math.Max(64, remaining));
            try
            {
                while (totalRead < remaining)
                {
                    int n = stream.Read(rented, totalRead, remaining - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                var r = new FastBinaryReader(rented.AsSpan(0, totalRead));
                RecordedPicture pic = DeserializeCore(ref r);
                stream.Position = startPos + r.Position;
                return pic;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        rented = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                if (totalRead == rented.Length)
                {
                    byte[] next = ArrayPool<byte>.Shared.Rent(rented.Length * 2);
                    Buffer.BlockCopy(rented, 0, next, 0, totalRead);
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = next;
                }
                int n = stream.Read(rented, totalRead, rented.Length - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }
            var r = new FastBinaryReader(rented.AsSpan(0, totalRead));
            return DeserializeCore(ref r);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int ReadBoundedCount(ref FastBinaryReader br, int minBytesPerItem = 1)
    {
        int n = br.ReadInt32();
        if (n < 0 || n > MaxSerializedCount || (long)n * minBytesPerItem > br.Remaining)
            throw new InvalidDataException($"Invalid serialized element count: {n}.");
        return n;
    }

    private static RecordedPicture DeserializeCore(ref FastBinaryReader br)
    {
        if (br.ReadUInt32() != 0x4349504Du) throw new InvalidDataException("Invalid Morion RecordedPicture magic.");
        int version = br.ReadInt32();
        if (version is < 1 or > CurrentFormatVersion)
            throw new InvalidDataException($"Unsupported Morion RecordedPicture version: {version}.");
        RectF cull = ReadRectF(ref br);

        int stopN = ReadBoundedCount(ref br, 8);
        GradientStop[] stops = stopN > 0 ? new GradientStop[stopN] : [];
        for (int i = 0; i < stopN; i++) stops[i] = new GradientStop(br.ReadSingle(), ReadColor(ref br));

        int ptN = ReadBoundedCount(ref br, 8);
        PointF[] pts = ptN > 0 ? new PointF[ptN] : [];
        if (ptN > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                br.ReadBytes(checked(ptN * 8)).CopyTo(MemoryMarshal.AsBytes(pts.AsSpan()));
            }
            else
            {
                for (int i = 0; i < ptN; i++) pts[i] = new PointF(br.ReadSingle(), br.ReadSingle());
            }
        }

        int chrLen = ReadBoundedCount(ref br, 1);
        char[] chrs;
        if (chrLen > 0)
        {
            ReadOnlySpan<byte> utfSpan = br.ReadBytes(chrLen);
            int charCount = Encoding.UTF8.GetCharCount(utfSpan);
            chrs = new char[charCount];
            Encoding.UTF8.GetChars(utfSpan, chrs);
        }
        else
        {
            chrs = [];
        }

        RgbaImage[] images = [];
        if (version >= 2)
        {
            int imgN = ReadBoundedCount(ref br, 4);
            if (imgN > 0)
            {
                images = new RgbaImage[imgN];
                for (int i = 0; i < imgN; i++)
                {
                    int pngLen = ReadBoundedCount(ref br, 1);
                    ReadOnlySpan<byte> png = br.ReadBytes(pngLen);
                    images[i] = ImageCodec.TryDecode(png, out RgbaImage? img, out _) ? img : new RgbaImage(1, 1, new byte[4]);
                }
            }
        }

        int pathN = ReadBoundedCount(ref br, 13);
        VectorPath[] paths = pathN > 0 ? new VectorPath[pathN] : [];
        for (int i = 0; i < pathN; i++) paths[i] = ReadPath(ref br);

        CommandBuffer.RoundRectPairPayload[] roundRects = [];
        Matrix3x3[] matrices = [];
        SamplingOptions[] samplings = [];
        if (version >= 2)
        {
            int rrN = ReadBoundedCount(ref br, 48);
            if (rrN > 0)
            {
                roundRects = new CommandBuffer.RoundRectPairPayload[rrN];
                for (int i = 0; i < rrN; i++) roundRects[i] = new(ReadRoundRect(ref br), ReadRoundRect(ref br));
            }
            int matN = ReadBoundedCount(ref br, 36);
            if (matN > 0)
            {
                matrices = new Matrix3x3[matN];
                for (int i = 0; i < matN; i++)
                    matrices[i] = new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            }
            int sN = ReadBoundedCount(ref br, 11);
            if (sN > 0)
            {
                samplings = new SamplingOptions[sN];
                for (int i = 0; i < sN; i++)
                    samplings[i] = new((FilterMode)br.ReadByte(), (MipmapMode)br.ReadByte(), br.ReadBool(), new CubicResampler(br.ReadSingle(), br.ReadSingle()));
            }
        }

        int pntN = ReadBoundedCount(ref br, 16);
        Paint[] paints = pntN > 0 ? new Paint[pntN] : [];
        for (int i = 0; i < pntN; i++)
            paints[i] = version >= 3 ? ReadPaintV3(ref br) : (version == 2 ? ReadPaintV2(ref br) : ReadPaintV1(ref br));

        QrCodeMatrix[] qrMatrices = [];
        Color[] colors = [];
        ushort[] indices = [];
        CommandBuffer.VerticesSlice[] vertexSlices = [];
        CommandBuffer.VerticesPayload[] vertices = [];
        CommandBuffer.PatchPayload[] patches = [];
        if (version >= 3)
        {
            int qrN = ReadBoundedCount(ref br, 12);
            if (qrN > 0)
            {
                qrMatrices = new QrCodeMatrix[qrN];
                for (int i = 0; i < qrN; i++)
                {
                    int qVer = br.ReadInt32(), qSize = br.ReadInt32();
                    int modLen = ReadBoundedCount(ref br, 1);
                    bool[] mods = modLen > 0 ? new bool[modLen] : [];
                    for (int m = 0; m < modLen; m++) mods[m] = br.ReadBool();
                    qrMatrices[i] = new QrCodeMatrix(qVer, qSize, mods);
                }
            }
            int colN = ReadBoundedCount(ref br, 4);
            if (colN > 0)
            {
                colors = new Color[colN];
                for (int i = 0; i < colN; i++) colors[i] = ReadColor(ref br);
            }
            int idxN = ReadBoundedCount(ref br, BitConverter.IsLittleEndian ? 2 : 4);
            if (idxN > 0)
            {
                indices = new ushort[idxN];
                if (BitConverter.IsLittleEndian) br.ReadBytes(checked(idxN * 2)).CopyTo(MemoryMarshal.AsBytes(indices.AsSpan()));
                else for (int i = 0; i < idxN; i++) indices[i] = (ushort)br.ReadInt32();
            }
            int vsN = ReadBoundedCount(ref br, 33);
            if (vsN > 0)
            {
                vertexSlices = new CommandBuffer.VerticesSlice[vsN];
                for (int i = 0; i < vsN; i++)
                    vertexSlices[i] = new((VertexMode)br.ReadByte(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
            }
            int vN = ReadBoundedCount(ref br, 17);
            if (vN > 0)
            {
                vertices = new CommandBuffer.VerticesPayload[vN];
                for (int i = 0; i < vN; i++)
                {
                    var mode = (VertexMode)br.ReadByte();
                    PointF[] posArr = ReadPointsArray(ref br);
                    int cLen = ReadBoundedCount(ref br, 4);
                    Color[] cArr = cLen > 0 ? new Color[cLen] : [];
                    for (int k = 0; k < cLen; k++) cArr[k] = ReadColor(ref br);
                    PointF[] tArr = ReadPointsArray(ref br);
                    int iLen = ReadBoundedCount(ref br, 4);
                    ushort[] iArr = iLen > 0 ? new ushort[iLen] : [];
                    for (int k = 0; k < iLen; k++) iArr[k] = (ushort)br.ReadInt32();
                    vertices[i] = new(mode, posArr, cArr, tArr, iArr);
                }
            }
            int ppN = ReadBoundedCount(ref br, 12);
            if (ppN > 0)
            {
                patches = new CommandBuffer.PatchPayload[ppN];
                for (int i = 0; i < ppN; i++)
                {
                    PointF[] cubics = ReadPointsArray(ref br);
                    int ccLen = ReadBoundedCount(ref br, 4);
                    Color[] cc = ccLen > 0 ? new Color[ccLen] : [];
                    for (int k = 0; k < ccLen; k++) cc[k] = ReadColor(ref br);
                    PointF[] tex = ReadPointsArray(ref br);
                    patches[i] = new(cubics, cc, tex);
                }
            }
        }

        int opN = ReadBoundedCount(ref br, 16);
        DrawOp[] ops = opN > 0 ? new DrawOp[opN] : [];
        for (int i = 0; i < opN; i++)
        {
            ops[i] = version >= 3 ? ReadOpV3(ref br) : ReadOp(ref br);
        }
        return new RecordedPicture(cull, ops, stops, pts, chrs, images, paths, paints, [], [], roundRects, matrices, samplings, vertices, patches, [], [], [], qrMatrices, vertexSlices, colors, indices);
    }

    private static void WritePaintV3(ref FastBinaryWriter w, Paint p)
    {
        WritePaintV2(ref w, p);
        w.WriteBool(p.ColorF.HasValue);
        if (p.ColorF is { } cf) { w.WriteSingle(cf.R); w.WriteSingle(cf.G); w.WriteSingle(cf.B); w.WriteSingle(cf.A); }
    }

    private static Paint ReadPaintV3(ref FastBinaryReader br)
    {
        Paint p = ReadPaintV2(ref br, v3Shader: true);
        if (br.ReadBool()) p.ColorF = new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        return p;
    }

    private static void WritePaintV2(ref FastBinaryWriter w, Paint p)
    {
        WriteColor(ref w, p.Color);
        w.WriteBool(p.IsStroke); w.WriteSingle(p.StrokeWidth); w.WriteByte((byte)p.StrokeCap); w.WriteByte((byte)p.StrokeJoin);
        w.WriteSingle(p.MiterLimit); w.WriteBool(p.Antialias); w.WriteByte((byte)p.BlendMode);
        WriteShader(ref w, p.Shader);
        if (p.MaskFilter is BlurMaskFilter bmf) { w.WriteByte(1); w.WriteByte((byte)bmf.Style); w.WriteSingle(bmf.Sigma); }
        else w.WriteByte(0);
        if (p.PathEffect is DashPathEffect dpe)
        {
            w.WriteByte(1);
            w.WriteSingle(dpe.Phase);
            w.WriteInt32(dpe.Intervals.Length);
            for (int i = 0; i < dpe.Intervals.Length; i++) w.WriteSingle(dpe.Intervals[i]);
        }
        else w.WriteByte(0);
    }

    private static Paint ReadPaintV1(ref FastBinaryReader br) => new()
    {
        Color = ReadColor(ref br), IsStroke = br.ReadBool(), StrokeWidth = br.ReadSingle(),
        StrokeCap = (StrokeCap)br.ReadByte(), StrokeJoin = (StrokeJoin)br.ReadByte(),
        MiterLimit = br.ReadSingle(), Antialias = br.ReadBool()
    };

    private static Paint ReadPaintV2(ref FastBinaryReader br, bool v3Shader = false)
    {
        var p = new Paint
        {
            Color = ReadColor(ref br), IsStroke = br.ReadBool(), StrokeWidth = br.ReadSingle(),
            StrokeCap = (StrokeCap)br.ReadByte(), StrokeJoin = (StrokeJoin)br.ReadByte(),
            MiterLimit = br.ReadSingle(), Antialias = br.ReadBool(),
            BlendMode = (BlendMode)br.ReadByte(),
            Shader = ReadShader(ref br, v3Shader)
        };
        if (br.ReadByte() == 1) p.MaskFilter = MaskFilter.CreateBlur((BlurStyle)br.ReadByte(), br.ReadSingle());
        if (br.ReadByte() == 1)
        {
            float phase = br.ReadSingle();
            int len = ReadBoundedCount(ref br, 4);
            float[] intervals = new float[len];
            for (int i = 0; i < len; i++) intervals[i] = br.ReadSingle();
            p.PathEffect = new DashPathEffect(intervals, phase);
        }
        return p;
    }

    private static void WriteShader(ref FastBinaryWriter w, Shader? shader)
    {
        if (shader is null) { w.WriteByte(0); return; }
        switch (shader)
        {
            case SolidColorShader sc:
                w.WriteByte(1); w.WriteSingle(sc.Color.R); w.WriteSingle(sc.Color.G); w.WriteSingle(sc.Color.B); w.WriteSingle(sc.Color.A);
                break;
            case LinearGradientShader lg:
                w.WriteByte(2); w.WriteSingle(lg.Start.X); w.WriteSingle(lg.Start.Y); w.WriteSingle(lg.End.X); w.WriteSingle(lg.End.Y);
                w.WriteByte((byte)lg.TileMode); WriteStops(ref w, lg.Stops);
                break;
            case RadialGradientShader rg:
                w.WriteByte(3); w.WriteSingle(rg.Center.X); w.WriteSingle(rg.Center.Y); w.WriteSingle(rg.Radius);
                w.WriteByte((byte)rg.TileMode); WriteStops(ref w, rg.Stops);
                break;
            case SweepGradientShader sg:
                w.WriteByte(4); w.WriteSingle(sg.Center.X); w.WriteSingle(sg.Center.Y);
                w.WriteSingle(sg.StartAngleDegrees); w.WriteSingle(sg.EndAngleDegrees); w.WriteByte((byte)sg.TileMode); WriteStops(ref w, sg.Stops);
                break;
            case PerlinNoiseShader pn:
                w.WriteByte(5); w.WriteSingle(pn.BaseFrequencyX); w.WriteSingle(pn.BaseFrequencyY); w.WriteInt32(pn.Octaves); w.WriteSingle(pn.Seed); w.WriteBool(pn.IsTurbulence);
                break;
            case RuntimeShader rs when rs.SkslSource is not null:
                w.WriteByte(6); w.WriteString(rs.SkslSource);
                w.WriteInt32(rs.FloatUniforms.Count); foreach (var u in rs.FloatUniforms) { w.WriteString(u.Key); w.WriteSingle(u.Value); }
                w.WriteInt32(rs.VecUniforms.Count); foreach (var u in rs.VecUniforms) { w.WriteString(u.Key); w.WriteSingle(u.Value.R); w.WriteSingle(u.Value.G); w.WriteSingle(u.Value.B); w.WriteSingle(u.Value.A); }
                break;
            case TwoPointConicalGradientShader cg:
                w.WriteByte(7); w.WriteSingle(cg.Start.X); w.WriteSingle(cg.Start.Y); w.WriteSingle(cg.StartRadius);
                w.WriteSingle(cg.End.X); w.WriteSingle(cg.End.Y); w.WriteSingle(cg.EndRadius);
                w.WriteByte((byte)cg.TileMode); WriteStops(ref w, cg.Stops);
                break;
            case ImagePatternShader ip:
                w.WriteByte(8);
                byte[] ipPng = ImageCodec.EncodePng(ip.Image.Pixels, ip.Image.Width, ip.Image.Height);
                w.WriteInt32(ipPng.Length); w.WriteBytes(ipPng);
                w.WriteByte((byte)ip.TileX); w.WriteByte((byte)ip.TileY);
                w.WriteByte((byte)ip.Sampling.Filter); w.WriteByte((byte)ip.Sampling.Mipmap);
                w.WriteBool(ip.Sampling.UseCubic); w.WriteSingle(ip.Sampling.Cubic.B); w.WriteSingle(ip.Sampling.Cubic.C);
                break;
            case ComposeBlendShader cb:
                w.WriteByte(9); w.WriteByte((byte)cb.Mode); WriteShader(ref w, cb.Dst); WriteShader(ref w, cb.Src);
                break;
            default:
                w.WriteByte(0);
                return;
        }
        bool hasLocal = !shader.LocalMatrix.IsIdentity;
        w.WriteBool(hasLocal);
        if (hasLocal)
        {
            Transform2D lm = shader.LocalMatrix;
            w.WriteSingle(lm.M11); w.WriteSingle(lm.M12); w.WriteSingle(lm.M21); w.WriteSingle(lm.M22); w.WriteSingle(lm.Tx); w.WriteSingle(lm.Ty);
        }
    }

    private static Shader? ReadShader(ref FastBinaryReader br, bool v3Shader = false, int depth = 0)
    {
        if (depth > 16) throw new InvalidDataException("Shader nesting depth exceeded.");
        byte tag = br.ReadByte();
        if (tag == 0) return null;

        Shader? s = tag switch
        {
            1 => new SolidColorShader(new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle())),
            2 => ReadLinearShader(ref br),
            3 => ReadRadialShader(ref br),
            4 => ReadSweepShader(ref br),
            5 => new PerlinNoiseShader(br.ReadSingle(), br.ReadSingle(), br.ReadInt32(), br.ReadSingle(), br.ReadBool(), null),
            6 => ReadRuntimeShader(ref br),
            7 when v3Shader => ReadConicalShader(ref br),
            8 when v3Shader => ReadImagePatternShader(ref br),
            9 when v3Shader => ReadComposeShader(ref br, depth + 1),
            _ => null
        };
        if (v3Shader && s is not null && br.ReadBool())
        {
            var lm = new Transform2D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            s.SetLocalMatrix(in lm);
        }
        return s;
    }

    private static LinearGradientShader ReadLinearShader(ref FastBinaryReader br) =>
        new(new PointF(br.ReadSingle(), br.ReadSingle()), new PointF(br.ReadSingle(), br.ReadSingle()), ReadStops(ref br, out TileMode tile), tile);

    private static RadialGradientShader ReadRadialShader(ref FastBinaryReader br) =>
        new(new PointF(br.ReadSingle(), br.ReadSingle()), br.ReadSingle(), ReadStops(ref br, out TileMode tile), tile);

    private static SweepGradientShader ReadSweepShader(ref FastBinaryReader br)
    {
        var center = new PointF(br.ReadSingle(), br.ReadSingle());
        float startDeg = br.ReadSingle(), endDeg = br.ReadSingle();
        GradientStop[] stops = ReadStops(ref br, out TileMode tile);
        return new SweepGradientShader(center, stops, startDeg, endDeg, tile);
    }

    private static TwoPointConicalGradientShader ReadConicalShader(ref FastBinaryReader br)
    {
        var s = new PointF(br.ReadSingle(), br.ReadSingle()); float sr = br.ReadSingle();
        var e = new PointF(br.ReadSingle(), br.ReadSingle()); float er = br.ReadSingle();
        GradientStop[] stops = ReadStops(ref br, out TileMode tile);
        return new TwoPointConicalGradientShader(s, sr, e, er, stops, tile);
    }

    private static ImagePatternShader ReadImagePatternShader(ref FastBinaryReader br)
    {
        int pngLen = ReadBoundedCount(ref br, 1);
        ReadOnlySpan<byte> png = br.ReadBytes(pngLen);
        RgbaImage img = ImageCodec.TryDecode(png, out RgbaImage? dec, out _) ? dec : new RgbaImage(1, 1, new byte[4]);
        var tx = (TileMode)br.ReadByte(); var ty = (TileMode)br.ReadByte();
        var samp = new SamplingOptions((FilterMode)br.ReadByte(), (MipmapMode)br.ReadByte(), br.ReadBool(), new CubicResampler(br.ReadSingle(), br.ReadSingle()));
        return new ImagePatternShader(img, tx, ty, samp);
    }

    private static ComposeBlendShader? ReadComposeShader(ref FastBinaryReader br, int depth)
    {
        var mode = (BlendMode)br.ReadByte();
        Shader? dst = ReadShader(ref br, v3Shader: true, depth);
        Shader? src = ReadShader(ref br, v3Shader: true, depth);
        return dst is not null && src is not null ? new ComposeBlendShader(dst, src, mode) : null;
    }

    private static GradientStop[] ReadStops(ref FastBinaryReader br, out TileMode tile)
    {
        tile = (TileMode)br.ReadByte();
        return ReadStops(ref br);
    }

    private static void WritePointsArray(ref FastBinaryWriter w, PointF[]? pts)
    {
        if (pts is null || pts.Length == 0) { w.WriteInt32(0); return; }
        w.WriteInt32(pts.Length);
        if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(pts.AsSpan()));
        else for (int i = 0; i < pts.Length; i++) { w.WriteSingle(pts[i].X); w.WriteSingle(pts[i].Y); }
    }

    private static PointF[] ReadPointsArray(ref FastBinaryReader br)
    {
        int n = ReadBoundedCount(ref br, 8);
        if (n == 0) return [];
        var arr = new PointF[n];
        if (BitConverter.IsLittleEndian) br.ReadBytes(checked(n * 8)).CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
        else for (int i = 0; i < n; i++) arr[i] = new PointF(br.ReadSingle(), br.ReadSingle());
        return arr;
    }

    private static RuntimeShader? ReadRuntimeShader(ref FastBinaryReader br)
    {
        string sksl = br.ReadString();
        bool ok = RuntimeShader.TryCompileSksl(sksl, out RuntimeShader? rs, out _);
        int fn = ReadBoundedCount(ref br, 5);
        for (int i = 0; i < fn; i++) { string k = br.ReadString(); float v = br.ReadSingle(); rs?.SetUniform(k, v); }
        int vn = ReadBoundedCount(ref br, 17);
        for (int i = 0; i < vn; i++) { string k = br.ReadString(); float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle(), w = br.ReadSingle(); rs?.SetUniform(k, x, y, z, w); }
        return ok ? rs : null;
    }

    private static void WriteStops(ref FastBinaryWriter w, IReadOnlyList<GradientStop> stops)
    {
        w.WriteInt32(stops.Count);
        for (int i = 0; i < stops.Count; i++) { w.WriteSingle(stops[i].Offset); WriteColor(ref w, stops[i].Color); }
    }

    private static GradientStop[] ReadStops(ref FastBinaryReader br)
    {
        int n = ReadBoundedCount(ref br, 8);
        GradientStop[] arr = n > 0 ? new GradientStop[n] : [];
        for (int i = 0; i < n; i++) arr[i] = new GradientStop(br.ReadSingle(), ReadColor(ref br));
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteColor(ref FastBinaryWriter w, Color c)
    {
        Span<byte> s = w.ReserveSpan(4);
        s[0] = c.R; s[1] = c.G; s[2] = c.B; s[3] = c.A;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color ReadColor(ref FastBinaryReader br)
    {
        ReadOnlySpan<byte> s = br.ReadBytes(4);
        return new Color(s[0], s[1], s[2], s[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRectF(ref FastBinaryWriter w, RectF r)
    {
        w.WriteSingle(r.X); w.WriteSingle(r.Y); w.WriteSingle(r.Width); w.WriteSingle(r.Height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RectF ReadRectF(ref FastBinaryReader br) =>
        new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

    private static void WriteRoundRect(ref FastBinaryWriter w, in RoundRect rr)
    {
        WriteRectF(ref w, rr.Rect);
        w.WriteSingle(rr.TopLeft.Rx); w.WriteSingle(rr.TopLeft.Ry);
        w.WriteSingle(rr.TopRight.Rx); w.WriteSingle(rr.TopRight.Ry);
        w.WriteSingle(rr.BottomRight.Rx); w.WriteSingle(rr.BottomRight.Ry);
        w.WriteSingle(rr.BottomLeft.Rx); w.WriteSingle(rr.BottomLeft.Ry);
    }

    private static RoundRect ReadRoundRect(ref FastBinaryReader br) => new(
        ReadRectF(ref br),
        new CornerRadius(br.ReadSingle(), br.ReadSingle()),
        new CornerRadius(br.ReadSingle(), br.ReadSingle()),
        new CornerRadius(br.ReadSingle(), br.ReadSingle()),
        new CornerRadius(br.ReadSingle(), br.ReadSingle()));

    private static void WritePath(ref FastBinaryWriter w, VectorPath path)
    {
        w.WriteByte((byte)path.FillType);
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        w.WriteInt32(verbs.Length);
        if (!verbs.IsEmpty) w.WriteBytes(MemoryMarshal.AsBytes(verbs));

        ReadOnlySpan<PointF> pts = path.PointsSpan;
        w.WriteInt32(pts.Length);
        if (!pts.IsEmpty)
        {
            if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(pts));
            else for (int i = 0; i < pts.Length; i++) { w.WriteSingle(pts[i].X); w.WriteSingle(pts[i].Y); }
        }

        ReadOnlySpan<float> ws = path.ConicWeightsSpan;
        w.WriteInt32(ws.Length);
        if (!ws.IsEmpty)
        {
            if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(ws));
            else for (int i = 0; i < ws.Length; i++) w.WriteSingle(ws[i]);
        }
    }

    private static VectorPath ReadPath(ref FastBinaryReader br)
    {
        var fillType = (PathFillType)br.ReadByte();
        int vCnt = ReadBoundedCount(ref br, 1);
        ReadOnlySpan<PathVerb> verbs = vCnt > 0 ? MemoryMarshal.Cast<byte, PathVerb>(br.ReadBytes(vCnt)) : [];

        int pCnt = ReadBoundedCount(ref br, 8);
        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<PointF> pts = pCnt > 0 ? MemoryMarshal.Cast<byte, PointF>(br.ReadBytes(checked(pCnt * 8))) : [];
            int wCnt = ReadBoundedCount(ref br, 4);
            ReadOnlySpan<float> ws = wCnt > 0 ? MemoryMarshal.Cast<byte, float>(br.ReadBytes(checked(wCnt * 4))) : [];
            return VectorPath.CreateFromSerialized(fillType, verbs, pts, ws);
        }

        PointF[] ptArr = pCnt > 0 ? new PointF[pCnt] : [];
        for (int k = 0; k < pCnt; k++) ptArr[k] = new PointF(br.ReadSingle(), br.ReadSingle());
        int wc = ReadBoundedCount(ref br, 4);
        float[] wArr = wc > 0 ? new float[wc] : [];
        for (int k = 0; k < wc; k++) wArr[k] = br.ReadSingle();
        return VectorPath.CreateFromSerialized(fillType, verbs, ptArr, wArr);
    }

    private static void WriteOpV3(ref FastBinaryWriter w, in DrawOp op)
    {
        WriteOp(ref w, in op);
        w.WriteByte((byte)op.BrushKind);
        w.WriteByte((byte)op.StrokeCap);
        w.WriteByte((byte)op.StrokeJoin);
        WriteColor(ref w, op.BorderOuter);
        WriteColor(ref w, op.BorderInner);
        w.WriteBool(op.FontFamily is not null);
        if (op.FontFamily is not null) w.WriteString(op.FontFamily);
    }

    private static DrawOp ReadOpV3(ref FastBinaryReader br)
    {
        DrawOp op = ReadOp(ref br);
        return op with
        {
            BrushKind = (BrushKind)br.ReadByte(),
            StrokeCap = (StrokeCap)br.ReadByte(),
            StrokeJoin = (StrokeJoin)br.ReadByte(),
            BorderOuter = ReadColor(ref br),
            BorderInner = ReadColor(ref br),
            FontFamily = br.ReadBool() ? br.ReadString() : null
        };
    }

    private static void WriteOp(ref FastBinaryWriter w, in DrawOp op)
    {
        w.WriteByte((byte)op.Kind); WriteRectF(ref w, op.Bounds); WriteRectF(ref w, op.SecondaryBounds);
        WriteColor(ref w, op.Color); WriteColor(ref w, op.SecondaryColor); WriteColor(ref w, op.ShadowColor);
        w.WriteSingle(op.Transform.M11); w.WriteSingle(op.Transform.M12); w.WriteSingle(op.Transform.M21); w.WriteSingle(op.Transform.M22); w.WriteSingle(op.Transform.Tx); w.WriteSingle(op.Transform.Ty);
        w.WriteSingle(op.CornerRadius); w.WriteSingle(op.StrokeWidth); w.WriteSingle(op.Opacity);
        w.WriteSingle(op.ScalarA); w.WriteSingle(op.ScalarB); w.WriteSingle(op.ScalarC); w.WriteSingle(op.ScalarD);
        w.WriteBool(op.FlagA); w.WriteBool(op.FlagB); w.WriteInt32(op.IntParamA); w.WriteInt32(op.IntParamB);
        w.WriteByte((byte)op.TextAlign);
        w.WriteInt32(op.DataOffset); w.WriteInt32(op.DataLength); w.WriteInt32(op.TextOffset); w.WriteInt32(op.TextLength);
        w.WriteInt32(op.ResourceIndex); w.WriteInt32(op.SecondaryResourceIndex);
    }

    private static DrawOp ReadOp(ref FastBinaryReader br) => new()
    {
        Kind = (DrawOpKind)br.ReadByte(), Bounds = ReadRectF(ref br), SecondaryBounds = ReadRectF(ref br),
        Color = ReadColor(ref br), SecondaryColor = ReadColor(ref br), ShadowColor = ReadColor(ref br),
        Transform = new Transform2D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
        CornerRadius = br.ReadSingle(), StrokeWidth = br.ReadSingle(), Opacity = br.ReadSingle(),
        ScalarA = br.ReadSingle(), ScalarB = br.ReadSingle(), ScalarC = br.ReadSingle(), ScalarD = br.ReadSingle(),
        FlagA = br.ReadBool(), FlagB = br.ReadBool(), IntParamA = br.ReadInt32(), IntParamB = br.ReadInt32(),
        TextAlign = (TextAlign)br.ReadByte(),
        DataOffset = br.ReadInt32(), DataLength = br.ReadInt32(), TextOffset = br.ReadInt32(), TextLength = br.ReadInt32(),
        ResourceIndex = br.ReadInt32(), SecondaryResourceIndex = br.ReadInt32()
    };

    private ref struct FastBinaryWriter(int initialCapacity)
    {
        private byte[] _buf = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _pos = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureCapacity(int additional)
        {
            if (_pos + additional <= _buf.Length) return;
            Grow(additional);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow(int additional)
        {
            int nextSize = Math.Max(_buf.Length * 2, _pos + additional);
            byte[] next = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(_buf, 0, next, 0, _pos);
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> ReserveSpan(int count)
        {
            EnsureCapacity(count);
            Span<byte> s = _buf.AsSpan(_pos, count);
            _pos += count;
            return s;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteByte(byte v) { EnsureCapacity(1); _buf[_pos++] = v; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBool(bool v) { EnsureCapacity(1); _buf[_pos++] = v ? (byte)1 : (byte)0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInt32(int v)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos, 4), v);
            _pos += 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUInt32(uint v)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_pos, 4), v);
            _pos += 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteSingle(float v)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), v);
            _pos += 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBytes(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            data.CopyTo(ReserveSpan(data.Length));
        }

        public void WriteString(string value)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value);
            uint u = (uint)byteCount;
            while (u > 0x7Fu) { WriteByte((byte)(u | ~0x7Fu)); u >>= 7; }
            WriteByte((byte)u);
            if (byteCount > 0) Encoding.UTF8.GetBytes(value, ReserveSpan(byteCount));
        }

        public readonly void FlushTo(Stream stream) => stream.Write(_buf, 0, _pos);

        public void Dispose()
        {
            byte[] b = _buf;
            _buf = [];
            if (b.Length > 0) ArrayPool<byte>.Shared.Return(b);
        }
    }

    private ref struct FastBinaryReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = 0;

        public readonly int Position => _pos;
        public readonly int Remaining => _data.Length - _pos;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte ReadByte()
        {
            if ((uint)_pos >= (uint)_data.Length) throw new EndOfStreamException();
            return _data[_pos++];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ReadBool() => ReadByte() != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadInt32()
        {
            if (_data.Length - _pos < 4) throw new EndOfStreamException();
            int val = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return val;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint ReadUInt32()
        {
            if (_data.Length - _pos < 4) throw new EndOfStreamException();
            uint val = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return val;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ReadSingle()
        {
            if (_data.Length - _pos < 4) throw new EndOfStreamException();
            float val = BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return val;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            if (count < 0 || count > _data.Length - _pos) throw new EndOfStreamException();
            ReadOnlySpan<byte> s = _data.Slice(_pos, count);
            _pos += count;
            return s;
        }

        public string ReadString()
        {
            int len = 0, shift = 0;
            byte b;
            do
            {
                if (shift == 35) throw new FormatException("Invalid 7-bit encoded string length.");
                b = ReadByte();
                len |= (b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            if (len < 0 || len > _data.Length - _pos) throw new InvalidDataException("Invalid serialized string length.");
            if (len == 0) return string.Empty;
            return Encoding.UTF8.GetString(ReadBytes(len));
        }
    }
}
