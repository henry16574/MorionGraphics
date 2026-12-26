using Morion.Graphics.Surface;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private static void WritePaintV4(ref FastBinaryWriter w, Paint p)
    {
        WriteColor(ref w, p.Color);
        w.WriteBool(p.IsStroke); w.WriteSingle(p.StrokeWidth); w.WriteByte((byte)p.StrokeCap); w.WriteByte((byte)p.StrokeJoin);
        w.WriteSingle(p.MiterLimit); w.WriteBool(p.Antialias); w.WriteByte((byte)p.BlendMode);
        WriteShader(ref w, p.Shader);
        if (p.MaskFilter is BlurMaskFilter bmf) { w.WriteByte(1); w.WriteByte((byte)bmf.Style); w.WriteSingle(bmf.Sigma); }
        else w.WriteByte(0);
        WritePathEffect(ref w, p.PathEffect);
        w.WriteBool(p.ColorF.HasValue);
        if (p.ColorF is { } cf) { w.WriteSingle(cf.R); w.WriteSingle(cf.G); w.WriteSingle(cf.B); w.WriteSingle(cf.A); }
        ColorFilter.WriteTo(ref w, p.ColorFilter);
        ImageFilter.WriteTo(ref w, p.ImageFilter);
        WriteColorSpace(ref w, p.ColorSpace);
    }

    private static Paint ReadPaintV4(ref FastBinaryReader br)
    {
        Paint p = ReadPaintV3(ref br);
        p.ColorFilter = ColorFilter.ReadFrom(ref br);
        p.ImageFilter = ImageFilter.ReadFrom(ref br);
        p.ColorSpace = ReadColorSpace(ref br);
        return p;
    }

    private static Paint ReadPaintV3(ref FastBinaryReader br)
    {
        Paint p = ReadPaintV2(ref br, v3Shader: true);
        if (br.ReadBool()) p.ColorF = new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        return p;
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
        p.PathEffect = ReadPathEffect(ref br);
        return p;
    }

    private static void WriteColorSpace(ref FastBinaryWriter w, ColorSpace? cs)
    {
        if (cs is null) { w.WriteByte(0); return; }
        switch (cs.Kind)
        {
            case ColorSpaceKind.Srgb: w.WriteByte(1); break;
            case ColorSpaceKind.LinearSrgb: w.WriteByte(2); break;
            case ColorSpaceKind.DisplayP3: w.WriteByte(3); break;
            case ColorSpaceKind.Rec2020: w.WriteByte(4); break;
            case ColorSpaceKind.CustomIcc when !cs.IccProfileBytes.IsEmpty:
                w.WriteByte(5); w.WriteInt32(cs.IccProfileBytes.Length); w.WriteBytes(cs.IccProfileBytes); break;
            default: w.WriteByte(1); break;
        }
    }

    private static ColorSpace? ReadColorSpace(ref FastBinaryReader br)
    {
        byte tag = br.ReadByte();
        if (tag == 5)
        {
            int len = ReadBoundedCount(ref br, 1);
            return ColorSpace.TryFromIccProfile(br.ReadBytes(len), out ColorSpace? cs) && cs is not null ? cs : ColorSpace.Srgb;
        }
        return tag switch
        {
            0 => null, 1 => ColorSpace.Srgb, 2 => ColorSpace.LinearSrgb, 3 => ColorSpace.DisplayP3, 4 => ColorSpace.Rec2020,
            _ => throw new InvalidDataException($"Unknown serialized ColorSpace tag: {tag}.")
        };
    }
}
