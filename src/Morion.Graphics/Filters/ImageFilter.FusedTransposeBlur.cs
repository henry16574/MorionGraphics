using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private const int MaxFusedTransposeRadius = 24;

    /// <summary>
    /// 區塊轉置融合三階段單趟管線 Box Blur（2-pass 取代 6-pass，100% 安全無 unsafe 區塊）：
    /// Pass 1 沿垂直方向單趟融合 3 次 Box Blur（L1 stackalloc ushort 環形緩衝，零中間 pack/unpack 與 ArrayPool strip 配置）
    /// 並執行暫存器內 16×16 uint 轉置寫入 midT；Pass 2 對 midT 執行完全相同之連續垂直融合核心與轉置直接寫入 dst。
    /// </summary>
    internal static bool TryProcessOpaqueFusedTranspose3PassBoxBlur(
        RgbaImage src, int w, int h,
        int rx0, int rx1, int rx2,
        int ry0, int ry1, int ry2,
        out RgbaImage result)
    {
        result = null!;
        if (!TryProcessFusedTranspose3PassBoxBlur(src.RgbaPixels, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha: true, out byte[] dst))
        {
            return false;
        }
        result = new RgbaImage(w, h, dst, hasNonOpaqueAlpha: false);
        return true;
    }

    internal static bool TryProcessFusedTranspose3PassBoxBlur(
        byte[] srcBytes, int w, int h,
        int rx0, int rx1, int rx2,
        int ry0, int ry1, int ry2,
        bool forceOpaqueAlpha,
        out byte[] dst)
    {
        dst = null!;
        if (!CanRunFusedTranspose3PassBoxBlur(w, h, rx0, rx1, rx2, ry0, ry1, ry2, out bool useAvx512))
        {
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && w >= 16 && h >= 16)
            {
                int totalBytes128 = w * h * 4;
                if (srcBytes.Length >= totalBytes128)
                {
                    byte[] candidate = GC.AllocateUninitializedArray<byte>(totalBytes128);
                    if (TryProcessFusedTranspose3PassBoxBlurVector128(srcBytes, candidate, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha))
                    {
                        dst = candidate;
                        return true;
                    }
                }
            }
            return false;
        }

        int totalBytes = w * h * 4;
        if (srcBytes.Length < totalBytes) return false;
        dst = GC.AllocateUninitializedArray<byte>(totalBytes);
        RunFusedTranspose3PassBoxBlurCore(srcBytes, dst, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha, useAvx512);
        return true;
    }

    internal static bool TryProcessFusedTranspose3PassBoxBlurInto(
        byte[] srcBytes, byte[] dst, int w, int h,
        int rx0, int rx1, int rx2,
        int ry0, int ry1, int ry2,
        bool forceOpaqueAlpha)
    {
        if (!CanRunFusedTranspose3PassBoxBlur(w, h, rx0, rx1, rx2, ry0, ry1, ry2, out bool useAvx512))
        {
            return Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && w >= 16 && h >= 16
                && TryProcessFusedTranspose3PassBoxBlurVector128(srcBytes, dst, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha);
        }

        int totalBytes = w * h * 4;
        if (srcBytes.Length < totalBytes || dst.Length < totalBytes) return false;
        RunFusedTranspose3PassBoxBlurCore(srcBytes, dst, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha, useAvx512);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanRunFusedTranspose3PassBoxBlur(
        int w, int h, int rx0, int rx1, int rx2, int ry0, int ry1, int ry2, out bool useAvx512)
    {
        useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported;
        bool useAvx2 = Avx2.IsSupported;
        if ((!useAvx512 && !useAvx2) || w < 16 || h < 16) return false;
        if (rx0 <= 0 || rx1 <= 0 || rx2 <= 0 || ry0 <= 0 || ry1 <= 0 || ry2 <= 0) return false;
        return rx1 <= MaxFusedTransposeRadius && rx2 <= MaxFusedTransposeRadius &&
               ry1 <= MaxFusedTransposeRadius && ry2 <= MaxFusedTransposeRadius;
    }

    private static void RunFusedTranspose3PassBoxBlurCore(
        byte[] srcBytes, byte[] dst, int w, int h,
        int rx0, int rx1, int rx2,
        int ry0, int ry1, int ry2,
        bool forceOpaqueAlpha, bool useAvx512)
    {
        int midStride = ((h & 63) == 0) ? (h + 16) * 4 : h * 4;
        byte[] midT = ArrayPool<byte>.Shared.Rent(w * midStride);
        try
        {
            // Pass 1: src[w x h] -> midT[h x w] (vertical blur ry0,ry1,ry2 + 16x16 transpose)
            RunFusedTransposePass(srcBytes, w * 4, midT, midStride, w, h, ry0, ry1, ry2, forceOpaqueAlpha: false, useAvx512);
            // Pass 2: midT[h x w] -> dst[w x h] (vertical blur rx0,rx1,rx2 + 16x16 transpose)
            RunFusedTransposePass(midT, midStride, dst, w * 4, h, w, rx0, rx1, rx2, forceOpaqueAlpha, useAvx512);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(midT);
        }
    }

    private static void RunFusedTransposePass(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int width, int height,
        int r0, int r1, int r2, bool forceOpaqueAlpha, bool useAvx512)
    {
        int fullStrips = width >> 4;
        bool hasTail = (width & 15) != 0;
        int maxWorkers = MorionExecutionOptions.EnableIntraImageMultiThreading
            ? MorionExecutionOptions.ResolveHalfCoreWorkerCount()
            : 1;
        int workers = Math.Min(fullStrips, maxWorkers);
        int cap0 = (int)BitOperations.RoundUpToPowerOf2((uint)((2 * r1) + 2));
        int cap1 = (int)BitOperations.RoundUpToPowerOf2((uint)((2 * r2) + 2));
        if (workers <= 1 || width * height < 32768)
        {
            Span<ushort> ring0Span = stackalloc ushort[cap0 * 64];
            Span<ushort> ring1Span = stackalloc ushort[cap1 * 64];
            Span<uint> tileSpan = stackalloc uint[256];
            if (useAvx512)
            {
                for (int s = 0; s < fullStrips; s++)
                    FusedStrip3PassAvx512(src, srcStride, dstT, dstStride, height, s << 4, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail)
                    FusedStrip3PassAvx512(src, srcStride, dstT, dstStride, height, width - 16, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
            else
            {
                for (int s = 0; s < fullStrips; s++)
                    FusedStrip3PassAvx2(src, srcStride, dstT, dstStride, height, s << 4, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail)
                    FusedStrip3PassAvx2(src, srcStride, dstT, dstStride, height, width - 16, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
            return;
        }

        RunFusedTransposePassParallel(src, srcStride, dstT, dstStride, width, height, fullStrips, hasTail, workers, r0, r1, r2, cap0, cap1, forceOpaqueAlpha, useAvx512);
    }

    private static void RunFusedTransposePassParallel(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int width, int height, int fullStrips, bool hasTail, int workers,
        int r0, int r1, int r2, int cap0, int cap1, bool forceOpaqueAlpha, bool useAvx512)
    {
        int baseStrips = fullStrips / workers;
        int extra = fullStrips % workers;
        Parallel.For(0, workers, worker =>
        {
            Span<ushort> ring0Span = stackalloc ushort[cap0 * 64];
            Span<ushort> ring1Span = stackalloc ushort[cap1 * 64];
            Span<uint> tileSpan = stackalloc uint[256];
            int s0 = (worker * baseStrips) + Math.Min(worker, extra);
            int s1 = s0 + baseStrips + (worker < extra ? 1 : 0);
            if (useAvx512)
            {
                for (int s = s0; s < s1; s++)
                    FusedStrip3PassAvx512(src, srcStride, dstT, dstStride, height, s << 4, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail && worker == workers - 1)
                    FusedStrip3PassAvx512(src, srcStride, dstT, dstStride, height, width - 16, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
            else
            {
                for (int s = s0; s < s1; s++)
                    FusedStrip3PassAvx2(src, srcStride, dstT, dstStride, height, s << 4, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
                if (hasTail && worker == workers - 1)
                    FusedStrip3PassAvx2(src, srcStride, dstT, dstStride, height, width - 16, r0, r1, r2, cap0 - 1, cap1 - 1, forceOpaqueAlpha, ring0Span, ring1Span, tileSpan);
            }
        });
    }

    // ──────────────────────── AVX-512 BW 16-pixel Fused 3-Stage + 16×16 Transpose ────────────────────────

    private static void FusedStrip3PassAvx512(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int height, int stripX,
        int r0, int r1, int r2, int mask0, int mask1, bool forceOpaqueAlpha,
        Span<ushort> ring0Span, Span<ushort> ring1Span, Span<uint> tileSpan)
    {
        GetRecip16(r0, out ushort recip0, out ushort half0);
        GetRecip16(r1, out ushort recip1, out ushort half1);
        GetRecip16(r2, out ushort recip2, out ushort half2);

        Vector512<ushort> vRecip0 = Vector512.Create(recip0);
        Vector512<ushort> vHalf0 = Vector512.Create(half0);
        Vector512<ushort> vRecip1 = Vector512.Create(recip1);
        Vector512<ushort> vHalf1 = Vector512.Create(half1);
        Vector512<ushort> vRecip2 = Vector512.Create(recip2);
        Vector512<ushort> vHalf2 = Vector512.Create(half2);
        Vector512<uint> vAlpha = forceOpaqueAlpha ? Vector512.Create(0xFF000000u) : Vector512<uint>.Zero;

        ref ushort ring0 = ref MemoryMarshal.GetReference(ring0Span);
        ref ushort ring1 = ref MemoryMarshal.GetReference(ring1Span);
        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);

        // Stage 0 init at y0 = 0
        Load16Pixels512(ref sCol, out Vector512<ushort> s0SrcFirstLo, out Vector512<ushort> s0SrcFirstHi);
        Load16Pixels512(ref Unsafe.Add(ref sCol, (height - 1) * srcStride), out Vector512<ushort> s0SrcLastLo, out Vector512<ushort> s0SrcLastHi);

        Vector512<ushort> acc0Lo = s0SrcFirstLo * (ushort)(r0 + 1);
        Vector512<ushort> acc0Hi = s0SrcFirstHi * (ushort)(r0 + 1);
        for (int k = 1; k <= r0; k++)
        {
            int ky = k < height ? k : height - 1;
            Load16Pixels512(ref Unsafe.Add(ref sCol, ky * srcStride), out Vector512<ushort> vkLo, out Vector512<ushort> vkHi);
            acc0Lo += vkLo;
            acc0Hi += vkHi;
        }

        // Stage 1 init at y1 = 0 (prime ring0[0..r1])
        int y0 = 0;
        Vector512<ushort> s0FirstLo = Avx512BW.MultiplyHigh(acc0Lo + vHalf0, vRecip0);
        Vector512<ushort> s0FirstHi = Avx512BW.MultiplyHigh(acc0Hi + vHalf0, vRecip0);
        StoreRing512(ref ring0, 0, s0FirstLo, s0FirstHi);

        Vector512<ushort> acc1Lo = s0FirstLo * (ushort)(r1 + 1);
        Vector512<ushort> acc1Hi = s0FirstHi * (ushort)(r1 + 1);
        for (int k = 1; k <= r1; k++)
        {
            if (y0 < height - 1)
            {
                int enterIdx = y0 + r0 + 1;
                Vector512<ushort> eLo, eHi;
                if (enterIdx < height) Load16Pixels512(ref Unsafe.Add(ref sCol, enterIdx * srcStride), out eLo, out eHi);
                else { eLo = s0SrcLastLo; eHi = s0SrcLastHi; }
                int leaveIdx = y0 - r0;
                Vector512<ushort> lLo, lHi;
                if (leaveIdx >= 0) Load16Pixels512(ref Unsafe.Add(ref sCol, leaveIdx * srcStride), out lLo, out lHi);
                else { lLo = s0SrcFirstLo; lHi = s0SrcFirstHi; }
                acc0Lo = acc0Lo + eLo - lLo;
                acc0Hi = acc0Hi + eHi - lHi;
            }
            y0++;
            Vector512<ushort> q0Lo = Avx512BW.MultiplyHigh(acc0Lo + vHalf0, vRecip0);
            Vector512<ushort> q0Hi = Avx512BW.MultiplyHigh(acc0Hi + vHalf0, vRecip0);
            StoreRing512(ref ring0, k & mask0, q0Lo, q0Hi);
            acc1Lo += q0Lo;
            acc1Hi += q0Hi;
        }

        // Stage 2 init at y2 = 0 (prime ring1[0..r2])
        int y1 = 0;
        Vector512<ushort> s1FirstLo = Avx512BW.MultiplyHigh(acc1Lo + vHalf1, vRecip1);
        Vector512<ushort> s1FirstHi = Avx512BW.MultiplyHigh(acc1Hi + vHalf1, vRecip1);
        StoreRing512(ref ring1, 0, s1FirstLo, s1FirstHi);

        Vector512<ushort> acc2Lo = s1FirstLo * (ushort)(r2 + 1);
        Vector512<ushort> acc2Hi = s1FirstHi * (ushort)(r2 + 1);
        for (int k = 1; k <= r2; k++)
        {
            if (y1 < height - 1)
            {
                if (y0 < height - 1)
                {
                    int enterIdx = y0 + r0 + 1;
                    Vector512<ushort> eLo, eHi;
                    if (enterIdx < height) Load16Pixels512(ref Unsafe.Add(ref sCol, enterIdx * srcStride), out eLo, out eHi);
                    else { eLo = s0SrcLastLo; eHi = s0SrcLastHi; }
                    int leaveIdx = y0 - r0;
                    Vector512<ushort> lLo, lHi;
                    if (leaveIdx >= 0) Load16Pixels512(ref Unsafe.Add(ref sCol, leaveIdx * srcStride), out lLo, out lHi);
                    else { lLo = s0SrcFirstLo; lHi = s0SrcFirstHi; }
                    acc0Lo = acc0Lo + eLo - lLo;
                    acc0Hi = acc0Hi + eHi - lHi;
                }
                y0++;
                Vector512<ushort> q0Lo = Avx512BW.MultiplyHigh(acc0Lo + vHalf0, vRecip0);
                Vector512<ushort> q0Hi = Avx512BW.MultiplyHigh(acc0Hi + vHalf0, vRecip0);
                StoreRing512(ref ring0, y0 & mask0, q0Lo, q0Hi);

                int leave1Idx = y1 - r1;
                Vector512<ushort> l1Lo, l1Hi;
                if (leave1Idx >= 0) LoadRing512(ref ring0, leave1Idx & mask0, out l1Lo, out l1Hi);
                else { l1Lo = s0FirstLo; l1Hi = s0FirstHi; }
                acc1Lo = acc1Lo + q0Lo - l1Lo;
                acc1Hi = acc1Hi + q0Hi - l1Hi;
            }
            y1++;
            Vector512<ushort> q1Lo = Avx512BW.MultiplyHigh(acc1Lo + vHalf1, vRecip1);
            Vector512<ushort> q1Hi = Avx512BW.MultiplyHigh(acc1Hi + vHalf1, vRecip1);
            StoreRing512(ref ring1, k & mask1, q1Lo, q1Hi);
            acc2Lo += q1Lo;
            acc2Hi += q1Hi;
        }

        // Branch-free interior range for y2: y2 >= r2, y0 >= r0, y0 + r0 + 1 < height
        int rSum = r1 + r2;
        int interiorStart = Math.Min(height, Math.Max(r2, Math.Max(0, r0 - rSum)));
        int interiorEnd = Math.Min(height - 1, height - r0 - rSum - 2);
        if (interiorEnd < interiorStart) interiorEnd = interiorStart - 1;

        int y2 = 0;
        int proEnd = Math.Min(interiorStart, height);
        for (; y2 < proEnd; y2++)
        {
            EmitAndFlushTile512(acc2Lo, acc2Hi, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);
            if (y2 == height - 1) { y2++; break; }
            AdvanceClamped512(
                ref sCol, srcStride, height, r0, r1, r2, mask0, mask1, ref ring0, ref ring1,
                s0SrcFirstLo, s0SrcFirstHi, s0SrcLastLo, s0SrcLastHi,
                s0FirstLo, s0FirstHi, s1FirstLo, s1FirstHi,
                vHalf0, vRecip0, vHalf1, vRecip1,
                ref y0, ref y1, y2, ref acc0Lo, ref acc0Hi, ref acc1Lo, ref acc1Hi, ref acc2Lo, ref acc2Hi);
        }

        for (; y2 <= interiorEnd; y2++)
        {
            EmitAndFlushTile512(acc2Lo, acc2Hi, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);

            Load16Pixels512(ref Unsafe.Add(ref sCol, (y0 + r0 + 1) * srcStride), out Vector512<ushort> eLo, out Vector512<ushort> eHi);
            Load16Pixels512(ref Unsafe.Add(ref sCol, (y0 - r0) * srcStride), out Vector512<ushort> lLo, out Vector512<ushort> lHi);
            acc0Lo = acc0Lo + eLo - lLo;
            acc0Hi = acc0Hi + eHi - lHi;
            y0++;

            Vector512<ushort> q0Lo = Avx512BW.MultiplyHigh(acc0Lo + vHalf0, vRecip0);
            Vector512<ushort> q0Hi = Avx512BW.MultiplyHigh(acc0Hi + vHalf0, vRecip0);
            StoreRing512(ref ring0, y0 & mask0, q0Lo, q0Hi);

            LoadRing512(ref ring0, (y1 - r1) & mask0, out Vector512<ushort> l1Lo, out Vector512<ushort> l1Hi);
            acc1Lo = acc1Lo + q0Lo - l1Lo;
            acc1Hi = acc1Hi + q0Hi - l1Hi;
            y1++;

            Vector512<ushort> q1Lo = Avx512BW.MultiplyHigh(acc1Lo + vHalf1, vRecip1);
            Vector512<ushort> q1Hi = Avx512BW.MultiplyHigh(acc1Hi + vHalf1, vRecip1);
            StoreRing512(ref ring1, y1 & mask1, q1Lo, q1Hi);

            LoadRing512(ref ring1, (y2 - r2) & mask1, out Vector512<ushort> l2Lo, out Vector512<ushort> l2Hi);
            acc2Lo = acc2Lo + q1Lo - l2Lo;
            acc2Hi = acc2Hi + q1Hi - l2Hi;
        }

        for (; y2 < height; y2++)
        {
            EmitAndFlushTile512(acc2Lo, acc2Hi, vHalf2, vRecip2, vAlpha, ref tile, ref dBase, dstStride, y2);
            if (y2 == height - 1) break;
            AdvanceClamped512(
                ref sCol, srcStride, height, r0, r1, r2, mask0, mask1, ref ring0, ref ring1,
                s0SrcFirstLo, s0SrcFirstHi, s0SrcLastLo, s0SrcLastHi,
                s0FirstLo, s0FirstHi, s1FirstLo, s1FirstHi,
                vHalf0, vRecip0, vHalf1, vRecip1,
                ref y0, ref y1, y2, ref acc0Lo, ref acc0Hi, ref acc1Lo, ref acc1Hi, ref acc2Lo, ref acc2Hi);
        }

        FlushTailRows(ref tile, ref dBase, dstStride, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceClamped512(
        ref byte sCol, int srcStride, int height, int r0, int r1, int r2,
        int mask0, int mask1, ref ushort ring0, ref ushort ring1,
        Vector512<ushort> s0SrcFirstLo, Vector512<ushort> s0SrcFirstHi,
        Vector512<ushort> s0SrcLastLo, Vector512<ushort> s0SrcLastHi,
        Vector512<ushort> s0FirstLo, Vector512<ushort> s0FirstHi,
        Vector512<ushort> s1FirstLo, Vector512<ushort> s1FirstHi,
        Vector512<ushort> vHalf0, Vector512<ushort> vRecip0,
        Vector512<ushort> vHalf1, Vector512<ushort> vRecip1,
        ref int y0, ref int y1, int y2,
        ref Vector512<ushort> acc0Lo, ref Vector512<ushort> acc0Hi,
        ref Vector512<ushort> acc1Lo, ref Vector512<ushort> acc1Hi,
        ref Vector512<ushort> acc2Lo, ref Vector512<ushort> acc2Hi)
    {
        if (y1 < height - 1)
        {
            if (y0 < height - 1)
            {
                int enterIdx = y0 + r0 + 1;
                Vector512<ushort> eLo, eHi;
                if (enterIdx < height) Load16Pixels512(ref Unsafe.Add(ref sCol, enterIdx * srcStride), out eLo, out eHi);
                else { eLo = s0SrcLastLo; eHi = s0SrcLastHi; }
                int leaveIdx = y0 - r0;
                Vector512<ushort> lLo, lHi;
                if (leaveIdx >= 0) Load16Pixels512(ref Unsafe.Add(ref sCol, leaveIdx * srcStride), out lLo, out lHi);
                else { lLo = s0SrcFirstLo; lHi = s0SrcFirstHi; }
                acc0Lo = acc0Lo + eLo - lLo;
                acc0Hi = acc0Hi + eHi - lHi;
            }
            y0++;
            Vector512<ushort> q0Lo = Avx512BW.MultiplyHigh(acc0Lo + vHalf0, vRecip0);
            Vector512<ushort> q0Hi = Avx512BW.MultiplyHigh(acc0Hi + vHalf0, vRecip0);
            StoreRing512(ref ring0, y0 & mask0, q0Lo, q0Hi);

            int leave1Idx = y1 - r1;
            Vector512<ushort> l1Lo, l1Hi;
            if (leave1Idx >= 0) LoadRing512(ref ring0, leave1Idx & mask0, out l1Lo, out l1Hi);
            else { l1Lo = s0FirstLo; l1Hi = s0FirstHi; }
            acc1Lo = acc1Lo + q0Lo - l1Lo;
            acc1Hi = acc1Hi + q0Hi - l1Hi;
        }
        y1++;
        Vector512<ushort> q1Lo = Avx512BW.MultiplyHigh(acc1Lo + vHalf1, vRecip1);
        Vector512<ushort> q1Hi = Avx512BW.MultiplyHigh(acc1Hi + vHalf1, vRecip1);
        StoreRing512(ref ring1, y1 & mask1, q1Lo, q1Hi);

        int leave2Idx = y2 - r2;
        Vector512<ushort> l2Lo, l2Hi;
        if (leave2Idx >= 0) LoadRing512(ref ring1, leave2Idx & mask1, out l2Lo, out l2Hi);
        else { l2Lo = s1FirstLo; l2Hi = s1FirstHi; }
        acc2Lo = acc2Lo + q1Lo - l2Lo;
        acc2Hi = acc2Hi + q1Hi - l2Hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitAndFlushTile512(
        Vector512<ushort> acc2Lo, Vector512<ushort> acc2Hi,
        Vector512<ushort> vHalf2, Vector512<ushort> vRecip2, Vector512<uint> vAlpha,
        ref uint tile, ref byte dBase, int dstStride, int y2)
    {
        Vector512<ushort> q2Lo = Avx512BW.MultiplyHigh(acc2Lo + vHalf2, vRecip2);
        Vector512<ushort> q2Hi = Avx512BW.MultiplyHigh(acc2Hi + vHalf2, vRecip2);
        Vector512<uint> packed = Vector512.Create(
            Avx512BW.ConvertToVector256Byte(q2Lo),
            Avx512BW.ConvertToVector256Byte(q2Hi)).AsUInt32() | vAlpha;
        int rowInTile = y2 & 15;
        packed.StoreUnsafe(ref tile, (nuint)(rowInTile * 16));
        if (rowInTile == 15)
        {
            TransposeAndStore16x16Avx512(ref tile, ref Unsafe.Add(ref dBase, (y2 - 15) * 4), dstStride);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load16Pixels512(ref byte ptr, out Vector512<ushort> lo, out Vector512<ushort> hi)
    {
        lo = Avx512BW.ConvertToVector512UInt16(Vector256.LoadUnsafe(ref ptr, 0));
        hi = Avx512BW.ConvertToVector512UInt16(Vector256.LoadUnsafe(ref ptr, 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRing512(ref ushort ring, int slot, Vector512<ushort> lo, Vector512<ushort> hi)
    {
        nuint off = (nuint)(slot * 64);
        lo.StoreUnsafe(ref ring, off);
        hi.StoreUnsafe(ref ring, off + 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadRing512(ref ushort ring, int slot, out Vector512<ushort> lo, out Vector512<ushort> hi)
    {
        nuint off = (nuint)(slot * 64);
        lo = Vector512.LoadUnsafe(ref ring, off);
        hi = Vector512.LoadUnsafe(ref ring, off + 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeAndStore16x16Avx512(ref uint tile, ref byte dBase, int dstStride)
    {
        Vector512<uint> r0 = Vector512.LoadUnsafe(ref tile, 0);
        Vector512<uint> r1 = Vector512.LoadUnsafe(ref tile, 16);
        Vector512<uint> r2 = Vector512.LoadUnsafe(ref tile, 32);
        Vector512<uint> r3 = Vector512.LoadUnsafe(ref tile, 48);
        Vector512<uint> r4 = Vector512.LoadUnsafe(ref tile, 64);
        Vector512<uint> r5 = Vector512.LoadUnsafe(ref tile, 80);
        Vector512<uint> r6 = Vector512.LoadUnsafe(ref tile, 96);
        Vector512<uint> r7 = Vector512.LoadUnsafe(ref tile, 112);
        Vector512<uint> r8 = Vector512.LoadUnsafe(ref tile, 128);
        Vector512<uint> r9 = Vector512.LoadUnsafe(ref tile, 144);
        Vector512<uint> r10 = Vector512.LoadUnsafe(ref tile, 160);
        Vector512<uint> r11 = Vector512.LoadUnsafe(ref tile, 176);
        Vector512<uint> r12 = Vector512.LoadUnsafe(ref tile, 192);
        Vector512<uint> r13 = Vector512.LoadUnsafe(ref tile, 208);
        Vector512<uint> r14 = Vector512.LoadUnsafe(ref tile, 224);
        Vector512<uint> r15 = Vector512.LoadUnsafe(ref tile, 240);

        Vector512<uint> a0 = Avx512F.UnpackLow(r0, r1);
        Vector512<uint> a1 = Avx512F.UnpackHigh(r0, r1);
        Vector512<uint> a2 = Avx512F.UnpackLow(r2, r3);
        Vector512<uint> a3 = Avx512F.UnpackHigh(r2, r3);
        Vector512<uint> a4 = Avx512F.UnpackLow(r4, r5);
        Vector512<uint> a5 = Avx512F.UnpackHigh(r4, r5);
        Vector512<uint> a6 = Avx512F.UnpackLow(r6, r7);
        Vector512<uint> a7 = Avx512F.UnpackHigh(r6, r7);
        Vector512<uint> a8 = Avx512F.UnpackLow(r8, r9);
        Vector512<uint> a9 = Avx512F.UnpackHigh(r8, r9);
        Vector512<uint> a10 = Avx512F.UnpackLow(r10, r11);
        Vector512<uint> a11 = Avx512F.UnpackHigh(r10, r11);
        Vector512<uint> a12 = Avx512F.UnpackLow(r12, r13);
        Vector512<uint> a13 = Avx512F.UnpackHigh(r12, r13);
        Vector512<uint> a14 = Avx512F.UnpackLow(r14, r15);
        Vector512<uint> a15 = Avx512F.UnpackHigh(r14, r15);

        Vector512<uint> b0 = Avx512F.UnpackLow(a0.AsUInt64(), a2.AsUInt64()).AsUInt32();
        Vector512<uint> b1 = Avx512F.UnpackHigh(a0.AsUInt64(), a2.AsUInt64()).AsUInt32();
        Vector512<uint> b2 = Avx512F.UnpackLow(a1.AsUInt64(), a3.AsUInt64()).AsUInt32();
        Vector512<uint> b3 = Avx512F.UnpackHigh(a1.AsUInt64(), a3.AsUInt64()).AsUInt32();
        Vector512<uint> b4 = Avx512F.UnpackLow(a4.AsUInt64(), a6.AsUInt64()).AsUInt32();
        Vector512<uint> b5 = Avx512F.UnpackHigh(a4.AsUInt64(), a6.AsUInt64()).AsUInt32();
        Vector512<uint> b6 = Avx512F.UnpackLow(a5.AsUInt64(), a7.AsUInt64()).AsUInt32();
        Vector512<uint> b7 = Avx512F.UnpackHigh(a5.AsUInt64(), a7.AsUInt64()).AsUInt32();
        Vector512<uint> b8 = Avx512F.UnpackLow(a8.AsUInt64(), a10.AsUInt64()).AsUInt32();
        Vector512<uint> b9 = Avx512F.UnpackHigh(a8.AsUInt64(), a10.AsUInt64()).AsUInt32();
        Vector512<uint> b10 = Avx512F.UnpackLow(a9.AsUInt64(), a11.AsUInt64()).AsUInt32();
        Vector512<uint> b11 = Avx512F.UnpackHigh(a9.AsUInt64(), a11.AsUInt64()).AsUInt32();
        Vector512<uint> b12 = Avx512F.UnpackLow(a12.AsUInt64(), a14.AsUInt64()).AsUInt32();
        Vector512<uint> b13 = Avx512F.UnpackHigh(a12.AsUInt64(), a14.AsUInt64()).AsUInt32();
        Vector512<uint> b14 = Avx512F.UnpackLow(a13.AsUInt64(), a15.AsUInt64()).AsUInt32();
        Vector512<uint> b15 = Avx512F.UnpackHigh(a13.AsUInt64(), a15.AsUInt64()).AsUInt32();

        Vector512<uint> c0 = Avx512F.Shuffle4x128(b0, b4, 0x88);
        Vector512<uint> c1 = Avx512F.Shuffle4x128(b1, b5, 0x88);
        Vector512<uint> c2 = Avx512F.Shuffle4x128(b2, b6, 0x88);
        Vector512<uint> c3 = Avx512F.Shuffle4x128(b3, b7, 0x88);
        Vector512<uint> c4 = Avx512F.Shuffle4x128(b0, b4, 0xDD);
        Vector512<uint> c5 = Avx512F.Shuffle4x128(b1, b5, 0xDD);
        Vector512<uint> c6 = Avx512F.Shuffle4x128(b2, b6, 0xDD);
        Vector512<uint> c7 = Avx512F.Shuffle4x128(b3, b7, 0xDD);
        Vector512<uint> c8 = Avx512F.Shuffle4x128(b8, b12, 0x88);
        Vector512<uint> c9 = Avx512F.Shuffle4x128(b9, b13, 0x88);
        Vector512<uint> c10 = Avx512F.Shuffle4x128(b10, b14, 0x88);
        Vector512<uint> c11 = Avx512F.Shuffle4x128(b11, b15, 0x88);
        Vector512<uint> c12 = Avx512F.Shuffle4x128(b8, b12, 0xDD);
        Vector512<uint> c13 = Avx512F.Shuffle4x128(b9, b13, 0xDD);
        Vector512<uint> c14 = Avx512F.Shuffle4x128(b10, b14, 0xDD);
        Vector512<uint> c15 = Avx512F.Shuffle4x128(b11, b15, 0xDD);

        Avx512F.Shuffle4x128(c0, c8, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(0 * dstStride));
        Avx512F.Shuffle4x128(c1, c9, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(1 * dstStride));
        Avx512F.Shuffle4x128(c2, c10, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(2 * dstStride));
        Avx512F.Shuffle4x128(c3, c11, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(3 * dstStride));
        Avx512F.Shuffle4x128(c4, c12, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(4 * dstStride));
        Avx512F.Shuffle4x128(c5, c13, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(5 * dstStride));
        Avx512F.Shuffle4x128(c6, c14, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(6 * dstStride));
        Avx512F.Shuffle4x128(c7, c15, 0x88).AsByte().StoreUnsafe(ref dBase, (nuint)(7 * dstStride));
        Avx512F.Shuffle4x128(c0, c8, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(8 * dstStride));
        Avx512F.Shuffle4x128(c1, c9, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(9 * dstStride));
        Avx512F.Shuffle4x128(c2, c10, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(10 * dstStride));
        Avx512F.Shuffle4x128(c3, c11, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(11 * dstStride));
        Avx512F.Shuffle4x128(c4, c12, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(12 * dstStride));
        Avx512F.Shuffle4x128(c5, c13, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(13 * dstStride));
        Avx512F.Shuffle4x128(c6, c14, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(14 * dstStride));
        Avx512F.Shuffle4x128(c7, c15, 0xDD).AsByte().StoreUnsafe(ref dBase, (nuint)(15 * dstStride));
    }

    // ──────────────────────── AVX2 Fallback 16-pixel Fused 3-Stage + 16×16 Transpose ────────────────────────

    private static void FusedStrip3PassAvx2(
        byte[] src, int srcStride, byte[] dstT, int dstStride, int height, int stripX,
        int r0, int r1, int r2, int mask0, int mask1, bool forceOpaqueAlpha,
        Span<ushort> ring0Span, Span<ushort> ring1Span, Span<uint> tileSpan)
    {
        GetRecip16(r0, out ushort recip0, out ushort half0);
        GetRecip16(r1, out ushort recip1, out ushort half1);
        GetRecip16(r2, out ushort recip2, out ushort half2);

        Vector256<ushort> vRecip0 = Vector256.Create(recip0);
        Vector256<ushort> vHalf0 = Vector256.Create(half0);
        Vector256<ushort> vRecip1 = Vector256.Create(recip1);
        Vector256<ushort> vHalf1 = Vector256.Create(half1);
        Vector256<ushort> vRecip2 = Vector256.Create(recip2);
        Vector256<ushort> vHalf2 = Vector256.Create(half2);
        Vector256<uint> vAlpha = forceOpaqueAlpha ? Vector256.Create(0xFF000000u) : Vector256<uint>.Zero;

        ref ushort ring0 = ref MemoryMarshal.GetReference(ring0Span);
        ref ushort ring1 = ref MemoryMarshal.GetReference(ring1Span);
        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);

        Load16Pixels256(ref sCol, out Vector256<ushort> sf0, out Vector256<ushort> sf1, out Vector256<ushort> sf2, out Vector256<ushort> sf3);
        Load16Pixels256(ref Unsafe.Add(ref sCol, (height - 1) * srcStride), out Vector256<ushort> sl0, out Vector256<ushort> sl1, out Vector256<ushort> sl2, out Vector256<ushort> sl3);

        ushort f0 = (ushort)(r0 + 1);
        Vector256<ushort> a0_0 = sf0 * f0, a0_1 = sf1 * f0, a0_2 = sf2 * f0, a0_3 = sf3 * f0;
        for (int k = 1; k <= r0; k++)
        {
            int ky = k < height ? k : height - 1;
            Load16Pixels256(ref Unsafe.Add(ref sCol, ky * srcStride), out Vector256<ushort> v0, out Vector256<ushort> v1, out Vector256<ushort> v2, out Vector256<ushort> v3);
            a0_0 += v0; a0_1 += v1; a0_2 += v2; a0_3 += v3;
        }

        int y0 = 0;
        Vector256<ushort> s0f0 = Avx2.MultiplyHigh(a0_0 + vHalf0, vRecip0);
        Vector256<ushort> s0f1 = Avx2.MultiplyHigh(a0_1 + vHalf0, vRecip0);
        Vector256<ushort> s0f2 = Avx2.MultiplyHigh(a0_2 + vHalf0, vRecip0);
        Vector256<ushort> s0f3 = Avx2.MultiplyHigh(a0_3 + vHalf0, vRecip0);
        StoreRing256(ref ring0, 0, s0f0, s0f1, s0f2, s0f3);

        ushort f1 = (ushort)(r1 + 1);
        Vector256<ushort> a1_0 = s0f0 * f1, a1_1 = s0f1 * f1, a1_2 = s0f2 * f1, a1_3 = s0f3 * f1;
        for (int k = 1; k <= r1; k++)
        {
            if (y0 < height - 1)
            {
                int ei = y0 + r0 + 1, li = y0 - r0;
                Vector256<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                if (ei < height) Load16Pixels256(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                if (li >= 0) Load16Pixels256(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
            }
            y0++;
            Vector256<ushort> q0 = Avx2.MultiplyHigh(a0_0 + vHalf0, vRecip0);
            Vector256<ushort> q1 = Avx2.MultiplyHigh(a0_1 + vHalf0, vRecip0);
            Vector256<ushort> q2 = Avx2.MultiplyHigh(a0_2 + vHalf0, vRecip0);
            Vector256<ushort> q3 = Avx2.MultiplyHigh(a0_3 + vHalf0, vRecip0);
            StoreRing256(ref ring0, k & mask0, q0, q1, q2, q3);
            a1_0 += q0; a1_1 += q1; a1_2 += q2; a1_3 += q3;
        }

        int y1 = 0;
        Vector256<ushort> s1f0 = Avx2.MultiplyHigh(a1_0 + vHalf1, vRecip1);
        Vector256<ushort> s1f1 = Avx2.MultiplyHigh(a1_1 + vHalf1, vRecip1);
        Vector256<ushort> s1f2 = Avx2.MultiplyHigh(a1_2 + vHalf1, vRecip1);
        Vector256<ushort> s1f3 = Avx2.MultiplyHigh(a1_3 + vHalf1, vRecip1);
        StoreRing256(ref ring1, 0, s1f0, s1f1, s1f2, s1f3);

        ushort f2 = (ushort)(r2 + 1);
        Vector256<ushort> a2_0 = s1f0 * f2, a2_1 = s1f1 * f2, a2_2 = s1f2 * f2, a2_3 = s1f3 * f2;
        for (int k = 1; k <= r2; k++)
        {
            if (y1 < height - 1)
            {
                if (y0 < height - 1)
                {
                    int ei = y0 + r0 + 1, li = y0 - r0;
                    Vector256<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                    if (ei < height) Load16Pixels256(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                    else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                    if (li >= 0) Load16Pixels256(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                    else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                    a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
                }
                y0++;
                Vector256<ushort> q0 = Avx2.MultiplyHigh(a0_0 + vHalf0, vRecip0);
                Vector256<ushort> q1 = Avx2.MultiplyHigh(a0_1 + vHalf0, vRecip0);
                Vector256<ushort> q2 = Avx2.MultiplyHigh(a0_2 + vHalf0, vRecip0);
                Vector256<ushort> q3 = Avx2.MultiplyHigh(a0_3 + vHalf0, vRecip0);
                StoreRing256(ref ring0, y0 & mask0, q0, q1, q2, q3);

                int l1i = y1 - r1;
                Vector256<ushort> l1_0, l1_1, l1_2, l1_3;
                if (l1i >= 0) LoadRing256(ref ring0, l1i & mask0, out l1_0, out l1_1, out l1_2, out l1_3);
                else { l1_0 = s0f0; l1_1 = s0f1; l1_2 = s0f2; l1_3 = s0f3; }
                a1_0 = a1_0 + q0 - l1_0; a1_1 = a1_1 + q1 - l1_1; a1_2 = a1_2 + q2 - l1_2; a1_3 = a1_3 + q3 - l1_3;
            }
            y1++;
            Vector256<ushort> qq0 = Avx2.MultiplyHigh(a1_0 + vHalf1, vRecip1);
            Vector256<ushort> qq1 = Avx2.MultiplyHigh(a1_1 + vHalf1, vRecip1);
            Vector256<ushort> qq2 = Avx2.MultiplyHigh(a1_2 + vHalf1, vRecip1);
            Vector256<ushort> qq3 = Avx2.MultiplyHigh(a1_3 + vHalf1, vRecip1);
            StoreRing256(ref ring1, k & mask1, qq0, qq1, qq2, qq3);
            a2_0 += qq0; a2_1 += qq1; a2_2 += qq2; a2_3 += qq3;
        }

        for (int y2 = 0; y2 < height; y2++)
        {
            Vector256<ushort> o0 = Avx2.MultiplyHigh(a2_0 + vHalf2, vRecip2);
            Vector256<ushort> o1 = Avx2.MultiplyHigh(a2_1 + vHalf2, vRecip2);
            Vector256<ushort> o2 = Avx2.MultiplyHigh(a2_2 + vHalf2, vRecip2);
            Vector256<ushort> o3 = Avx2.MultiplyHigh(a2_3 + vHalf2, vRecip2);
            Vector128<byte> loB = Sse2.PackUnsignedSaturate(o0.GetLower().AsInt16(), o0.GetUpper().AsInt16());
            Vector128<byte> mlB = Sse2.PackUnsignedSaturate(o1.GetLower().AsInt16(), o1.GetUpper().AsInt16());
            Vector128<byte> mhB = Sse2.PackUnsignedSaturate(o2.GetLower().AsInt16(), o2.GetUpper().AsInt16());
            Vector128<byte> hiB = Sse2.PackUnsignedSaturate(o3.GetLower().AsInt16(), o3.GetUpper().AsInt16());
            nuint rOff = (nuint)((y2 & 15) * 16);
            (Vector256.Create(loB, mlB).AsUInt32() | vAlpha).StoreUnsafe(ref tile, rOff);
            (Vector256.Create(mhB, hiB).AsUInt32() | vAlpha).StoreUnsafe(ref tile, rOff + 8);
            if ((y2 & 15) == 15)
            {
                TransposeAndStore16x16Avx2(ref tile, ref Unsafe.Add(ref dBase, (y2 - 15) * 4), dstStride);
            }

            if (y2 == height - 1) break;
            if (y1 < height - 1)
            {
                if (y0 < height - 1)
                {
                    int ei = y0 + r0 + 1, li = y0 - r0;
                    Vector256<ushort> e0, e1, e2, e3, l0, l1, l2, l3;
                    if (ei < height) Load16Pixels256(ref Unsafe.Add(ref sCol, ei * srcStride), out e0, out e1, out e2, out e3);
                    else { e0 = sl0; e1 = sl1; e2 = sl2; e3 = sl3; }
                    if (li >= 0) Load16Pixels256(ref Unsafe.Add(ref sCol, li * srcStride), out l0, out l1, out l2, out l3);
                    else { l0 = sf0; l1 = sf1; l2 = sf2; l3 = sf3; }
                    a0_0 = a0_0 + e0 - l0; a0_1 = a0_1 + e1 - l1; a0_2 = a0_2 + e2 - l2; a0_3 = a0_3 + e3 - l3;
                }
                y0++;
                Vector256<ushort> q0 = Avx2.MultiplyHigh(a0_0 + vHalf0, vRecip0);
                Vector256<ushort> q1 = Avx2.MultiplyHigh(a0_1 + vHalf0, vRecip0);
                Vector256<ushort> q2 = Avx2.MultiplyHigh(a0_2 + vHalf0, vRecip0);
                Vector256<ushort> q3 = Avx2.MultiplyHigh(a0_3 + vHalf0, vRecip0);
                StoreRing256(ref ring0, y0 & mask0, q0, q1, q2, q3);

                int l1i = y1 - r1;
                Vector256<ushort> l1_0, l1_1, l1_2, l1_3;
                if (l1i >= 0) LoadRing256(ref ring0, l1i & mask0, out l1_0, out l1_1, out l1_2, out l1_3);
                else { l1_0 = s0f0; l1_1 = s0f1; l1_2 = s0f2; l1_3 = s0f3; }
                a1_0 = a1_0 + q0 - l1_0; a1_1 = a1_1 + q1 - l1_1; a1_2 = a1_2 + q2 - l1_2; a1_3 = a1_3 + q3 - l1_3;
            }
            y1++;
            Vector256<ushort> qq0 = Avx2.MultiplyHigh(a1_0 + vHalf1, vRecip1);
            Vector256<ushort> qq1 = Avx2.MultiplyHigh(a1_1 + vHalf1, vRecip1);
            Vector256<ushort> qq2 = Avx2.MultiplyHigh(a1_2 + vHalf1, vRecip1);
            Vector256<ushort> qq3 = Avx2.MultiplyHigh(a1_3 + vHalf1, vRecip1);
            StoreRing256(ref ring1, y1 & mask1, qq0, qq1, qq2, qq3);

            int l2i = y2 - r2;
            Vector256<ushort> l2_0, l2_1, l2_2, l2_3;
            if (l2i >= 0) LoadRing256(ref ring1, l2i & mask1, out l2_0, out l2_1, out l2_2, out l2_3);
            else { l2_0 = s1f0; l2_1 = s1f1; l2_2 = s1f2; l2_3 = s1f3; }
            a2_0 = a2_0 + qq0 - l2_0; a2_1 = a2_1 + qq1 - l2_1; a2_2 = a2_2 + qq2 - l2_2; a2_3 = a2_3 + qq3 - l2_3;
        }

        FlushTailRows(ref tile, ref dBase, dstStride, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load16Pixels256(
        ref byte ptr,
        out Vector256<ushort> v0, out Vector256<ushort> v1,
        out Vector256<ushort> v2, out Vector256<ushort> v3)
    {
        v0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref ptr, 0)).AsUInt16();
        v1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref ptr, 16)).AsUInt16();
        v2 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref ptr, 32)).AsUInt16();
        v3 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref ptr, 48)).AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRing256(
        ref ushort ring, int slot,
        Vector256<ushort> v0, Vector256<ushort> v1,
        Vector256<ushort> v2, Vector256<ushort> v3)
    {
        nuint off = (nuint)(slot * 64);
        v0.StoreUnsafe(ref ring, off);
        v1.StoreUnsafe(ref ring, off + 16);
        v2.StoreUnsafe(ref ring, off + 32);
        v3.StoreUnsafe(ref ring, off + 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadRing256(
        ref ushort ring, int slot,
        out Vector256<ushort> v0, out Vector256<ushort> v1,
        out Vector256<ushort> v2, out Vector256<ushort> v3)
    {
        nuint off = (nuint)(slot * 64);
        v0 = Vector256.LoadUnsafe(ref ring, off);
        v1 = Vector256.LoadUnsafe(ref ring, off + 16);
        v2 = Vector256.LoadUnsafe(ref ring, off + 32);
        v3 = Vector256.LoadUnsafe(ref ring, off + 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeAndStore16x16Avx2(ref uint tile, ref byte dBase, int dstStride)
    {
        Transpose8x8ToDst(ref tile, ref dBase, dstStride);
        Transpose8x8ToDst(ref Unsafe.Add(ref tile, 8), ref Unsafe.Add(ref dBase, 8 * dstStride), dstStride);
        Transpose8x8ToDst(ref Unsafe.Add(ref tile, 128), ref Unsafe.Add(ref dBase, 32), dstStride);
        Transpose8x8ToDst(ref Unsafe.Add(ref tile, 136), ref Unsafe.Add(ref dBase, (8 * dstStride) + 32), dstStride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8ToDst(ref uint src8, ref byte dst8, int dstStride)
    {
        Vector256<uint> r0 = Vector256.LoadUnsafe(ref src8, 0);
        Vector256<uint> r1 = Vector256.LoadUnsafe(ref src8, 16);
        Vector256<uint> r2 = Vector256.LoadUnsafe(ref src8, 32);
        Vector256<uint> r3 = Vector256.LoadUnsafe(ref src8, 48);
        Vector256<uint> r4 = Vector256.LoadUnsafe(ref src8, 64);
        Vector256<uint> r5 = Vector256.LoadUnsafe(ref src8, 80);
        Vector256<uint> r6 = Vector256.LoadUnsafe(ref src8, 96);
        Vector256<uint> r7 = Vector256.LoadUnsafe(ref src8, 112);

        Vector256<uint> t0 = Avx2.UnpackLow(r0, r1);
        Vector256<uint> t1 = Avx2.UnpackHigh(r0, r1);
        Vector256<uint> t2 = Avx2.UnpackLow(r2, r3);
        Vector256<uint> t3 = Avx2.UnpackHigh(r2, r3);
        Vector256<uint> t4 = Avx2.UnpackLow(r4, r5);
        Vector256<uint> t5 = Avx2.UnpackHigh(r4, r5);
        Vector256<uint> t6 = Avx2.UnpackLow(r6, r7);
        Vector256<uint> t7 = Avx2.UnpackHigh(r6, r7);

        Vector256<uint> u0 = Avx2.Shuffle(t0.AsSingle(), t2.AsSingle(), 0x44).AsUInt32();
        Vector256<uint> u1 = Avx2.Shuffle(t0.AsSingle(), t2.AsSingle(), 0xEE).AsUInt32();
        Vector256<uint> u2 = Avx2.Shuffle(t1.AsSingle(), t3.AsSingle(), 0x44).AsUInt32();
        Vector256<uint> u3 = Avx2.Shuffle(t1.AsSingle(), t3.AsSingle(), 0xEE).AsUInt32();
        Vector256<uint> u4 = Avx2.Shuffle(t4.AsSingle(), t6.AsSingle(), 0x44).AsUInt32();
        Vector256<uint> u5 = Avx2.Shuffle(t4.AsSingle(), t6.AsSingle(), 0xEE).AsUInt32();
        Vector256<uint> u6 = Avx2.Shuffle(t5.AsSingle(), t7.AsSingle(), 0x44).AsUInt32();
        Vector256<uint> u7 = Avx2.Shuffle(t5.AsSingle(), t7.AsSingle(), 0xEE).AsUInt32();

        Avx2.Permute2x128(u0, u4, 0x20).AsByte().StoreUnsafe(ref dst8, (nuint)(0 * dstStride));
        Avx2.Permute2x128(u1, u5, 0x20).AsByte().StoreUnsafe(ref dst8, (nuint)(1 * dstStride));
        Avx2.Permute2x128(u2, u6, 0x20).AsByte().StoreUnsafe(ref dst8, (nuint)(2 * dstStride));
        Avx2.Permute2x128(u3, u7, 0x20).AsByte().StoreUnsafe(ref dst8, (nuint)(3 * dstStride));
        Avx2.Permute2x128(u0, u4, 0x31).AsByte().StoreUnsafe(ref dst8, (nuint)(4 * dstStride));
        Avx2.Permute2x128(u1, u5, 0x31).AsByte().StoreUnsafe(ref dst8, (nuint)(5 * dstStride));
        Avx2.Permute2x128(u2, u6, 0x31).AsByte().StoreUnsafe(ref dst8, (nuint)(6 * dstStride));
        Avx2.Permute2x128(u3, u7, 0x31).AsByte().StoreUnsafe(ref dst8, (nuint)(7 * dstStride));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushTailRows(ref uint tile, ref byte dBase, int dstStride, int height)
    {
        int rem = height & 15;
        if (rem == 0) return;
        int colStartByte = (height - rem) * 4;
        for (int c = 0; c < 16; c++)
        {
            ref byte dRow = ref Unsafe.Add(ref dBase, (c * dstStride) + colStartByte);
            for (int r = 0; r < rem; r++)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, r * 4), Unsafe.Add(ref tile, (r * 16) + c));
            }
        }
    }
}
