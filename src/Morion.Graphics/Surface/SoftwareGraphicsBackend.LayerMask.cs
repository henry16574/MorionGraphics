using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Surface;

public sealed partial class SoftwareGraphicsBackend
{
    private void CompositeLayerWithMaskOrClipAlpha(
        byte[] layerBuf,
        int lw,
        int originX,
        int originY,
        byte[] dstBuf,
        int dstW,
        int dstOriginX,
        int dstOriginY,
        int x0,
        int y0,
        int x1,
        int y1,
        float opAlpha,
        BlendMode mode,
        IBlender? blender,
        byte[]? clipMask,
        LayerPaint paint)
    {
        RgbaImage? maskImg = paint.Mask;
        LayerMaskChannel channel = paint.MaskChannel;
        bool invertMask = paint.InvertMask;
        RectF maskBounds = paint.MaskBounds ?? new RectF(0f, 0f, Width, Height);
        bool clipToDstAlpha = paint.ClipToDestinationAlpha;

        for (int py = y0; py < y1; py++)
        {
            int srcRow = ((py - originY) * lw) - originX;
            int dstRow = ((py - dstOriginY) * dstW) - dstOriginX;
            for (int px = x0; px < x1; px++)
            {
                int di = (dstRow + px) * 4;
                byte dstAByte = dstBuf[di + 3];
                if (clipToDstAlpha && dstAByte == 0) continue;

                int si = (srcRow + px) * 4;
                float srcA = layerBuf[si + 3] / 255f;
                float ma = clipMask is not null ? clipMask[(py * Width) + px] / 255f : 1f;
                float layerMaskA = maskImg is not null
                    ? SampleLayerMask(maskImg, maskBounds, px, py, channel, invertMask)
                    : 1f;

                float effA = srcA * opAlpha * ma * layerMaskA;
                if (effA <= 0.001f && mode == BlendMode.SrcOver) continue;

                var cf = new ColorF(layerBuf[si] / 255f, layerBuf[si + 1] / 255f, layerBuf[si + 2] / 255f, effA);
                if (paint.ColorFilter is not null) cf = paint.ColorFilter.Apply(cf);

                if (clipToDstAlpha)
                {
                    var dstOpaque = new ColorF(dstBuf[di] / 255f, dstBuf[di + 1] / 255f, dstBuf[di + 2] / 255f, 1f);
                    ColorF blended = blender is not null
                        ? blender.Blend(dstOpaque, cf).Clamp01()
                        : PixelBlender.Blend(dstOpaque, cf, mode);
                    dstBuf[di] = (byte)Math.Clamp(MathF.Round(blended.R * 255f), 0f, 255f);
                    dstBuf[di + 1] = (byte)Math.Clamp(MathF.Round(blended.G * 255f), 0f, 255f);
                    dstBuf[di + 2] = (byte)Math.Clamp(MathF.Round(blended.B * 255f), 0f, 255f);
                    dstBuf[di + 3] = dstAByte;
                }
                else
                {
                    PixelBlender.BlendRgba8888(dstBuf, di, cf.ToColor(), mode, blender);
                }
            }
        }
    }

    internal static float SampleLayerMask(
        RgbaImage mask,
        RectF bounds,
        int px,
        int py,
        LayerMaskChannel channel,
        bool invert)
    {
        float val = 0f;
        if (bounds.Width > 0f && bounds.Height > 0f &&
            px + 0.5f >= bounds.Left && px + 0.5f <= bounds.Right &&
            py + 0.5f >= bounds.Top && py + 0.5f <= bounds.Bottom)
        {
            float u = (px + 0.5f - bounds.Left) / bounds.Width;
            float v = (py + 0.5f - bounds.Top) / bounds.Height;
            float sx = Math.Clamp((u * mask.Width) - 0.5f, 0f, mask.Width - 1f);
            float sy = Math.Clamp((v * mask.Height) - 0.5f, 0f, mask.Height - 1f);
            int x0 = (int)MathF.Floor(sx);
            int y0 = (int)MathF.Floor(sy);
            int x1 = Math.Min(x0 + 1, mask.Width - 1);
            int y1 = Math.Min(y0 + 1, mask.Height - 1);
            float fx = sx - x0;
            float fy = sy - y0;

            float v00 = ReadMaskPixel(mask, x0, y0, channel);
            float v10 = ReadMaskPixel(mask, x1, y0, channel);
            float v01 = ReadMaskPixel(mask, x0, y1, channel);
            float v11 = ReadMaskPixel(mask, x1, y1, channel);

            float top = v00 + ((v10 - v00) * fx);
            float bot = v01 + ((v11 - v01) * fx);
            val = top + ((bot - top) * fy);
        }

        return invert ? 1f - val : val;
    }

    private static float ReadMaskPixel(RgbaImage mask, int x, int y, LayerMaskChannel channel)
    {
        int idx = ((y * mask.Width) + x) * 4;
        byte[] buf = mask.RgbaPixels;
        if (channel == LayerMaskChannel.Alpha)
        {
            return buf[idx + 3] / 255f;
        }
        float luma = ((0.2126f * buf[idx]) + (0.7152f * buf[idx + 1]) + (0.0722f * buf[idx + 2])) / 255f;
        return luma * (buf[idx + 3] / 255f);
    }
}
