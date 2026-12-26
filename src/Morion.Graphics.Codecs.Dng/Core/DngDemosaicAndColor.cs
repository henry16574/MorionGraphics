using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Dng.Core;

/// <summary>
/// 純託管 Adobe DNG / TIFF-EP 色彩管線：
/// 實作原地正規化、Malvar-He-Cutler 5×5 Bayer CFA 去馬賽克（AVX2+FMA 平行內區）、
/// AsShotNeutral 白平衡、<c>ColorMatrix1</c> XYZ→sRGB 轉換、EV 曝光補償、LUT Gamma 與 EXIF 方向校正。
/// </summary>
internal static partial class DngDemosaicAndColor
{
    public static RgbaImage ConvertRawToRgba(float[] samples, DngIfdMetadata meta)
    {
        byte[] rgba = ConvertRawToRgbaBytes(samples, meta, reusableRgba: null, out int cw, out int ch);
        return new RgbaImage(cw, ch, rgba, hasNonOpaqueAlpha: false);
    }

    public static byte[] ConvertRawToRgbaBytes(
        float[] samples, DngIfdMetadata meta, byte[]? reusableRgba, out int outW, out int outH)
    {
        DngContainerParser.ResolveCropRect(meta.Width, meta.Height, meta, out _, out _, out int cw, out int ch);
        bool swap = meta.Orientation is >= 5 and <= 8;
        int finalW = swap ? ch : cw;
        int finalH = swap ? cw : ch;
        byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(checked(finalW * finalH * 4));
        ConvertRawToRgbaSpan(samples, meta, rgba, out outW, out outH);
        return rgba;
    }

