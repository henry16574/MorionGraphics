using Morion.Graphics.Surface;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private void WriteV4ExtendedResources(ref FastBinaryWriter w)
    {
        w.WriteInt32(_layerPaints.Length);
        for (int i = 0; i < _layerPaints.Length; i++) WriteLayerPaint(ref w, _layerPaints[i]);

        w.WriteInt32(_regions.Length);
        for (int i = 0; i < _regions.Length; i++) WriteRegion(ref w, _regions[i]);

        w.WriteInt32(_atlases.Length);
        for (int i = 0; i < _atlases.Length; i++) WriteAtlasPayload(ref w, _atlases[i]);

        w.WriteInt32(_lattices.Length);
        for (int i = 0; i < _lattices.Length; i++) WriteLatticePayload(ref w, _lattices[i]);

        WriteTextBlobs(ref w, _textBlobs);
    }

    private static void ReadV4ExtendedResources(
        ref FastBinaryReader br,
        out LayerPaint[] layerPaints,
        out Region[] regions,
        out CommandBuffer.AtlasPayload[] atlases,
        out CommandBuffer.LatticePayload[] lattices,
        out TextBlob[] textBlobs)
    {
        int lpN = ReadBoundedCount(ref br, 11);
        layerPaints = lpN > 0 ? new LayerPaint[lpN] : [];
        for (int i = 0; i < lpN; i++) layerPaints[i] = ReadLayerPaint(ref br);

        int regN = ReadBoundedCount(ref br, 4);
        regions = regN > 0 ? new Region[regN] : [];
        for (int i = 0; i < regN; i++) regions[i] = ReadRegion(ref br);

        int atlN = ReadBoundedCount(ref br, 19);
        atlases = atlN > 0 ? new CommandBuffer.AtlasPayload[atlN] : [];
        for (int i = 0; i < atlN; i++) atlases[i] = ReadAtlasPayload(ref br);

        int latN = ReadBoundedCount(ref br, 23);
        lattices = latN > 0 ? new CommandBuffer.LatticePayload[latN] : [];
        for (int i = 0; i < latN; i++) lattices[i] = ReadLatticePayload(ref br);

        textBlobs = ReadTextBlobs(ref br);
    }

    private static void WriteLayerPaint(ref FastBinaryWriter w, LayerPaint lp)
    {
        w.WriteSingle(lp.Opacity);
        w.WriteByte((byte)lp.BlendMode);
        ColorFilter.WriteTo(ref w, lp.ColorFilter);
        ImageFilter.WriteTo(ref w, lp.ImageFilter);
        ImageFilter.WriteTo(ref w, lp.BackdropFilter);
        w.WriteBool(lp.Mask is not null);
        if (lp.Mask is not null) WritePngImage(ref w, lp.Mask);
        w.WriteByte((byte)lp.MaskChannel);
        w.WriteBool(lp.InvertMask);
        w.WriteBool(lp.MaskBounds.HasValue);
        if (lp.MaskBounds is { } mb) WriteRectF(ref w, mb);
        w.WriteBool(lp.ClipToDestinationAlpha);
    }

    private static LayerPaint ReadLayerPaint(ref FastBinaryReader br) => new()
    {
        Opacity = br.ReadSingle(),
        BlendMode = (BlendMode)br.ReadByte(),
        ColorFilter = ColorFilter.ReadFrom(ref br),
        ImageFilter = ImageFilter.ReadFrom(ref br),
        BackdropFilter = ImageFilter.ReadFrom(ref br),
        Mask = br.ReadBool() ? ReadPngImage(ref br) : null,
        MaskChannel = (LayerMaskChannel)br.ReadByte(),
        InvertMask = br.ReadBool(),
        MaskBounds = br.ReadBool() ? ReadRectF(ref br) : null,
        ClipToDestinationAlpha = br.ReadBool()
    };

    private static void WriteRegion(ref FastBinaryWriter w, Region reg)
    {
        ReadOnlySpan<RectI> rects = reg.AsRectsSpan();
        w.WriteInt32(rects.Length);
        for (int i = 0; i < rects.Length; i++)
        {
            RectI r = rects[i];
            w.WriteInt32(r.X); w.WriteInt32(r.Y); w.WriteInt32(r.Width); w.WriteInt32(r.Height);
        }
    }

    private static Region ReadRegion(ref FastBinaryReader br)
    {
        int n = ReadBoundedCount(ref br, 16);
        if (n == 0) return new Region();
        var rects = new RectI[n];
        for (int i = 0; i < n; i++)
            rects[i] = new RectI(br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
        return Region.FromSerializedRects(rects);
    }

    private static void WriteAtlasPayload(ref FastBinaryWriter w, CommandBuffer.AtlasPayload ap)
    {
        WritePngImage(ref w, ap.Atlas);
        AtlasSprite[] sprites = ap.Sprites ?? [];
        w.WriteInt32(sprites.Length);
        for (int i = 0; i < sprites.Length; i++)
        {
            WriteRectF(ref w, sprites[i].SourceRect);
            Transform2D xf = sprites[i].Transform;
            WriteTransform2D(ref w, in xf);
            WriteColor(ref w, sprites[i].Tint);
        }
        SamplingOptions samp = ap.Sampling;
        WriteSampling(ref w, in samp);
    }

    private static CommandBuffer.AtlasPayload ReadAtlasPayload(ref FastBinaryReader br)
    {
        RgbaImage atlas = ReadPngImage(ref br);
        int n = ReadBoundedCount(ref br, 44);
        AtlasSprite[] sprites = n > 0 ? new AtlasSprite[n] : [];
        for (int i = 0; i < n; i++)
            sprites[i] = new AtlasSprite(ReadRectF(ref br), ReadTransform2D(ref br), ReadColor(ref br));
        return new CommandBuffer.AtlasPayload(atlas, sprites, ReadSampling(ref br));
    }

    private static void WriteLatticePayload(ref FastBinaryWriter w, CommandBuffer.LatticePayload lp)
    {
        WritePngImage(ref w, lp.Image);
        int[] xs = lp.Lattice.XDivs ?? [];
        int[] ys = lp.Lattice.YDivs ?? [];
        w.WriteInt32(xs.Length);
        for (int i = 0; i < xs.Length; i++) w.WriteInt32(xs[i]);
        w.WriteInt32(ys.Length);
        for (int i = 0; i < ys.Length; i++) w.WriteInt32(ys[i]);
        SamplingOptions samp = lp.Sampling;
        WriteSampling(ref w, in samp);
    }

    private static CommandBuffer.LatticePayload ReadLatticePayload(ref FastBinaryReader br)
    {
        RgbaImage img = ReadPngImage(ref br);
        int xn = ReadBoundedCount(ref br, 4);
        int[] xs = xn > 0 ? new int[xn] : [];
        for (int i = 0; i < xn; i++) xs[i] = br.ReadInt32();
        int yn = ReadBoundedCount(ref br, 4);
        int[] ys = yn > 0 ? new int[yn] : [];
        for (int i = 0; i < yn; i++) ys[i] = br.ReadInt32();
        return new CommandBuffer.LatticePayload(img, new ImageLattice(xs, ys), ReadSampling(ref br));
    }
}
