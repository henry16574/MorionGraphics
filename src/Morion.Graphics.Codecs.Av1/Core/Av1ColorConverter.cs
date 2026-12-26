using Morion.Graphics.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 8/10/12-bit YUV / Identity RGB / Monochrome → 8-bit <see cref="RgbaImage"/> 色彩轉換與 Alpha 合成。</summary>
internal static partial class Av1ColorConverter
{
    public static RgbaImage ConvertToRgba<TPixel>(
        Av1FrameBuffer<TPixel> frame,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        int colorPrimaries,
        int transferCharacteristics,
        int matrixCoefficients,
        bool fullRange,
        int chromaSamplePosition)
        where TPixel : unmanaged
    {
        int w = Math.Clamp(cropW, 1, Math.Max(1, frame.UpscaledWidth - cropX));
        int h = Math.Clamp(cropH, 1, Math.Max(1, frame.Height - cropY));
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
        ConvertToRgbaInto(frame, cropX, cropY, w, h, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange, chromaSamplePosition, rgba);
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
    }

    public static bool ConvertToRgbaInto<TPixel>(
        Av1FrameBuffer<TPixel> frame,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        int colorPrimaries,
        int transferCharacteristics,
        int matrixCoefficients,
        bool fullRange,
        int chromaSamplePosition,
        Span<byte> rgba)
        where TPixel : unmanaged
    {
        int w = Math.Clamp(cropW, 1, Math.Max(1, frame.UpscaledWidth - cropX));
        int h = Math.Clamp(cropH, 1, Math.Max(1, frame.Height - cropY));
        long needed = (long)w * h * 4L;
        if (needed <= 0 || needed > int.MaxValue || rgba.Length < needed) return false;
        int bitDepth = frame.BitDepth;
        int shift = bitDepth - 8;
        int half = shift > 0 ? (1 << (shift - 1)) : 0;

        Span<TPixel> ySpan = frame.PlaneY.Span;
        int yStride = frame.PlaneY.Stride;
        int yOrigin = frame.PlaneY.OriginOffset;

        if (frame.IsMono || frame.PlaneU is null || frame.PlaneV is null)
        {
            for (int y = 0; y < h; y++)
            {
                int yRow = yOrigin + ((cropY + y) * yStride);
                int dstRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int rawY = ReadPx(ySpan, yRow + cropX + x);
                    byte v = fullRange
                        ? (byte)Math.Clamp((rawY + half) >> shift, 0, 255)
                        : (byte)Math.Clamp(((((rawY - (16 << shift)) * 298) + (128 << shift)) >> (8 + shift)), 0, 255);
                    rgba[dstRow + (x * 4) + 0] = v;
                    rgba[dstRow + (x * 4) + 1] = v;
                    rgba[dstRow + (x * 4) + 2] = v;
                    rgba[dstRow + (x * 4) + 3] = 255;
                }
            }
            return true;
        }

        Span<TPixel> uSpan = frame.PlaneU.Span;
        Span<TPixel> vSpan = frame.PlaneV.Span;
        int uvStride = frame.PlaneU.Stride;
        int uvOrigin = frame.PlaneU.OriginOffset;
        int ssX = frame.SubX;
        int ssY = frame.SubY;
        int uvW = (frame.UpscaledWidth + ssX) >> ssX;
        int uvH = (frame.Height + ssY) >> ssY;

        // AV1 Identity RGB (MC=0): plane 0 = G, plane 1 = B, plane 2 = R
        if (matrixCoefficients == 0 && ssX == 0 && ssY == 0)
        {
            ConvertIdentityRgbSimd(frame, cropX, cropY, w, h, shift, half, rgba);
            return true;
        }

