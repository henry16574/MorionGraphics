using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Encoder
{
    internal readonly struct QuantRecip
    {
        public readonly int QStep;
        public readonly uint Mul;
        public readonly int Shift;

        public QuantRecip(int qStep)
        {
            QStep = qStep;
            if (qStep <= 0)
            {
                Mul = 0;
                Shift = 0;
            }
            else
            {
                Shift = 16 + BitOperations.Log2((uint)qStep);
                Mul = (uint)(((1UL << Shift) + (ulong)qStep - 1UL) / (ulong)qStep);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Quantize(int val)
        {
            if (QStep <= 0) return val;
            int mask = val >> 31;
            uint abs = (uint)((val ^ mask) - mask);
            uint n = abs + (uint)(QStep >> 1);
            int q = (int)(((ulong)n * Mul) >> Shift);
            return (q ^ mask) - mask;
        }
    }

    private static readonly Vector256<byte> Vp8GatherRMask = Vector256.Create(
        (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    private static readonly Vector256<byte> Vp8GatherGMask = Vector256.Create(
        (byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    private static readonly Vector256<byte> Vp8GatherBMask = Vector256.Create(
        (byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8RgbaFloatAvx2(ref byte src, out Vector256<float> rF, out Vector256<float> gF, out Vector256<float> bF)
    {
        Vector256<byte> raw = Vector256.LoadUnsafe(ref src);
        Vector256<int> perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
        rF = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, Vp8GatherRMask).AsInt32(), perm).GetLower().AsByte()));
        gF = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, Vp8GatherGMask).AsInt32(), perm).GetLower().AsByte()));
        bF = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Avx2.PermuteVar8x32(Avx2.Shuffle(raw, Vp8GatherBMask).AsInt32(), perm).GetLower().AsByte()));
    }

    /// <summary>單 pass 融合雙列 AVX2+FMA（含大圖 <c>Parallel.For</c>）RGBA → YUV420 轉換（只讀取 RGBA 一次）。</summary>
    private static void ConvertRgbaToYuv420Simd(
        ReadOnlySpan<byte> rgba, int w, int h, int yStride, int yH, int cStride, int cH,
        byte[] yPlane, byte[] uPlane, byte[] vPlane)
    {
        bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread &&
                        (long)w * h >= 65_536 && cH >= 16 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            ConvertRgbaToYuv420Parallel(rgba, w, h, yStride, yH, cStride, cH, yPlane, uPlane, vPlane);
            return;
        }
        ConvertRgbaToYuv420Band(rgba, w, h, yStride, yH, cStride, 0, cH, yPlane, uPlane, vPlane);
    }

    private static void ConvertRgbaToYuv420Parallel(
        ReadOnlySpan<byte> rgba, int w, int h, int yStride, int yH, int cStride, int cH,
        byte[] yPlane, byte[] uPlane, byte[] vPlane)
    {
        int rgbaLen = w * h * 4;
        byte[] copied = System.Buffers.ArrayPool<byte>.Shared.Rent(rgbaLen);
        try
        {
            rgba[..rgbaLen].CopyTo(copied);
            int strips = Math.Min(Environment.ProcessorCount, cH / 8);
            int rowsPerStrip = (cH + strips - 1) / strips;
            Parallel.For(0, strips, s =>
            {
                int cy0 = s * rowsPerStrip;
                int cy1 = Math.Min(cH, cy0 + rowsPerStrip);
                if (cy0 < cy1)
                    ConvertRgbaToYuv420Band(copied.AsSpan(0, rgbaLen), w, h, yStride, yH, cStride, cy0, cy1, yPlane, uPlane, vPlane);
            });
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(copied);
        }
    }

    private static void ConvertRgbaToYuv420Band(
        ReadOnlySpan<byte> rgba, int w, int h, int yStride, int yH, int cStride, int cyStart, int cyEnd,
        byte[] yPlane, byte[] uPlane, byte[] vPlane)
    {
        bool useAvx2 = Avx2.IsSupported && Fma.IsSupported;
        ref byte srcBase = ref MemoryMarshal.GetReference(rgba);
        ref byte yBase = ref MemoryMarshal.GetArrayDataReference(yPlane);
        ref byte uBase = ref MemoryMarshal.GetArrayDataReference(uPlane);
        ref byte vBase = ref MemoryMarshal.GetArrayDataReference(vPlane);

        Vector256<float> cYR = Vector256.Create(0.256788f), cYG = Vector256.Create(0.504129f), cYB = Vector256.Create(0.097906f), c16 = Vector256.Create(16f);
        Vector256<float> cUR = Vector256.Create(-0.148223f * 0.25f), cUG = Vector256.Create(-0.290993f * 0.25f), cUB = Vector256.Create(0.439216f * 0.25f);
        Vector256<float> cVR = Vector256.Create(0.439216f * 0.25f), cVG = Vector256.Create(-0.367788f * 0.25f), cVB = Vector256.Create(-0.071427f * 0.25f);
        Vector256<float> c128 = Vector256.Create(128f);
        Vector256<int> hPerm = Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7);

        for (int cy = cyStart; cy < cyEnd; cy++)
        {
            int y0 = cy * 2;
            int y1 = y0 + 1;
            int sy0 = y0 < h ? y0 : h - 1;
            int sy1 = y1 < h ? y1 : h - 1;
            int r0 = sy0 * w * 4;
            int r1 = sy1 * w * 4;
            int yRow0 = y0 * yStride;
            int yRow1 = y1 * yStride;
            bool writeY1 = y1 < yH;
            int cRow = cy * cStride;
            int cx = 0;

            if (useAvx2 && sy1 < h)
            {
                for (; (cx + 8) * 2 <= w; cx += 8)
                {
                    int col = cx * 8;
                    int x = cx * 2;
                    Load8RgbaFloatAvx2(ref Unsafe.Add(ref srcBase, r0 + col), out Vector256<float> r0a, out Vector256<float> g0a, out Vector256<float> b0a);
                    Load8RgbaFloatAvx2(ref Unsafe.Add(ref srcBase, r0 + col + 32), out Vector256<float> r0b, out Vector256<float> g0b, out Vector256<float> b0b);
                    Load8RgbaFloatAvx2(ref Unsafe.Add(ref srcBase, r1 + col), out Vector256<float> r1a, out Vector256<float> g1a, out Vector256<float> b1a);
                    Load8RgbaFloatAvx2(ref Unsafe.Add(ref srcBase, r1 + col + 32), out Vector256<float> r1b, out Vector256<float> g1b, out Vector256<float> b1b);

                    // Emit 16 luma pixels for row y0 and row y1 from the exact same loaded floats
                    Vector256<int> y0aI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cYB, b0a, Fma.MultiplyAdd(cYG, g0a, Fma.MultiplyAdd(cYR, r0a, c16)))));
                    Vector256<int> y0bI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cYB, b0b, Fma.MultiplyAdd(cYG, g0b, Fma.MultiplyAdd(cYR, r0b, c16)))));
                    Sse2.PackUnsignedSaturate(
                        Sse2.PackSignedSaturate(y0aI.GetLower(), y0aI.GetUpper()),
                        Sse2.PackSignedSaturate(y0bI.GetLower(), y0bI.GetUpper())).StoreUnsafe(ref Unsafe.Add(ref yBase, yRow0 + x));

                    if (writeY1)
                    {
                        Vector256<int> y1aI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cYB, b1a, Fma.MultiplyAdd(cYG, g1a, Fma.MultiplyAdd(cYR, r1a, c16)))));
                        Vector256<int> y1bI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cYB, b1b, Fma.MultiplyAdd(cYG, g1b, Fma.MultiplyAdd(cYR, r1b, c16)))));
                        Sse2.PackUnsignedSaturate(
                            Sse2.PackSignedSaturate(y1aI.GetLower(), y1aI.GetUpper()),
                            Sse2.PackSignedSaturate(y1bI.GetLower(), y1bI.GetUpper())).StoreUnsafe(ref Unsafe.Add(ref yBase, yRow1 + x));
                    }

                    Vector256<float> rSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(r0a + r1a, r0b + r1b).AsInt32(), hPerm).AsSingle();
                    Vector256<float> gSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(g0a + g1a, g0b + g1b).AsInt32(), hPerm).AsSingle();
                    Vector256<float> bSum = Avx2.PermuteVar8x32(Avx.HorizontalAdd(b0a + b1a, b0b + b1b).AsInt32(), hPerm).AsSingle();

                    Vector256<int> uI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cUB, bSum, Fma.MultiplyAdd(cUG, gSum, Fma.MultiplyAdd(cUR, rSum, c128)))));
                    Vector256<int> vI = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(Fma.MultiplyAdd(cVB, bSum, Fma.MultiplyAdd(cVG, gSum, Fma.MultiplyAdd(cVR, rSum, c128)))));
                    Vector128<short> u16 = Sse2.PackSignedSaturate(uI.GetLower(), uI.GetUpper());
                    Vector128<short> v16 = Sse2.PackSignedSaturate(vI.GetLower(), vI.GetUpper());
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref uBase, cRow + cx), Sse2.PackUnsignedSaturate(u16, u16).AsUInt64().ToScalar());
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref vBase, cRow + cx), Sse2.PackUnsignedSaturate(v16, v16).AsUInt64().ToScalar());
                }
            }

            for (; cx < cStride; cx++)
            {
                int x0 = cx * 2;
                int x1 = x0 + 1;
                int sx0 = Math.Min(x0, w - 1);
                int sx1 = Math.Min(x1, w - 1);
                int o00 = r0 + (sx0 * 4), o01 = r0 + (sx1 * 4);
                int o10 = r1 + (sx0 * 4), o11 = r1 + (sx1 * 4);

                byte rA = Unsafe.Add(ref srcBase, o00), gA = Unsafe.Add(ref srcBase, o00 + 1), bA = Unsafe.Add(ref srcBase, o00 + 2);
                byte rB = Unsafe.Add(ref srcBase, o01), gB = Unsafe.Add(ref srcBase, o01 + 1), bB = Unsafe.Add(ref srcBase, o01 + 2);
                byte rC = Unsafe.Add(ref srcBase, o10), gC = Unsafe.Add(ref srcBase, o10 + 1), bC = Unsafe.Add(ref srcBase, o10 + 2);
                byte rD = Unsafe.Add(ref srcBase, o11), gD = Unsafe.Add(ref srcBase, o11 + 1), bD = Unsafe.Add(ref srcBase, o11 + 2);

                Unsafe.Add(ref yBase, yRow0 + x0) = ClampByte((int)MathF.Round(16f + (0.256788f * rA) + (0.504129f * gA) + (0.097906f * bA)));
                if (x1 < yStride) Unsafe.Add(ref yBase, yRow0 + x1) = ClampByte((int)MathF.Round(16f + (0.256788f * rB) + (0.504129f * gB) + (0.097906f * bB)));
                if (writeY1)
                {
                    Unsafe.Add(ref yBase, yRow1 + x0) = ClampByte((int)MathF.Round(16f + (0.256788f * rC) + (0.504129f * gC) + (0.097906f * bC)));
                    if (x1 < yStride) Unsafe.Add(ref yBase, yRow1 + x1) = ClampByte((int)MathF.Round(16f + (0.256788f * rD) + (0.504129f * gD) + (0.097906f * bD)));
                }

                float r = (rA + rB + rC + rD) * 0.25f;
                float g = (gA + gB + gC + gD) * 0.25f;
                float b = (bA + bB + bC + bD) * 0.25f;
                Unsafe.Add(ref uBase, cRow + cx) = ClampByte((int)MathF.Round(128f - (0.148223f * r) - (0.290993f * g) + (0.439216f * b)));
                Unsafe.Add(ref vBase, cRow + cx) = ClampByte((int)MathF.Round(128f + (0.439216f * r) - (0.367788f * g) - (0.071427f * b)));
            }
        }
    }

    /// <summary>計算 16×16 或 8×8 區塊於指定 Intra 預測模式之 SAD（SSE2 / ARM64 AdvSimd）。</summary>
    internal static long ComputeSadForModeSimd(
        byte[] orig, byte[] recon, int stride, int baseX, int baseY, int n, int mode, bool hasTop, bool hasLeft)
    {
        if (Sse2.IsSupported && (n == 16 || n == 8))
        {
            ref byte origRef = ref MemoryMarshal.GetArrayDataReference(orig);
            ref byte reconRef = ref MemoryMarshal.GetArrayDataReference(recon);
            if (n == 16)
                return ComputeSad16x16Sse2(ref origRef, ref reconRef, stride, baseX, baseY, mode, hasTop, hasLeft);
            return ComputeSad8x8Sse2(ref origRef, ref reconRef, stride, baseX, baseY, mode, hasTop, hasLeft);
        }
        return ComputeSadForMode(orig, recon, stride, baseX, baseY, n, mode, hasTop, hasLeft);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ComputeSad16x16Sse2(
        ref byte origRef, ref byte reconRef, int stride, int baseX, int baseY, int mode, bool hasTop, bool hasLeft)
    {
        Vector128<ulong> sad = Vector128<ulong>.Zero;
        int origOff = (baseY * stride) + baseX;
        if (mode == 0)
        {
            int sum = 0, cnt = 0;
            if (hasTop) { int topOff = ((baseY - 1) * stride) + baseX; for (int i = 0; i < 16; i++) sum += Unsafe.Add(ref reconRef, topOff + i); cnt += 16; }
            if (hasLeft) { for (int i = 0; i < 16; i++) sum += Unsafe.Add(ref reconRef, ((baseY + i) * stride) + baseX - 1); cnt += 16; }
            byte dc = cnt == 0 ? (byte)128 : (byte)((sum + (cnt >> 1)) / cnt);
            Vector128<byte> vDc = Vector128.Create(dc);
            for (int r = 0; r < 16; r++, origOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref Unsafe.Add(ref origRef, origOff)), vDc).AsUInt64());
        }
        else if (mode == 1)
        {
            Vector128<byte> vTop = Vector128.LoadUnsafe(ref Unsafe.Add(ref reconRef, ((baseY - 1) * stride) + baseX));
            for (int r = 0; r < 16; r++, origOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref Unsafe.Add(ref origRef, origOff)), vTop).AsUInt64());
        }
        else if (mode == 2)
        {
            int leftOff = origOff - 1;
            for (int r = 0; r < 16; r++, origOff += stride, leftOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref Unsafe.Add(ref origRef, origOff)), Vector128.Create(Unsafe.Add(ref reconRef, leftOff))).AsUInt64());
        }
        else
        {
            int topOff = ((baseY - 1) * stride) + baseX;
            Vector128<byte> vTop = Vector128.LoadUnsafe(ref Unsafe.Add(ref reconRef, topOff));
            Vector128<byte> zero = Vector128<byte>.Zero;
            Vector128<short> vTl = Vector128.Create((short)Unsafe.Add(ref reconRef, topOff - 1));
            Vector128<short> topLo = Sse2.Subtract(Sse2.UnpackLow(vTop, zero).AsInt16(), vTl);
            Vector128<short> topHi = Sse2.Subtract(Sse2.UnpackHigh(vTop, zero).AsInt16(), vTl);
            int leftOff = origOff - 1;
            for (int r = 0; r < 16; r++, origOff += stride, leftOff += stride)
            {
                Vector128<short> vLeft = Vector128.Create((short)Unsafe.Add(ref reconRef, leftOff));
                Vector128<byte> pred = Sse2.PackUnsignedSaturate(Sse2.Add(topLo, vLeft), Sse2.Add(topHi, vLeft));
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref Unsafe.Add(ref origRef, origOff)), pred).AsUInt64());
            }
        }
        return (long)(sad.GetElement(0) + sad.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ComputeSad8x8Sse2(
        ref byte origRef, ref byte reconRef, int stride, int baseX, int baseY, int mode, bool hasTop, bool hasLeft)
    {
        Vector128<ulong> sad = Vector128<ulong>.Zero;
        int origOff = (baseY * stride) + baseX;
        if (mode == 0)
        {
            int sum = 0, cnt = 0;
            if (hasTop) { int topOff = ((baseY - 1) * stride) + baseX; for (int i = 0; i < 8; i++) sum += Unsafe.Add(ref reconRef, topOff + i); cnt += 8; }
            if (hasLeft) { for (int i = 0; i < 8; i++) sum += Unsafe.Add(ref reconRef, ((baseY + i) * stride) + baseX - 1); cnt += 8; }
            byte dc = cnt == 0 ? (byte)128 : (byte)((sum + (cnt >> 1)) / cnt);
            Vector128<byte> vDc = Vector128.Create(dc);
            for (int r = 0; r < 8; r++, origOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origRef, origOff))).AsByte(), vDc).AsUInt64());
        }
        else if (mode == 1)
        {
            Vector128<byte> vTop = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref reconRef, ((baseY - 1) * stride) + baseX))).AsByte();
            for (int r = 0; r < 8; r++, origOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origRef, origOff))).AsByte(), vTop).AsUInt64());
        }
        else if (mode == 2)
        {
            int leftOff = origOff - 1;
            for (int r = 0; r < 8; r++, origOff += stride, leftOff += stride)
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origRef, origOff))).AsByte(), Vector128.Create(Unsafe.Add(ref reconRef, leftOff))).AsUInt64());
        }
        else
        {
            int topOff = ((baseY - 1) * stride) + baseX;
            Vector128<byte> vTop = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref reconRef, topOff))).AsByte();
            Vector128<short> vTl = Vector128.Create((short)Unsafe.Add(ref reconRef, topOff - 1));
            Vector128<short> topDiff = Sse2.Subtract(Sse2.UnpackLow(vTop, Vector128<byte>.Zero).AsInt16(), vTl);
            int leftOff = origOff - 1;
            for (int r = 0; r < 8; r++, origOff += stride, leftOff += stride)
            {
                Vector128<short> vLeft = Vector128.Create((short)Unsafe.Add(ref reconRef, leftOff));
                Vector128<byte> pred = Sse2.PackUnsignedSaturate(Sse2.Add(topDiff, vLeft), Vector128<short>.Zero);
                sad = Sse2.Add(sad, Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origRef, origOff))).AsByte(), pred).AsUInt64());
            }
        }
        return (long)sad.GetElement(0);
    }

    /// <summary>SSE2 位元級一致 4×4 整數正向 DCT（從 orig - pred 計算）。</summary>
    internal static void Fdct4x4ResidualSimd(byte[] orig, byte[] pred, int stride, int px, int py, Span<int> output)
    {
        if (!Sse41.IsSupported)
        {
            Fdct4x4Residual(orig, pred, stride, px, py, output);
            return;
        }

        ref byte oRef = ref MemoryMarshal.GetArrayDataReference(orig);
        ref byte pRef = ref MemoryMarshal.GetArrayDataReference(pred);
        int baseOff = (py * stride) + px;

        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int off = baseOff + (i * stride);
            int p0 = (Unsafe.Add(ref oRef, off) - Unsafe.Add(ref pRef, off)) << 3;
            int p1 = (Unsafe.Add(ref oRef, off + 1) - Unsafe.Add(ref pRef, off + 1)) << 3;
            int p2 = (Unsafe.Add(ref oRef, off + 2) - Unsafe.Add(ref pRef, off + 2)) << 3;
            int p3 = (Unsafe.Add(ref oRef, off + 3) - Unsafe.Add(ref pRef, off + 3)) << 3;

            int a1 = p0 + p3, b1 = p1 + p2, c1 = p1 - p2, d1 = p0 - p3;
            int o = i * 4;
            tmp[o] = a1 + b1;
            tmp[o + 1] = ((c1 * 2217) + (d1 * 5352) + 1812) >> 12;
            tmp[o + 2] = a1 - b1;
            tmp[o + 3] = ((d1 * 2217) - (c1 * 5352) + 937) >> 12;
        }

        // Vectorize all 4 columns simultaneously in 128-bit SSE4.1
        ref int tRef = ref MemoryMarshal.GetReference(tmp);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref tRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref tRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref tRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref tRef, 12);

        Vector128<int> a = Sse2.Add(r0, r3);
        Vector128<int> b = Sse2.Add(r1, r2);
        Vector128<int> c = Sse2.Subtract(r1, r2);
        Vector128<int> d = Sse2.Subtract(r0, r3);

        Vector128<int> v2217 = Vector128.Create(2217);
        Vector128<int> v5352 = Vector128.Create(5352);
        Vector128<int> o0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(a, b), Vector128.Create(7)), 4);
        Vector128<int> o2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(a, b), Vector128.Create(7)), 4);
        Vector128<int> nzMask = Sse2.AndNot(Sse2.CompareEqual(d, Vector128<int>.Zero), Vector128.Create(1));
        Vector128<int> o1 = Sse2.Add(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(c, v2217), Sse41.MultiplyLow(d, v5352)), Vector128.Create(12000)), 16), nzMask);
        Vector128<int> o3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(d, v2217), Sse41.MultiplyLow(c, v5352)), Vector128.Create(51000)), 16);

        ref int outRef = ref MemoryMarshal.GetReference(output);
        o0.StoreUnsafe(ref outRef, 0);
        o1.StoreUnsafe(ref outRef, 4);
        o2.StoreUnsafe(ref outRef, 8);
        o3.StoreUnsafe(ref outRef, 12);
    }

    /// <summary>SSE4.1 位元級一致 4×4 整數反向 DCT 並飽和累加回重建平面。</summary>
    internal static void AddIdct4x4Simd(ReadOnlySpan<int> input, byte[] plane, int stride, int px, int py)
    {
        if (!Sse41.IsSupported)
        {
            AddIdct4x4(input, plane, stride, px, py);
            return;
        }

        const int cospi8 = 20091, sinpi8 = 35468;
        ref int inRef = ref MemoryMarshal.GetReference(input);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref inRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref inRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref inRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref inRef, 12);

        Vector128<int> vCos = Vector128.Create(cospi8);
        Vector128<int> vSin = Vector128.Create(sinpi8);

        Vector128<int> a = Sse2.Add(r0, r2);
        Vector128<int> b = Sse2.Subtract(r0, r2);
        Vector128<int> c = Sse2.Subtract(
            Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r1, vSin), 16),
            Sse2.Add(r3, Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r3, vCos), 16)));
        Vector128<int> d = Sse2.Add(
            Sse2.Add(r1, Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r1, vCos), 16)),
            Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r3, vSin), 16));

        Span<int> tmp = stackalloc int[16];
        ref int tRef = ref MemoryMarshal.GetReference(tmp);
        Sse2.Add(a, d).StoreUnsafe(ref tRef, 0);
        Sse2.Add(b, c).StoreUnsafe(ref tRef, 4);
        Sse2.Subtract(b, c).StoreUnsafe(ref tRef, 8);
        Sse2.Subtract(a, d).StoreUnsafe(ref tRef, 12);

        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(plane);
        int baseOff = (py * stride) + px;
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int t0 = tmp[o], t1 = tmp[o + 1], t2 = tmp[o + 2], t3 = tmp[o + 3];
            int a1 = t0 + t2, b1 = t0 - t2;
            int c1 = ((t1 * sinpi8) >> 16) - (t3 + ((t3 * cospi8) >> 16));
            int d1 = (t1 + ((t1 * cospi8) >> 16)) + ((t3 * sinpi8) >> 16);
            int rowOff = baseOff + (i * stride);
            Unsafe.Add(ref dstRef, rowOff) = ClampByte(Unsafe.Add(ref dstRef, rowOff) + ((a1 + d1 + 4) >> 3));
            Unsafe.Add(ref dstRef, rowOff + 1) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 1) + ((b1 + c1 + 4) >> 3));
            Unsafe.Add(ref dstRef, rowOff + 2) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 2) + ((b1 - c1 + 4) >> 3));
            Unsafe.Add(ref dstRef, rowOff + 3) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 3) + ((a1 - d1 + 4) >> 3));
        }
    }

    /// <summary>SSE2 DC-only 4×4 殘差飽和累加（免除完整反向 DCT）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AddDcOnly4x4Simd(int dcVal, byte[] plane, int stride, int px, int py)
    {
        int d = (dcVal + 4) >> 3;
        if (d == 0) return;
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(plane);
        int baseOff = (py * stride) + px;
        if (Sse2.IsSupported)
        {
            Vector128<short> vDc = Vector128.Create((short)d);
            Vector128<byte> vZero = Vector128<byte>.Zero;
            for (int i = 0; i < 4; i++)
            {
                ref byte row = ref Unsafe.Add(ref dstRef, baseOff + (i * stride));
                Vector128<short> p = Sse2.UnpackLow(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref row)).AsByte(), vZero).AsInt16();
                Unsafe.WriteUnaligned(ref row, Sse2.PackUnsignedSaturate(Sse2.Add(p, vDc), p).AsUInt32().ToScalar());
            }
            return;
        }
        for (int i = 0; i < 4; i++)
        {
            int rowOff = baseOff + (i * stride);
            Unsafe.Add(ref dstRef, rowOff) = ClampByte(Unsafe.Add(ref dstRef, rowOff) + d);
            Unsafe.Add(ref dstRef, rowOff + 1) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 1) + d);
            Unsafe.Add(ref dstRef, rowOff + 2) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 2) + d);
            Unsafe.Add(ref dstRef, rowOff + 3) = ClampByte(Unsafe.Add(ref dstRef, rowOff + 3) + d);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void QuantizeAc15Simd(Span<int> blk, QuantRecip rAc)
    {
        if (Avx2.IsSupported && rAc.QStep > 0)
        {
            ref int bRef = ref MemoryMarshal.GetReference(blk);
            Vector256<int> vHalf = Vector256.Create(rAc.QStep >> 1);
            Vector256<uint> vMul = Vector256.Create(rAc.Mul);
            Vector256<int> vMin = Vector256.Create(-2047);
            Vector256<int> vMax = Vector256.Create(2047);
            Vector128<ulong> vShift = Vector128.CreateScalar((ulong)rAc.Shift);

            for (int off = 0; off < 16; off += 8)
            {
                Vector256<int> v = Vector256.LoadUnsafe(ref bRef, (nuint)off);
                Vector256<int> sign = Avx2.ShiftRightArithmetic(v, 31);
                Vector256<uint> n = Avx2.Add(Avx2.Subtract(Avx2.Xor(v, sign), sign), vHalf).AsUInt32();
                Vector256<ulong> evenQ = Avx2.ShiftRightLogical(Avx2.Multiply(n, vMul), vShift);
                Vector256<uint> oddN = Avx2.ShiftRightLogical(n.AsUInt64(), 32).AsUInt32();
                Vector256<ulong> oddQ = Avx2.ShiftRightLogical(Avx2.Multiply(oddN, vMul), vShift);
                Vector256<int> qAbs = Avx2.Blend(evenQ.AsInt32(), Avx2.ShiftLeftLogical(oddQ, 32).AsInt32(), 0xAA);
                Vector256<int> q = Avx2.Subtract(Avx2.Xor(qAbs, sign), sign);
                q = Avx2.Max(vMin, Avx2.Min(vMax, q));
                q.StoreUnsafe(ref bRef, (nuint)off);
            }
            bRef = 0;
            return;
        }
        for (int k = 1; k < 16; k++)
            blk[k] = Math.Clamp(rAc.Quantize(blk[k]), -2047, 2047);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Int(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
        Vector128<int> t1 = Sse2.UnpackHigh(r0, r1);
        Vector128<int> t2 = Sse2.UnpackLow(r2, r3);
        Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Fwht4x4Simd(ReadOnlySpan<int> input, Span<int> output)
    {
        if (!Sse2.IsSupported) { Fwht4x4(input, output); return; }
        ref int inRef = ref MemoryMarshal.GetReference(input);
        ref int outRef = ref MemoryMarshal.GetReference(output);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref inRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref inRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref inRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref inRef, 12);
        Transpose4x4Int(ref r0, ref r1, ref r2, ref r3);
        Vector128<int> a = Sse2.Add(r0, r3), b = Sse2.Add(r1, r2), c = Sse2.Subtract(r1, r2), d = Sse2.Subtract(r0, r3);
        r0 = Sse2.Add(a, b); r1 = Sse2.Add(c, d); r2 = Sse2.Subtract(a, b); r3 = Sse2.Subtract(d, c);
        Transpose4x4Int(ref r0, ref r1, ref r2, ref r3);
        a = Sse2.Add(r0, r3); b = Sse2.Add(r1, r2); c = Sse2.Subtract(r1, r2); d = Sse2.Subtract(r0, r3);
        Vector128<int> v1 = Vector128.Create(1);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(a, b), v1), 1).StoreUnsafe(ref outRef, 0);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(c, d), v1), 1).StoreUnsafe(ref outRef, 4);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(a, b), v1), 1).StoreUnsafe(ref outRef, 8);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(d, c), v1), 1).StoreUnsafe(ref outRef, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void InverseWht4x4Simd(Span<int> input)
    {
        if (!Sse2.IsSupported) { InverseWht4x4(input); return; }
        ref int ioRef = ref MemoryMarshal.GetReference(input);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref ioRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref ioRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref ioRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref ioRef, 12);
        Transpose4x4Int(ref r0, ref r1, ref r2, ref r3);
        Vector128<int> a = Sse2.Add(r0, r3), b = Sse2.Add(r1, r2), c = Sse2.Subtract(r1, r2), d = Sse2.Subtract(r0, r3);
        r0 = Sse2.Add(a, b); r1 = Sse2.Add(c, d); r2 = Sse2.Subtract(a, b); r3 = Sse2.Subtract(d, c);
        Transpose4x4Int(ref r0, ref r1, ref r2, ref r3);
        a = Sse2.Add(r0, r3); b = Sse2.Add(r1, r2); c = Sse2.Subtract(r1, r2); d = Sse2.Subtract(r0, r3);
        Vector128<int> v3 = Vector128.Create(3);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(a, b), v3), 3).StoreUnsafe(ref ioRef, 0);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(c, d), v3), 3).StoreUnsafe(ref ioRef, 4);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(a, b), v3), 3).StoreUnsafe(ref ioRef, 8);
        Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(d, c), v3), 3).StoreUnsafe(ref ioRef, 12);
    }

    /// <summary>SSE4.1 / AVX2 加速 16×16 與 8×8 VP8 編碼端 Intra 預測填值。</summary>
    internal static void ApplyIntraModeSimd(byte[] recon, int stride, int baseX, int baseY, int n, int mode)
    {
        ref byte rBase = ref MemoryMarshal.GetArrayDataReference(recon);
        int dstOff = (baseY * stride) + baseX;
        switch (mode)
        {
            case 0: // DC_PRED
            {
                int sum = 0, cnt = 0;
                if (baseY > 0)
                {
                    ref byte top = ref Unsafe.Add(ref rBase, dstOff - stride);
                    if (n == 16 && Sse2.IsSupported)
                    {
                        Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref top), Vector128<byte>.Zero);
                        sum += sad.GetElement(0) + sad.GetElement(4);
                    }
                    else if (n == 8 && Sse2.IsSupported)
                    {
                        sum += Sse2.SumAbsoluteDifferences(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref top)).AsByte(), Vector128<byte>.Zero).ToScalar();
                    }
                    else
                    {
                        for (int i = 0; i < n; i++) sum += Unsafe.Add(ref top, i);
                    }
                    cnt += n;
                }
                if (baseX > 0)
                {
                    for (int i = 0; i < n; i++) sum += Unsafe.Add(ref rBase, dstOff + (i * stride) - 1);
                    cnt += n;
                }
                byte dc = cnt == 0 ? (byte)128 : (byte)((sum + (cnt >> 1)) / cnt);
                if (n == 16)
                {
                    Vector128<byte> v = Vector128.Create(dc);
                    for (int r = 0; r < 16; r++) v.StoreUnsafe(ref Unsafe.Add(ref rBase, dstOff + (r * stride)));
                }
                else
                {
                    ulong v = dc * 0x0101010101010101UL;
                    for (int r = 0; r < 8; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref rBase, dstOff + (r * stride)), v);
                }
                break;
            }
            case 1: // V_PRED
                if (n == 16)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref rBase, dstOff - stride));
                    for (int r = 0; r < 16; r++) v.StoreUnsafe(ref Unsafe.Add(ref rBase, dstOff + (r * stride)));
                }
                else
                {
                    ulong v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rBase, dstOff - stride));
                    for (int r = 0; r < 8; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref rBase, dstOff + (r * stride)), v);
                }
                break;
            case 2: // H_PRED
                if (n == 16)
                {
                    for (int r = 0; r < 16; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref rBase, dstOff + (r * stride));
                        Vector128.Create(Unsafe.Subtract(ref row, 1)).StoreUnsafe(ref row);
                    }
                }
                else
                {
                    for (int r = 0; r < 8; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref rBase, dstOff + (r * stride));
                        Unsafe.WriteUnaligned(ref row, Unsafe.Subtract(ref row, 1) * 0x0101010101010101UL);
                    }
                }
                break;
            default: // TM_PRED
            {
                short tl = Unsafe.Add(ref rBase, dstOff - stride - 1);
                if (n == 16 && Avx2.IsSupported)
                {
                    Vector256<short> topDelta = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref rBase, dstOff - stride))) - Vector256.Create(tl);
                    for (int r = 0; r < 16; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref rBase, dstOff + (r * stride));
                        Vector256<short> v = Vector256.Create((short)Unsafe.Subtract(ref row, 1)) + topDelta;
                        Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).StoreUnsafe(ref row);
                    }
                    return;
                }
                if (n == 8 && Sse41.IsSupported)
                {
                    Vector128<short> topDelta = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rBase, dstOff - stride))).AsByte()) - Vector128.Create(tl);
                    for (int r = 0; r < 8; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref rBase, dstOff + (r * stride));
                        Vector128<short> v = Vector128.Create((short)Unsafe.Subtract(ref row, 1)) + topDelta;
                        Unsafe.WriteUnaligned(ref row, Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar());
                    }
                    return;
                }
                for (int r = 0; r < n; r++)
                {
                    int row = (baseY + r) * stride;
                    int left = recon[row + baseX - 1];
                    for (int c = 0; c < n; c++)
                        recon[row + baseX + c] = ClampByte(recon[((baseY - 1) * stride) + baseX + c] + left - tl);
                }
                break;
            }
        }
    }
}
