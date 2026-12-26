using Morion.Graphics.Surface;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    internal static void WriteShader(ref FastBinaryWriter w, Shader? shader)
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
                w.WriteByte(8); WritePngImage(ref w, ip.Image); w.WriteByte((byte)ip.TileX); w.WriteByte((byte)ip.TileY);
                SamplingOptions ipSamp = ip.Sampling; WriteSampling(ref w, in ipSamp);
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
        if (hasLocal) { Transform2D lm = shader.LocalMatrix; WriteTransform2D(ref w, in lm); }
    }

    internal static Shader? ReadShader(ref FastBinaryReader br, bool v3Shader = false, int depth = 0)
    {
        if (depth > 16) throw new InvalidDataException("Shader nesting depth exceeded.");
        byte tag = br.ReadByte();
        if (tag == 0) return null;

        Shader? s = tag switch
        {
            1 => new SolidColorShader(new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle())),
            2 => new LinearGradientShader(new PointF(br.ReadSingle(), br.ReadSingle()), new PointF(br.ReadSingle(), br.ReadSingle()), ReadStops(ref br, out TileMode lTile), lTile),
            3 => new RadialGradientShader(new PointF(br.ReadSingle(), br.ReadSingle()), br.ReadSingle(), ReadStops(ref br, out TileMode rTile), rTile),
            4 => ReadSweepShader(ref br),
            5 => new PerlinNoiseShader(br.ReadSingle(), br.ReadSingle(), br.ReadInt32(), br.ReadSingle(), br.ReadBool(), null),
            6 => ReadRuntimeShader(ref br),
            7 when v3Shader => ReadConicalShader(ref br),
            8 when v3Shader => ReadImagePatternShader(ref br),
            9 when v3Shader => ReadComposeShader(ref br, depth + 1),
            _ => throw new InvalidDataException($"Unknown serialized shader tag: {tag}.")
        };
        if (v3Shader && br.ReadBool())
        {
            Transform2D lm = ReadTransform2D(ref br);
            s?.SetLocalMatrix(in lm);
        }
        return s;
    }

    private static SweepGradientShader ReadSweepShader(ref FastBinaryReader br)
    {
        var center = new PointF(br.ReadSingle(), br.ReadSingle());
        float startDeg = br.ReadSingle(), endDeg = br.ReadSingle();
        return new SweepGradientShader(center, ReadStops(ref br, out TileMode tile), startDeg, endDeg, tile);
    }

    private static TwoPointConicalGradientShader ReadConicalShader(ref FastBinaryReader br)
    {
        var s = new PointF(br.ReadSingle(), br.ReadSingle()); float sr = br.ReadSingle();
        var e = new PointF(br.ReadSingle(), br.ReadSingle()); float er = br.ReadSingle();
        return new TwoPointConicalGradientShader(s, sr, e, er, ReadStops(ref br, out TileMode tile), tile);
    }

    private static ImagePatternShader ReadImagePatternShader(ref FastBinaryReader br)
    {
        RgbaImage img = ReadPngImage(ref br);
        var tx = (TileMode)br.ReadByte(); var ty = (TileMode)br.ReadByte();
        return new ImagePatternShader(img, tx, ty, ReadSampling(ref br));
    }

    private static ComposeBlendShader? ReadComposeShader(ref FastBinaryReader br, int depth)
    {
        var mode = (BlendMode)br.ReadByte();
        Shader? dst = ReadShader(ref br, v3Shader: true, depth);
        Shader? src = ReadShader(ref br, v3Shader: true, depth);
        return dst is not null && src is not null ? new ComposeBlendShader(dst, src, mode) : null;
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

    private static GradientStop[] ReadStops(ref FastBinaryReader br, out TileMode tile)
    {
        tile = (TileMode)br.ReadByte();
        int n = ReadBoundedCount(ref br, 8);
        GradientStop[] arr = n > 0 ? new GradientStop[n] : [];
        for (int i = 0; i < n; i++) arr[i] = new GradientStop(br.ReadSingle(), ReadColor(ref br));
        return arr;
    }

    private static void WriteStops(ref FastBinaryWriter w, IReadOnlyList<GradientStop> stops)
    {
        w.WriteInt32(stops.Count);
        for (int i = 0; i < stops.Count; i++) { w.WriteSingle(stops[i].Offset); WriteColor(ref w, stops[i].Color); }
    }

    private static void WritePngImage(ref FastBinaryWriter w, RgbaImage img)
    {
        byte[] png = ImageCodec.EncodePng(img.Pixels, img.Width, img.Height);
        w.WriteInt32(png.Length); w.WriteBytes(png);
    }

    private static RgbaImage ReadPngImage(ref FastBinaryReader br)
    {
        int pngLen = ReadBoundedCount(ref br, 1);
        return ImageCodec.TryDecode(br.ReadBytes(pngLen), out RgbaImage? img, out _) ? img : new RgbaImage(1, 1, new byte[4]);
    }

    internal static void WriteSampling(ref FastBinaryWriter w, in SamplingOptions s)
    {
        w.WriteByte((byte)s.Filter); w.WriteByte((byte)s.Mipmap); w.WriteBool(s.UseCubic);
        w.WriteSingle(s.Cubic.B); w.WriteSingle(s.Cubic.C);
    }

    internal static SamplingOptions ReadSampling(ref FastBinaryReader br) =>
        new((FilterMode)br.ReadByte(), (MipmapMode)br.ReadByte(), br.ReadBool(), new CubicResampler(br.ReadSingle(), br.ReadSingle()));

    internal static void WriteTransform2D(ref FastBinaryWriter w, in Transform2D t)
    {
        w.WriteSingle(t.M11); w.WriteSingle(t.M12); w.WriteSingle(t.M21); w.WriteSingle(t.M22); w.WriteSingle(t.Tx); w.WriteSingle(t.Ty);
    }

    internal static Transform2D ReadTransform2D(ref FastBinaryReader br) =>
        new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteColor(ref FastBinaryWriter w, Color c)
    {
        Span<byte> s = w.ReserveSpan(4);
        s[0] = c.R; s[1] = c.G; s[2] = c.B; s[3] = c.A;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Color ReadColor(ref FastBinaryReader br)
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
}