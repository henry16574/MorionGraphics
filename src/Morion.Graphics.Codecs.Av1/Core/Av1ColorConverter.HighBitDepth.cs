using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1ColorConverter
{
    /// <summary>將 8/10/12-bit AV1 影格緩衝區直接轉換為高位深 <see cref="Pixmap"/>（預設保留 10/12-bit 至 <see cref="PixelFormat.Rgba16161616"/>）。</summary>
    public static Pixmap ConvertToPixmap<TPixel>(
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
        PixelFormat? targetFormat = null)
        where TPixel : unmanaged
    {
        int w = Math.Clamp(cropW, 1, Math.Max(1, frame.UpscaledWidth - cropX));
        int h = Math.Clamp(cropH, 1, Math.Max(1, frame.Height - cropY));
        int bitDepth = frame.BitDepth;

        if (bitDepth <= 8 && (targetFormat is null or PixelFormat.Rgba8888))
        {
            RgbaImage img = ConvertToRgba(frame, cropX, cropY, w, h, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange, chromaSamplePosition);
            return Pixmap.FromRgbaImage(img, ResolveColorSpace(colorPrimaries));
        }

        ColorSpace cs = ResolveColorSpace(colorPrimaries);
        byte[] dstBytes = new byte[checked(w * h * 8)];
        WriteRgba16Into(frame, cropX, cropY, w, h, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange, chromaSamplePosition, dstBytes, w * 8);
        var pm = new Pixmap(new PixmapInfo(w, h, PixelFormat.Rgba16161616, AlphaType.Opaque, cs), dstBytes, w * 8);
        return targetFormat.HasValue && targetFormat.Value != pm.Info.Format ? pm.ConvertTo(pm.Info with { Format = targetFormat.Value }) : pm;
    }
    public static void WriteRgba16Into<TPixel>(
        Av1FrameBuffer<TPixel> frame, int cropX, int cropY, int w, int h, int colorPrimaries,
        int transferCharacteristics, int matrixCoefficients, bool fullRange, int chromaSamplePosition,
        Span<byte> dstRgba16, int dstRowBytes) where TPixel : unmanaged
    {
        _ = transferCharacteristics;
        int bitDepth = frame.BitDepth, maxVal = (1 << bitDepth) - 1, halfMax = maxVal >> 1, shift = bitDepth - 8;
        Span<TPixel> ySpan = frame.PlaneY.Span;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;

        if (frame.IsMono || frame.PlaneU is null || frame.PlaneV is null)
        {
            double yBias = fullRange ? 0.0 : (16 << Math.Max(0, shift));
            double yScale = fullRange ? (65535.0 / maxVal) : (65535.0 / (219 << Math.Max(0, shift)));
            for (int y = 0; y < h; y++)
            {
                int yRow = yOrigin + ((cropY + y) * yStride);
                Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, w * 8));
                const int dstRow = 0;
                for (int x = 0; x < w; x++)
                {
                    int rawY = ReadPx(ySpan, yRow + cropX + x);
                    ushort v = (ushort)Math.Clamp((int)Math.Round((rawY - yBias) * yScale), 0, 65535);
                    int di = dstRow + (x * 4);
                    dstU16[di] = v; dstU16[di + 1] = v; dstU16[di + 2] = v; dstU16[di + 3] = 65535;
                }
            }
        }
        else if (matrixCoefficients == 0 && frame.SubX == 0 && frame.SubY == 0)
        {
            Span<TPixel> uSpan = frame.PlaneU.Span;
            Span<TPixel> vSpan = frame.PlaneV.Span;
            int uvStride = frame.PlaneU.Stride;
            int uvOrigin = frame.PlaneU.OriginOffset;
            for (int y = 0; y < h; y++)
            {
                int srcRow = yOrigin + ((cropY + y) * yStride);
                int uvRow = uvOrigin + ((cropY + y) * uvStride);
                Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, w * 8));
                const int dstRow = 0;
                for (int x = 0; x < w; x++)
                {
                    int gx = srcRow + cropX + x;
                    int uvx = uvRow + cropX + x;
                    int di = dstRow + (x * 4);
                    dstU16[di] = ScaleToU16(ReadPx(vSpan, uvx), maxVal, halfMax);
                    dstU16[di + 1] = ScaleToU16(ReadPx(ySpan, gx), maxVal, halfMax);
                    dstU16[di + 2] = ScaleToU16(ReadPx(uSpan, uvx), maxVal, halfMax);
                    dstU16[di + 3] = 65535;
                }
            }
        }
        else
        {
            Span<TPixel> uSpan = frame.PlaneU.Span;
            Span<TPixel> vSpan = frame.PlaneV.Span;
            int uvStride = frame.PlaneU.Stride;
            int uvOrigin = frame.PlaneU.OriginOffset;
            int ssX = frame.SubX;
            int ssY = frame.SubY;
            int uvW = (frame.UpscaledWidth + ssX) >> ssX;
            int uvH = (frame.Height + ssY) >> ssY;

            if (matrixCoefficients == 8)
            {
                int halfVal = 1 << (bitDepth - 1);
                double yBiasCg = fullRange ? 0.0 : (16 << Math.Max(0, shift));
                double yScaleCg = fullRange ? (65535.0 / maxVal) : (65535.0 / (219 << Math.Max(0, shift)));
                double uvScaleCg = fullRange ? (65535.0 / maxVal) : (65535.0 / (224 << Math.Max(0, shift)));
                for (int y = 0; y < h; y++)
                {
                    int sy = cropY + y;
                    int yRow = yOrigin + (sy * yStride);
                    Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, w * 8));
                const int dstRow = 0;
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
                        double yy = (ReadPx(ySpan, yRow + sx) - yBiasCg) * yScaleCg;
                        double cg = (uRaw - halfVal) * uvScaleCg;
                        double co = (vRaw - halfVal) * uvScaleCg;
                        double tmp = yy - cg;
                        int di = dstRow + (x * 4);
                        dstU16[di] = (ushort)Math.Clamp((int)Math.Round(tmp + co), 0, 65535);
                        dstU16[di + 1] = (ushort)Math.Clamp((int)Math.Round(yy + cg), 0, 65535);
                        dstU16[di + 2] = (ushort)Math.Clamp((int)Math.Round(tmp - co), 0, 65535);
                        dstU16[di + 3] = 65535;
                    }
                }
            }
            else
            {
                (double kr, double kb) = matrixCoefficients switch
                {
                    1 => (0.2126, 0.0722),
                    7 => (0.212, 0.087),
                    9 or 10 => (0.2627, 0.0593),
                    5 or 6 => (0.299, 0.114),
                    _ => colorPrimaries switch
                    {
                        1 => (0.2126, 0.0722),
                        9 => (0.2627, 0.0593),
                        _ => (0.299, 0.114)
                    }
                };
                double kg = 1.0 - kr - kb;
                double yBias = fullRange ? 0.0 : (16 << Math.Max(0, shift));
                double yScale = fullRange ? (65535.0 / maxVal) : (65535.0 / (219 << Math.Max(0, shift)));
                double uvScale = fullRange ? (65535.0 / maxVal) : (65535.0 / (224 << Math.Max(0, shift)));
                double uvBias = 128 << Math.Max(0, shift);
                double crToR = 2.0 * (1.0 - kr) * uvScale;
                double cbToB = 2.0 * (1.0 - kb) * uvScale;
                double cbToG = (-2.0 * kb * (1.0 - kb) / kg) * uvScale;
                double crToG = (-2.0 * kr * (1.0 - kr) / kg) * uvScale;

                for (int y = 0; y < h; y++)
                {
                    int sy = cropY + y;
                    int yRow = yOrigin + (sy * yStride);
                    Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, w * 8));
                const int dstRow = 0;
                    for (int x = 0; x < w; x++)
                    {
                        int sx = cropX + x;
                        double yv = (ReadPx(ySpan, yRow + sx) - yBias) * yScale;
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
                        double cb = uRaw - uvBias;
                        double cr = vRaw - uvBias;

                        int di = dstRow + (x * 4);
                        dstU16[di] = (ushort)Math.Clamp((int)Math.Round(yv + (crToR * cr)), 0, 65535);
                        dstU16[di + 1] = (ushort)Math.Clamp((int)Math.Round(yv + (cbToG * cb) + (crToG * cr)), 0, 65535);
                        dstU16[di + 2] = (ushort)Math.Clamp((int)Math.Round(yv + (cbToB * cb)), 0, 65535);
                        dstU16[di + 3] = 65535;
                    }
                }
            }
        }
    }

    /// <summary>將 8/10/12-bit 單色 Alpha 輔助平面套用至 <see cref="PixelFormat.Rgba16161616"/> <see cref="Pixmap"/>。</summary>
    public static Pixmap ApplyAlphaPlaneToPixmap<TPixel>(
        Pixmap target,
        Av1FrameBuffer<TPixel> alphaFrame,
        int cropX,
        int cropY,
        bool fullRange)
        where TPixel : unmanaged
    {
        if (target.Info.Format != PixelFormat.Rgba16161616)
            target = target.ConvertTo(target.Info with { Format = PixelFormat.Rgba16161616, AlphaType = AlphaType.Unpremultiplied });
        ApplyAlphaPlaneToRgba16Span(target.Span, target.Width, target.Height, target.RowBytes, alphaFrame, cropX, cropY, fullRange, out bool anyAlpha);
        return new Pixmap(target.Info with { AlphaType = anyAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque }, target.ReadOnlySpan.ToArray(), target.RowBytes);
    }

    public static void ApplyAlphaPlaneToRgba16Span<TPixel>(
        Span<byte> dst, int w, int h, int dstRowBytes, Av1FrameBuffer<TPixel> alphaFrame,
        int cropX, int cropY, bool fullRange, out bool anyAlpha) where TPixel : unmanaged
    {
        int bitDepth = alphaFrame.BitDepth;
        int maxVal = (1 << bitDepth) - 1;
        int halfMax = maxVal >> 1;
        int shift = Math.Max(0, bitDepth - 8);
        double yBias = fullRange ? 0.0 : (16 << shift);
        double yScale = fullRange ? (65535.0 / maxVal) : (65535.0 / (219 << shift));
        Span<TPixel> aSpan = alphaFrame.PlaneY.Span;
        int aStride = alphaFrame.PlaneY.Stride;
        int aOrigin = alphaFrame.PlaneY.OriginOffset;
        int maxAy = alphaFrame.Height - 1;
        int maxAx = alphaFrame.UpscaledWidth - 1;
        anyAlpha = false;

        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp(cropY + y, 0, maxAy);
            int aRow = aOrigin + (sy * aStride);
            int dstRow = y * dstRowBytes;
            for (int x = 0; x < w; x++)
            {
                int sx = Math.Clamp(cropX + x, 0, maxAx);
                int raw = ReadPx(aSpan, aRow + sx);
                ushort a = fullRange
                    ? ScaleToU16(raw, maxVal, halfMax)
                    : (ushort)Math.Clamp((int)Math.Round((raw - yBias) * yScale), 0, 65535);
                if (a < 65535) anyAlpha = true;
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(dstRow + (x * 8) + 6, 2), a);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ScaleToU16(int val, int maxVal, int halfMax) =>
        (ushort)Math.Clamp((((long)val * 65535L) + halfMax) / maxVal, 0L, 65535L);

    private static ColorSpace ResolveColorSpace(int colorPrimaries) => colorPrimaries switch
    {
        9 => ColorSpace.Rec2020,
        12 => ColorSpace.DisplayP3,
        _ => ColorSpace.Srgb
    };
}