        // AV1 YCgCo (MC=8)
        if (matrixCoefficients == 8)
        {
            int maxSample = (1 << bitDepth) - 1;
            int halfVal = 1 << (bitDepth - 1);
            int yBiasCg = fullRange ? 0 : (16 << shift);
            double yScaleCg = fullRange ? 1.0 : (255.0 / 219.0);
            double uvScaleCg = fullRange ? 1.0 : (255.0 / 224.0);
            for (int y = 0; y < h; y++)
            {
                int sy = cropY + y;
                int yRow = yOrigin + (sy * yStride);
                int dstRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int sx = cropX + x;
                    int uRaw, vRaw;
                    if (ssX == 0 && ssY == 0)
                    {
                        int uvOff = uvOrigin + (sy * uvStride) + sx;
                        uRaw = ReadPx(uSpan, uvOff);
                        vRaw = ReadPx(vSpan, uvOff);
                    }
                    else
                    {
                        SampleChromaBilinear(uSpan, vSpan, uvOrigin, uvStride, uvW, uvH, sx, sy, ssX, ssY, chromaSamplePosition, out uRaw, out vRaw);
                    }
                    int yy = fullRange ? ReadPx(ySpan, yRow + sx) : (int)Math.Round((ReadPx(ySpan, yRow + sx) - yBiasCg) * yScaleCg);
                    int cg = fullRange ? (uRaw - halfVal) : (int)Math.Round((uRaw - halfVal) * uvScaleCg);
                    int co = fullRange ? (vRaw - halfVal) : (int)Math.Round((vRaw - halfVal) * uvScaleCg);
                    int tmp = yy - cg;
                    int r = Math.Clamp(tmp + co, 0, maxSample);
                    int g = Math.Clamp(yy + cg, 0, maxSample);
                    int b = Math.Clamp(tmp - co, 0, maxSample);
                    int di = dstRow + (x * 4);
                    rgba[di] = (byte)Math.Clamp((r + half) >> shift, 0, 255);
                    rgba[di + 1] = (byte)Math.Clamp((g + half) >> shift, 0, 255);
                    rgba[di + 2] = (byte)Math.Clamp((b + half) >> shift, 0, 255);
                    rgba[di + 3] = 255;
                }
            }
            return true;
        }

        // YCbCr matrix coefficients (fixed-point 16-bit)
        (double kr, double kb) = matrixCoefficients switch
        {
            1 => (0.2126, 0.0722),        // BT.709
            7 => (0.212, 0.087),          // SMPTE-240M
            9 or 10 => (0.2627, 0.0593),  // BT.2020
            5 or 6 => (0.299, 0.114),     // BT.601
            _ => colorPrimaries switch
            {
                1 => (0.2126, 0.0722),
                9 => (0.2627, 0.0593),
                _ => (0.299, 0.114)
            }
        };
        double kg = 1.0 - kr - kb;
        double yBias = fullRange ? 0.0 : (16 << shift);
        double yScale = fullRange ? (1.0 / (1 << shift)) : (255.0 / (219 << shift));
        double uvScale = fullRange ? (255.0 / ((1 << bitDepth) - 1)) : (255.0 / (224 << shift));
        double uvBias = 128 << shift;

        int iYScale = (int)Math.Round(yScale * 65536.0);
        int iCrToR = (int)Math.Round((2.0 * (1.0 - kr)) * uvScale * 65536.0);
        int iCbToB = (int)Math.Round((2.0 * (1.0 - kb)) * uvScale * 65536.0);
        int iCbToG = (int)Math.Round((-2.0 * kb * (1.0 - kb) / kg) * uvScale * 65536.0);
        int iCrToG = (int)Math.Round((-2.0 * kr * (1.0 - kr) / kg) * uvScale * 65536.0);
        int iYBias = (int)Math.Round(yBias);
        int iUvBias = (int)Math.Round(uvBias);

        // Parallel SIMD fast paths for 8-bit 4:2:0/4:4:4 and 10/12-bit 4:2:0/4:4:4 (exact bit-for-bit match)
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && ssX == 1 && ssY == 1 && chromaSamplePosition == 0)
        {
            Av1FrameBuffer<byte> fb8 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<byte>>(ref frame);
            Convert420CenteredByteSimd(fb8, cropX, cropY, w, h, iYScale, iCrToR, iCbToB, iCbToG, iCrToG, iYBias, iUvBias, rgba);
            return true;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && ssX == 0 && ssY == 0)
        {
            Av1FrameBuffer<byte> fb8 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<byte>>(ref frame);
            Convert444YCbCrByteSimd(fb8, cropX, cropY, w, h, iYScale, iCrToR, iCbToB, iCbToG, iCrToG, iYBias, iUvBias, rgba);
            return true;
        }
        if (typeof(TPixel) == typeof(ushort) && ssX == 1 && ssY == 1 && chromaSamplePosition == 0)
        {
            Av1FrameBuffer<ushort> fb16 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<ushort>>(ref frame);
            ConvertHighBitDepth420CenteredSimd(fb16, cropX, cropY, w, h, iYScale, iCrToR, iCbToB, iCbToG, iCrToG, iYBias, iUvBias, rgba);
            return true;
        }
        if (typeof(TPixel) == typeof(ushort) && ssX == 0 && ssY == 0)
        {
            Av1FrameBuffer<ushort> fb16 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<ushort>>(ref frame);
            ConvertHighBitDepth444Simd(fb16, cropX, cropY, w, h, iYScale, iCrToR, iCbToB, iCbToG, iCrToG, iYBias, iUvBias, rgba);
            return true;
        }

        for (int y = 0; y < h; y++)
        {
            int sy = cropY + y;
            int yRow = yOrigin + (sy * yStride);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int sx = cropX + x;
                int yVal = (ReadPx(ySpan, yRow + sx) - iYBias) * iYScale;
                int uRaw, vRaw;
                if (ssX == 0 && ssY == 0)
                {
                    int uvOff = uvOrigin + (sy * uvStride) + sx;
                    uRaw = ReadPx(uSpan, uvOff);
                    vRaw = ReadPx(vSpan, uvOff);
                }
                else
                {
                    SampleChromaBilinear(uSpan, vSpan, uvOrigin, uvStride, uvW, uvH, sx, sy, ssX, ssY, chromaSamplePosition, out uRaw, out vRaw);
                }
                int cb = uRaw - iUvBias;
                int cr = vRaw - iUvBias;

                int r = (yVal + (iCrToR * cr) + 32768) >> 16;
                int g = (yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16;
                int b = (yVal + (iCbToB * cb) + 32768) >> 16;

                rgba[dstRow + (x * 4) + 0] = (byte)Math.Clamp(r, 0, 255);
                rgba[dstRow + (x * 4) + 1] = (byte)Math.Clamp(g, 0, 255);
                rgba[dstRow + (x * 4) + 2] = (byte)Math.Clamp(b, 0, 255);
                rgba[dstRow + (x * 4) + 3] = 255;
            }
        }

        return true;
    }

    /// <summary>將解碼後的 Alpha 輔助平面合併至主影像 Alpha 通道。</summary>
    public static void ApplyAlphaPlane<TPixel>(
        RgbaImage target,
        Av1FrameBuffer<TPixel> alphaFrame,
        int cropX,
        int cropY,
        bool fullRange)
        where TPixel : unmanaged =>
        ApplyAlphaPlaneInto(target.RgbaPixels, target.Width, target.Height, alphaFrame, cropX, cropY, fullRange, out _);

    public static void ApplyAlphaPlaneInto<TPixel>(
        Span<byte> dst,
        int w,
        int h,
        Av1FrameBuffer<TPixel> alphaFrame,
        int cropX,
        int cropY,
        bool fullRange,
        out bool hasNonOpaqueAlpha)
        where TPixel : unmanaged
    {
        int bitDepth = alphaFrame.BitDepth;
        int shift = bitDepth - 8;
        int half = shift > 0 ? (1 << (shift - 1)) : 0;
        Span<TPixel> aSpan = alphaFrame.PlaneY.Span;
        int aStride = alphaFrame.PlaneY.Stride;
        int aOrigin = alphaFrame.PlaneY.OriginOffset;
        int maxAy = alphaFrame.Height - 1;
        int maxAx = alphaFrame.UpscaledWidth - 1;
        bool nonOpaque = false;

        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp(cropY + y, 0, maxAy);
            int aRow = aOrigin + (sy * aStride);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int sx = Math.Clamp(cropX + x, 0, maxAx);
                int raw = ReadPx(aSpan, aRow + sx);
                byte a = fullRange
                    ? (byte)Math.Clamp((raw + half) >> shift, 0, 255)
                    : (byte)Math.Clamp(((((raw - (16 << shift)) * 298) + (128 << shift)) >> (8 + shift)), 0, 255);
                if (a != 255) nonOpaque = true;
                dst[dstRow + (x * 4) + 3] = a;
            }
        }
        hasNonOpaqueAlpha = nonOpaque;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleChromaBilinear<TPixel>(
        ReadOnlySpan<TPixel> uSpan, ReadOnlySpan<TPixel> vSpan,
        int uvOrigin, int uvStride, int uvW, int uvH,
        int x, int y, int ssX, int ssY, int chromaPos,
        out int uOut, out int vOut)
        where TPixel : unmanaged
    {
        // chromaPos: 0=UNKNOWN (centered), 1=VERTICAL (left), 2=COLOCATED (top-left)
        int maxX = uvW - 1;
        int maxY = uvH - 1;
        if (ssX == 1 && ssY == 1)
        {
            int ux0, ux1, wx, uy0, uy1, wy;
            if (chromaPos == 2) // colocated
            {
                ux0 = x >> 1; ux1 = Math.Min(ux0 + 1, maxX); wx = (x & 1) == 0 ? 0 : 2;
                uy0 = y >> 1; uy1 = Math.Min(uy0 + 1, maxY); wy = (y & 1) == 0 ? 0 : 2;
            }
            else if (chromaPos == 1) // vertical (MPEG-2 / BT.709 left)
            {
                ux0 = x >> 1; ux1 = Math.Min(ux0 + 1, maxX); wx = (x & 1) == 0 ? 0 : 2;
                int yScaled = (y * 2) - 1;
                uy0 = Math.Clamp(yScaled >> 2, 0, maxY);
                uy1 = Math.Clamp(uy0 + 1, 0, maxY);
                wy = Math.Clamp(yScaled - (uy0 << 2), 0, 4);
                int idx00 = uvOrigin + (uy0 * uvStride) + ux0, idx01 = uvOrigin + (uy0 * uvStride) + ux1;
                int idx10 = uvOrigin + (uy1 * uvStride) + ux0, idx11 = uvOrigin + (uy1 * uvStride) + ux1;
                int w00 = (4 - wx) * (4 - wy), w01 = wx * (4 - wy), w10 = (4 - wx) * wy, w11 = wx * wy;
                uOut = ((w00 * ReadPx(uSpan, idx00)) + (w01 * ReadPx(uSpan, idx01)) + (w10 * ReadPx(uSpan, idx10)) + (w11 * ReadPx(uSpan, idx11)) + 8) >> 4;
                vOut = ((w00 * ReadPx(vSpan, idx00)) + (w01 * ReadPx(vSpan, idx01)) + (w10 * ReadPx(vSpan, idx10)) + (w11 * ReadPx(vSpan, idx11)) + 8) >> 4;
                return;
            }
            else // centered
            {
                int xPos = (x * 2) - 1;
                int yPos = (y * 2) - 1;
                ux0 = Math.Clamp(xPos >> 2, 0, maxX);
                ux1 = Math.Clamp(ux0 + 1, 0, maxX);
                wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
                uy0 = Math.Clamp(yPos >> 2, 0, maxY);
                uy1 = Math.Clamp(uy0 + 1, 0, maxY);
                wy = Math.Clamp(yPos - (uy0 << 2), 0, 4);
                int idx00 = uvOrigin + (uy0 * uvStride) + ux0, idx01 = uvOrigin + (uy0 * uvStride) + ux1;
                int idx10 = uvOrigin + (uy1 * uvStride) + ux0, idx11 = uvOrigin + (uy1 * uvStride) + ux1;
                int w00 = (4 - wx) * (4 - wy), w01 = wx * (4 - wy), w10 = (4 - wx) * wy, w11 = wx * wy;
                uOut = ((w00 * ReadPx(uSpan, idx00)) + (w01 * ReadPx(uSpan, idx01)) + (w10 * ReadPx(uSpan, idx10)) + (w11 * ReadPx(uSpan, idx11)) + 8) >> 4;
                vOut = ((w00 * ReadPx(vSpan, idx00)) + (w01 * ReadPx(vSpan, idx01)) + (w10 * ReadPx(vSpan, idx10)) + (w11 * ReadPx(vSpan, idx11)) + 8) >> 4;
                return;
            }
            int i00 = uvOrigin + (uy0 * uvStride) + ux0, i01 = uvOrigin + (uy0 * uvStride) + ux1;
            int i10 = uvOrigin + (uy1 * uvStride) + ux0, i11 = uvOrigin + (uy1 * uvStride) + ux1;
            int bw00 = (4 - wx) * (4 - wy), bw01 = wx * (4 - wy), bw10 = (4 - wx) * wy, bw11 = wx * wy;
            uOut = ((bw00 * ReadPx(uSpan, i00)) + (bw01 * ReadPx(uSpan, i01)) + (bw10 * ReadPx(uSpan, i10)) + (bw11 * ReadPx(uSpan, i11)) + 8) >> 4;
            vOut = ((bw00 * ReadPx(vSpan, i00)) + (bw01 * ReadPx(vSpan, i01)) + (bw10 * ReadPx(vSpan, i10)) + (bw11 * ReadPx(vSpan, i11)) + 8) >> 4;
        }
        else
        {
            // 4:2:2 (ssX=1, ssY=0)
            int uy = Math.Clamp(y, 0, maxY);
            int row = uvOrigin + (uy * uvStride);
            if (chromaPos == 0)
            {
                int xPos = (x * 2) - 1;
                int ux0 = Math.Clamp(xPos >> 2, 0, maxX);
                int ux1 = Math.Clamp(ux0 + 1, 0, maxX);
                int wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
                uOut = (((4 - wx) * ReadPx(uSpan, row + ux0)) + (wx * ReadPx(uSpan, row + ux1)) + 2) >> 2;
                vOut = (((4 - wx) * ReadPx(vSpan, row + ux0)) + (wx * ReadPx(vSpan, row + ux1)) + 2) >> 2;
            }
            else
            {
                int ux0 = Math.Clamp(x >> 1, 0, maxX);
                int ux1 = Math.Min(ux0 + 1, maxX);
                if ((x & 1) == 0)
                {
                    uOut = ReadPx(uSpan, row + ux0);
                    vOut = ReadPx(vSpan, row + ux0);
                }
                else
                {
                    uOut = (ReadPx(uSpan, row + ux0) + ReadPx(uSpan, row + ux1) + 1) >> 1;
                    vOut = (ReadPx(vSpan, row + ux0) + ReadPx(vSpan, row + ux1) + 1) >> 1;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx)))
            : Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx)));
}
