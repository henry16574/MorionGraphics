using Morion.Graphics.Surface;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    internal static void WriteTo(ref RecordedPicture.FastBinaryWriter w, ImageFilter? filter)
    {
        if (filter is null)
        {
            w.WriteByte(0);
            return;
        }
        filter.WritePayload(ref w);
    }

    internal static ImageFilter? ReadFrom(ref RecordedPicture.FastBinaryReader br, int depth = 0)
    {
        if (depth > 32)
            throw new InvalidDataException("ImageFilter nesting depth exceeded.");

        byte tag = br.ReadByte();
        if (tag == 0) return null;

        switch (tag)
        {
            case 1:
            {
                float sx = br.ReadSingle(), sy = br.ReadSingle();
                var tile = (TileMode)br.ReadByte();
                return new GaussianBlurImageFilter(sx, sy, tile, ReadFrom(ref br, depth + 1));
            }
            case 2:
            {
                float dx = br.ReadSingle(), dy = br.ReadSingle(), sx = br.ReadSingle(), sy = br.ReadSingle();
                Color c = RecordedPicture.ReadColor(ref br);
                bool shadowOnly = br.ReadBool();
                return new DropShadowImageFilter(dx, dy, sx, sy, c, shadowOnly, ReadFrom(ref br, depth + 1));
            }
            case 3:
            {
                int kw = br.ReadInt32(), kh = br.ReadInt32();
                int kLen = RecordedPicture.ReadBoundedCount(ref br, 4);
                if (kw <= 0 || kh <= 0 || (long)kw * kh != kLen)
                    throw new InvalidDataException("Invalid serialized MatrixConvolution kernel dimensions.");
                var kernel = new float[kLen];
                for (int i = 0; i < kLen; i++) kernel[i] = br.ReadSingle();
                float gain = br.ReadSingle(), bias = br.ReadSingle();
                var offset = new PointI(br.ReadInt32(), br.ReadInt32());
                var tile = (TileMode)br.ReadByte();
                bool convolveAlpha = br.ReadBool();
                return new MatrixConvolutionImageFilter(kw, kh, kernel, gain, bias, offset, tile, convolveAlpha, ReadFrom(ref br, depth + 1));
            }
            case 4:
            {
                int rx = br.ReadInt32(), ry = br.ReadInt32();
                bool dilate = br.ReadBool();
                return new MorphologyImageFilter(rx, ry, dilate, ReadFrom(ref br, depth + 1));
            }
            case 5:
            {
                ColorFilter? cf = ColorFilter.ReadFrom(ref br, depth + 1);
                ImageFilter? inp = ReadFrom(ref br, depth + 1);
                return cf is not null ? new ColorFilterImageFilter(cf, inp) : inp;
            }
            case 6:
            {
                float dx = br.ReadSingle(), dy = br.ReadSingle();
                return new OffsetImageFilter(dx, dy, ReadFrom(ref br, depth + 1));
            }
            case 7:
            {
                Transform2D m = RecordedPicture.ReadTransform2D(ref br);
                SamplingOptions s = RecordedPicture.ReadSampling(ref br);
                return new MatrixTransformImageFilter(m, s, ReadFrom(ref br, depth + 1));
            }
            case 8:
            {
                var mode = (BlendMode)br.ReadByte();
                ImageFilter? bg = ReadFrom(ref br, depth + 1);
                ImageFilter? fg = ReadFrom(ref br, depth + 1);
                return new BlendImageFilter(mode, bg, fg);
            }
            case 9:
            {
                float k1 = br.ReadSingle(), k2 = br.ReadSingle(), k3 = br.ReadSingle(), k4 = br.ReadSingle();
                bool enforcePm = br.ReadBool();
                ImageFilter? bg = ReadFrom(ref br, depth + 1);
                ImageFilter? fg = ReadFrom(ref br, depth + 1);
                return new ArithmeticImageFilter(k1, k2, k3, k4, enforcePm, bg, fg);
            }
            case 10:
            {
                byte rawX = br.ReadByte();
                byte rawY = br.ReadByte();
                if (rawX > 3 || rawY > 3)
                    throw new InvalidDataException($"Invalid DisplacementMap ColorChannel ({rawX}, {rawY}).");
                var xChan = (ColorChannel)rawX;
                var yChan = (ColorChannel)rawY;
                float scale = br.ReadSingle();
                ImageFilter? disp = ReadFrom(ref br, depth + 1);
                ImageFilter? col = ReadFrom(ref br, depth + 1);
                return disp is not null ? new DisplacementMapImageFilter(xChan, yChan, scale, disp, col) : col;
            }
            case 11:
            {
                Shader? sh = RecordedPicture.ReadShader(ref br, v3Shader: true);
                return sh is not null ? new ShaderImageFilter(sh) : null;
            }
            case 12:
            {
                ImageFilter? outer = ReadFrom(ref br, depth + 1);
                ImageFilter? inner = ReadFrom(ref br, depth + 1);
                return outer is not null && inner is not null
                    ? new ComposeImageFilter(outer, inner)
                    : outer ?? inner;
            }
            case 13:
            {
                int n = RecordedPicture.ReadBoundedCount(ref br, 1);
                var list = new List<ImageFilter>(n);
                for (int i = 0; i < n; i++)
                {
                    ImageFilter? f = ReadFrom(ref br, depth + 1);
                    if (f is not null) list.Add(f);
                }
                return new MergeImageFilter([.. list]);
            }
            case 14:
            {
                var kind = (LightKind)br.ReadByte();
                bool isDiffuse = br.ReadBool();
                var dir = new Point3F(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var loc = new Point3F(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                float spotExp = br.ReadSingle(), cutoff = br.ReadSingle();
                Color lc = RecordedPicture.ReadColor(ref br);
                float surfScale = br.ReadSingle(), kFactor = br.ReadSingle(), shininess = br.ReadSingle();
                return new LightingImageFilter(kind, isDiffuse, dir, loc, spotExp, cutoff, lc, surfScale, kFactor, shininess, ReadFrom(ref br, depth + 1));
            }
            default:
                throw new InvalidDataException($"Unknown serialized ImageFilter tag: {tag}.");
        }
    }
}
