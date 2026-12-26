using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// HEVC 解碼幀（8/10/12-bit YCbCr / Identity GBR / Monochrome）轉 RGBA8888 與 Alpha 平面套用。
/// 正確遵循 VUI 與 ISOBMFF <c>colr nclx</c> 之 <c>matrix_coefficients</c>（含 Identity=0 GBR 通道置換：Y=G, Cb=B, Cr=R）。
/// </summary>
internal static partial class HevcColorConverter
{
    public static RgbaImage ToRgba(
        HevcFrameBuffer fb,
        int containerMatrixCoefficients,
        bool containerFullRange,
        bool hasContainerColr,
        int extraCropX = 0,
        int extraCropY = 0,
        int overrideOutW = 0,
        int overrideOutH = 0)
    {
        ResolveCropWindow(fb, extraCropX, extraCropY, overrideOutW, overrideOutH, out _, out _, out int outW, out int outH);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(outW * outH * 4));
        _ = TryWriteRgbaInto(fb, rgba, containerMatrixCoefficients, containerFullRange, hasContainerColr, out _, out _, extraCropX, extraCropY, overrideOutW, overrideOutH);
        return new RgbaImage(outW, outH, rgba, hasNonOpaqueAlpha: false);
    }

    public static void ResolveCropWindow(
        HevcFrameBuffer fb,
        int extraCropX,
        int extraCropY,
        int overrideOutW,
        int overrideOutH,
        out int cropX,
        out int cropY,
        out int outW,
        out int outH)
    {
        HevcSps sps = fb.Sps;
        cropX = Math.Clamp(sps.CropOffsetX + extraCropX, 0, Math.Max(0, fb.Width - 1));
        cropY = Math.Clamp(sps.CropOffsetY + extraCropY, 0, Math.Max(0, fb.Height - 1));
        int spsW = Math.Clamp(sps.CroppedWidth, 1, fb.Width - Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1)));
        int spsH = Math.Clamp(sps.CroppedHeight, 1, fb.Height - Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1)));
        outW = overrideOutW > 0 ? Math.Clamp(overrideOutW, 1, fb.Width - cropX) : Math.Clamp(spsW, 1, fb.Width - cropX);
        outH = overrideOutH > 0 ? Math.Clamp(overrideOutH, 1, fb.Height - cropY) : Math.Clamp(spsH, 1, fb.Height - cropY);
    }

    public static bool TryWriteRgbaInto(
        HevcFrameBuffer fb,
        Span<byte> rgba,
        int containerMatrixCoefficients,
        bool containerFullRange,
        bool hasContainerColr,
        out int outW,
        out int outH,
        int extraCropX = 0,
        int extraCropY = 0,
        int overrideOutW = 0,
        int overrideOutH = 0)
    {
        HevcSps sps = fb.Sps;
        ResolveCropWindow(fb, extraCropX, extraCropY, overrideOutW, overrideOutH, out int cropX, out int cropY, out outW, out outH);
        long needed = (long)outW * outH * 4L;
        if (needed <= 0 || needed > int.MaxValue || rgba.Length < needed)
            return false;

        int mc;
        bool fullRange;
        if (sps.ColourDescriptionPresent)
        {
            mc = sps.MatrixCoefficients;
            fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : (hasContainerColr ? containerFullRange : mc == 0);
        }
        else if (hasContainerColr)
        {
            mc = containerMatrixCoefficients;
            fullRange = containerFullRange || mc == 0;
        }
        else
        {
            mc = 6;
            fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : false;
        }
        if (mc == 0) fullRange = true;

        int bdY = fb.BitDepthLuma;
        int bdC = fb.BitDepthChroma;
        float scaleY = 255f / ((1 << bdY) - 1);
        float scaleC = 255f / ((1 << bdC) - 1);
        float midC = 1 << (bdC - 1);
        int yOff = 16 << (bdY - 8);
        float yLimScale = 255f / (219 << (bdY - 8));
        float cLimScale = 255f / (224 << (bdC - 8));
        ref byte dstBase = ref MemoryMarshal.GetReference(rgba);

        if (fb.ChromaArrayType == 0)
        {
            for (int y = 0; y < outH; y++)
            {
                int sy = cropY + y;
                for (int x = 0; x < outW; x++)
                {
                    int rawY = fb.PlaneY[(sy * fb.Width) + cropX + x];
                    byte g = ClampByte(fullRange
                        ? (int)MathF.Round(rawY * scaleY)
                        : (int)MathF.Round((rawY - yOff) * yLimScale));
                    int o = ((y * outW) + x) * 4;
                    rgba[o] = g;
                    rgba[o + 1] = g;
                    rgba[o + 2] = g;
                    rgba[o + 3] = 255;
                }
            }
            return true;
        }

        if (mc == 0)
        {
            for (int y = 0; y < outH; y++)
            {
                int sy = cropY + y;
                int cy = Math.Min(sy / fb.SubHeightC, fb.ChromaHeight - 1);
                int dstRow = y * outW * 4;
                int x = ConvertIdentityGbrRowSimd(
                    outW, cropX, fb.SubWidthC, fb.ChromaWidth,
                    ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneY), sy * fb.Width),
                    ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneCb), cy * fb.ChromaWidth),
                    ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneCr), cy * fb.ChromaWidth),
                    ref Unsafe.Add(ref dstBase, dstRow),
                    fullRange, scaleY, scaleC, yOff, yLimScale);
                for (; x < outW; x++)
                {
                    int sx = cropX + x;
                    int cx = Math.Min(sx / fb.SubWidthC, fb.ChromaWidth - 1);
                    int gRaw = fb.PlaneY[(sy * fb.Width) + sx];
                    int bRaw = fb.PlaneCb[(cy * fb.ChromaWidth) + cx];
                    int rRaw = fb.PlaneCr[(cy * fb.ChromaWidth) + cx];
                    int o = dstRow + (x * 4);
                    rgba[o] = ClampByte(fullRange ? (int)MathF.Round(rRaw * scaleC) : (int)MathF.Round((rRaw - yOff) * yLimScale));
                    rgba[o + 1] = ClampByte(fullRange ? (int)MathF.Round(gRaw * scaleY) : (int)MathF.Round((gRaw - yOff) * yLimScale));
                    rgba[o + 2] = ClampByte(fullRange ? (int)MathF.Round(bRaw * scaleC) : (int)MathF.Round((bRaw - yOff) * yLimScale));
                    rgba[o + 3] = 255;
                }
            }
            return true;
        }

        (float kr, float kb) = mc switch
        {
            1 => (0.2126f, 0.0722f),
            4 => (0.30f, 0.11f),
            5 or 6 => (0.299f, 0.114f),
            7 => (0.212f, 0.087f),
            9 or 10 => (0.2627f, 0.0593f),
            _ => (0.299f, 0.114f)
        };
        float kg = 1f - kr - kb;
        float rv = 2f * (1f - kr);
        float bu = 2f * (1f - kb);
        float gu = -(2f * kb * (1f - kb)) / kg;
        float gv = -(2f * kr * (1f - kr)) / kg;

        for (int y = 0; y < outH; y++)
        {
            int sy = cropY + y;
            int cy = Math.Min(sy / fb.SubHeightC, fb.ChromaHeight - 1);
            int dstRow = y * outW * 4;
            int x = ConvertYCbCrRowSimd(
                outW, cropX, fb.SubWidthC, fb.ChromaWidth,
                ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneY), sy * fb.Width),
                ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneCb), cy * fb.ChromaWidth),
                ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(fb.PlaneCr), cy * fb.ChromaWidth),
                ref Unsafe.Add(ref dstBase, dstRow),
                fullRange, scaleY, scaleC, midC, yOff, yLimScale, cLimScale, rv, gu, gv, bu);
            for (; x < outW; x++)
            {
                int sx = cropX + x;
                int cx = Math.Min(sx / fb.SubWidthC, fb.ChromaWidth - 1);
                int yRaw = fb.PlaneY[(sy * fb.Width) + sx];
                int cbRaw = fb.PlaneCb[(cy * fb.ChromaWidth) + cx];
                int crRaw = fb.PlaneCr[(cy * fb.ChromaWidth) + cx];

                float yf = fullRange ? (yRaw * scaleY) : ((yRaw - yOff) * yLimScale);
                float cb = fullRange ? ((cbRaw - midC) * scaleC) : ((cbRaw - midC) * cLimScale);
                float cr = fullRange ? ((crRaw - midC) * scaleC) : ((crRaw - midC) * cLimScale);

                int o = dstRow + (x * 4);
                rgba[o] = ClampByte((int)MathF.Round(yf + (rv * cr)));
                rgba[o + 1] = ClampByte((int)MathF.Round(yf + (gu * cb) + (gv * cr)));
                rgba[o + 2] = ClampByte((int)MathF.Round(yf + (bu * cb)));
                rgba[o + 3] = 255;
            }
        }
        return true;
    }

    public static RgbaImage ApplyAsAlpha(HevcFrameBuffer alphaFrame, RgbaImage target, bool fallbackFullRange = true)
    {
        ApplyAsAlphaInto(alphaFrame, target.RgbaPixels, target.Width, target.Height, out bool nonOpaque, fallbackFullRange);
        bool hasNonOpaque = target.HasNonOpaqueAlpha || nonOpaque;
        return hasNonOpaque != target.HasNonOpaqueAlpha
            ? new RgbaImage(target.Width, target.Height, target.RgbaPixels, hasNonOpaque)
            : target;
    }

    public static void ApplyAsAlphaInto(
        HevcFrameBuffer alphaFrame, Span<byte> px, int tw, int th, out bool hasNonOpaque, bool fallbackFullRange = true)
    {
        HevcSps sps = alphaFrame.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, alphaFrame.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, alphaFrame.Height - 1));
        int aw = Math.Clamp(sps.CroppedWidth, 1, alphaFrame.Width - cropX);
        int ah = Math.Clamp(sps.CroppedHeight, 1, alphaFrame.Height - cropY);
        int copyW = Math.Min(aw, tw);
        int copyH = Math.Min(ah, th);

        bool fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : fallbackFullRange;
        int bd = alphaFrame.BitDepthLuma;
        float scale = 255f / ((1 << bd) - 1);
        int yOff = 16 << (bd - 8);
        float yLimScale = 255f / (219 << (bd - 8));

        hasNonOpaque = false;
        for (int y = 0; y < copyH; y++)
        {
            int sy = cropY + y;
            for (int x = 0; x < copyW; x++)
            {
                int raw = alphaFrame.PlaneY[(sy * alphaFrame.Width) + cropX + x];
                byte a = ClampByte(fullRange
                    ? (int)MathF.Round(raw * scale)
                    : (int)MathF.Round((raw - yOff) * yLimScale));
                if (a < 255) hasNonOpaque = true;
                px[(((y * tw) + x) * 4) + 3] = a;
            }
        }
    }

    public static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    /// <summary>將 8/10/12-bit HEVC 影格轉換為保留完整位深精度之 <see cref="Pixmap"/>。</summary>
    public static Pixmap ToPixmap(
        HevcFrameBuffer fb,
        int containerMatrixCoefficients,
        bool containerFullRange,
        bool hasContainerColr,
        PixelFormat? targetFormat = null)
    {
        int bdY = fb.BitDepthLuma;
        int bdC = fb.BitDepthChroma;
        if (bdY <= 8 && bdC <= 8 && (targetFormat is null or PixelFormat.Rgba8888))
        {
            RgbaImage img = ToRgba(fb, containerMatrixCoefficients, containerFullRange, hasContainerColr);
            return Pixmap.FromRgbaImage(img);
        }

        HevcSps sps0 = fb.Sps;
        int cx0 = Math.Clamp(sps0.CropOffsetX, 0, Math.Max(0, fb.Width - 1));
        int cy0 = Math.Clamp(sps0.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int w0 = Math.Clamp(sps0.CroppedWidth, 1, fb.Width - cx0), h0 = Math.Clamp(sps0.CroppedHeight, 1, fb.Height - cy0);
        byte[] dstBytes = new byte[checked(w0 * h0 * 8)];
        WriteRgba16Into(fb, containerMatrixCoefficients, containerFullRange, hasContainerColr, dstBytes, w0 * 8, 0, 0, w0, h0, out ColorManagement.ColorSpace cs0);
        var pm = new Pixmap(new PixmapInfo(w0, h0, PixelFormat.Rgba16161616, AlphaType.Opaque, cs0), dstBytes, w0 * 8);
        return targetFormat.HasValue && targetFormat.Value != pm.Info.Format ? pm.ConvertTo(pm.Info with { Format = targetFormat.Value }) : pm;
    }
    public static void WriteRgba16Into(
        HevcFrameBuffer fb, int containerMatrixCoefficients, bool containerFullRange, bool hasContainerColr,
        Span<byte> dstRgba16, int dstRowBytes, int exX, int exY, int reqW, int reqH, out ColorManagement.ColorSpace cs)
    {
        int bdY = fb.BitDepthLuma, bdC = fb.BitDepthChroma;
        HevcSps sps = fb.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX + exX, 0, Math.Max(0, fb.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY + exY, 0, Math.Max(0, fb.Height - 1));
        int outW = reqW > 0 ? Math.Clamp(reqW, 1, fb.Width - cropX) : Math.Clamp(sps.CroppedWidth, 1, fb.Width - cropX);
        int outH = reqH > 0 ? Math.Clamp(reqH, 1, fb.Height - cropY) : Math.Clamp(sps.CroppedHeight, 1, fb.Height - cropY);

        int mc;
        bool fullRange;
        if (sps.ColourDescriptionPresent)
        {
            mc = sps.MatrixCoefficients;
            fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : (hasContainerColr ? containerFullRange : mc == 0);
        }
        else if (hasContainerColr)
        {
            mc = containerMatrixCoefficients;
            fullRange = containerFullRange || mc == 0;
        }
        else
        {
            mc = 6;
            fullRange = sps.VideoSignalTypePresent && sps.VideoFullRangeFlag;
        }
        if (mc == 0) fullRange = true;

        cs = sps.ColourDescriptionPresent
            ? sps.ColourPrimaries switch { 9 => ColorManagement.ColorSpace.Rec2020, 12 => ColorManagement.ColorSpace.DisplayP3, _ => ColorManagement.ColorSpace.Srgb }
            : ColorManagement.ColorSpace.Srgb;
        double scaleY = 65535.0 / ((1 << bdY) - 1);
        double scaleC = 65535.0 / ((1 << bdC) - 1);
        double midC = 1 << (bdC - 1);
        int yOff = 16 << (bdY - 8);
        double yLimScale = 65535.0 / (219 << (bdY - 8));
        double cLimScale = 65535.0 / (224 << (bdC - 8));

        if (fb.ChromaArrayType == 0)
        {
            for (int y = 0; y < outH; y++)
            {
                int sy = cropY + y;
                for (int x = 0; x < outW; x++)
                {
                    int rawY = fb.PlaneY[(sy * fb.Width) + cropX + x];
                    ushort g = ClampU16(fullRange ? (int)Math.Round(rawY * scaleY) : (int)Math.Round((rawY - yOff) * yLimScale));
                    Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, outW * 8));
                    int o = x * 4;
                    dstU16[o] = g; dstU16[o + 1] = g; dstU16[o + 2] = g; dstU16[o + 3] = 65535;
                }
            }
        }
        else if (mc == 0)
        {
            for (int y = 0; y < outH; y++)
            {
                int sy = cropY + y;
                int cy = Math.Min(sy / fb.SubHeightC, fb.ChromaHeight - 1);
                for (int x = 0; x < outW; x++)
                {
                    int sx = cropX + x;
                    int cx = Math.Min(sx / fb.SubWidthC, fb.ChromaWidth - 1);
                    int gRaw = fb.PlaneY[(sy * fb.Width) + sx];
                    int bRaw = fb.PlaneCb[(cy * fb.ChromaWidth) + cx];
                    int rRaw = fb.PlaneCr[(cy * fb.ChromaWidth) + cx];
                    Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, outW * 8));
                    int o = x * 4;
                    dstU16[o] = ClampU16(fullRange ? (int)Math.Round(rRaw * scaleC) : (int)Math.Round((rRaw - yOff) * yLimScale));
                    dstU16[o + 1] = ClampU16(fullRange ? (int)Math.Round(gRaw * scaleY) : (int)Math.Round((gRaw - yOff) * yLimScale));
                    dstU16[o + 2] = ClampU16(fullRange ? (int)Math.Round(bRaw * scaleC) : (int)Math.Round((bRaw - yOff) * yLimScale));
                    dstU16[o + 3] = 65535;
                }
            }
        }
        else
        {
            (double kr, double kb) = mc switch
            {
                1 => (0.2126, 0.0722),
                4 => (0.30, 0.11),
                5 or 6 => (0.299, 0.114),
                7 => (0.212, 0.087),
                9 or 10 => (0.2627, 0.0593),
                _ => (0.299, 0.114)
            };
            double kg = 1.0 - kr - kb;
            double rv = 2.0 * (1.0 - kr);
            double bu = 2.0 * (1.0 - kb);
            double gu = (-2.0 * kb * (1.0 - kb)) / kg;
            double gv = (-2.0 * kr * (1.0 - kr)) / kg;

            for (int y = 0; y < outH; y++)
            {
                int sy = cropY + y;
                int cy = Math.Min(sy / fb.SubHeightC, fb.ChromaHeight - 1);
                for (int x = 0; x < outW; x++)
                {
                    int sx = cropX + x;
                    int cx = Math.Min(sx / fb.SubWidthC, fb.ChromaWidth - 1);
                    int yRaw = fb.PlaneY[(sy * fb.Width) + sx];
                    int cbRaw = fb.PlaneCb[(cy * fb.ChromaWidth) + cx];
                    int crRaw = fb.PlaneCr[(cy * fb.ChromaWidth) + cx];
                    double yf = fullRange ? (yRaw * scaleY) : ((yRaw - yOff) * yLimScale);
                    double cb = fullRange ? ((cbRaw - midC) * scaleC) : ((cbRaw - midC) * cLimScale);
                    double cr = fullRange ? ((crRaw - midC) * scaleC) : ((crRaw - midC) * cLimScale);
                    Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dstRgba16.Slice(y * dstRowBytes, outW * 8));
                    int o = x * 4;
                    dstU16[o] = ClampU16((int)Math.Round(yf + (rv * cr)));
                    dstU16[o + 1] = ClampU16((int)Math.Round(yf + (gu * cb) + (gv * cr)));
                    dstU16[o + 2] = ClampU16((int)Math.Round(yf + (bu * cb)));
                    dstU16[o + 3] = 65535;
                }
            }
        }
    }

    /// <summary>以 16-bit 精度將單色 HEVC Alpha 輔助幀套用至 <see cref="Pixmap"/>。</summary>
    public static Pixmap ApplyAsAlphaToPixmap(HevcFrameBuffer alphaFrame, Pixmap target, bool fallbackFullRange = true)
    {
        if (target.Info.Format != PixelFormat.Rgba16161616)
            target = target.ConvertTo(target.Info with { Format = PixelFormat.Rgba16161616, AlphaType = AlphaType.Unpremultiplied });
        byte[] copy = target.ReadOnlySpan.ToArray();
        ApplyAlphaToRgba16Span(alphaFrame, copy, target.Width, target.Height, target.RowBytes, fallbackFullRange, out bool anyAlpha);
        return new Pixmap(target.Info with { AlphaType = anyAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque }, copy, target.RowBytes);
    }

    public static void ApplyAlphaToRgba16Span(HevcFrameBuffer alphaFrame, Span<byte> dst, int targetW, int targetH, int dstRowBytes, bool fallbackFullRange, out bool anyAlpha)
    {
        HevcSps sps = alphaFrame.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, alphaFrame.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, alphaFrame.Height - 1));
        int copyW = Math.Min(Math.Clamp(sps.CroppedWidth, 1, alphaFrame.Width - cropX), targetW);
        int copyH = Math.Min(Math.Clamp(sps.CroppedHeight, 1, alphaFrame.Height - cropY), targetH);
        bool fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : fallbackFullRange;
        int bd = alphaFrame.BitDepthLuma;
        double scale = 65535.0 / ((1 << bd) - 1);
        int yOff = 16 << (bd - 8);
        double yLimScale = 65535.0 / (219 << (bd - 8));

        anyAlpha = false;
        for (int y = 0; y < copyH; y++)
        {
            int sy = cropY + y;
            for (int x = 0; x < copyW; x++)
            {
                int raw = alphaFrame.PlaneY[(sy * alphaFrame.Width) + cropX + x];
                ushort a = ClampU16(fullRange ? (int)Math.Round(raw * scale) : (int)Math.Round((raw - yOff) * yLimScale));
                if (a < 65535) anyAlpha = true;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice((y * dstRowBytes) + (x * 8) + 6, 2), a);
            }
        }
    }

    private static ushort ClampU16(int v) => (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : v));
}
