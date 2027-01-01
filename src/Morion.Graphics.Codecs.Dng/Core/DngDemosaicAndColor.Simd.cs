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

    private static Vector256<int> EvenPerm8 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7); }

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

    /// <summary>AVX2+FMA 內區無邊界檢查 5×5 Malvar-He-Cutler Bayer 去馬賽克（委派至共用 <see cref="Morion.Graphics.Imaging.BayerDemosaic"/>）。</summary>
    private static void DemosaicMalvar5x5Fast(float[] raw, int w, int h, byte[] pattern, float[] rgb)
    {
        byte p00 = pattern.Length >= 4 ? pattern[0] : (byte)0;
        byte p01 = pattern.Length >= 4 ? pattern[1] : (byte)1;
        byte p10 = pattern.Length >= 4 ? pattern[2] : (byte)1;
        byte p11 = pattern.Length >= 4 ? pattern[3] : (byte)2;
        Morion.Graphics.Imaging.BayerDemosaic.DemosaicFloatArraysCore(raw, w, h, p00, p01, p10, p11, rgb);
    }

    internal static void DemosaicMalvar5x5FastForTest(float[] raw, int w, int h, byte[] pattern, float[] rgb) =>
        DemosaicMalvar5x5Fast(raw, w, h, pattern, rgb);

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