    public static void ConvertRawToRgbaSpan(
        float[] samples, DngIfdMetadata meta, Span<byte> dstRgba, out int outW, out int outH)
    {
        int rawW = meta.Width, rawH = meta.Height;
        int spp = Math.Max(1, meta.SamplesPerPixel);

        NormalizeSamplesInPlace(samples, meta, spp);

        int rgbLen = rawW * rawH * 3;
        bool isCfa = meta.PhotometricInterpretation == 32803;
        bool whiteIsZero = meta.PhotometricInterpretation == 0;
        float[]? rentedRgb = null;
        float[] rgbLin;
        if (isCfa)
        {
            rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen);
            rgbLin = rentedRgb;
            DemosaicMalvar5x5Fast(samples, rawW, rawH, meta.CfaPattern, rgbLin);
        }
        else if (spp == 3)
        {
            rgbLin = samples;
        }
        else
        {
            rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen);
            rgbLin = rentedRgb;
            int totalPx = rawW * rawH;
            if (spp >= 3)
            {
                for (int i = 0; i < totalPx; i++)
                {
                    int si = i * spp, di = i * 3;
                    rgbLin[di] = samples[si];
                    rgbLin[di + 1] = samples[si + 1];
                    rgbLin[di + 2] = samples[si + 2];
                }
            }
            else
            {
                for (int i = 0; i < totalPx; i++)
                {
                    float g = whiteIsZero ? (1f - samples[i]) : samples[i];
                    int di = i * 3;
                    rgbLin[di] = g;
                    rgbLin[di + 1] = g;
                    rgbLin[di + 2] = g;
                }
            }
        }

        byte[]? rentedTmp = null;
        try
        {
            ResolveColorParams(meta, out float wbR, out float wbG, out float wbB, out bool applyCamToSrgb, out float m0, out float m1, out float m2, out float m3, out float m4, out float m5, out float m6, out float m7, out float m8, out float evGain);

            DngContainerParser.ResolveCropRect(rawW, rawH, meta, out int cx, out int cy, out int cw, out int ch);
            bool needOrient = meta.Orientation is >= 2 and <= 8;
            bool simpleWb = wbR == 1f && wbG == 1f && wbB == 1f && !applyCamToSrgb && evGain == 1f;
            bool useParallel = MorionExecutionOptions.EnableIntraImageMultiThreading && (long)cw * ch >= ParallelPixelThreshold && ch >= 16 && Environment.ProcessorCount > 1;

            if (!needOrient && !useParallel)
            {
                ConvertRowsSpanRange(rgbLin, dstRgba, rawW, cx, cy, cw, 0, ch, simpleWb, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);
                outW = cw;
                outH = ch;
                return;
            }

            int rawBytesLen = checked(cw * ch * 4);
            rentedTmp = ArrayPool<byte>.Shared.Rent(rawBytesLen);
            if (useParallel)
                ConvertRowsParallel(rgbLin, rentedTmp, rawW, cx, cy, cw, ch, simpleWb, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);
            else
                ConvertRowsSpanRange(rgbLin, rentedTmp.AsSpan(0, rawBytesLen), rawW, cx, cy, cw, 0, ch, simpleWb, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);

            if (needOrient)
            {
                byte[] oriented = ApplyExifOrientationFast(rentedTmp, ref cw, ref ch, meta.Orientation);
                oriented.AsSpan(0, cw * ch * 4).CopyTo(dstRgba);
            }
            else
            {
                rentedTmp.AsSpan(0, rawBytesLen).CopyTo(dstRgba);
            }

            outW = cw;
            outH = ch;
        }
        finally
        {
            if (rentedTmp is not null) ArrayPool<byte>.Shared.Return(rentedTmp);
            if (rentedRgb is not null) ArrayPool<float>.Shared.Return(rentedRgb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte LinearToSrgbByteFastRef(float lin, ref byte lutRef)
    {
        if (lin <= 0f) return 0;
        if (lin >= 1f) return 255;
        return Unsafe.Add(ref lutRef, (int)((lin * SrgbByteLutMax) + 0.5f));
    }

    public static Pixmap ConvertRawToPixmap(float[] samples, DngIfdMetadata meta, PixelFormat? targetFormat)
    {
        int rawW = meta.Width, rawH = meta.Height;
        int spp = Math.Max(1, meta.SamplesPerPixel);

        NormalizeSamplesInPlace(samples, meta, spp);

        int rgbLen = rawW * rawH * 3;
        bool isCfa = meta.PhotometricInterpretation == 32803;
        bool whiteIsZero = meta.PhotometricInterpretation == 0;
        float[]? rentedRgb = null;
        float[] rgbLin;
        if (isCfa)
        {
            rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen);
            rgbLin = rentedRgb;
            DemosaicMalvar5x5Fast(samples, rawW, rawH, meta.CfaPattern, rgbLin);
        }
        else if (spp == 3)
        {
            rgbLin = samples;
        }
        else
        {
            rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen);
            rgbLin = rentedRgb;
            int totalPx = rawW * rawH;
            if (spp >= 3)
            {
                for (int i = 0; i < totalPx; i++)
                {
                    int si = i * spp, di = i * 3;
                    rgbLin[di] = samples[si];
                    rgbLin[di + 1] = samples[si + 1];
                    rgbLin[di + 2] = samples[si + 2];
                }
            }
            else
            {
                for (int i = 0; i < totalPx; i++)
                {
                    float g = whiteIsZero ? (1f - samples[i]) : samples[i];
                    int di = i * 3;
                    rgbLin[di] = g;
                    rgbLin[di + 1] = g;
                    rgbLin[di + 2] = g;
                }
            }
        }

        try
        {
            ResolveColorParams(meta, out float wbR, out float wbG, out float wbB, out bool applyCamToSrgb, out float m0, out float m1, out float m2, out float m3, out float m4, out float m5, out float m6, out float m7, out float m8, out float evGain);
            DngContainerParser.ResolveCropRect(rawW, rawH, meta, out int cx, out int cy, out int cw, out int ch);

            PixelFormat outFmt = targetFormat ?? (meta.BitsPerSample > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
            bool writeLinear = outFmt is PixelFormat.RgbaF16 or PixelFormat.RgbaF32;
            var outInfo = new PixmapInfo(
                cw, ch, outFmt, AlphaType.Opaque,
                writeLinear ? ColorSpace.LinearSrgb : ColorSpace.Srgb);
            int bpp = outInfo.BytesPerPixel;
            byte[] outBytes = GC.AllocateUninitializedArray<byte>(checked(cw * ch * bpp));

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)cw * ch >= ParallelPixelThreshold && ch >= 16 && Environment.ProcessorCount > 1)
                WritePixmapRowsParallel(rgbLin, outBytes, rawW, cx, cy, cw, ch, outFmt, writeLinear, bpp, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);
            else
                WritePixmapRowsRange(rgbLin, outBytes, rawW, cx, cy, cw, cw * bpp, 0, ch, outFmt, writeLinear, bpp, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);

            if (meta.Orientation is >= 2 and <= 8)
            {
                outBytes = ApplyExifOrientationBpp(outBytes, ref cw, ref ch, bpp, meta.Orientation);
                outInfo = outInfo with { Width = cw, Height = ch };
            }

            return new Pixmap(outInfo, outBytes, cw * bpp);
        }
        finally
        {
            if (rentedRgb is not null) ArrayPool<float>.Shared.Return(rentedRgb);
        }
    }

    private static void ResolveColorParams(
        DngIfdMetadata meta,
        out float wbR, out float wbG, out float wbB,
        out bool applyCamToSrgb,
        out float m0, out float m1, out float m2,
        out float m3, out float m4, out float m5,
        out float m6, out float m7, out float m8,
        out float evGain)
    {
        wbR = 1f; wbG = 1f; wbB = 1f;
        if (meta.AsShotNeutral.Length >= 3)
        {
            wbR = meta.AsShotNeutral[0] > 1e-4f ? 1f / meta.AsShotNeutral[0] : 1f;
            wbG = meta.AsShotNeutral[1] > 1e-4f ? 1f / meta.AsShotNeutral[1] : 1f;
            wbB = meta.AsShotNeutral[2] > 1e-4f ? 1f / meta.AsShotNeutral[2] : 1f;
            float normG = wbG > 1e-4f ? wbG : 1f;
            wbR /= normG; wbG = 1f; wbB /= normG;
        }

        applyCamToSrgb = meta.ColorMatrix1.Length >= 9;
        m0 = 1f; m1 = 0f; m2 = 0f;
        m3 = 0f; m4 = 1f; m5 = 0f;
        m6 = 0f; m7 = 0f; m8 = 1f;
        if (applyCamToSrgb)
        {
            Span<float> camToSrgb = stackalloc float[9];
            ComputeCameraToSrgbMatrix(meta.ColorMatrix1, camToSrgb);
            m0 = camToSrgb[0]; m1 = camToSrgb[1]; m2 = camToSrgb[2];
            m3 = camToSrgb[3]; m4 = camToSrgb[4]; m5 = camToSrgb[5];
            m6 = camToSrgb[6]; m7 = camToSrgb[7]; m8 = camToSrgb[8];
        }

        evGain = MathF.Abs(meta.BaselineExposure) > 1e-4f ? MathF.Pow(2f, meta.BaselineExposure) : 1f;
    }

    private static byte[] ApplyExifOrientationBpp(byte[] src, ref int w, ref int h, int bpp, int ori)
    {
        if (bpp == 4) return ApplyExifOrientationFast(src, ref w, ref h, ori);
        bool swap = ori is >= 5 and <= 8;
        int dw = swap ? h : w, dh = swap ? w : h;
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(dw * dh * bpp));
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                (int dx, int dy) = ori switch
                {
                    2 => (w - 1 - x, y),
                    3 => (w - 1 - x, h - 1 - y),
                    4 => (x, h - 1 - y),
                    5 => (y, x),
                    6 => (h - 1 - y, x),
                    7 => (h - 1 - y, w - 1 - x),
                    8 => (y, w - 1 - x),
                    _ => (x, y)
                };
                src.AsSpan(((y * w) + x) * bpp, bpp).CopyTo(dst.AsSpan(((dy * dw) + dx) * bpp, bpp));
            }
        }
        w = dw; h = dh;
        return dst;
    }

    private static void ComputeCameraToSrgbMatrix(float[] cm1, Span<float> dst3x3)
    {
        Span<float> camToXyz = stackalloc float[9];
        if (!TryInvert3x3(cm1, camToXyz))
        {
            dst3x3[0] = 1f; dst3x3[4] = 1f; dst3x3[8] = 1f;
            return;
        }
        ReadOnlySpan<float> xyzToSrgb =
        [
             3.1338561f, -1.6168667f, -0.4906146f,
            -0.9787684f,  1.9161415f,  0.0334540f,
             0.0719453f, -0.2289914f,  1.4052427f
        ];
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                dst3x3[(r * 3) + c] =
                    (xyzToSrgb[r * 3] * camToXyz[c]) +
                    (xyzToSrgb[(r * 3) + 1] * camToXyz[3 + c]) +
                    (xyzToSrgb[(r * 3) + 2] * camToXyz[6 + c]);
            }
        }
    }

    private static bool TryInvert3x3(float[] m, Span<float> inv)
    {
        float c00 = (m[4] * m[8]) - (m[5] * m[7]);
        float c01 = (m[5] * m[6]) - (m[3] * m[8]);
        float c02 = (m[3] * m[7]) - (m[4] * m[6]);
        float det = (m[0] * c00) + (m[1] * c01) + (m[2] * c02);
        if (MathF.Abs(det) < 1e-8f) return false;
        float invDet = 1f / det;
        inv[0] = c00 * invDet;
        inv[1] = ((m[2] * m[7]) - (m[1] * m[8])) * invDet;
        inv[2] = ((m[1] * m[5]) - (m[2] * m[4])) * invDet;
        inv[3] = c01 * invDet;
        inv[4] = ((m[0] * m[8]) - (m[2] * m[6])) * invDet;
        inv[5] = ((m[2] * m[3]) - (m[0] * m[5])) * invDet;
        inv[6] = c02 * invDet;
        inv[7] = ((m[1] * m[6]) - (m[0] * m[7])) * invDet;
        inv[8] = ((m[0] * m[4]) - (m[1] * m[3])) * invDet;
        return true;
    }

    private static void ConvertRowsParallel(
        float[] rgbLin, byte[] rgba, int rawW, int cx, int cy, int cw, int ch, bool simpleWb,
        float wbR, float wbG, float wbB, bool applyCamToSrgb,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8, float evGain)
    {
        int strips = Math.Min(Environment.ProcessorCount, ch / 8);
        int rowsPerStrip = (ch + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(ch, y0 + rowsPerStrip);
            if (y0 < y1) ConvertRowsSpanRange(rgbLin, rgba, rawW, cx, cy, cw, y0, y1, simpleWb, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);
        });
    }

    private static void ConvertRowsSpanRange(
        float[] rgbLin, Span<byte> rgba, int rawW, int cx, int cy, int cw, int y0, int y1, bool simpleWb,
        float wbR, float wbG, float wbB, bool applyCamToSrgb,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8, float evGain)
    {
        ref float srcRef = ref MemoryMarshal.GetArrayDataReference(rgbLin);
        ref byte dstRef = ref MemoryMarshal.GetReference(rgba);
        ref byte lutRef = ref MemoryMarshal.GetArrayDataReference(LinearToSrgbByteLut);
        for (int y = y0; y < y1; y++)
        {
            int srcRow = (((cy + y) * rawW) + cx) * 3;
            int dstRow = y * cw * 4;
            if (simpleWb)
            {
                for (int x = 0; x < cw; x++)
                {
                    int si = srcRow + (x * 3);
                    byte rb = LinearToSrgbByteFastRef(Unsafe.Add(ref srcRef, si), ref lutRef);
                    byte gb = LinearToSrgbByteFastRef(Unsafe.Add(ref srcRef, si + 1), ref lutRef);
                    byte bb = LinearToSrgbByteFastRef(Unsafe.Add(ref srcRef, si + 2), ref lutRef);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstRow + (x * 4)), (uint)rb | ((uint)gb << 8) | ((uint)bb << 16) | 0xFF000000u);
                }
            }
            else
            {
                for (int x = 0; x < cw; x++)
                {
                    int si = srcRow + (x * 3);
                    float r = MathF.Max(0f, Unsafe.Add(ref srcRef, si) * wbR);
                    float g = MathF.Max(0f, Unsafe.Add(ref srcRef, si + 1) * wbG);
                    float b = MathF.Max(0f, Unsafe.Add(ref srcRef, si + 2) * wbB);
                    if (applyCamToSrgb)
                    {
                        float sr = (m0 * r) + (m1 * g) + (m2 * b);
                        float sg = (m3 * r) + (m4 * g) + (m5 * b);
                        float sb = (m6 * r) + (m7 * g) + (m8 * b);
                        r = sr; g = sg; b = sb;
                    }
                    byte rb = LinearToSrgbByteFastRef(Math.Clamp(r * evGain, 0f, 1f), ref lutRef);
                    byte gb = LinearToSrgbByteFastRef(Math.Clamp(g * evGain, 0f, 1f), ref lutRef);
                    byte bb = LinearToSrgbByteFastRef(Math.Clamp(b * evGain, 0f, 1f), ref lutRef);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstRow + (x * 4)), (uint)rb | ((uint)gb << 8) | ((uint)bb << 16) | 0xFF000000u);
                }
            }
        }
    }

    private static void WritePixmapRowsParallel(
        float[] rgbLin, byte[] outBytes, int rawW, int cx, int cy, int cw, int ch, PixelFormat outFmt, bool writeLinear, int bpp,
        float wbR, float wbG, float wbB, bool applyCamToSrgb,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8, float evGain)
    {
        int strips = Math.Min(Environment.ProcessorCount, ch / 8);
        int rowsPerStrip = (ch + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(ch, y0 + rowsPerStrip);
            if (y0 < y1) WritePixmapRowsRange(rgbLin, outBytes, rawW, cx, cy, cw, cw * bpp, y0, y1, outFmt, writeLinear, bpp, wbR, wbG, wbB, applyCamToSrgb, m0, m1, m2, m3, m4, m5, m6, m7, m8, evGain);
        });
    }

    private static void WritePixmapRowsRange(
        float[] rgbLin, Span<byte> outSpan, int rawW, int cx, int cy, int cw, int dstRowBytes, int y0, int y1, PixelFormat outFmt, bool writeLinear, int bpp,
        float wbR, float wbG, float wbB, bool applyCamToSrgb,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8, float evGain)
    {
        bool isRgba16 = outFmt == PixelFormat.Rgba16161616, isRgba8 = outFmt == PixelFormat.Rgba8888, isBgra8 = outFmt == PixelFormat.Bgra8888;
        ref byte lutRef = ref MemoryMarshal.GetArrayDataReference(LinearToSrgbByteLut), outRef = ref MemoryMarshal.GetReference(outSpan);
        for (int y = y0; y < y1; y++)
        {
            int srcRow = (((cy + y) * rawW) + cx) * 3, dstRow = y * dstRowBytes;
            for (int x = 0; x < cw; x++)
            {
                int si = srcRow + (x * 3);
                float r = MathF.Max(0f, rgbLin[si] * wbR);
                float g = MathF.Max(0f, rgbLin[si + 1] * wbG);
                float b = MathF.Max(0f, rgbLin[si + 2] * wbB);
                if (applyCamToSrgb)
                {
                    float sr = (m0 * r) + (m1 * g) + (m2 * b);
                    float sg = (m3 * r) + (m4 * g) + (m5 * b);
                    float sb = (m6 * r) + (m7 * g) + (m8 * b);
                    r = sr; g = sg; b = sb;
                }
                r = Math.Clamp(r * evGain, 0f, writeLinear ? float.MaxValue : 1f);
                g = Math.Clamp(g * evGain, 0f, writeLinear ? float.MaxValue : 1f);
                b = Math.Clamp(b * evGain, 0f, writeLinear ? float.MaxValue : 1f);
                if (isRgba16)
                {
                    ushort r16 = (ushort)Math.Clamp((int)((LinearToSrgbFloatFast(r) * 65535f) + 0.5f), 0, 65535);
                    ushort g16 = (ushort)Math.Clamp((int)((LinearToSrgbFloatFast(g) * 65535f) + 0.5f), 0, 65535);
                    ushort b16 = (ushort)Math.Clamp((int)((LinearToSrgbFloatFast(b) * 65535f) + 0.5f), 0, 65535);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref outRef, dstRow + (x * 8)), r16 | ((ulong)g16 << 16) | ((ulong)b16 << 32) | (0xFFFFUL << 48));
                }
                else if (isRgba8 || isBgra8)
                {
                    uint rb0 = LinearToSrgbByteFastRef(isBgra8 ? b : r, ref lutRef), rb2 = LinearToSrgbByteFastRef(isBgra8 ? r : b, ref lutRef);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref outRef, dstRow + (x * 4)), rb0 | ((uint)LinearToSrgbByteFastRef(g, ref lutRef) << 8) | (rb2 << 16) | 0xFF000000u);
                }
                else
                {
                    ColorF cf = writeLinear ? new ColorF(r, g, b, 1f) : new ColorF(LinearToSrgbFloatFast(r), LinearToSrgbFloatFast(g), LinearToSrgbFloatFast(b), 1f);
                    PixelConverter.WritePixel(outSpan.Slice(dstRow + (x * bpp), bpp), outFmt, cf);
                }
            }
        }
    }

    internal static byte[] ApplyExifOrientation(byte[] src, ref int w, ref int h, int ori) =>
        ApplyExifOrientationFast(src, ref w, ref h, ori);
}
