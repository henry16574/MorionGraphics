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
        bool hasContainerColr)
    {
        HevcSps sps = fb.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int outW = Math.Clamp(sps.CroppedWidth, 1, fb.Width - cropX);
        int outH = Math.Clamp(sps.CroppedHeight, 1, fb.Height - cropY);

        // Priority: VUI matrix_coefficients==0 (Identity GBR) always wins over generic container nclx!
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
            mc = 6; // BT.601 fallback
            fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : false;
        }

        // Identity (GBR) is always full-range unless explicitly specified otherwise
        if (mc == 0) fullRange = true;

        byte[] rgba = GC.AllocateUninitializedArray<byte>(outW * outH * 4);
        int bdY = fb.BitDepthLuma;
        int bdC = fb.BitDepthChroma;
        float scaleY = 255f / ((1 << bdY) - 1);
        float scaleC = 255f / ((1 << bdC) - 1);
        float midC = (1 << (bdC - 1));
        int yOff = 16 << (bdY - 8);
        float yLimScale = 255f / (219 << (bdY - 8));
        float cLimScale = 255f / (224 << (bdC - 8));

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
            return new RgbaImage(outW, outH, rgba, hasNonOpaqueAlpha: false);
        }

        // Identity matrix (matrix_coefficients == 0): G = PlaneY, B = PlaneCb, R = PlaneCr (ITU-T H.265 / ISO 23001-8)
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
                    ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow),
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
            return new RgbaImage(outW, outH, rgba, hasNonOpaqueAlpha: false);
        }

        // YCbCr matrix coefficients (Kr, Kb)
        (float kr, float kb) = mc switch
        {
            1 => (0.2126f, 0.0722f),   // BT.709
            4 => (0.30f, 0.11f),       // FCC
            5 or 6 => (0.299f, 0.114f), // BT.601
            7 => (0.212f, 0.087f),     // SMPTE 240M
            9 or 10 => (0.2627f, 0.0593f), // BT.2020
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
                ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow),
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

        return new RgbaImage(outW, outH, rgba, hasNonOpaqueAlpha: false);
    }

    public static RgbaImage ApplyAsAlpha(HevcFrameBuffer alphaFrame, RgbaImage target, bool fallbackFullRange = true)
    {
        HevcSps sps = alphaFrame.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, alphaFrame.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, alphaFrame.Height - 1));
        int aw = Math.Clamp(sps.CroppedWidth, 1, alphaFrame.Width - cropX);
        int ah = Math.Clamp(sps.CroppedHeight, 1, alphaFrame.Height - cropY);
        int tw = target.Width;
        int th = target.Height;
        int copyW = Math.Min(aw, tw);
        int copyH = Math.Min(ah, th);

        bool fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : fallbackFullRange;
        int bd = alphaFrame.BitDepthLuma;
        float scale = 255f / ((1 << bd) - 1);
        int yOff = 16 << (bd - 8);
        float yLimScale = 255f / (219 << (bd - 8));

        byte[] px = target.RgbaPixels;
        bool hasNonOpaque = target.HasNonOpaqueAlpha;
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
        return hasNonOpaque != target.HasNonOpaqueAlpha
            ? new RgbaImage(tw, th, px, hasNonOpaque)
            : target;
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

        HevcSps sps = fb.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int outW = Math.Clamp(sps.CroppedWidth, 1, fb.Width - cropX);
        int outH = Math.Clamp(sps.CroppedHeight, 1, fb.Height - cropY);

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

        ColorManagement.ColorSpace cs = sps.ColourDescriptionPresent
            ? sps.ColourPrimaries switch
            {
                9 => ColorManagement.ColorSpace.Rec2020,
                12 => ColorManagement.ColorSpace.DisplayP3,
                _ => ColorManagement.ColorSpace.Srgb
            }
            : ColorManagement.ColorSpace.Srgb;

        byte[] dstBytes = new byte[checked(outW * outH * 8)];
        Span<ushort> dstU16 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(dstBytes.AsSpan());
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
                    int o = ((y * outW) + x) * 4;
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
                    int o = ((y * outW) + x) * 4;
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
                    int o = ((y * outW) + x) * 4;
                    dstU16[o] = ClampU16((int)Math.Round(yf + (rv * cr)));
                    dstU16[o + 1] = ClampU16((int)Math.Round(yf + (gu * cb) + (gv * cr)));
                    dstU16[o + 2] = ClampU16((int)Math.Round(yf + (bu * cb)));
                    dstU16[o + 3] = 65535;
                }
            }
        }

        var pm = new Pixmap(new PixmapInfo(outW, outH, PixelFormat.Rgba16161616, AlphaType.Opaque, cs), dstBytes, outW * 8);
        return targetFormat.HasValue && targetFormat.Value != pm.Info.Format
            ? pm.ConvertTo(pm.Info with { Format = targetFormat.Value })
            : pm;
    }

    /// <summary>以 16-bit 精度將單色 HEVC Alpha 輔助幀套用至 <see cref="Pixmap"/>。</summary>
    public static Pixmap ApplyAsAlphaToPixmap(HevcFrameBuffer alphaFrame, Pixmap target, bool fallbackFullRange = true)
    {
        if (target.Info.Format != PixelFormat.Rgba16161616)
            target = target.ConvertTo(target.Info with { Format = PixelFormat.Rgba16161616, AlphaType = AlphaType.Unpremultiplied });

        HevcSps sps = alphaFrame.Sps;
        int cropX = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, alphaFrame.Width - 1));
        int cropY = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, alphaFrame.Height - 1));
        int copyW = Math.Min(Math.Clamp(sps.CroppedWidth, 1, alphaFrame.Width - cropX), target.Width);
        int copyH = Math.Min(Math.Clamp(sps.CroppedHeight, 1, alphaFrame.Height - cropY), target.Height);
        bool fullRange = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : fallbackFullRange;
        int bd = alphaFrame.BitDepthLuma;
        double scale = 65535.0 / ((1 << bd) - 1);
        int yOff = 16 << (bd - 8);
        double yLimScale = 65535.0 / (219 << (bd - 8));

        byte[] copy = target.ReadOnlySpan.ToArray();
        bool anyAlpha = false;
        for (int y = 0; y < copyH; y++)
        {
            int sy = cropY + y;
            for (int x = 0; x < copyW; x++)
            {
                int raw = alphaFrame.PlaneY[(sy * alphaFrame.Width) + cropX + x];
                ushort a = ClampU16(fullRange ? (int)Math.Round(raw * scale) : (int)Math.Round((raw - yOff) * yLimScale));
                if (a < 65535) anyAlpha = true;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan((y * target.RowBytes) + (x * 8) + 6, 2), a);
            }
        }

        return new Pixmap(target.Info with { AlphaType = anyAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque }, copy, target.RowBytes);
    }

    private static ushort ClampU16(int v) => (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : v));
}
