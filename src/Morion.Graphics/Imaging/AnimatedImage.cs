using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public enum EncodedOrigin : byte
{
    TopLeft = 1,
    TopRight = 2,
    BottomRight = 3,
    BottomLeft = 4,
    LeftTop = 5,
    RightTop = 6,
    RightBottom = 7,
    LeftBottom = 8
}

public enum FrameDisposalMethod : byte
{
    None = 0,
    DoNotDispose = 1,
    RestoreBackground = 2,
    RestorePrevious = 3
}

public readonly record struct ImageFrame(
    RgbaImage Image,
    int DelayMs,
    FrameDisposalMethod Disposal = FrameDisposalMethod.DoNotDispose);

public sealed class AnimatedImage
{
    public AnimatedImage(
        int width,
        int height,
        int loopCount,
        IReadOnlyList<ImageFrame> frames,
        EncodedOrigin origin = EncodedOrigin.TopLeft,
        ColorSpace? colorSpace = null)
    {
        Width = width;
        Height = height;
        LoopCount = loopCount;
        Frames = frames ?? throw new ArgumentNullException(nameof(frames));
        Origin = origin;
        ColorSpace = colorSpace ?? ColorSpace.Srgb;
    }

    public int Width { get; }
    public int Height { get; }
    public int LoopCount { get; }
    public IReadOnlyList<ImageFrame> Frames { get; }
    public EncodedOrigin Origin { get; }
    public ColorSpace ColorSpace { get; }
}

public static class ExifOrientationHelper
{
    public static RgbaImage ApplyOrigin(RgbaImage src, EncodedOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(src);
        if (origin == EncodedOrigin.TopLeft || (byte)origin < 1 || (byte)origin > 8) return src;

        bool swapAxes = origin is EncodedOrigin.LeftTop or EncodedOrigin.RightTop or EncodedOrigin.RightBottom or EncodedOrigin.LeftBottom;
        int w = src.Width, h = src.Height;
        int outW = swapAxes ? h : w;
        int outH = swapAxes ? w : h;
        byte[] s = src.RgbaPixels;
        byte[] d = new byte[outW * outH * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                (int dx, int dy) = origin switch
                {
                    EncodedOrigin.TopRight => (w - 1 - x, y),
                    EncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    EncodedOrigin.BottomLeft => (x, h - 1 - y),
                    EncodedOrigin.LeftTop => (y, x),
                    EncodedOrigin.RightTop => (h - 1 - y, x),
                    EncodedOrigin.RightBottom => (h - 1 - y, w - 1 - x),
                    EncodedOrigin.LeftBottom => (y, w - 1 - x),
                    _ => (x, y)
                };

                int si = ((y * w) + x) * 4;
                int di = ((dy * outW) + dx) * 4;
                d[di] = s[si];
                d[di + 1] = s[si + 1];
                d[di + 2] = s[si + 2];
                d[di + 3] = s[si + 3];
            }
        }

        return new RgbaImage(outW, outH, d, src.HasNonOpaqueAlpha);
    }
}
