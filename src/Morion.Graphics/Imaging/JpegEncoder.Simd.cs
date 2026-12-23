using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class JpegEncoder
{
    private static readonly Vector256<byte> RgbaGatherRMask = Vector256.Create(
        (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    private static readonly Vector256<byte> RgbaGatherGMask = Vector256.Create(
        (byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    private static readonly Vector256<byte> RgbaGatherBMask = Vector256.Create(
        (byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8RgbaAsFloatAvx2(ref byte src, out Vector256<float> rF, out Vector256<float> gF, out Vector256<float> bF)
    {
        Vector256<byte> raw = Vector256.LoadUnsafe(ref src);
        Vector256<int> rI = Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, RgbaGatherRMask).AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).GetLower().AsByte());
        Vector256<int> gI = Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, RgbaGatherGMask).AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).GetLower().AsByte());
        Vector256<int> bI = Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, RgbaGatherBMask).AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).GetLower().AsByte());
        rF = Avx.ConvertToVector256Single(rI);
        gF = Avx.ConvertToVector256Single(gI);
        bF = Avx.ConvertToVector256Single(bI);
    }

    /// <summary>將 8×8 內部 RGBA 區塊以 AVX2+FMA / ARM64 AdvSimd 轉換為 Y/Cb/Cr 浮點區塊。</summary>
    internal static void FillBlock444Simd(
        byte[] rgbaBytes, int width, int bx, int by,
        Span<float> blockY, Span<float> blockCb, Span<float> blockCr)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
        ref float yRef = ref MemoryMarshal.GetReference(blockY);
        ref float cbRef = ref MemoryMarshal.GetReference(blockCb);
        ref float crRef = ref MemoryMarshal.GetReference(blockCr);
        int rowStride = width * 4;
        int colOff = bx * 4;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            Vector256<float> cYR = Vector256.Create(0.299f), cYG = Vector256.Create(0.587f), cYB = Vector256.Create(0.114f), cNeg128 = Vector256.Create(-128f);
            Vector256<float> cCbR = Vector256.Create(-0.168736f), cCbG = Vector256.Create(-0.331264f), cHalf = Vector256.Create(0.5f);
            Vector256<float> cCrG = Vector256.Create(-0.418688f), cCrB = Vector256.Create(-0.081312f);

            for (int r = 0; r < 8; r++)
            {
                ref byte rowPtr = ref Unsafe.Add(ref srcBase, ((by + r) * rowStride) + colOff);
                Load8RgbaAsFloatAvx2(ref rowPtr, out Vector256<float> rF, out Vector256<float> gF, out Vector256<float> bF);
                nuint bi = (nuint)(r * 8);
                Fma.MultiplyAdd(cYB, bF, Fma.MultiplyAdd(cYG, gF, Fma.MultiplyAdd(cYR, rF, cNeg128))).StoreUnsafe(ref yRef, bi);
                Fma.MultiplyAdd(cHalf, bF, Fma.MultiplyAdd(cCbG, gF, cCbR * rF)).StoreUnsafe(ref cbRef, bi);
                Fma.MultiplyAdd(cCrB, bF, Fma.MultiplyAdd(cCrG, gF, cHalf * rF)).StoreUnsafe(ref crRef, bi);
            }
            return;
        }

        for (int r = 0; r < 8; r++)
        {
            int o = ((by + r) * rowStride) + colOff;
            int bi = r * 8;
            for (int c = 0; c < 8; c++, o += 4)
            {
                float r8 = Unsafe.Add(ref srcBase, o);
                float g8 = Unsafe.Add(ref srcBase, o + 1);
                float b8 = Unsafe.Add(ref srcBase, o + 2);
                Unsafe.Add(ref yRef, bi + c) = (0.299f * r8) + (0.587f * g8) + (0.114f * b8) - 128f;
                Unsafe.Add(ref cbRef, bi + c) = (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                Unsafe.Add(ref crRef, bi + c) = (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
            }
        }
    }

    /// <summary>將 8×8 內部 RGBA 區塊以 AVX2+FMA 轉換為 Y 亮度浮點區塊（4:2:0）。</summary>
    internal static void FillYBlock420Simd(
        byte[] rgbaBytes, int width, int x0, int y0, Span<float> blockY)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
        ref float yRef = ref MemoryMarshal.GetReference(blockY);
        int rowStride = width * 4;
        int colOff = x0 * 4;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            Vector256<float> cYR = Vector256.Create(0.299f), cYG = Vector256.Create(0.587f), cYB = Vector256.Create(0.114f), cNeg128 = Vector256.Create(-128f);
            for (int r = 0; r < 8; r++)
            {
                ref byte rowPtr = ref Unsafe.Add(ref srcBase, ((y0 + r) * rowStride) + colOff);
                Load8RgbaAsFloatAvx2(ref rowPtr, out Vector256<float> rF, out Vector256<float> gF, out Vector256<float> bF);
                Fma.MultiplyAdd(cYB, bF, Fma.MultiplyAdd(cYG, gF, Fma.MultiplyAdd(cYR, rF, cNeg128))).StoreUnsafe(ref yRef, (nuint)(r * 8));
            }
            return;
        }

        for (int r = 0; r < 8; r++)
        {
            int o = ((y0 + r) * rowStride) + colOff;
            int bi = r * 8;
            for (int c = 0; c < 8; c++, o += 4)
            {
                Unsafe.Add(ref yRef, bi + c) = (0.299f * Unsafe.Add(ref srcBase, o)) + (0.587f * Unsafe.Add(ref srcBase, o + 1)) + (0.114f * Unsafe.Add(ref srcBase, o + 2)) - 128f;
            }
        }
    }

    /// <summary>將 16×16 內部 RGBA 區塊以 AVX2+FMA 執行 2×2 盒式平均並輸出 Cb/Cr 8×8 浮點區塊（4:2:0）。</summary>
    internal static void FillCbCrBlock420Simd(
        byte[] rgbaBytes, int width, int bx, int by, Span<float> blockCb, Span<float> blockCr)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
        ref float cbRef = ref MemoryMarshal.GetReference(blockCb);
        ref float crRef = ref MemoryMarshal.GetReference(blockCr);
        int rowStride = width * 4;
        int colOff = bx * 4;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            Vector256<float> cCbR = Vector256.Create(-0.168736f * 0.25f), cCbG = Vector256.Create(-0.331264f * 0.25f), cCbB = Vector256.Create(0.5f * 0.25f);
            Vector256<float> cCrR = Vector256.Create(0.5f * 0.25f), cCrG = Vector256.Create(-0.418688f * 0.25f), cCrB = Vector256.Create(-0.081312f * 0.25f);

            for (int r = 0; r < 8; r++)
            {
                ref byte r0Ptr = ref Unsafe.Add(ref srcBase, ((by + (r * 2)) * rowStride) + colOff);
                ref byte r1Ptr = ref Unsafe.Add(ref r0Ptr, rowStride);

                Load8RgbaAsFloatAvx2(ref r0Ptr, out Vector256<float> r0a, out Vector256<float> g0a, out Vector256<float> b0a);
                Load8RgbaAsFloatAvx2(ref Unsafe.Add(ref r0Ptr, 32), out Vector256<float> r0b, out Vector256<float> g0b, out Vector256<float> b0b);
                Load8RgbaAsFloatAvx2(ref r1Ptr, out Vector256<float> r1a, out Vector256<float> g1a, out Vector256<float> b1a);
                Load8RgbaAsFloatAvx2(ref Unsafe.Add(ref r1Ptr, 32), out Vector256<float> r1b, out Vector256<float> g1b, out Vector256<float> b1b);

                Vector256<float> rSum = Avx.HorizontalAdd(r0a + r1a, r0b + r1b);
                Vector256<float> gSum = Avx.HorizontalAdd(g0a + g1a, g0b + g1b);
                Vector256<float> bSum = Avx.HorizontalAdd(b0a + b1a, b0b + b1b);
                // Reorder horizontal-add lanes [0..1, 4..5, 2..3, 6..7] -> [0,1,2,3,4,5,6,7]
                rSum = Avx2.PermuteVar8x32(rSum.AsInt32(), Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7)).AsSingle();
                gSum = Avx2.PermuteVar8x32(gSum.AsInt32(), Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7)).AsSingle();
                bSum = Avx2.PermuteVar8x32(bSum.AsInt32(), Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7)).AsSingle();

                nuint bi = (nuint)(r * 8);
                Fma.MultiplyAdd(cCbB, bSum, Fma.MultiplyAdd(cCbG, gSum, cCbR * rSum)).StoreUnsafe(ref cbRef, bi);
                Fma.MultiplyAdd(cCrB, bSum, Fma.MultiplyAdd(cCrG, gSum, cCrR * rSum)).StoreUnsafe(ref crRef, bi);
            }
            return;
        }

        for (int r = 0; r < 8; r++)
        {
            int row0 = (by + (r * 2)) * rowStride;
            int row1 = row0 + rowStride;
            for (int c = 0; c < 8; c++)
            {
                int cx = colOff + (c * 8);
                int o00 = row0 + cx, o01 = o00 + 4;
                int o10 = row1 + cx, o11 = o10 + 4;
                float rSum = Unsafe.Add(ref srcBase, o00) + Unsafe.Add(ref srcBase, o01) + Unsafe.Add(ref srcBase, o10) + Unsafe.Add(ref srcBase, o11);
                float gSum = Unsafe.Add(ref srcBase, o00 + 1) + Unsafe.Add(ref srcBase, o01 + 1) + Unsafe.Add(ref srcBase, o10 + 1) + Unsafe.Add(ref srcBase, o11 + 1);
                float bSum = Unsafe.Add(ref srcBase, o00 + 2) + Unsafe.Add(ref srcBase, o01 + 2) + Unsafe.Add(ref srcBase, o10 + 2) + Unsafe.Add(ref srcBase, o11 + 2);
                Unsafe.Add(ref cbRef, (r * 8) + c) = ((-0.168736f * rSum) - (0.331264f * gSum) + (0.5f * bSum)) * 0.25f;
                Unsafe.Add(ref crRef, (r * 8) + c) = ((0.5f * rSum) - (0.418688f * gSum) - (0.081312f * bSum)) * 0.25f;
            }
        }
    }

    /// <summary>將 16×16 內部 RGBA 區塊於單次掃描內以 AVX2+FMA 轉換為 4 個 Y 8×8 與 Cb/Cr 8×8 浮點區塊（4:2:0）。</summary>
    internal static void FillMcu420Simd(
        byte[] rgbaBytes, int width, int bx, int by,
        Span<float> blockY00, Span<float> blockY01, Span<float> blockY10, Span<float> blockY11,
        Span<float> blockCb, Span<float> blockCr)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgbaBytes);
        ref float cbRef = ref MemoryMarshal.GetReference(blockCb);
        ref float crRef = ref MemoryMarshal.GetReference(blockCr);
        int rowStride = width * 4;
        int colOff = bx * 4;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            Vector256<float> cYR = Vector256.Create(0.299f), cYG = Vector256.Create(0.587f), cYB = Vector256.Create(0.114f), cNeg128 = Vector256.Create(-128f);
            Vector256<float> cCbR = Vector256.Create(-0.168736f * 0.25f), cCbG = Vector256.Create(-0.331264f * 0.25f), cCbB = Vector256.Create(0.5f * 0.25f);
            Vector256<float> cCrR = Vector256.Create(0.5f * 0.25f), cCrG = Vector256.Create(-0.418688f * 0.25f), cCrB = Vector256.Create(-0.081312f * 0.25f);
            Vector256<int> haddPerm = Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7);

            for (int r = 0; r < 8; r++)
            {
                ref float yLRef = ref MemoryMarshal.GetReference(r < 4 ? blockY00 : blockY10);
                ref float yRRef = ref MemoryMarshal.GetReference(r < 4 ? blockY01 : blockY11);
                int yLocal = r < 4 ? (r * 2) : ((r - 4) * 2);
                nuint yOff0 = (nuint)(yLocal * 8);
                nuint yOff1 = (nuint)((yLocal + 1) * 8);

                ref byte r0Ptr = ref Unsafe.Add(ref srcBase, ((by + (r * 2)) * rowStride) + colOff);
                ref byte r1Ptr = ref Unsafe.Add(ref r0Ptr, rowStride);

                Load8RgbaAsFloatAvx2(ref r0Ptr, out Vector256<float> r0a, out Vector256<float> g0a, out Vector256<float> b0a);
                Load8RgbaAsFloatAvx2(ref Unsafe.Add(ref r0Ptr, 32), out Vector256<float> r0b, out Vector256<float> g0b, out Vector256<float> b0b);
                Load8RgbaAsFloatAvx2(ref r1Ptr, out Vector256<float> r1a, out Vector256<float> g1a, out Vector256<float> b1a);
                Load8RgbaAsFloatAvx2(ref Unsafe.Add(ref r1Ptr, 32), out Vector256<float> r1b, out Vector256<float> g1b, out Vector256<float> b1b);

                Fma.MultiplyAdd(cYB, b0a, Fma.MultiplyAdd(cYG, g0a, Fma.MultiplyAdd(cYR, r0a, cNeg128))).StoreUnsafe(ref yLRef, yOff0);
                Fma.MultiplyAdd(cYB, b0b, Fma.MultiplyAdd(cYG, g0b, Fma.MultiplyAdd(cYR, r0b, cNeg128))).StoreUnsafe(ref yRRef, yOff0);
                Fma.MultiplyAdd(cYB, b1a, Fma.MultiplyAdd(cYG, g1a, Fma.MultiplyAdd(cYR, r1a, cNeg128))).StoreUnsafe(ref yLRef, yOff1);
                Fma.MultiplyAdd(cYB, b1b, Fma.MultiplyAdd(cYG, g1b, Fma.MultiplyAdd(cYR, r1b, cNeg128))).StoreUnsafe(ref yRRef, yOff1);

                Vector256<float> rSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(r0a + r1a, r0b + r1b).AsInt32(), haddPerm).AsSingle();
                Vector256<float> gSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(g0a + g1a, g0b + g1b).AsInt32(), haddPerm).AsSingle();
                Vector256<float> bSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(b0a + b1a, b0b + b1b).AsInt32(), haddPerm).AsSingle();

                nuint bi = (nuint)(r * 8);
                Fma.MultiplyAdd(cCbB, bSum, Fma.MultiplyAdd(cCbG, gSum, cCbR * rSum)).StoreUnsafe(ref cbRef, bi);
                Fma.MultiplyAdd(cCrB, bSum, Fma.MultiplyAdd(cCrG, gSum, cCrR * rSum)).StoreUnsafe(ref crRef, bi);
            }
            return;
        }

        FillYBlock420Simd(rgbaBytes, width, bx, by, blockY00);
        FillYBlock420Simd(rgbaBytes, width, bx + 8, by, blockY01);
        FillYBlock420Simd(rgbaBytes, width, bx, by + 8, blockY10);
        FillYBlock420Simd(rgbaBytes, width, bx + 8, by + 8, blockY11);
        FillCbCrBlock420Simd(rgbaBytes, width, bx, by, blockCb, blockCr);
    }

    /// <summary>向量化量化 64 個 DCT 係數並輸出至 ZigZag 順序陣列。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuantizeDctToZigZagSimd(
        ReadOnlySpan<float> dct, ReadOnlySpan<float> invQtNatural, ReadOnlySpan<float> invQtZigZag, Span<short> zzOut)
    {
        if (Avx.IsSupported && invQtNatural.Length >= 64)
        {
            Span<int> qNat = stackalloc int[64];
            ref float dRef = ref MemoryMarshal.GetReference(dct);
            ref float iRef = ref MemoryMarshal.GetReference(invQtNatural);
            ref int qRef = ref MemoryMarshal.GetReference(qNat);

            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 0), Vector256.LoadUnsafe(ref iRef, 0)))).StoreUnsafe(ref qRef, 0);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 8), Vector256.LoadUnsafe(ref iRef, 8)))).StoreUnsafe(ref qRef, 8);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 16), Vector256.LoadUnsafe(ref iRef, 16)))).StoreUnsafe(ref qRef, 16);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 24), Vector256.LoadUnsafe(ref iRef, 24)))).StoreUnsafe(ref qRef, 24);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 32), Vector256.LoadUnsafe(ref iRef, 32)))).StoreUnsafe(ref qRef, 32);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 40), Vector256.LoadUnsafe(ref iRef, 40)))).StoreUnsafe(ref qRef, 40);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 48), Vector256.LoadUnsafe(ref iRef, 48)))).StoreUnsafe(ref qRef, 48);
            Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Avx.Multiply(Vector256.LoadUnsafe(ref dRef, 56), Vector256.LoadUnsafe(ref iRef, 56)))).StoreUnsafe(ref qRef, 56);

            ref int zzIdxRef = ref MemoryMarshal.GetArrayDataReference(ZigZagToNatural);
            ref short outRef = ref MemoryMarshal.GetReference(zzOut);
            for (int k = 0; k < 64; k++)
                Unsafe.Add(ref outRef, k) = (short)Unsafe.Add(ref qRef, Unsafe.Add(ref zzIdxRef, k));
            return;
        }

        if (AdvSimd.IsSupported && invQtNatural.Length >= 64)
        {
            Span<int> qNat = stackalloc int[64];
            ref float dRef = ref MemoryMarshal.GetReference(dct);
            ref float iRef = ref MemoryMarshal.GetReference(invQtNatural);
            ref int qRef = ref MemoryMarshal.GetReference(qNat);
            for (int k = 0; k < 64; k += 4)
            {
                Vector128<float> p = AdvSimd.Multiply(Vector128.LoadUnsafe(ref dRef, (nuint)k), Vector128.LoadUnsafe(ref iRef, (nuint)k));
                AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(p)).StoreUnsafe(ref qRef, (nuint)k);
            }
            ref int zzIdxRef = ref MemoryMarshal.GetArrayDataReference(ZigZagToNatural);
            ref short outRef = ref MemoryMarshal.GetReference(zzOut);
            for (int k = 0; k < 64; k++)
                Unsafe.Add(ref outRef, k) = (short)Unsafe.Add(ref qRef, Unsafe.Add(ref zzIdxRef, k));
            return;
        }

        for (int k = 0; k < 64; k++)
            zzOut[k] = (short)MathF.Round(dct[ZigZagToNatural[k]] * invQtZigZag[k]);
    }

    /// <summary>使用 AVX2 建立 64 個 ZigZag 係數之非零位元遮罩（bit k = 1 代表 zz[k] != 0）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong BuildNonZeroMask64Simd(ReadOnlySpan<short> zz)
    {
        if (Avx2.IsSupported)
        {
            ref short zRef = ref MemoryMarshal.GetReference(zz);
            Vector256<short> zero = Vector256<short>.Zero;
            Vector256<short> c0 = Avx2.CompareEqual(Vector256.LoadUnsafe(ref zRef, 0), zero);
            Vector256<short> c1 = Avx2.CompareEqual(Vector256.LoadUnsafe(ref zRef, 16), zero);
            Vector256<sbyte> p01 = Avx2.Permute4x64(Avx2.PackSignedSaturate(c0, c1).AsInt64(), 0xD8).AsSByte();
            uint mLo = (uint)~Avx2.MoveMask(p01.AsByte());

            Vector256<short> c2 = Avx2.CompareEqual(Vector256.LoadUnsafe(ref zRef, 32), zero);
            Vector256<short> c3 = Avx2.CompareEqual(Vector256.LoadUnsafe(ref zRef, 48), zero);
            Vector256<sbyte> p23 = Avx2.Permute4x64(Avx2.PackSignedSaturate(c2, c3).AsInt64(), 0xD8).AsSByte();
            uint mHi = (uint)~Avx2.MoveMask(p23.AsByte());

            return (ulong)mLo | ((ulong)mHi << 32);
        }

        ulong mask = 0;
        for (int k = 0; k < 64; k++)
            if (zz[k] != 0) mask |= 1UL << k;
        return mask;
    }

    /// <summary>使用 AVX2 反向掃描 64 個 ZigZag 係數中最後一個非零索引。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindLastNonZeroSimd(ReadOnlySpan<short> zz)
    {
        if (Avx2.IsSupported)
        {
            ref short zRef = ref MemoryMarshal.GetReference(zz);
            Vector256<short> zero = Vector256<short>.Zero;
            for (int baseIdx = 48; baseIdx >= 0; baseIdx -= 16)
            {
                int eqMask = Avx2.MoveMask(Avx2.CompareEqual(Vector256.LoadUnsafe(ref zRef, (nuint)baseIdx), zero).AsByte());
                uint nzMask = (uint)~eqMask;
                if (nzMask != 0)
                {
                    int highestByte = 31 - BitOperations.LeadingZeroCount(nzMask);
                    int idx = baseIdx + (highestByte >> 1);
                    return idx > 0 ? idx : 0;
                }
            }
            return 0;
        }

        for (int k = 63; k >= 1; k--)
            if (zz[k] != 0) return k;
        return 0;
    }
}
