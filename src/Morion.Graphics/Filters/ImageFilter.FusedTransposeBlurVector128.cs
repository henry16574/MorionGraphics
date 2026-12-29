using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    /// <summary>
    /// 跨平台 <c>Vector128</c> 區塊轉置融合 3-pass Box Blur 入口（8-px 條帶 + 8×8 轉置 + <c>ArrayPool</c> 環形緩衝，堆疊配置僅 256 B）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool TryProcessFusedTranspose3PassBoxBlurVector128(
        byte[] srcBytes, byte[] dst, int w, int h,
        int rx0, int rx1, int rx2,
        int ry0, int ry1, int ry2,
        bool forceOpaqueAlpha)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || w < 8 || h < 8)
            return false;
        if (rx0 <= 0 || rx1 <= 0 || rx2 <= 0 || ry0 <= 0 || ry1 <= 0 || ry2 <= 0)
            return false;
        if (rx0 > 127 || ry0 > 127 || rx1 > MaxFusedTransposeRadius || rx2 > MaxFusedTransposeRadius ||
            ry1 > MaxFusedTransposeRadius || ry2 > MaxFusedTransposeRadius)
            return false;

        long totalBytesL = (long)w * h * 4;
        if (totalBytesL > int.MaxValue || srcBytes.Length < totalBytesL || dst.Length < totalBytesL)
            return false;

        int midStride = ((h & 63) == 0) ? (h + 16) * 4 : h * 4;
        long midBytesL = (long)w * midStride;
        if (midBytesL > int.MaxValue)
            return false;

        byte[] midT = ArrayPool<byte>.Shared.Rent((int)midBytesL);
        try
        {
            RunFusedTransposePassVector128(srcBytes, w * 4, midT, midStride, w, h, ry0, ry1, ry2, forceOpaqueAlpha: false);
            RunFusedTransposePassVector128(midT, midStride, dst, w * 4, h, w, rx0, rx1, rx2, forceOpaqueAlpha);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(midT);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunFusedTransposePassVector128(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int width, int height,
        int r0, int r1, int r2, bool forceOpaqueAlpha)
    {
        int fullStrips = width >> 3;
        bool hasTail = (width & 7) != 0;
        int maxWorkers = MorionExecutionOptions.EnableIntraImageMultiThreading
            ? MorionExecutionOptions.ResolveHalfCoreWorkerCount()
            : 1;
        int workers = Math.Min(fullStrips, maxWorkers);
        int cap0 = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)((2 * r1) + 2));
        int cap1 = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)((2 * r2) + 2));

        if (workers <= 1 || (long)width * height < 32768)
        {
            ushort[] ringBuf = ArrayPool<ushort>.Shared.Rent((cap0 + cap1) * 32);
            try
            {
                Span<ushort> ring0Span = ringBuf.AsSpan(0, cap0 * 32);
                Span<ushort> ring1Span = ringBuf.AsSpan(cap0 * 32, cap1 * 32);
                Span<uint> tileSpan = stackalloc uint[64];
                for (int s = 0; s < fullStrips; s++)
                    FusedStrip3PassVector128(src, srcStride, dstT, dstStride, height, s << 3, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail)
                    FusedStrip3PassVector128(src, srcStride, dstT, dstStride, height, width - 8, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
            finally
            {
                ArrayPool<ushort>.Shared.Return(ringBuf);
            }
            return;
        }

        RunFusedTransposePassVector128Parallel(
            src, srcStride, dstT, dstStride, width, height, fullStrips, hasTail, workers, r0, r1, r2, cap0, cap1, forceOpaqueAlpha);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunFusedTransposePassVector128Parallel(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int width, int height,
        int fullStrips, bool hasTail, int workers, int r0, int r1, int r2, int cap0, int cap1, bool forceOpaqueAlpha)
    {
        int baseStrips = fullStrips / workers;
        int extra = fullStrips % workers;
        Parallel.For(0, workers, worker =>
        {
            ushort[] ringBuf = ArrayPool<ushort>.Shared.Rent((cap0 + cap1) * 32);
            try
            {
                Span<ushort> ring0Span = ringBuf.AsSpan(0, cap0 * 32);
                Span<ushort> ring1Span = ringBuf.AsSpan(cap0 * 32, cap1 * 32);
                Span<uint> tileSpan = stackalloc uint[64];
                int s0 = (worker * baseStrips) + Math.Min(worker, extra);
                int s1 = s0 + baseStrips + (worker < extra ? 1 : 0);
                for (int s = s0; s < s1; s++)
                    FusedStrip3PassVector128(src, srcStride, dstT, dstStride, height, s << 3, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail && worker == workers - 1)
                    FusedStrip3PassVector128(src, srcStride, dstT, dstStride, height, width - 8, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
            finally
            {
                ArrayPool<ushort>.Shared.Return(ringBuf);
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FusedStrip3PassVector128(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int height, int stripX,
        int r0, int r1, int r2, int mask0, int mask1, bool forceOpaqueAlpha,
        Span<ushort> ring0Span, Span<ushort> ring1Span, Span<uint> tileSpan)
    {
        GetRecip16(r0, out ushort recip0, out ushort half0);
        GetRecip16(r1, out ushort recip1, out ushort half1);
        GetRecip16(r2, out ushort recip2, out ushort half2);

        Vector128<ushort> vRecip0 = Vector128.Create(recip0);
        Vector128<ushort> vHalf0 = Vector128.Create(half0);
        Vector128<ushort> vRecip1 = Vector128.Create(recip1);
        Vector128<ushort> vHalf1 = Vector128.Create(half1);
        Vector128<ushort> vRecip2 = Vector128.Create(recip2);
        Vector128<ushort> vHalf2 = Vector128.Create(half2);
        Vector128<uint> vAlpha = forceOpaqueAlpha ? Vector128.Create(0xFF000000u) : Vector128<uint>.Zero;

        ref ushort ring0 = ref MemoryMarshal.GetReference(ring0Span);
        ref ushort ring1 = ref MemoryMarshal.GetReference(ring1Span);
        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);

        Load8Pixels128(ref sCol, out Vector128<ushort> sf0, out Vector128<ushort> sf1, out Vector128<ushort> sf2, out Vector128<ushort> sf3);
        Load8Pixels128(ref Unsafe.Add(ref sCol, (height - 1) * srcStride), out Vector128<ushort> sl0, out Vector128<ushort> sl1, out Vector128<ushort> sl2, out Vector128<ushort> sl3);

        ushort f0 = (ushort)(r0 + 1);
        Vector128<ushort> a0_0 = sf0 * f0, a0_1 = sf1 * f0, a0_2 = sf2 * f0, a0_3 = sf3 * f0;
        for (int k = 1; k <= r0; k++)
        {
            int ky = k < height ? k : height - 1;
            Load8Pixels128(ref Unsafe.Add(ref sCol, ky * srcStride), out Vector128<ushort> v0, out Vector128<ushort> v1, out Vector128<ushort> v2, out Vector128<ushort> v3);
            a0_0 += v0; a0_1 += v1; a0_2 += v2; a0_3 += v3;
        }

        int y0 = 0;
        Vector128<ushort> s0f0 = MulHighU16Blur(a0_0 + vHalf0, vRecip0);
        Vector128<ushort> s0f1 = MulHighU16Blur(a0_1 + vHalf0, vRecip0);
        Vector128<ushort> s0f2 = MulHighU16Blur(a0_2 + vHalf0, vRecip0);
        Vector128<ushort> s0f3 = MulHighU16Blur(a0_3 + vHalf0, vRecip0);
        StoreRing128(ref ring0, 0, s0f0, s0f1, s0f2, s0f3);

        ushort f1 = (ushort)(r1 + 1);
        Vector128<ushort> a1_0 = s0f0 * f1, a1_1 = s0f1 * f1, a1_2 = s0f2 * f1, a1_3 = s0f3 * f1;
        for (int k = 1; k <= r1; k++)
        {
            if (y0 < height - 1)
            {
                int ei = y0 + r0 + 1, li = y0 - r0;
                Vector128<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                if (ei < height) Load8Pixels128(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                if (li >= 0) Load8Pixels128(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
            }
            y0++;
            Vector128<ushort> q0 = MulHighU16Blur(a0_0 + vHalf0, vRecip0);
            Vector128<ushort> q1 = MulHighU16Blur(a0_1 + vHalf0, vRecip0);
            Vector128<ushort> q2 = MulHighU16Blur(a0_2 + vHalf0, vRecip0);
            Vector128<ushort> q3 = MulHighU16Blur(a0_3 + vHalf0, vRecip0);
            StoreRing128(ref ring0, k & mask0, q0, q1, q2, q3);
            a1_0 += q0; a1_1 += q1; a1_2 += q2; a1_3 += q3;
        }

        int y1 = 0;
        Vector128<ushort> s1f0 = MulHighU16Blur(a1_0 + vHalf1, vRecip1);
        Vector128<ushort> s1f1 = MulHighU16Blur(a1_1 + vHalf1, vRecip1);
        Vector128<ushort> s1f2 = MulHighU16Blur(a1_2 + vHalf1, vRecip1);
        Vector128<ushort> s1f3 = MulHighU16Blur(a1_3 + vHalf1, vRecip1);
        StoreRing128(ref ring1, 0, s1f0, s1f1, s1f2, s1f3);

        ushort f2 = (ushort)(r2 + 1);
        Vector128<ushort> a2_0 = s1f0 * f2, a2_1 = s1f1 * f2, a2_2 = s1f2 * f2, a2_3 = s1f3 * f2;
        for (int k = 1; k <= r2; k++)
        {
            if (y1 < height - 1)
            {
                if (y0 < height - 1)
                {
                    int ei = y0 + r0 + 1, li = y0 - r0;
                    Vector128<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                    if (ei < height) Load8Pixels128(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                    else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                    if (li >= 0) Load8Pixels128(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                    else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                    a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
                }
                y0++;
                Vector128<ushort> q0 = MulHighU16Blur(a0_0 + vHalf0, vRecip0);
                Vector128<ushort> q1 = MulHighU16Blur(a0_1 + vHalf0, vRecip0);
                Vector128<ushort> q2 = MulHighU16Blur(a0_2 + vHalf0, vRecip0);
                Vector128<ushort> q3 = MulHighU16Blur(a0_3 + vHalf0, vRecip0);
                StoreRing128(ref ring0, y0 & mask0, q0, q1, q2, q3);

                int l1i = y1 - r1;
                Vector128<ushort> l1_0, l1_1, l1_2, l1_3;
                if (l1i >= 0) LoadRing128(ref ring0, l1i & mask0, out l1_0, out l1_1, out l1_2, out l1_3);
                else { l1_0 = s0f0; l1_1 = s0f1; l1_2 = s0f2; l1_3 = s0f3; }
                a1_0 = a1_0 + q0 - l1_0; a1_1 = a1_1 + q1 - l1_1; a1_2 = a1_2 + q2 - l1_2; a1_3 = a1_3 + q3 - l1_3;
            }
            y1++;
            Vector128<ushort> qq0 = MulHighU16Blur(a1_0 + vHalf1, vRecip1);
            Vector128<ushort> qq1 = MulHighU16Blur(a1_1 + vHalf1, vRecip1);
            Vector128<ushort> qq2 = MulHighU16Blur(a1_2 + vHalf1, vRecip1);
            Vector128<ushort> qq3 = MulHighU16Blur(a1_3 + vHalf1, vRecip1);
            StoreRing128(ref ring1, k & mask1, qq0, qq1, qq2, qq3);
            a2_0 += qq0; a2_1 += qq1; a2_2 += qq2; a2_3 += qq3;
        }

        int rSum = r1 + r2;
        int interiorStart = Math.Min(height, Math.Max(r2, Math.Max(0, r0 - rSum)));
        int interiorEnd = Math.Min(height - 1, height - r0 - rSum - 2);
        if (interiorEnd < interiorStart) interiorEnd = interiorStart - 1;

        int y2 = 0;
        int proEnd = Math.Min(interiorStart, height);
        for (; y2 < proEnd; y2++)
        {
            EmitAndFlushTile128(a2_0, a2_1, a2_2, a2_3, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);
            if (y2 == height - 1) { y2++; break; }
            AdvanceClamped128(
                ref sCol, srcStride, height, r0, r1, r2, mask0, mask1, ref ring0, ref ring1,
                sf0, sf1, sf2, sf3, sl0, sl1, sl2, sl3, s0f0, s0f1, s0f2, s0f3, s1f0, s1f1, s1f2, s1f3,
                vHalf0, vRecip0, vHalf1, vRecip1, ref y0, ref y1, y2,
                ref a0_0, ref a0_1, ref a0_2, ref a0_3,
                ref a1_0, ref a1_1, ref a1_2, ref a1_3,
                ref a2_0, ref a2_1, ref a2_2, ref a2_3);
        }

        for (; y2 <= interiorEnd; y2++)
        {
            EmitAndFlushTile128(a2_0, a2_1, a2_2, a2_3, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);

            Load8Pixels128(ref Unsafe.Add(ref sCol, (y0 + r0 + 1) * srcStride), out Vector128<ushort> e0, out Vector128<ushort> e1, out Vector128<ushort> e2, out Vector128<ushort> e3);
            Load8Pixels128(ref Unsafe.Add(ref sCol, (y0 - r0) * srcStride), out Vector128<ushort> l0, out Vector128<ushort> l1, out Vector128<ushort> l2, out Vector128<ushort> l3);
            a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
            y0++;

            Vector128<ushort> q0 = MulHighU16Blur(a0_0 + vHalf0, vRecip0);
            Vector128<ushort> q1 = MulHighU16Blur(a0_1 + vHalf0, vRecip0);
            Vector128<ushort> q2 = MulHighU16Blur(a0_2 + vHalf0, vRecip0);
            Vector128<ushort> q3 = MulHighU16Blur(a0_3 + vHalf0, vRecip0);
            StoreRing128(ref ring0, y0 & mask0, q0, q1, q2, q3);

            LoadRing128(ref ring0, (y1 - r1) & mask0, out Vector128<ushort> l1_0, out Vector128<ushort> l1_1, out Vector128<ushort> l1_2, out Vector128<ushort> l1_3);
            a1_0 = a1_0 + q0 - l1_0; a1_1 = a1_1 + q1 - l1_1; a1_2 = a1_2 + q2 - l1_2; a1_3 = a1_3 + q3 - l1_3;
            y1++;

            Vector128<ushort> qq0 = MulHighU16Blur(a1_0 + vHalf1, vRecip1);
            Vector128<ushort> qq1 = MulHighU16Blur(a1_1 + vHalf1, vRecip1);
            Vector128<ushort> qq2 = MulHighU16Blur(a1_2 + vHalf1, vRecip1);
            Vector128<ushort> qq3 = MulHighU16Blur(a1_3 + vHalf1, vRecip1);
            StoreRing128(ref ring1, y1 & mask1, qq0, qq1, qq2, qq3);

            LoadRing128(ref ring1, (y2 - r2) & mask1, out Vector128<ushort> l2_0, out Vector128<ushort> l2_1, out Vector128<ushort> l2_2, out Vector128<ushort> l2_3);
            a2_0 = a2_0 + qq0 - l2_0; a2_1 = a2_1 + qq1 - l2_1; a2_2 = a2_2 + qq2 - l2_2; a2_3 = a2_3 + qq3 - l2_3;
        }

        for (; y2 < height; y2++)
        {
            EmitAndFlushTile128(a2_0, a2_1, a2_2, a2_3, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);
            if (y2 == height - 1) break;
            AdvanceClamped128(
                ref sCol, srcStride, height, r0, r1, r2, mask0, mask1, ref ring0, ref ring1,
                sf0, sf1, sf2, sf3, sl0, sl1, sl2, sl3, s0f0, s0f1, s0f2, s0f3, s1f0, s1f1, s1f2, s1f3,
                vHalf0, vRecip0, vHalf1, vRecip1, ref y0, ref y1, y2,
                ref a0_0, ref a0_1, ref a0_2, ref a0_3,
                ref a1_0, ref a1_1, ref a1_2, ref a1_3,
                ref a2_0, ref a2_1, ref a2_2, ref a2_3);
        }

        FlushTailRows8(ref tile, ref dBase, dstStride, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceClamped128(
        ref byte sCol, int srcStride, int height, int r0, int r1, int r2,
        int mask0, int mask1, ref ushort ring0, ref ushort ring1,
        Vector128<ushort> sf0, Vector128<ushort> sf1, Vector128<ushort> sf2, Vector128<ushort> sf3,
        Vector128<ushort> sl0, Vector128<ushort> sl1, Vector128<ushort> sl2, Vector128<ushort> sl3,
        Vector128<ushort> s0f0, Vector128<ushort> s0f1, Vector128<ushort> s0f2, Vector128<ushort> s0f3,
        Vector128<ushort> s1f0, Vector128<ushort> s1f1, Vector128<ushort> s1f2, Vector128<ushort> s1f3,
        Vector128<ushort> vHalf0, Vector128<ushort> vRecip0,
        Vector128<ushort> vHalf1, Vector128<ushort> vRecip1,
        ref int y0, ref int y1, int y2,
        ref Vector128<ushort> a0_0, ref Vector128<ushort> a0_1, ref Vector128<ushort> a0_2, ref Vector128<ushort> a0_3,
        ref Vector128<ushort> a1_0, ref Vector128<ushort> a1_1, ref Vector128<ushort> a1_2, ref Vector128<ushort> a1_3,
        ref Vector128<ushort> a2_0, ref Vector128<ushort> a2_1, ref Vector128<ushort> a2_2, ref Vector128<ushort> a2_3)
    {
        if (y1 < height - 1)
        {
            if (y0 < height - 1)
            {
                int ei = y0 + r0 + 1, li = y0 - r0;
                Vector128<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                if (ei < height) Load8Pixels128(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                if (li >= 0) Load8Pixels128(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
            }
            y0++;
            Vector128<ushort> q0 = MulHighU16Blur(a0_0 + vHalf0, vRecip0);
            Vector128<ushort> q1 = MulHighU16Blur(a0_1 + vHalf0, vRecip0);
            Vector128<ushort> q2 = MulHighU16Blur(a0_2 + vHalf0, vRecip0);
            Vector128<ushort> q3 = MulHighU16Blur(a0_3 + vHalf0, vRecip0);
            StoreRing128(ref ring0, y0 & mask0, q0, q1, q2, q3);

            int l1i = y1 - r1;
            Vector128<ushort> l1_0, l1_1, l1_2, l1_3;
            if (l1i >= 0) LoadRing128(ref ring0, l1i & mask0, out l1_0, out l1_1, out l1_2, out l1_3);
            else { l1_0 = s0f0; l1_1 = s0f1; l1_2 = s0f2; l1_3 = s0f3; }
            a1_0 = a1_0 + q0 - l1_0; a1_1 = a1_1 + q1 - l1_1; a1_2 = a1_2 + q2 - l1_2; a1_3 = a1_3 + q3 - l1_3;
        }
        y1++;
        Vector128<ushort> qq0 = MulHighU16Blur(a1_0 + vHalf1, vRecip1);
        Vector128<ushort> qq1 = MulHighU16Blur(a1_1 + vHalf1, vRecip1);
        Vector128<ushort> qq2 = MulHighU16Blur(a1_2 + vHalf1, vRecip1);
        Vector128<ushort> qq3 = MulHighU16Blur(a1_3 + vHalf1, vRecip1);
        StoreRing128(ref ring1, y1 & mask1, qq0, qq1, qq2, qq3);

        int l2i = y2 - r2;
        Vector128<ushort> l2_0, l2_1, l2_2, l2_3;
        if (l2i >= 0) LoadRing128(ref ring1, l2i & mask1, out l2_0, out l2_1, out l2_2, out l2_3);
        else { l2_0 = s1f0; l2_1 = s1f1; l2_2 = s1f2; l2_3 = s1f3; }
        a2_0 = a2_0 + qq0 - l2_0; a2_1 = a2_1 + qq1 - l2_1; a2_2 = a2_2 + qq2 - l2_2; a2_3 = a2_3 + qq3 - l2_3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitAndFlushTile128(
        Vector128<ushort> a2_0, Vector128<ushort> a2_1, Vector128<ushort> a2_2, Vector128<ushort> a2_3,
        Vector128<ushort> vHalf2, Vector128<ushort> vRecip2, Vector128<uint> vAlpha,
        ref uint tile, ref byte dBase, int dstStride, int y2)
    {
        Vector128<uint> pLo = PackBytesSat(MulHighU16Blur(a2_0 + vHalf2, vRecip2), MulHighU16Blur(a2_1 + vHalf2, vRecip2)).AsUInt32() | vAlpha;
        Vector128<uint> pHi = PackBytesSat(MulHighU16Blur(a2_2 + vHalf2, vRecip2), MulHighU16Blur(a2_3 + vHalf2, vRecip2)).AsUInt32() | vAlpha;
        int rowInTile = y2 & 7;
        nuint rOff = (nuint)(rowInTile * 8);
        pLo.StoreUnsafe(ref tile, rOff);
        pHi.StoreUnsafe(ref tile, rOff + 4);
        if (rowInTile == 7)
            TransposeAndStore8x8Vector128(ref tile, ref Unsafe.Add(ref dBase, (y2 - 7) * 4), dstStride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeAndStore8x8Vector128(ref uint tile, ref byte dBase, int dstStride)
    {
        Transpose4x4BlockToDst(ref tile, ref dBase, dstStride);
        Transpose4x4BlockToDst(ref Unsafe.Add(ref tile, 4), ref Unsafe.Add(ref dBase, 4 * dstStride), dstStride);
        Transpose4x4BlockToDst(ref Unsafe.Add(ref tile, 32), ref Unsafe.Add(ref dBase, 16), dstStride);
        Transpose4x4BlockToDst(ref Unsafe.Add(ref tile, 36), ref Unsafe.Add(ref dBase, (4 * dstStride) + 16), dstStride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4BlockToDst(ref uint src, ref byte dst, int dstStride)
    {
        Vector128<uint> r0 = Vector128.LoadUnsafe(ref src, 0);
        Vector128<uint> r1 = Vector128.LoadUnsafe(ref src, 8);
        Vector128<uint> r2 = Vector128.LoadUnsafe(ref src, 16);
        Vector128<uint> r3 = Vector128.LoadUnsafe(ref src, 24);

        if (Sse.IsSupported)
        {
            Vector128<float> t0 = Sse.UnpackLow(r0.AsSingle(), r1.AsSingle());
            Vector128<float> t1 = Sse.UnpackHigh(r0.AsSingle(), r1.AsSingle());
            Vector128<float> t2 = Sse.UnpackLow(r2.AsSingle(), r3.AsSingle());
            Vector128<float> t3 = Sse.UnpackHigh(r2.AsSingle(), r3.AsSingle());
            Sse.MoveLowToHigh(t0, t2).AsByte().StoreUnsafe(ref dst, (nuint)(0 * dstStride));
            Sse.MoveHighToLow(t2, t0).AsByte().StoreUnsafe(ref dst, (nuint)(1 * dstStride));
            Sse.MoveLowToHigh(t1, t3).AsByte().StoreUnsafe(ref dst, (nuint)(2 * dstStride));
            Sse.MoveHighToLow(t3, t1).AsByte().StoreUnsafe(ref dst, (nuint)(3 * dstStride));
            return;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<uint> t0 = AdvSimd.Arm64.ZipLow(r0, r1);
            Vector128<uint> t1 = AdvSimd.Arm64.ZipHigh(r0, r1);
            Vector128<uint> t2 = AdvSimd.Arm64.ZipLow(r2, r3);
            Vector128<uint> t3 = AdvSimd.Arm64.ZipHigh(r2, r3);
            AdvSimd.Arm64.ZipLow(t0.AsUInt64(), t2.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(0 * dstStride));
            AdvSimd.Arm64.ZipHigh(t0.AsUInt64(), t2.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(1 * dstStride));
            AdvSimd.Arm64.ZipLow(t1.AsUInt64(), t3.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(2 * dstStride));
            AdvSimd.Arm64.ZipHigh(t1.AsUInt64(), t3.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(3 * dstStride));
            return;
        }
        Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0)).AsByte().StoreUnsafe(ref dst, (nuint)(0 * dstStride));
        Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1)).AsByte().StoreUnsafe(ref dst, (nuint)(1 * dstStride));
        Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2)).AsByte().StoreUnsafe(ref dst, (nuint)(2 * dstStride));
        Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3)).AsByte().StoreUnsafe(ref dst, (nuint)(3 * dstStride));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8Pixels128(
        ref byte ptr,
        out Vector128<ushort> v0, out Vector128<ushort> v1,
        out Vector128<ushort> v2, out Vector128<ushort> v3)
    {
        Vector128<byte> b0 = Vector128.LoadUnsafe(ref ptr, 0);
        Vector128<byte> b1 = Vector128.LoadUnsafe(ref ptr, 16);
        v0 = WidenBytesLoU16(b0);
        v1 = WidenBytesHiU16(b0);
        v2 = WidenBytesLoU16(b1);
        v3 = WidenBytesHiU16(b1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRing128(
        ref ushort ring, int slot,
        Vector128<ushort> v0, Vector128<ushort> v1,
        Vector128<ushort> v2, Vector128<ushort> v3)
    {
        nuint off = (nuint)(slot * 32);
        v0.StoreUnsafe(ref ring, off);
        v1.StoreUnsafe(ref ring, off + 8);
        v2.StoreUnsafe(ref ring, off + 16);
        v3.StoreUnsafe(ref ring, off + 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadRing128(
        ref ushort ring, int slot,
        out Vector128<ushort> v0, out Vector128<ushort> v1,
        out Vector128<ushort> v2, out Vector128<ushort> v3)
    {
        nuint off = (nuint)(slot * 32);
        v0 = Vector128.LoadUnsafe(ref ring, off);
        v1 = Vector128.LoadUnsafe(ref ring, off + 8);
        v2 = Vector128.LoadUnsafe(ref ring, off + 16);
        v3 = Vector128.LoadUnsafe(ref ring, off + 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushTailRows8(ref uint tile, ref byte dBase, int dstStride, int height)
    {
        int rem = height & 7;
        if (rem == 0) return;
        int colStartByte = (height - rem) * 4;
        for (int c = 0; c < 8; c++)
        {
            ref byte dRow = ref Unsafe.Add(ref dBase, (c * dstStride) + colStartByte);
            for (int r = 0; r < rem; r++)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, r * 4), Unsafe.Add(ref tile, (r * 8) + c));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> WidenBytesLoU16(Vector128<byte> v) =>
        Sse2.IsSupported ? Sse2.UnpackLow(v, Vector128<byte>.Zero).AsUInt16() : Vector128.WidenLower(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> WidenBytesHiU16(Vector128<byte> v) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(v, Vector128<byte>.Zero).AsUInt16() : Vector128.WidenUpper(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MulHighU16Blur(Vector128<ushort> a, Vector128<ushort> b)
    {
        if (Sse2.IsSupported)
            return Sse2.MultiplyHigh(a, b);
        Vector128<uint> lo = (Vector128.WidenLower(a) * Vector128.WidenLower(b)) >>> 16;
        Vector128<uint> hi = (Vector128.WidenUpper(a) * Vector128.WidenUpper(b)) >>> 16;
        return Vector128.Narrow(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackBytesSat(Vector128<ushort> lo, Vector128<ushort> hi)
    {
        if (Sse2.IsSupported)
            return Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
        Vector128<ushort> maxByte = Vector128.Create((ushort)255);
        return Vector128.Narrow(Vector128.Min(lo, maxByte), Vector128.Min(hi, maxByte));
    }
}
