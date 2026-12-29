using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Dng.Core;

internal static partial class DngDemosaicAndColor
{
    private const int SrgbByteLutSize = 16384;
    private const int SrgbByteLutMax = SrgbByteLutSize - 1;
    private const int SrgbFloatLutSize = 4096;
    private const int SrgbFloatLutMax = SrgbFloatLutSize - 1;
    private const int ParallelPixelThreshold = 32768;

    private static readonly float[] SrgbByteToLinearLut = BuildSrgbByteToLinearLut();
    private static readonly ushort[] SrgbByteToLinearU16LeLut = BuildSrgbByteToLinearU16Lut(bigEndian: false);
    private static readonly ushort[] SrgbByteToLinearU16BeLut = BuildSrgbByteToLinearU16Lut(bigEndian: true);
    private static readonly byte[] LinearToSrgbByteLut = BuildLinearToSrgbByteLut();
    private static readonly float[] LinearToSrgbFloatLut = BuildLinearToSrgbFloatLut();

    private static readonly Vector256<int> EvenPerm8 = Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7);

    private static float[] BuildSrgbByteToLinearLut()
    {
        float[] lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i * (1f / 255f);
            lut[i] = s <= 0.04045f ? s * (1f / 12.92f) : MathF.Pow((s + 0.055f) * (1f / 1.055f), 2.4f);
        }
        return lut;
    }

    private static ushort[] BuildSrgbByteToLinearU16Lut(bool bigEndian)
    {
        ushort[] lut = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort v = (ushort)Math.Clamp((int)MathF.Round(SrgbByteToLinearLut[i] * 65535f), 0, 65535);
            lut[i] = bigEndian ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v) : v;
        }
        return lut;
    }

    private static byte[] BuildLinearToSrgbByteLut()
    {
        byte[] lut = new byte[SrgbByteLutSize];
        for (int i = 0; i < SrgbByteLutSize; i++)
        {
            float lin = i * (1f / SrgbByteLutMax);
            float s = lin <= 0.0031308f ? lin * 12.92f : (1.055f * MathF.Pow(lin, 1f / 2.4f)) - 0.055f;
            lut[i] = (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
        }
        return lut;
    }

    private static float[] BuildLinearToSrgbFloatLut()
    {
        float[] lut = new float[SrgbFloatLutSize];
        for (int i = 0; i < SrgbFloatLutSize; i++)
        {
            float lin = i * (1f / SrgbFloatLutMax);
            lut[i] = lin <= 0.0031308f ? lin * 12.92f : (1.055f * MathF.Pow(lin, 1f / 2.4f)) - 0.055f;
        }
        return lut;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte LinearToSrgbByteFast(float lin)
    {
        if (lin <= 0f) return 0;
        if (lin >= 1f) return 255;
        int idx = (int)((lin * SrgbByteLutMax) + 0.5f);
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(LinearToSrgbByteLut), idx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float LinearToSrgbFloatFast(float lin)
    {
        if (lin <= 0f) return 0f;
        if (lin >= 1f) return 1f;
        float pos = lin * SrgbFloatLutMax;
        int idx = (int)pos;
        if (idx >= SrgbFloatLutMax) return LinearToSrgbFloatLut[SrgbFloatLutMax];
        float frac = pos - idx;
        ref float lut = ref MemoryMarshal.GetArrayDataReference(LinearToSrgbFloatLut);
        float a = Unsafe.Add(ref lut, idx);
        float b = Unsafe.Add(ref lut, idx + 1);
        return MathF.FusedMultiplyAdd(b - a, frac, a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float SrgbByteToLinear(byte b) =>
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(SrgbByteToLinearLut), b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ushort SrgbByteToLinearU16(byte b, bool bigEndian) =>
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bigEndian ? SrgbByteToLinearU16BeLut : SrgbByteToLinearU16LeLut), b);

    /// <summary>原地正規化原始取樣（免除額外全幀 <c>norm</c> 陣列配置），於無 Linearization LUT 時啟用 AVX2/AVX-512F。</summary>
    private static void NormalizeSamplesInPlace(float[] samples, DngIfdMetadata meta, int spp)
    {
        int rawW = meta.Width, rawH = meta.Height;
        float maxRange = (1 << Math.Clamp(meta.BitsPerSample, 1, 16)) - 1;
        float blackDefault = meta.BlackLevel.Length > 0 ? meta.BlackLevel[0] : 0f;
        float whiteDefault = meta.WhiteLevel.Length > 0 ? meta.WhiteLevel[0] : maxRange;
        bool hasLinLut = meta.LinearizationTable.Length > 0;
        bool singleBlack = meta.BlackLevel.Length <= 1;
        bool singleWhite = meta.WhiteLevel.Length <= 1;

        if (!hasLinLut && singleBlack && singleWhite)
        {
            float blk = blackDefault;
            float invRange = 1f / MathF.Max(1f, whiteDefault - blk);
            int total = rawW * rawH * spp;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && total >= ParallelPixelThreshold * 2 && Environment.ProcessorCount > 1)
                NormRangeParallel(samples, total, blk, invRange);
            else
                NormRangeCore(samples, 0, total, blk, invRange);
            return;
        }

        // Precompute 4 Bayer black levels when spp == 1 and no linearization table
        float b00 = meta.BlackLevel.Length > 0 ? meta.BlackLevel[0] : blackDefault;
        float b01 = meta.BlackLevel.Length > 1 ? meta.BlackLevel[1] : b00;
        float b10 = meta.BlackLevel.Length > 2 ? meta.BlackLevel[2] : b01;
        float b11 = meta.BlackLevel.Length > 3 ? meta.BlackLevel[3] : b10;

        ushort[] linLut = meta.LinearizationTable;
        int linMax = linLut.Length - 1;
        float[] blkArr = meta.BlackLevel;
        float[] whtArr = meta.WhiteLevel;

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)rawW * rawH >= ParallelPixelThreshold && rawH >= 16 && Environment.ProcessorCount > 1)
            NormRowsParallel(samples, rawW, rawH, spp, singleBlack, blackDefault, blkArr, b00, b01, b10, b11, hasLinLut, linLut, linMax, whtArr, whiteDefault);
        else
            NormRowsCore(samples, rawW, 0, rawH, spp, singleBlack, blackDefault, blkArr, b00, b01, b10, b11, hasLinLut, linLut, linMax, whtArr, whiteDefault);
    }

    private static void NormRangeParallel(float[] samples, int total, float blk, float invRange)
    {
        int strips = Math.Min(Environment.ProcessorCount, 8);
        int chunk = ((total + strips - 1) / strips + 15) & ~15;
        Parallel.For(0, (total + chunk - 1) / chunk, s =>
        {
            int start = s * chunk;
            int end = Math.Min(total, start + chunk);
            if (start < end) NormRangeCore(samples, start, end, blk, invRange);
        });
    }

    private static void NormRangeCore(float[] samples, int start, int end, float blk, float invRange)
    {
        ref float sRef = ref MemoryMarshal.GetArrayDataReference(samples);
        int i = start;
        if (Avx512F.IsSupported && end - i >= 16)
        {
            Vector512<float> vBlk = Vector512.Create(blk), vInv = Vector512.Create(invRange);
            Vector512<float> vZero = Vector512<float>.Zero, vOne = Vector512<float>.One;
            for (; i + 16 <= end; i += 16)
            {
                Vector512<float> v = (Vector512.LoadUnsafe(ref sRef, (nuint)i) - vBlk) * vInv;
                Avx512F.Min(Avx512F.Max(v, vZero), vOne).StoreUnsafe(ref sRef, (nuint)i);
            }
        }
        else if (Avx.IsSupported && end - i >= 8)
        {
            Vector256<float> vBlk = Vector256.Create(blk), vInv = Vector256.Create(invRange);
            Vector256<float> vZero = Vector256<float>.Zero, vOne = Vector256<float>.One;
            for (; i + 8 <= end; i += 8)
            {
                Vector256<float> v = (Vector256.LoadUnsafe(ref sRef, (nuint)i) - vBlk) * vInv;
                Avx.Min(Avx.Max(v, vZero), vOne).StoreUnsafe(ref sRef, (nuint)i);
            }
        }
        else if (!Avx512F.IsSupported && !Avx.IsSupported && Vector128.IsHardwareAccelerated && end - i >= 4)
        {
            i = NormRangeVector128Core(ref sRef, i, end, blk, invRange);
        }
        for (; i < end; i++)
        {
            float v = (Unsafe.Add(ref sRef, i) - blk) * invRange;
            Unsafe.Add(ref sRef, i) = v < 0f ? 0f : (v > 1f ? 1f : v);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int NormRangeVector128Core(ref float sRef, int i, int end, float blk, float invRange)
    {
        Vector128<float> vBlk = Vector128.Create(blk);
        Vector128<float> vInv = Vector128.Create(invRange);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        for (; i + 4 <= end; i += 4)
        {
            Vector128<float> v = (Vector128.LoadUnsafe(ref sRef, (nuint)i) - vBlk) * vInv;
            Vector128.MinNative(Vector128.MaxNative(v, vZero), vOne).StoreUnsafe(ref sRef, (nuint)i);
        }
        return i;
    }

    internal static void NormRangeCoreForTest(float[] samples, int start, int end, float blk, float invRange) =>
        NormRangeCore(samples, start, end, blk, invRange);

    private static void NormRowsParallel(
        float[] samples, int rawW, int rawH, int spp, bool singleBlack, float blackDefault, float[] blkArr,
        float b00, float b01, float b10, float b11, bool hasLinLut, ushort[] linLut, int linMax, float[] whtArr, float whiteDefault)
    {
        int strips = Math.Min(Environment.ProcessorCount, rawH / 8);
        int rowsPerStrip = (rawH + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(rawH, y0 + rowsPerStrip);
            if (y0 < y1) NormRowsCore(samples, rawW, y0, y1, spp, singleBlack, blackDefault, blkArr, b00, b01, b10, b11, hasLinLut, linLut, linMax, whtArr, whiteDefault);
        });
    }

    private static void NormRowsCore(
        float[] samples, int rawW, int y0, int y1, int spp, bool singleBlack, float blackDefault, float[] blkArr,
        float b00, float b01, float b10, float b11, bool hasLinLut, ushort[] linLut, int linMax, float[] whtArr, float whiteDefault)
    {
        bool perChannelBlack = spp > 1 && blkArr.Length >= spp;
        for (int y = y0; y < y1; y++)
        {
            int rowPx = y * rawW;
            bool oddY = (y & 1) != 0;
            float blkEven = oddY ? b10 : b00, blkOdd = oddY ? b11 : b01;
            for (int x = 0; x < rawW; x++)
            {
                float spatialBlk = singleBlack ? blackDefault : ((x & 1) == 0 ? blkEven : blkOdd);
                int baseIdx = (rowPx + x) * spp;
                for (int s = 0; s < spp; s++)
                {
                    int idx = baseIdx + s;
                    float v = samples[idx];
                    if (hasLinLut) v = linLut[Math.Clamp((int)MathF.Round(v), 0, linMax)];
                    float blk = perChannelBlack ? blkArr[s] : spatialBlk;
                    float wht = s < whtArr.Length ? whtArr[s] : whiteDefault;
                    samples[idx] = Math.Clamp((v - blk) / MathF.Max(1f, wht - blk), 0f, 1f);
                }
            }
        }
    }

    /// <summary>AVX2+FMA 內區無邊界檢查 5×5 Malvar-He-Cutler Bayer 去馬賽克（搭配 <c>Parallel.For</c> 分列）。</summary>
    private static void DemosaicMalvar5x5Fast(float[] raw, int w, int h, byte[] pattern, float[] rgb)
    {
        byte p00 = pattern.Length >= 4 ? pattern[0] : (byte)0;
        byte p01 = pattern.Length >= 4 ? pattern[1] : (byte)1;
        byte p10 = pattern.Length >= 4 ? pattern[2] : (byte)1;
        byte p11 = pattern.Length >= 4 ? pattern[3] : (byte)2;

        bool canVectorize = (Avx2.IsSupported && Fma.IsSupported) ? (w >= 20 && h >= 5) : (w >= 12 && h >= 5);

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= ParallelPixelThreshold && h >= 16 && Environment.ProcessorCount > 1)
            DemosaicMalvar5x5Parallel(raw, w, h, p00, p01, p10, p11, canVectorize, rgb);
        else
            for (int y = 0; y < h; y++) DemosaicMalvar5x5Row(raw, w, h, y, p00, p01, p10, p11, canVectorize, rgb);
    }

    internal static void DemosaicMalvar5x5FastForTest(float[] raw, int w, int h, byte[] pattern, float[] rgb) =>
        DemosaicMalvar5x5Fast(raw, w, h, pattern, rgb);

    private static void DemosaicMalvar5x5Parallel(float[] raw, int w, int h, byte p00, byte p01, byte p10, byte p11, bool canVectorize, float[] rgb)
    {
        int strips = Math.Min(Environment.ProcessorCount, h / 8);
        int rowsPerStrip = (h + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(h, y0 + rowsPerStrip);
            for (int y = y0; y < y1; y++) DemosaicMalvar5x5Row(raw, w, h, y, p00, p01, p10, p11, canVectorize, rgb);
        });
    }

    private static void DemosaicMalvar5x5Row(float[] raw, int w, int h, int y, byte p00, byte p01, byte p10, byte p11, bool canVectorize, float[] rgb)
    {
            bool interiorY = canVectorize && y >= 2 && y < h - 2;
            if (!interiorY)
            {
                DemosaicRowBorder(raw, w, h, y, p00, p01, p10, p11, rgb);
                return;
            }

            byte cEven = (y & 1) == 0 ? p00 : p10;
            byte cOdd = (y & 1) == 0 ? p01 : p11;

            // Left border (x = 0, 1)
            DemosaicPixelClamped(raw, w, h, 0, y, cEven, cOdd, rgb);
            DemosaicPixelClamped(raw, w, h, 1, y, cOdd, cEven, rgb);

            int x = 2;
            if (Avx2.IsSupported && Fma.IsSupported && w - 2 - x >= 16)
            {
                ref float rRef = ref MemoryMarshal.GetArrayDataReference(raw);
                ref float dRef = ref MemoryMarshal.GetArrayDataReference(rgb);
                int rowC = y * w;
                int rowU1 = rowC - w, rowD1 = rowC + w;
                int rowU2 = rowC - (2 * w), rowD2 = rowC + (2 * w);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> vOne = Vector256<float>.One;
                Vector256<float> vHalf = Vector256.Create(0.5f);
                Vector256<float> vEighth = Vector256.Create(0.125f);
                Vector256<float> v1p5 = Vector256.Create(1.5f);
                Vector256<float> v2 = Vector256.Create(2f);
                Vector256<float> v4 = Vector256.Create(4f);
                Vector256<float> v5 = Vector256.Create(5f);
                Vector256<float> v6 = Vector256.Create(6f);

                int vecEnd = w - 18;
                for (; x <= vecEnd; x += 16)
                {
                    LoadDeinterleaved16(ref rRef, rowC + x, out Vector256<float> cE, out Vector256<float> cO);
                    LoadDeinterleaved16(ref rRef, rowC + x - 1, out Vector256<float> l1E, out Vector256<float> l1O);
                    LoadDeinterleaved16(ref rRef, rowC + x + 1, out Vector256<float> r1E, out Vector256<float> r1O);
                    LoadDeinterleaved16(ref rRef, rowC + x - 2, out Vector256<float> l2E, out Vector256<float> l2O);
                    LoadDeinterleaved16(ref rRef, rowC + x + 2, out Vector256<float> r2E, out Vector256<float> r2O);
                    LoadDeinterleaved16(ref rRef, rowU1 + x, out Vector256<float> u1E, out Vector256<float> u1O);
                    LoadDeinterleaved16(ref rRef, rowD1 + x, out Vector256<float> d1E, out Vector256<float> d1O);
                    LoadDeinterleaved16(ref rRef, rowU2 + x, out Vector256<float> u2E, out Vector256<float> u2O);
                    LoadDeinterleaved16(ref rRef, rowD2 + x, out Vector256<float> d2E, out Vector256<float> d2O);
                    LoadDeinterleaved16(ref rRef, rowU1 + x - 1, out Vector256<float> ulE, out Vector256<float> ulO);
                    LoadDeinterleaved16(ref rRef, rowU1 + x + 1, out Vector256<float> urE, out Vector256<float> urO);
                    LoadDeinterleaved16(ref rRef, rowD1 + x - 1, out Vector256<float> dlE, out Vector256<float> dlO);
                    LoadDeinterleaved16(ref rRef, rowD1 + x + 1, out Vector256<float> drE, out Vector256<float> drO);

                    ComputeMalvar8(cE, l1E, r1E, l2E, r2E, u1E, d1E, u2E, d2E, ulE, urE, dlE, drE,
                        cEven, cOdd == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                        out Vector256<float> rE, out Vector256<float> gE, out Vector256<float> bE);

                    ComputeMalvar8(cO, l1O, r1O, l2O, r2O, u1O, d1O, u2O, d2O, ulO, urO, dlO, drO,
                        cOdd, cEven == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                        out Vector256<float> rO, out Vector256<float> gO, out Vector256<float> bO);

                    // Interleave 8 pairs back to RGBRGB... (16 pixels = 48 floats)
                    Vector256<float> r0 = Avx.UnpackLow(rE, rO);
                    Vector256<float> r1 = Avx.UnpackHigh(rE, rO);
                    Vector256<float> g0 = Avx.UnpackLow(gE, gO);
                    Vector256<float> g1 = Avx.UnpackHigh(gE, gO);
                    Vector256<float> b0 = Avx.UnpackLow(bE, bO);
                    Vector256<float> b1 = Avx.UnpackHigh(bE, bO);

                    int dBase = (rowC + x) * 3;
                    StoreInterleavedPair4(ref dRef, dBase, r0.GetLower(), g0.GetLower(), b0.GetLower());
                    StoreInterleavedPair4(ref dRef, dBase + 12, r1.GetLower(), g1.GetLower(), b1.GetLower());
                    StoreInterleavedPair4(ref dRef, dBase + 24, r0.GetUpper(), g0.GetUpper(), b0.GetUpper());
                    StoreInterleavedPair4(ref dRef, dBase + 36, r1.GetUpper(), g1.GetUpper(), b1.GetUpper());
                }
            }
            else if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && w - 2 - x >= 8)
            {
                x = DemosaicMalvar5x5RowVector128(raw, w, y, x, cEven, cOdd, rgb);
            }

            // Remaining interior pixels (no clamping needed!)
            int innerEnd = w - 2;
            int rowBase = y * w;
            for (; x < innerEnd; x++)
            {
                bool evenX = (x & 1) == 0;
                byte cfa = evenX ? cEven : cOdd;
                byte hNb = evenX ? cOdd : cEven;
                int p = rowBase + x;
                float c = raw[p];
                float l1 = raw[p - 1], r1 = raw[p + 1], l2 = raw[p - 2], r2 = raw[p + 2];
                float u1 = raw[p - w], d1 = raw[p + w], u2 = raw[p - (2 * w)], d2 = raw[p + (2 * w)];
                float ul = raw[p - w - 1], ur = raw[p - w + 1], dl = raw[p + w - 1], dr = raw[p + w + 1];
                float r, g, b;
                if (cfa == 1)
                {
                    float diag = ul + ur + dl + dr;
                    float cross = ((5f * c) + (4f * (l1 + r1)) - (l2 + r2 + diag) + (0.5f * (u2 + d2))) * 0.125f;
                    float vert = ((5f * c) + (4f * (u1 + d1)) - (u2 + d2 + diag) + (0.5f * (l2 + r2))) * 0.125f;
                    g = c;
                    if (hNb == 0) { r = cross; b = vert; } else { b = cross; r = vert; }
                }
                else
                {
                    float axial2 = l2 + r2 + u2 + d2;
                    g = ((4f * c) + (2f * (l1 + r1 + u1 + d1)) - axial2) * 0.125f;
                    float opp = ((6f * c) + (2f * (ul + ur + dl + dr)) - (1.5f * axial2)) * 0.125f;
                    if (cfa == 0) { r = c; b = opp; } else { b = c; r = opp; }
                }
                int di = p * 3;
                rgb[di] = Math.Clamp(r, 0f, 1f);
                rgb[di + 1] = Math.Clamp(g, 0f, 1f);
                rgb[di + 2] = Math.Clamp(b, 0f, 1f);
            }

            // Right border (w - 2, w - 1)
            for (; x < w; x++)
            {
                bool evenX = (x & 1) == 0;
                DemosaicPixelClamped(raw, w, h, x, y, evenX ? cEven : cOdd, evenX ? cOdd : cEven, rgb);
            }
        }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadDeinterleaved16(
        ref float rRef, int offset, out Vector256<float> even, out Vector256<float> odd)
    {
        Vector256<float> a = Vector256.LoadUnsafe(ref rRef, (nuint)offset);
        Vector256<float> b = Vector256.LoadUnsafe(ref rRef, (nuint)(offset + 8));
        Vector256<float> eLo = Avx.Shuffle(a, b, 0x88); // [a0,a2,b0,b2 | a4,a6,b4,b6]
        Vector256<float> oLo = Avx.Shuffle(a, b, 0xDD); // [a1,a3,b1,b3 | a5,a7,b5,b7]
        even = Avx2.PermuteVar8x32(eLo, Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7));
        odd = Avx2.PermuteVar8x32(oLo, Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeMalvar8(
        Vector256<float> c,
        Vector256<float> l1, Vector256<float> r1, Vector256<float> l2, Vector256<float> r2,
        Vector256<float> u1, Vector256<float> d1, Vector256<float> u2, Vector256<float> d2,
        Vector256<float> ul, Vector256<float> ur, Vector256<float> dl, Vector256<float> dr,
        byte cfa, bool redHorizontal,
        Vector256<float> vZero, Vector256<float> vOne, Vector256<float> vHalf, Vector256<float> vEighth,
        Vector256<float> v1p5, Vector256<float> v2, Vector256<float> v4, Vector256<float> v5, Vector256<float> v6,
        out Vector256<float> r, out Vector256<float> g, out Vector256<float> b)
    {
        Vector256<float> diag = (ul + ur) + (dl + dr);
        if (cfa == 1)
        {
            Vector256<float> h1 = l1 + r1, h2 = l2 + r2;
            Vector256<float> v1 = u1 + d1, v2s = u2 + d2;
            Vector256<float> cross = Fma.MultiplyAdd(v2s, vHalf, Fma.MultiplyAdd(h1, v4, Fma.MultiplyAdd(c, v5, -(h2 + diag)))) * vEighth;
            Vector256<float> vert = Fma.MultiplyAdd(h2, vHalf, Fma.MultiplyAdd(v1, v4, Fma.MultiplyAdd(c, v5, -(v2s + diag)))) * vEighth;
            g = Avx.Min(Avx.Max(c, vZero), vOne);
            if (redHorizontal)
            {
                r = Avx.Min(Avx.Max(cross, vZero), vOne);
                b = Avx.Min(Avx.Max(vert, vZero), vOne);
            }
            else
            {
                b = Avx.Min(Avx.Max(cross, vZero), vOne);
                r = Avx.Min(Avx.Max(vert, vZero), vOne);
            }
        }
        else
        {
            Vector256<float> axial2 = (l2 + r2) + (u2 + d2);
            Vector256<float> axial1 = (l1 + r1) + (u1 + d1);
            Vector256<float> gVal = Fma.MultiplyAdd(axial1, v2, Fma.MultiplyAdd(c, v4, -axial2)) * vEighth;
            Vector256<float> oppVal = Fma.MultiplyAdd(diag, v2, Fma.MultiplyAdd(c, v6, -(axial2 * v1p5))) * vEighth;
            g = Avx.Min(Avx.Max(gVal, vZero), vOne);
            Vector256<float> cClamped = Avx.Min(Avx.Max(c, vZero), vOne);
            Vector256<float> oClamped = Avx.Min(Avx.Max(oppVal, vZero), vOne);
            if (cfa == 0) { r = cClamped; b = oClamped; }
            else { b = cClamped; r = oClamped; }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int DemosaicMalvar5x5RowVector128(
        float[] raw, int w, int y, int x, byte cEven, byte cOdd, float[] rgb)
    {
        ref float rRef = ref MemoryMarshal.GetArrayDataReference(raw);
        ref float dRef = ref MemoryMarshal.GetArrayDataReference(rgb);
        int rowC = y * w;
        int rowU1 = rowC - w, rowD1 = rowC + w;
        int rowU2 = rowC - (2 * w), rowD2 = rowC + (2 * w);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vEighth = Vector128.Create(0.125f);
        Vector128<float> v1p5 = Vector128.Create(1.5f);
        Vector128<float> v2 = Vector128.Create(2f);
        Vector128<float> v4 = Vector128.Create(4f);
        Vector128<float> v5 = Vector128.Create(5f);
        Vector128<float> v6 = Vector128.Create(6f);

        int vecEnd = w - 10;
        for (; x <= vecEnd; x += 8)
        {
            LoadDeinterleaved8(ref rRef, rowC + x, out Vector128<float> cE, out Vector128<float> cO);
            LoadDeinterleaved8(ref rRef, rowC + x - 1, out Vector128<float> l1E, out Vector128<float> l1O);
            LoadDeinterleaved8(ref rRef, rowC + x + 1, out Vector128<float> r1E, out Vector128<float> r1O);
            LoadDeinterleaved8(ref rRef, rowC + x - 2, out Vector128<float> l2E, out Vector128<float> l2O);
            LoadDeinterleaved8(ref rRef, rowC + x + 2, out Vector128<float> r2E, out Vector128<float> r2O);
            LoadDeinterleaved8(ref rRef, rowU1 + x, out Vector128<float> u1E, out Vector128<float> u1O);
            LoadDeinterleaved8(ref rRef, rowD1 + x, out Vector128<float> d1E, out Vector128<float> d1O);
            LoadDeinterleaved8(ref rRef, rowU2 + x, out Vector128<float> u2E, out Vector128<float> u2O);
            LoadDeinterleaved8(ref rRef, rowD2 + x, out Vector128<float> d2E, out Vector128<float> d2O);
            LoadDeinterleaved8(ref rRef, rowU1 + x - 1, out Vector128<float> ulE, out Vector128<float> ulO);
            LoadDeinterleaved8(ref rRef, rowU1 + x + 1, out Vector128<float> urE, out Vector128<float> urO);
            LoadDeinterleaved8(ref rRef, rowD1 + x - 1, out Vector128<float> dlE, out Vector128<float> dlO);
            LoadDeinterleaved8(ref rRef, rowD1 + x + 1, out Vector128<float> drE, out Vector128<float> drO);

            ComputeMalvar4(cE, l1E, r1E, l2E, r2E, u1E, d1E, u2E, d2E, ulE, urE, dlE, drE,
                cEven, cOdd == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                out Vector128<float> rE, out Vector128<float> gE, out Vector128<float> bE);

            ComputeMalvar4(cO, l1O, r1O, l2O, r2O, u1O, d1O, u2O, d2O, ulO, urO, dlO, drO,
                cOdd, cEven == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                out Vector128<float> rO, out Vector128<float> gO, out Vector128<float> bO);

            int dBase = (rowC + x) * 3;
            if (Sse.IsSupported)
            {
                StoreInterleavedPair4(ref dRef, dBase, Sse.UnpackLow(rE, rO), Sse.UnpackLow(gE, gO), Sse.UnpackLow(bE, bO));
                StoreInterleavedPair4(ref dRef, dBase + 12, Sse.UnpackHigh(rE, rO), Sse.UnpackHigh(gE, gO), Sse.UnpackHigh(bE, bO));
            }
            else
            {
                StoreInterleavedPair4(ref dRef, dBase,
                    Vector128.Create(rE.GetElement(0), rO.GetElement(0), rE.GetElement(1), rO.GetElement(1)),
                    Vector128.Create(gE.GetElement(0), gO.GetElement(0), gE.GetElement(1), gO.GetElement(1)),
                    Vector128.Create(bE.GetElement(0), bO.GetElement(0), bE.GetElement(1), bO.GetElement(1)));
                StoreInterleavedPair4(ref dRef, dBase + 12,
                    Vector128.Create(rE.GetElement(2), rO.GetElement(2), rE.GetElement(3), rO.GetElement(3)),
                    Vector128.Create(gE.GetElement(2), gO.GetElement(2), gE.GetElement(3), gO.GetElement(3)),
                    Vector128.Create(bE.GetElement(2), bO.GetElement(2), bE.GetElement(3), bO.GetElement(3)));
            }
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadDeinterleaved8(
        ref float rRef, int offset, out Vector128<float> even, out Vector128<float> odd)
    {
        Vector128<float> a = Vector128.LoadUnsafe(ref rRef, (nuint)offset);
        Vector128<float> b = Vector128.LoadUnsafe(ref rRef, (nuint)(offset + 4));
        if (Sse.IsSupported)
        {
            even = Sse.Shuffle(a, b, 0x88);
            odd = Sse.Shuffle(a, b, 0xDD);
        }
        else
        {
            even = Vector128.Create(a.GetElement(0), a.GetElement(2), b.GetElement(0), b.GetElement(2));
            odd = Vector128.Create(a.GetElement(1), a.GetElement(3), b.GetElement(1), b.GetElement(3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeMalvar4(
        Vector128<float> c,
        Vector128<float> l1, Vector128<float> r1, Vector128<float> l2, Vector128<float> r2,
        Vector128<float> u1, Vector128<float> d1, Vector128<float> u2, Vector128<float> d2,
        Vector128<float> ul, Vector128<float> ur, Vector128<float> dl, Vector128<float> dr,
        byte cfa, bool redHorizontal,
        Vector128<float> vZero, Vector128<float> vOne, Vector128<float> vHalf, Vector128<float> vEighth,
        Vector128<float> v1p5, Vector128<float> v2, Vector128<float> v4, Vector128<float> v5, Vector128<float> v6,
        out Vector128<float> r, out Vector128<float> g, out Vector128<float> b)
    {
        Vector128<float> diag = (ul + ur) + (dl + dr);
        if (cfa == 1)
        {
            Vector128<float> h1 = l1 + r1, h2 = l2 + r2;
            Vector128<float> v1 = u1 + d1, v2s = u2 + d2;
            Vector128<float> cross = (((c * v5) + (h1 * v4) - (h2 + diag)) + (v2s * vHalf)) * vEighth;
            Vector128<float> vert = (((c * v5) + (v1 * v4) - (v2s + diag)) + (h2 * vHalf)) * vEighth;
            g = Vector128.MinNative(Vector128.MaxNative(c, vZero), vOne);
            if (redHorizontal)
            {
                r = Vector128.MinNative(Vector128.MaxNative(cross, vZero), vOne);
                b = Vector128.MinNative(Vector128.MaxNative(vert, vZero), vOne);
            }
            else
            {
                b = Vector128.MinNative(Vector128.MaxNative(cross, vZero), vOne);
                r = Vector128.MinNative(Vector128.MaxNative(vert, vZero), vOne);
            }
        }
        else
        {
            Vector128<float> axial2 = (l2 + r2) + (u2 + d2);
            Vector128<float> axial1 = (l1 + r1) + (u1 + d1);
            Vector128<float> gVal = (((c * v4) + (axial1 * v2)) - axial2) * vEighth;
            Vector128<float> oppVal = (((c * v6) + (diag * v2)) - (axial2 * v1p5)) * vEighth;
            g = Vector128.MinNative(Vector128.MaxNative(gVal, vZero), vOne);
            Vector128<float> cClamped = Vector128.MinNative(Vector128.MaxNative(c, vZero), vOne);
            Vector128<float> oClamped = Vector128.MinNative(Vector128.MaxNative(oppVal, vZero), vOne);
            if (cfa == 0) { r = cClamped; b = oClamped; }
            else { b = cClamped; r = oClamped; }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInterleavedPair4(
        ref float dRef, int dBase, Vector128<float> r4, Vector128<float> g4, Vector128<float> b4)
    {
        float r0 = r4.GetElement(0), g0 = g4.GetElement(0), b0 = b4.GetElement(0);
        float r1 = r4.GetElement(1), g1 = g4.GetElement(1), b1 = b4.GetElement(1);
        float r2 = r4.GetElement(2), g2 = g4.GetElement(2), b2 = b4.GetElement(2);
        float r3 = r4.GetElement(3), g3 = g4.GetElement(3), b3 = b4.GetElement(3);
        Vector128.Create(r0, g0, b0, r1).StoreUnsafe(ref dRef, (nuint)dBase);
        Vector128.Create(g1, b1, r2, g2).StoreUnsafe(ref dRef, (nuint)(dBase + 4));
        Vector128.Create(b2, r3, g3, b3).StoreUnsafe(ref dRef, (nuint)(dBase + 8));
    }

    private static void DemosaicRowBorder(
        float[] raw, int w, int h, int y, byte p00, byte p01, byte p10, byte p11, float[] rgb)
    {
        byte cEven = (y & 1) == 0 ? p00 : p10;
        byte cOdd = (y & 1) == 0 ? p01 : p11;
        for (int x = 0; x < w; x++)
        {
            bool evenX = (x & 1) == 0;
            DemosaicPixelClamped(raw, w, h, x, y, evenX ? cEven : cOdd, evenX ? cOdd : cEven, rgb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DemosaicPixelClamped(
        float[] raw, int w, int h, int x, int y, byte cfa, byte hNeighbor, float[] rgb)
    {
        static float S(float[] buf, int w, int h, int px, int py) =>
            buf[(Math.Clamp(py, 0, h - 1) * w) + Math.Clamp(px, 0, w - 1)];

        float c = S(raw, w, h, x, y);
        float r, g, b;
        if (cfa == 1)
        {
            float diag = S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                       + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1);
            float cross = (5f * c) + (4f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)))
                        - (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y) + diag)
                        + (0.5f * (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2)));
            float vert = (5f * c) + (4f * (S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1)))
                       - (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2) + diag)
                       + (0.5f * (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)));
            g = c;
            if (hNeighbor == 0) { r = cross * 0.125f; b = vert * 0.125f; }
            else { b = cross * 0.125f; r = vert * 0.125f; }
        }
        else
        {
            float axial2 = S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)
                         + S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2);
            float gVal = (4f * c) + (2f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)
                       + S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1))) - axial2;
            float oppVal = (6f * c) + (2f * (S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                         + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1))) - (1.5f * axial2);
            g = gVal * 0.125f;
            if (cfa == 0) { r = c; b = oppVal * 0.125f; }
            else { b = c; r = oppVal * 0.125f; }
        }
        int di = ((y * w) + x) * 3;
        rgb[di] = Math.Clamp(r, 0f, 1f);
        rgb[di + 1] = Math.Clamp(g, 0f, 1f);
        rgb[di + 2] = Math.Clamp(b, 0f, 1f);
    }

    /// <summary>快速 EXIF 方向轉換（外提 switch 分支、4-byte 直接搬移與 16×16 快取分塊轉置）。</summary>
    internal static byte[] ApplyExifOrientationFast(byte[] src, ref int w, ref int h, int ori)
    {
        bool swap = ori is >= 5 and <= 8;
        int dw = swap ? h : w, dh = swap ? w : h;
        byte[] dst = GC.AllocateUninitializedArray<byte>(dw * dh * 4);
        ref uint s32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetArrayDataReference(src));
        ref uint d32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetArrayDataReference(dst));

        int sw = w, sh = h;
        switch (ori)
        {
            case 2: // Flip H
                for (int y = 0; y < sh; y++)
                {
                    int row = y * sw;
                    for (int x = 0; x < sw; x++)
                        Unsafe.Add(ref d32, row + (sw - 1 - x)) = Unsafe.Add(ref s32, row + x);
                }
                break;
            case 3: // Rot 180
                int total = sw * sh;
                for (int i = 0; i < total; i++)
                    Unsafe.Add(ref d32, total - 1 - i) = Unsafe.Add(ref s32, i);
                break;
            case 4: // Flip V
                for (int y = 0; y < sh; y++)
                {
                    Buffer.BlockCopy(src, y * sw * 4, dst, (sh - 1 - y) * sw * 4, sw * 4);
                }
                break;
            case 5: // Transpose
            case 6: // Rot 90 CW
            case 7: // Transverse
            case 8: // Rot 270 CW
                const int Tile = 16;
                for (int ty = 0; ty < sh; ty += Tile)
                {
                    int yEnd = Math.Min(sh, ty + Tile);
                    for (int tx = 0; tx < sw; tx += Tile)
                    {
                        int xEnd = Math.Min(sw, tx + Tile);
                        for (int y = ty; y < yEnd; y++)
                        {
                            int sRow = y * sw;
                            for (int x = tx; x < xEnd; x++)
                            {
                                (int dx, int dy) = ori switch
                                {
                                    5 => (y, x),
                                    6 => (sh - 1 - y, x),
                                    7 => (sh - 1 - y, sw - 1 - x),
                                    _ => (y, sw - 1 - x)
                                };
                                Unsafe.Add(ref d32, (dy * dw) + dx) = Unsafe.Add(ref s32, sRow + x);
                            }
                        }
                    }
                }
                break;
            default:
                Buffer.BlockCopy(src, 0, dst, 0, sw * sh * 4);
                break;
        }

        w = dw; h = dh;
        return dst;
    }
}
