using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private const int MaxSerializedCount = 16_777_216;
    private const int CurrentFormatVersion = 4;

    public struct PooledBytes : IDisposable
    {
        private byte[]? _buf;
        private readonly int _len;

        public PooledBytes(byte[] buf, int len)
        {
            _buf = buf;
            _len = len;
        }

        public readonly ReadOnlySpan<byte> Span => _buf is null ? [] : _buf.AsSpan(0, _len);
        public readonly int Length => _len;

        public void Dispose()
        {
            byte[]? b = _buf;
            _buf = null;
            if (b is { Length: > 0 })
                ArrayPool<byte>.Shared.Return(b);
        }
    }

    public PooledBytes SerializeToPooled()
    {
        var w = new FastBinaryWriter(Math.Max(512, (_opCount * 140) + 128));
        try
        {
            WriteToCore(ref w);
            byte[] b = w.DetachBuffer(out int len);
            return new PooledBytes(b, len);
        }
        finally
        {
            w.Dispose();
        }
    }

    public static RecordedPicture Deserialize(ReadOnlySpan<byte> data)
    {
        var r = new FastBinaryReader(data);
        return DeserializeCore(ref r);
    }

    public void Serialize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var w = new FastBinaryWriter(Math.Max(512, (_opCount * 140) + 128));
        try
        {
            WriteToCore(ref w);
            w.FlushTo(stream);
        }
        finally
        {
            w.Dispose();
        }
    }

    private void WriteToCore(ref FastBinaryWriter w)
    {
            w.WriteUInt32(0x4349504Du); // "MPIC"
            w.WriteInt32(CurrentFormatVersion);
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
                if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(_points.AsSpan()));
                else for (int i = 0; i < _points.Length; i++) { w.WriteSingle(_points[i].X); w.WriteSingle(_points[i].Y); }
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
            for (int i = 0; i < _images.Length; i++) WritePngImage(ref w, _images[i]);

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
            for (int i = 0; i < _samplings.Length; i++) WriteSampling(ref w, in _samplings[i]);

            w.WriteInt32(_paints.Length);
            for (int i = 0; i < _paints.Length; i++) WritePaintV4(ref w, _paints[i]);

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
                else for (int i = 0; i < _indices.Length; i++) w.WriteUInt16(_indices[i]);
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

            WriteV4ExtendedResources(ref w);

            w.WriteInt32(_opCount);
            ReadOnlySpan<DrawOp> opsSpan = _ops.AsSpan(0, _opCount);
            for (int i = 0; i < opsSpan.Length; i++) WriteOpV3(ref w, in opsSpan[i]);

            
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

        const int MaxNonSeekableStreamBytes = 256 * 1024 * 1024;
        rented = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                if (totalRead >= MaxNonSeekableStreamBytes)
                    throw new InvalidDataException($"Serialized RecordedPicture stream exceeds {MaxNonSeekableStreamBytes} bytes.");
                if (totalRead == rented.Length)
                {
                    int nextLen = (int)Math.Min(MaxNonSeekableStreamBytes, checked((long)rented.Length * 2));
                    byte[] next = ArrayPool<byte>.Shared.Rent(nextLen);
                    Buffer.BlockCopy(rented, 0, next, 0, totalRead);
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = next;
                }
                int n = stream.Read(rented, totalRead, Math.Min(rented.Length, MaxNonSeekableStreamBytes) - totalRead);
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

    internal static int ReadBoundedCount(ref FastBinaryReader br, int minBytesPerItem = 1)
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
            if (BitConverter.IsLittleEndian) br.ReadBytes(checked(ptN * 8)).CopyTo(MemoryMarshal.AsBytes(pts.AsSpan()));
            else for (int i = 0; i < ptN; i++) pts[i] = new PointF(br.ReadSingle(), br.ReadSingle());
        }

        int chrLen = ReadBoundedCount(ref br, 1);
        char[] chrs;
        if (chrLen > 0)
        {
            ReadOnlySpan<byte> utfSpan = br.ReadBytes(chrLen);
            chrs = new char[Encoding.UTF8.GetCharCount(utfSpan)];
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
                for (int i = 0; i < imgN; i++) images[i] = ReadPngImage(ref br);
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
                for (int i = 0; i < sN; i++) samplings[i] = ReadSampling(ref br);
            }
        }

        int pntN = ReadBoundedCount(ref br, 16);
        Paint[] paints = pntN > 0 ? new Paint[pntN] : [];
        for (int i = 0; i < pntN; i++)
        {
            paints[i] = version switch
            {
                >= 4 => ReadPaintV4(ref br),
                3 => ReadPaintV3(ref br),
                2 => ReadPaintV2(ref br),
                _ => ReadPaintV1(ref br)
            };
        }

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
            int idxN = ReadBoundedCount(ref br, 2);
            if (idxN > 0)
            {
                indices = new ushort[idxN];
                if (BitConverter.IsLittleEndian) br.ReadBytes(checked(idxN * 2)).CopyTo(MemoryMarshal.AsBytes(indices.AsSpan()));
                else for (int i = 0; i < idxN; i++) indices[i] = br.ReadUInt16();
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

        LayerPaint[] layerPaints = [];
        Region[] regions = [];
        CommandBuffer.AtlasPayload[] atlases = [];
        CommandBuffer.LatticePayload[] lattices = [];
        TextBlob[] textBlobs = [];
        if (version >= 4)
        {
            ReadV4ExtendedResources(ref br, out layerPaints, out regions, out atlases, out lattices, out textBlobs);
        }

        int opN = ReadBoundedCount(ref br, 16);
        DrawOp[] ops = opN > 0 ? ArrayPool<DrawOp>.Shared.Rent(opN) : [];
        try
        {
            for (int i = 0; i < opN; i++)
            {
                ops[i] = version >= 3 ? ReadOpV3(ref br) : ReadOp(ref br);
            }
        }
        catch
        {
            if (ops.Length > 0)
                ArrayPool<DrawOp>.Shared.Return(ops, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<DrawOp>());
            throw;
        }
        return new RecordedPicture(cull, ops, stops, pts, chrs, images, paths, paints, layerPaints, regions, roundRects, matrices, samplings, vertices, patches, atlases, lattices, textBlobs, qrMatrices, vertexSlices, colors, indices, opN, opN > 0);
    }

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
        Transform2D opXf = op.Transform; WriteTransform2D(ref w, in opXf);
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
        Transform = ReadTransform2D(ref br),
        CornerRadius = br.ReadSingle(), StrokeWidth = br.ReadSingle(), Opacity = br.ReadSingle(),
        ScalarA = br.ReadSingle(), ScalarB = br.ReadSingle(), ScalarC = br.ReadSingle(), ScalarD = br.ReadSingle(),
        FlagA = br.ReadBool(), FlagB = br.ReadBool(), IntParamA = br.ReadInt32(), IntParamB = br.ReadInt32(),
        TextAlign = (TextAlign)br.ReadByte(),
        DataOffset = br.ReadInt32(), DataLength = br.ReadInt32(), TextOffset = br.ReadInt32(), TextLength = br.ReadInt32(),
        ResourceIndex = br.ReadInt32(), SecondaryResourceIndex = br.ReadInt32()
    };

    internal ref struct FastBinaryWriter(int initialCapacity)
    {
        private byte[] _buf = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _pos = 0;

        public readonly ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _pos);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureCapacity(int additional)
        {
            if (checked(_pos + additional) <= _buf.Length) return;
            Grow(additional);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow(int additional)
        {
            int required = checked(_pos + additional);
            long doubled = (long)_buf.Length * 2L;
            int nextSize = (int)Math.Min(int.MaxValue, Math.Max(doubled, required));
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUInt16(ushort v)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(ReserveSpan(2), v);
        }

        public byte[] DetachBuffer(out int length)
        {
            byte[] b = _buf;
            length = _pos;
            _buf = [];
            _pos = 0;
            return b;
        }

        public readonly void FlushTo(Stream stream)
        {
            if (stream is MemoryStream mem && mem.CanWrite)
            {
                int req = checked((int)mem.Position + _pos);
                if (mem.Capacity < req) mem.Capacity = req;
            }
            stream.Write(_buf, 0, _pos);
        }

        public void Dispose()
        {
            byte[] b = _buf;
            _buf = [];
            if (b.Length > 0) ArrayPool<byte>.Shared.Return(b);
        }
    }

    internal ref struct FastBinaryReader(ReadOnlySpan<byte> data)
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
        public ushort ReadUInt16()
        {
            if (_data.Length - _pos < 2) throw new EndOfStreamException();
            ushort val = BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(_pos, 2));
            _pos += 2;
            return val;
        }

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
