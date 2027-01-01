using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>
/// 純安全託管（零 <c>unsafe</c>）之 H.264 熱路徑 SIMD 算子：
/// 依 <c>Avx2</c> → <c>Sse2</c> → 可攜式 <c>Vector128&lt;T&gt;</c> → <c>Scalar</c> 階梯分派，
/// 所有路徑與 <c>Scalar</c> 基準保持位元級完全一致。
/// </summary>
internal static class AvcSimdKernels
{
    /// <summary>
    /// 計算 16×16 區塊之 SAD（<paramref name="pred"/> 為連續 256 位元組預測緩衝）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ComputeSad16x16(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (Sse2.IsSupported)
                return ComputeSad16x16Sse2(src, srcStride, srcOffset, pred);
            if (Vector128.IsHardwareAccelerated)
                return ComputeSad16x16Vector128(src, srcStride, srcOffset, pred);
        }
        return ComputeSad16x16Scalar(src, srcStride, srcOffset, pred);
    }

    /// <summary>
    /// 直接對兩個具跨距之 16×16 平面區塊計算 SAD（免除中繼 <c>stackalloc</c> 與拷貝）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ComputeSad16x16Strided(
        ReadOnlySpan<byte> src,
        int srcStride,
        int srcOffset,
        ReadOnlySpan<byte> refPlane,
        int refStride,
        int refOffset)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (Sse2.IsSupported)
                return ComputeSad16x16StridedSse2(src, srcStride, srcOffset, refPlane, refStride, refOffset);
            if (Vector128.IsHardwareAccelerated)
                return ComputeSad16x16StridedVector128(src, srcStride, srcOffset, refPlane, refStride, refOffset);
        }
        return ComputeSad16x16StridedScalar(src, srcStride, srcOffset, refPlane, refStride, refOffset);
    }

    /// <summary>
    /// 計算 8×8 區塊之 SAD（<paramref name="pred"/> 為連續 64 位元組預測緩衝）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ComputeSad8x8(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (Sse2.IsSupported)
                return ComputeSad8x8Sse2(src, srcStride, srcOffset, pred);
            if (Vector128.IsHardwareAccelerated)
                return ComputeSad8x8Vector128(src, srcStride, srcOffset, pred);
        }
        return ComputeSad8x8Scalar(src, srcStride, srcOffset, pred);
    }

    /// <summary>
    /// 計算 16×16 連續區塊之整數殘差（<c>dst[i] = src[i] - pred[i]</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ComputeResidualDiff16x16(
        ReadOnlySpan<byte> src,
        int srcStride,
        int srcOffset,
        ReadOnlySpan<byte> pred,
        Span<int> dst)
    {
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
        {
            ComputeResidualDiff16x16Vector128(src, srcStride, srcOffset, pred, dst);
            return;
        }
        ComputeResidualDiff16x16Scalar(src, srcStride, srcOffset, pred, dst);
    }

    /// <summary>
    /// 計算 8×8 區塊之整數殘差（<c>dst[i] = src[i] - pred[i]</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ComputeResidualDiff8x8(
        ReadOnlySpan<byte> src,
        int srcStride,
        int srcOffset,
        ReadOnlySpan<byte> pred,
        Span<int> dst)
    {
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
        {
            ComputeResidualDiff8x8Vector128(src, srcStride, srcOffset, pred, dst);
            return;
        }
        ComputeResidualDiff8x8Scalar(src, srcStride, srcOffset, pred, dst);
    }

    /// <summary>
    /// 將 16×16 連續預測與整數殘差相加並鉗位至 <c>[0..255]</c>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ReconstructClamped16x16(
        ReadOnlySpan<byte> pred,
        ReadOnlySpan<int> residual,
        Span<byte> dst,
        int dstStride,
        int dstOffset)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (Avx2.IsSupported)
            {
                ReconstructClamped16x16Avx2(pred, residual, dst, dstStride, dstOffset);
                return;
            }
            if (Sse2.IsSupported)
            {
                ReconstructClamped16x16Sse2(pred, residual, dst, dstStride, dstOffset);
                return;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                ReconstructClamped16x16Vector128(pred, residual, dst, dstStride, dstOffset);
                return;
            }
        }
        ReconstructClamped16x16Scalar(pred, residual, dst, dstStride, dstOffset);
    }

    /// <summary>
    /// 將 8×8 連續預測與整數殘差相加並鉗位至 <c>[0..255]</c>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ReconstructClamped8x8(
        ReadOnlySpan<byte> pred,
        ReadOnlySpan<int> residual,
        Span<byte> dst,
        int dstStride,
        int dstOffset)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (Sse2.IsSupported)
            {
                ReconstructClamped8x8Sse2(pred, residual, dst, dstStride, dstOffset);
                return;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                ReconstructClamped8x8Vector128(pred, residual, dst, dstStride, dstOffset);
                return;
            }
        }
        ReconstructClamped8x8Scalar(pred, residual, dst, dstStride, dstOffset);
    }

    /// <summary>
    /// 向量化 BT.601 單列 RGBA8888/BGRA8888/RGB888x → Y 轉換（回傳已處理像素數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ConvertPacked4ToLumaRow(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstY,
        int width,
        bool swapRedBlue,
        bool fullRange)
    {
        if (!BitConverter.IsLittleEndian || width < 8)
            return 0;

        if (Avx2.IsSupported)
            return ConvertPacked4ToLumaRowAvx2(srcRow, dstY, width, swapRedBlue, fullRange);
        if (Vector128.IsHardwareAccelerated)
            return ConvertPacked4ToLumaRowVector128(srcRow, dstY, width, swapRedBlue, fullRange);
        return 0;
    }

    /// <summary>
    /// 向量化 BT.601 雙列 2×2 下取樣 RGBA8888/BGRA8888/RGB888x → Cb/Cr 轉換（回傳已處理色度像素數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ConvertPacked4ToChromaRow(
        ReadOnlySpan<byte> srcRow0,
        ReadOnlySpan<byte> srcRow1,
        Span<byte> dstCb,
        Span<byte> dstCr,
        int halfWidth,
        bool swapRedBlue,
        bool fullRange)
    {
        if (!BitConverter.IsLittleEndian || halfWidth < 4 || !Vector128.IsHardwareAccelerated)
            return 0;

        return ConvertPacked4ToChromaRowVector128(srcRow0, srcRow1, dstCb, dstCr, halfWidth, swapRedBlue, fullRange);
    }

    /// <summary>
    /// 向量化 BT.601 YUV420 單列 → RGBA8888/BGRA8888/RGB888x 轉換（回傳已處理像素數；呼叫端須確保水平裁切偏移為偶數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ConvertYuvRowToPacked4(
        ReadOnlySpan<byte> yRow,
        ReadOnlySpan<byte> cbRow,
        ReadOnlySpan<byte> crRow,
        Span<byte> dstRow,
        int width,
        bool swapRedBlue,
        bool fullRange)
    {
        if (!BitConverter.IsLittleEndian || width < 8)
            return 0;

        if (Avx2.IsSupported)
            return ConvertYuvRowToPacked4Avx2(yRow, cbRow, crRow, dstRow, width, swapRedBlue, fullRange);
        if (Vector128.IsHardwareAccelerated)
            return ConvertYuvRowToPacked4Vector128(yRow, cbRow, crRow, dstRow, width, swapRedBlue, fullRange);
        return 0;
    }

    #region SAD Kernels

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ComputeSad16x16Sse2(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        Vector128<ulong> acc = Vector128<ulong>.Zero;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> s = Vector128.Create<byte>(src.Slice(sOff, 16));
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(s, p).AsUInt64());
            sOff += srcStride;
            pOff += 16;
        }
        return (int)(acc.GetElement(0) + acc.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ComputeSad16x16StridedSse2(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset,
        ReadOnlySpan<byte> refPlane, int refStride, int refOffset)
    {
        Vector128<ulong> acc = Vector128<ulong>.Zero;
        int sOff = srcOffset;
        int rOff = refOffset;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> s = Vector128.Create<byte>(src.Slice(sOff, 16));
            Vector128<byte> p = Vector128.Create<byte>(refPlane.Slice(rOff, 16));
            acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(s, p).AsUInt64());
            sOff += srcStride;
            rOff += refStride;
        }
        return (int)(acc.GetElement(0) + acc.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ComputeSad16x16Vector128(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        Vector128<ushort> acc = Vector128<ushort>.Zero;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> s = Vector128.Create<byte>(src.Slice(sOff, 16));
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            Vector128<byte> absDiff = Vector128.Max(s, p) - Vector128.Min(s, p);
            (Vector128<ushort> lo, Vector128<ushort> hi) = Vector128.Widen(absDiff);
            acc += lo + hi;
            sOff += srcStride;
            pOff += 16;
        }
        return Vector128.Sum(acc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ComputeSad16x16StridedVector128(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset,
        ReadOnlySpan<byte> refPlane, int refStride, int refOffset)
    {
        Vector128<ushort> acc = Vector128<ushort>.Zero;
        int sOff = srcOffset;
        int rOff = refOffset;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> s = Vector128.Create<byte>(src.Slice(sOff, 16));
            Vector128<byte> p = Vector128.Create<byte>(refPlane.Slice(rOff, 16));
            Vector128<byte> absDiff = Vector128.Max(s, p) - Vector128.Min(s, p);
            (Vector128<ushort> lo, Vector128<ushort> hi) = Vector128.Widen(absDiff);
            acc += lo + hi;
            sOff += srcStride;
            rOff += refStride;
        }
        return Vector128.Sum(acc);
    }

    internal static int ComputeSad16x16Scalar(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        int sad = 0;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 16; c++)
                sad += Math.Abs(src[sOff + c] - pred[pOff + c]);
            sOff += srcStride;
            pOff += 16;
        }
        return sad;
    }

    internal static int ComputeSad16x16StridedScalar(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset,
        ReadOnlySpan<byte> refPlane, int refStride, int refOffset)
    {
        int sad = 0;
        int sOff = srcOffset;
        int rOff = refOffset;
        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 16; c++)
                sad += Math.Abs(src[sOff + c] - refPlane[rOff + c]);
            sOff += srcStride;
            rOff += refStride;
        }
        return sad;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ComputeSad8x8Sse2(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        Vector128<ulong> acc = Vector128<ulong>.Zero;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r += 2)
        {
            ulong s0 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff, 8));
            ulong s1 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff + srcStride, 8));
            ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff, 8));
            ulong p1 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff + 8, 8));
            Vector128<byte> sv = Vector128.Create(s0, s1).AsByte();
            Vector128<byte> pv = Vector128.Create(p0, p1).AsByte();
            acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(sv, pv).AsUInt64());
            sOff += srcStride * 2;
            pOff += 16;
        }
        return (int)(acc.GetElement(0) + acc.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ComputeSad8x8Vector128(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        Vector128<ushort> acc = Vector128<ushort>.Zero;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r += 2)
        {
            ulong s0 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff, 8));
            ulong s1 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff + srcStride, 8));
            ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff, 8));
            ulong p1 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff + 8, 8));
            Vector128<byte> sv = Vector128.Create(s0, s1).AsByte();
            Vector128<byte> pv = Vector128.Create(p0, p1).AsByte();
            Vector128<byte> absDiff = Vector128.Max(sv, pv) - Vector128.Min(sv, pv);
            (Vector128<ushort> lo, Vector128<ushort> hi) = Vector128.Widen(absDiff);
            acc += lo + hi;
            sOff += srcStride * 2;
            pOff += 16;
        }
        return Vector128.Sum(acc);
    }

    internal static int ComputeSad8x8Scalar(ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred)
    {
        int sad = 0;
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
                sad += Math.Abs(src[sOff + c] - pred[pOff + c]);
            sOff += srcStride;
            pOff += 8;
        }
        return sad;
    }

    #endregion

    #region Residual Diff & Clamped Reconstruction Kernels

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ComputeResidualDiff16x16Vector128(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred, Span<int> dst)
    {
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> s = Vector128.Create<byte>(src.Slice(sOff, 16));
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            (Vector128<ushort> sLo, Vector128<ushort> sHi) = Vector128.Widen(s);
            (Vector128<ushort> pLo, Vector128<ushort> pHi) = Vector128.Widen(p);
            Vector128<int> d0 = Vector128.WidenLower(sLo).AsInt32() - Vector128.WidenLower(pLo).AsInt32();
            Vector128<int> d1 = Vector128.WidenUpper(sLo).AsInt32() - Vector128.WidenUpper(pLo).AsInt32();
            Vector128<int> d2 = Vector128.WidenLower(sHi).AsInt32() - Vector128.WidenLower(pHi).AsInt32();
            Vector128<int> d3 = Vector128.WidenUpper(sHi).AsInt32() - Vector128.WidenUpper(pHi).AsInt32();
            d0.CopyTo(dst.Slice(pOff, 4));
            d1.CopyTo(dst.Slice(pOff + 4, 4));
            d2.CopyTo(dst.Slice(pOff + 8, 4));
            d3.CopyTo(dst.Slice(pOff + 12, 4));
            sOff += srcStride;
            pOff += 16;
        }
    }

    internal static void ComputeResidualDiff16x16Scalar(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred, Span<int> dst)
    {
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 16; c++)
                dst[pOff + c] = src[sOff + c] - pred[pOff + c];
            sOff += srcStride;
            pOff += 16;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ComputeResidualDiff8x8Vector128(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred, Span<int> dst)
    {
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r += 2)
        {
            ulong s0 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff, 8));
            ulong s1 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(sOff + srcStride, 8));
            ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff, 8));
            ulong p1 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff + 8, 8));
            Vector128<byte> s = Vector128.Create(s0, s1).AsByte();
            Vector128<byte> p = Vector128.Create(p0, p1).AsByte();
            (Vector128<ushort> sLo, Vector128<ushort> sHi) = Vector128.Widen(s);
            (Vector128<ushort> pLo, Vector128<ushort> pHi) = Vector128.Widen(p);
            (Vector128.WidenLower(sLo).AsInt32() - Vector128.WidenLower(pLo).AsInt32()).CopyTo(dst.Slice(pOff, 4));
            (Vector128.WidenUpper(sLo).AsInt32() - Vector128.WidenUpper(pLo).AsInt32()).CopyTo(dst.Slice(pOff + 4, 4));
            (Vector128.WidenLower(sHi).AsInt32() - Vector128.WidenLower(pHi).AsInt32()).CopyTo(dst.Slice(pOff + 8, 4));
            (Vector128.WidenUpper(sHi).AsInt32() - Vector128.WidenUpper(pHi).AsInt32()).CopyTo(dst.Slice(pOff + 12, 4));
            sOff += srcStride * 2;
            pOff += 16;
        }
    }

    internal static void ComputeResidualDiff8x8Scalar(
        ReadOnlySpan<byte> src, int srcStride, int srcOffset, ReadOnlySpan<byte> pred, Span<int> dst)
    {
        int sOff = srcOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
                dst[pOff + c] = src[sOff + c] - pred[pOff + c];
            sOff += srcStride;
            pOff += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReconstructClamped16x16Avx2(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        int dOff = dstOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            Vector256<short> pLo = Avx2.ConvertToVector256Int16(p);
            Vector256<int> r0 = Vector256.Create<int>(residual.Slice(pOff, 8));
            Vector256<int> r1 = Vector256.Create<int>(residual.Slice(pOff + 8, 8));

            Vector256<int> p0 = Avx2.ConvertToVector256Int32(pLo.GetLower());
            Vector256<int> p1 = Avx2.ConvertToVector256Int32(pLo.GetUpper());
            Vector256<int> s0 = Avx2.Add(p0, r0);
            Vector256<int> s1 = Avx2.Add(p1, r1);

            Vector256<short> packed16 = Avx2.PackSignedSaturate(s0, s1);
            packed16 = Avx2.Permute4x64(packed16.AsInt64(), 0b11_01_10_00).AsInt16();
            Vector128<byte> packed8 = Sse2.PackUnsignedSaturate(packed16.GetLower(), packed16.GetUpper());
            packed8.CopyTo(dst.Slice(dOff, 16));

            dOff += dstStride;
            pOff += 16;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReconstructClamped16x16Sse2(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        int dOff = dstOffset;
        int pOff = 0;
        Vector128<byte> zero = Vector128<byte>.Zero;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            Vector128<short> p01 = Sse2.UnpackLow(p, zero).AsInt16();
            Vector128<short> p23 = Sse2.UnpackHigh(p, zero).AsInt16();
            Vector128<int> s0 = Sse2.Add(Sse2.UnpackLow(p01, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff, 4)));
            Vector128<int> s1 = Sse2.Add(Sse2.UnpackHigh(p01, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 4, 4)));
            Vector128<int> s2 = Sse2.Add(Sse2.UnpackLow(p23, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 8, 4)));
            Vector128<int> s3 = Sse2.Add(Sse2.UnpackHigh(p23, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 12, 4)));
            Vector128<short> lo16 = Sse2.PackSignedSaturate(s0, s1);
            Vector128<short> hi16 = Sse2.PackSignedSaturate(s2, s3);
            Sse2.PackUnsignedSaturate(lo16, hi16).CopyTo(dst.Slice(dOff, 16));
            dOff += dstStride;
            pOff += 16;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ReconstructClamped16x16Vector128(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        Vector128<int> zero = Vector128<int>.Zero;
        Vector128<int> max255 = Vector128.Create(255);
        int dOff = dstOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            Vector128<byte> p = Vector128.Create<byte>(pred.Slice(pOff, 16));
            (Vector128<ushort> pLo, Vector128<ushort> pHi) = Vector128.Widen(p);
            Vector128<int> s0 = Vector128.Min(Vector128.Max(Vector128.WidenLower(pLo).AsInt32() + Vector128.Create<int>(residual.Slice(pOff, 4)), zero), max255);
            Vector128<int> s1 = Vector128.Min(Vector128.Max(Vector128.WidenUpper(pLo).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 4, 4)), zero), max255);
            Vector128<int> s2 = Vector128.Min(Vector128.Max(Vector128.WidenLower(pHi).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 8, 4)), zero), max255);
            Vector128<int> s3 = Vector128.Min(Vector128.Max(Vector128.WidenUpper(pHi).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 12, 4)), zero), max255);
            Vector128<ushort> u0 = Vector128.Narrow(s0.AsUInt32(), s1.AsUInt32());
            Vector128<ushort> u1 = Vector128.Narrow(s2.AsUInt32(), s3.AsUInt32());
            Vector128.Narrow(u0, u1).CopyTo(dst.Slice(dOff, 16));
            dOff += dstStride;
            pOff += 16;
        }
    }

    internal static void ReconstructClamped16x16Scalar(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        int dOff = dstOffset;
        int pOff = 0;
        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 16; c++)
                dst[dOff + c] = AvcCommon.ClampByte(pred[pOff + c] + residual[pOff + c]);
            dOff += dstStride;
            pOff += 16;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReconstructClamped8x8Sse2(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        int dOff = dstOffset;
        int pOff = 0;
        Vector128<byte> zero = Vector128<byte>.Zero;
        for (int r = 0; r < 8; r += 2)
        {
            ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff, 8));
            ulong p1 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff + 8, 8));
            Vector128<byte> p = Vector128.Create(p0, p1).AsByte();
            Vector128<short> p01 = Sse2.UnpackLow(p, zero).AsInt16();
            Vector128<short> p23 = Sse2.UnpackHigh(p, zero).AsInt16();
            Vector128<int> s0 = Sse2.Add(Sse2.UnpackLow(p01, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff, 4)));
            Vector128<int> s1 = Sse2.Add(Sse2.UnpackHigh(p01, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 4, 4)));
            Vector128<int> s2 = Sse2.Add(Sse2.UnpackLow(p23, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 8, 4)));
            Vector128<int> s3 = Sse2.Add(Sse2.UnpackHigh(p23, zero.AsInt16()).AsInt32(), Vector128.Create<int>(residual.Slice(pOff + 12, 4)));
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(Sse2.PackSignedSaturate(s0, s1), Sse2.PackSignedSaturate(s2, s3));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(dOff, 8), packed.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(dOff + dstStride, 8), packed.AsUInt64().GetElement(1));
            dOff += dstStride * 2;
            pOff += 16;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ReconstructClamped8x8Vector128(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        Vector128<int> zero = Vector128<int>.Zero;
        Vector128<int> max255 = Vector128.Create(255);
        int dOff = dstOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r += 2)
        {
            ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff, 8));
            ulong p1 = BinaryPrimitives.ReadUInt64LittleEndian(pred.Slice(pOff + 8, 8));
            Vector128<byte> p = Vector128.Create(p0, p1).AsByte();
            (Vector128<ushort> pLo, Vector128<ushort> pHi) = Vector128.Widen(p);
            Vector128<int> s0 = Vector128.Min(Vector128.Max(Vector128.WidenLower(pLo).AsInt32() + Vector128.Create<int>(residual.Slice(pOff, 4)), zero), max255);
            Vector128<int> s1 = Vector128.Min(Vector128.Max(Vector128.WidenUpper(pLo).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 4, 4)), zero), max255);
            Vector128<int> s2 = Vector128.Min(Vector128.Max(Vector128.WidenLower(pHi).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 8, 4)), zero), max255);
            Vector128<int> s3 = Vector128.Min(Vector128.Max(Vector128.WidenUpper(pHi).AsInt32() + Vector128.Create<int>(residual.Slice(pOff + 12, 4)), zero), max255);
            Vector128<byte> packed = Vector128.Narrow(
                Vector128.Narrow(s0.AsUInt32(), s1.AsUInt32()),
                Vector128.Narrow(s2.AsUInt32(), s3.AsUInt32()));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(dOff, 8), packed.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(dOff + dstStride, 8), packed.AsUInt64().GetElement(1));
            dOff += dstStride * 2;
            pOff += 16;
        }
    }

    internal static void ReconstructClamped8x8Scalar(
        ReadOnlySpan<byte> pred, ReadOnlySpan<int> residual, Span<byte> dst, int dstStride, int dstOffset)
    {
        int dOff = dstOffset;
        int pOff = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
                dst[dOff + c] = AvcCommon.ClampByte(pred[pOff + c] + residual[pOff + c]);
            dOff += dstStride;
            pOff += 8;
        }
    }

    #endregion

    #region BT.601 Color Conversion Kernels

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ConvertPacked4ToLumaRowAvx2(
        ReadOnlySpan<byte> srcRow, Span<byte> dstY, int width, bool swapRedBlue, bool fullRange)
    {
        Vector256<uint> maskFF = Vector256.Create(0xFFu);
        Vector256<int> cR = Vector256.Create(fullRange ? 77 : 66);
        Vector256<int> cG = Vector256.Create(fullRange ? 150 : 129);
        Vector256<int> cB = Vector256.Create(fullRange ? 29 : 25);
        Vector256<int> cRound = Vector256.Create(128);
        Vector256<int> cOff = Vector256.Create(fullRange ? 0 : 16);
        Vector256<int> zero = Vector256<int>.Zero;
        Vector256<int> max255 = Vector256.Create(255);

        int x = 0;
        for (; x <= width - 8; x += 8)
        {
            Vector256<uint> px = Vector256.Create<byte>(srcRow.Slice(x * 4, 32)).AsUInt32();
            Vector256<int> c0 = (px & maskFF).AsInt32();
            Vector256<int> g = ((px >>> 8) & maskFF).AsInt32();
            Vector256<int> c2 = ((px >>> 16) & maskFF).AsInt32();
            Vector256<int> r = swapRedBlue ? c2 : c0;
            Vector256<int> b = swapRedBlue ? c0 : c2;

            Vector256<int> y = ((r * cR + g * cG + b * cB + cRound) >> 8) + cOff;
            y = Avx2.Min(Avx2.Max(y, zero), max255);

            Vector256<short> y16 = Avx2.PackSignedSaturate(y, y);
            y16 = Avx2.Permute4x64(y16.AsInt64(), 0b11_01_10_00).AsInt16();
            Vector128<byte> y8 = Sse2.PackUnsignedSaturate(y16.GetLower(), y16.GetUpper());
            BinaryPrimitives.WriteUInt64LittleEndian(dstY.Slice(x, 8), y8.AsUInt64().GetElement(0));
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertPacked4ToLumaRowVector128(
        ReadOnlySpan<byte> srcRow, Span<byte> dstY, int width, bool swapRedBlue, bool fullRange)
    {
        Vector128<uint> maskFF = Vector128.Create(0xFFu);
        Vector128<int> cR = Vector128.Create(fullRange ? 77 : 66);
        Vector128<int> cG = Vector128.Create(fullRange ? 150 : 129);
        Vector128<int> cB = Vector128.Create(fullRange ? 29 : 25);
        Vector128<int> cRound = Vector128.Create(128);
        Vector128<int> cOff = Vector128.Create(fullRange ? 0 : 16);
        Vector128<int> zero = Vector128<int>.Zero;
        Vector128<int> max255 = Vector128.Create(255);

        int x = 0;
        for (; x <= width - 4; x += 4)
        {
            Vector128<uint> px = Vector128.Create<byte>(srcRow.Slice(x * 4, 16)).AsUInt32();
            Vector128<int> c0 = (px & maskFF).AsInt32();
            Vector128<int> g = ((px >>> 8) & maskFF).AsInt32();
            Vector128<int> c2 = ((px >>> 16) & maskFF).AsInt32();
            Vector128<int> r = swapRedBlue ? c2 : c0;
            Vector128<int> b = swapRedBlue ? c0 : c2;

            Vector128<int> y = ((r * cR + g * cG + b * cB + cRound) >> 8) + cOff;
            y = Vector128.Min(Vector128.Max(y, zero), max255);
            dstY[x] = (byte)y.GetElement(0);
            dstY[x + 1] = (byte)y.GetElement(1);
            dstY[x + 2] = (byte)y.GetElement(2);
            dstY[x + 3] = (byte)y.GetElement(3);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ConvertPacked4ToChromaRowVector128(
        ReadOnlySpan<byte> srcRow0,
        ReadOnlySpan<byte> srcRow1,
        Span<byte> dstCb,
        Span<byte> dstCr,
        int halfWidth,
        bool swapRedBlue,
        bool fullRange)
    {
        Vector128<uint> maskFF = Vector128.Create(0xFFu);
        Vector128<int> cbR = Vector128.Create(fullRange ? -43 : -38);
        Vector128<int> cbG = Vector128.Create(fullRange ? -85 : -74);
        Vector128<int> cbB = Vector128.Create(fullRange ? 128 : 112);
        Vector128<int> crR = Vector128.Create(fullRange ? 128 : 112);
        Vector128<int> crG = Vector128.Create(fullRange ? -107 : -94);
        Vector128<int> crB = Vector128.Create(fullRange ? -21 : -18);
        Vector128<int> two = Vector128.Create(2);
        Vector128<int> c128 = Vector128.Create(128);
        Vector128<int> zero = Vector128<int>.Zero;
        Vector128<int> max255 = Vector128.Create(255);

        int cx = 0;
        for (; cx <= halfWidth - 2; cx += 2)
        {
            int sx = cx * 8;
            Vector128<uint> p0 = Vector128.Create<byte>(srcRow0.Slice(sx, 16)).AsUInt32();
            Vector128<uint> p1 = Vector128.Create<byte>(srcRow1.Slice(sx, 16)).AsUInt32();

            Vector128<int> c0a = (p0 & maskFF).AsInt32();
            Vector128<int> ga = ((p0 >>> 8) & maskFF).AsInt32();
            Vector128<int> c2a = ((p0 >>> 16) & maskFF).AsInt32();
            Vector128<int> c0b = (p1 & maskFF).AsInt32();
            Vector128<int> gb = ((p1 >>> 8) & maskFF).AsInt32();
            Vector128<int> c2b = ((p1 >>> 16) & maskFF).AsInt32();

            Vector128<int> rs = (swapRedBlue ? (c2a + c2b) : (c0a + c0b));
            Vector128<int> gs = ga + gb;
            Vector128<int> bs = (swapRedBlue ? (c0a + c0b) : (c2a + c2b));

            // Pair horizontal neighbors: (0+1) and (2+3)
            Vector128<int> rPair = Vector128.Create(rs.GetElement(0) + rs.GetElement(1), rs.GetElement(2) + rs.GetElement(3), 0, 0);
            Vector128<int> gPair = Vector128.Create(gs.GetElement(0) + gs.GetElement(1), gs.GetElement(2) + gs.GetElement(3), 0, 0);
            Vector128<int> bPair = Vector128.Create(bs.GetElement(0) + bs.GetElement(1), bs.GetElement(2) + bs.GetElement(3), 0, 0);

            Vector128<int> rAvg = (rPair + two) >> 2;
            Vector128<int> gAvg = (gPair + two) >> 2;
            Vector128<int> bAvg = (bPair + two) >> 2;

            Vector128<int> cb = Vector128.Min(Vector128.Max(((rAvg * cbR + gAvg * cbG + bAvg * cbB + c128) >> 8) + c128, zero), max255);
            Vector128<int> cr = Vector128.Min(Vector128.Max(((rAvg * crR + gAvg * crG + bAvg * crB + c128) >> 8) + c128, zero), max255);

            dstCb[cx] = (byte)cb.GetElement(0);
            dstCb[cx + 1] = (byte)cb.GetElement(1);
            dstCr[cx] = (byte)cr.GetElement(0);
            dstCr[cx + 1] = (byte)cr.GetElement(1);
        }
        return cx;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ConvertYuvRowToPacked4Avx2(
        ReadOnlySpan<byte> yRow,
        ReadOnlySpan<byte> cbRow,
        ReadOnlySpan<byte> crRow,
        Span<byte> dstRow,
        int width,
        bool swapRedBlue,
        bool fullRange)
    {
        Vector256<int> zero = Vector256<int>.Zero;
        Vector256<int> max255 = Vector256.Create(255);
        Vector256<int> c128 = Vector256.Create(128);
        Vector256<int> c16 = Vector256.Create(16);
        Vector256<int> c298 = Vector256.Create(298);
        Vector256<int> alpha = Vector256.Create(unchecked((int)0xFF000000));

        Vector256<int> crToR = Vector256.Create(fullRange ? 359 : 409);
        Vector256<int> cbToG = Vector256.Create(fullRange ? 88 : 100);
        Vector256<int> crToG = Vector256.Create(fullRange ? 183 : 208);
        Vector256<int> cbToB = Vector256.Create(fullRange ? 454 : 516);

        int x = 0;
        for (; x <= width - 8; x += 8)
        {
            ulong y8 = BinaryPrimitives.ReadUInt64LittleEndian(yRow.Slice(x, 8));
            Vector256<int> yv = Avx2.ConvertToVector256Int32(Vector128.CreateScalar(y8).AsByte());

            int cx = x >> 1;
            int cb0 = cbRow[cx] - 128;
            int cb1 = cbRow[cx + 1] - 128;
            int cb2 = cbRow[cx + 2] - 128;
            int cb3 = cbRow[cx + 3] - 128;
            int cr0 = crRow[cx] - 128;
            int cr1 = crRow[cx + 1] - 128;
            int cr2 = crRow[cx + 2] - 128;
            int cr3 = crRow[cx + 3] - 128;

            Vector256<int> cb = Vector256.Create(cb0, cb0, cb1, cb1, cb2, cb2, cb3, cb3);
            Vector256<int> cr = Vector256.Create(cr0, cr0, cr1, cr1, cr2, cr2, cr3, cr3);

            Vector256<int> r, g, b;
            if (fullRange)
            {
                r = yv + ((cr * crToR + c128) >> 8);
                g = yv - ((cb * cbToG + cr * crToG + c128) >> 8);
                b = yv + ((cb * cbToB + c128) >> 8);
            }
            else
            {
                Vector256<int> yc = Avx2.Max(yv - c16, zero) * c298;
                r = (yc + cr * crToR + c128) >> 8;
                g = (yc - cb * cbToG - cr * crToG + c128) >> 8;
                b = (yc + cb * cbToB + c128) >> 8;
            }

            r = Avx2.Min(Avx2.Max(r, zero), max255);
            g = Avx2.Min(Avx2.Max(g, zero), max255);
            b = Avx2.Min(Avx2.Max(b, zero), max255);

            Vector256<int> c0 = swapRedBlue ? b : r;
            Vector256<int> c2 = swapRedBlue ? r : b;
            Vector256<int> packed = c0 | (g << 8) | (c2 << 16) | alpha;
            packed.AsByte().CopyTo(dstRow.Slice(x * 4, 32));
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertYuvRowToPacked4Vector128(
        ReadOnlySpan<byte> yRow,
        ReadOnlySpan<byte> cbRow,
        ReadOnlySpan<byte> crRow,
        Span<byte> dstRow,
        int width,
        bool swapRedBlue,
        bool fullRange)
    {
        Vector128<int> zero = Vector128<int>.Zero;
        Vector128<int> max255 = Vector128.Create(255);
        Vector128<int> c128 = Vector128.Create(128);
        Vector128<int> c16 = Vector128.Create(16);
        Vector128<int> c298 = Vector128.Create(298);
        Vector128<int> alpha = Vector128.Create(unchecked((int)0xFF000000));

        Vector128<int> crToR = Vector128.Create(fullRange ? 359 : 409);
        Vector128<int> cbToG = Vector128.Create(fullRange ? 88 : 100);
        Vector128<int> crToG = Vector128.Create(fullRange ? 183 : 208);
        Vector128<int> cbToB = Vector128.Create(fullRange ? 454 : 516);

        int x = 0;
        for (; x <= width - 4; x += 4)
        {
            Vector128<int> yv = Vector128.Create((int)yRow[x], yRow[x + 1], yRow[x + 2], yRow[x + 3]);
            int cx = x >> 1;
            int cb0 = cbRow[cx] - 128;
            int cb1 = cbRow[cx + 1] - 128;
            int cr0 = crRow[cx] - 128;
            int cr1 = crRow[cx + 1] - 128;
            Vector128<int> cb = Vector128.Create(cb0, cb0, cb1, cb1);
            Vector128<int> cr = Vector128.Create(cr0, cr0, cr1, cr1);

            Vector128<int> r, g, b;
            if (fullRange)
            {
                r = yv + ((cr * crToR + c128) >> 8);
                g = yv - ((cb * cbToG + cr * crToG + c128) >> 8);
                b = yv + ((cb * cbToB + c128) >> 8);
            }
            else
            {
                Vector128<int> yc = Vector128.Max(yv - c16, zero) * c298;
                r = (yc + cr * crToR + c128) >> 8;
                g = (yc - cb * cbToG - cr * crToG + c128) >> 8;
                b = (yc + cb * cbToB + c128) >> 8;
            }

            r = Vector128.Min(Vector128.Max(r, zero), max255);
            g = Vector128.Min(Vector128.Max(g, zero), max255);
            b = Vector128.Min(Vector128.Max(b, zero), max255);

            Vector128<int> c0 = swapRedBlue ? b : r;
            Vector128<int> c2 = swapRedBlue ? r : b;
            Vector128<int> packed = c0 | (g << 8) | (c2 << 16) | alpha;
            packed.AsByte().CopyTo(dstRow.Slice(x * 4, 16));
        }
        return x;
    }

    #endregion
}
