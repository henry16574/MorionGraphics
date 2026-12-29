using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidSpanBounds()
        => throw new ArgumentOutOfRangeException("xEnd", "Span bounds exceed destination buffer length.");

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidRectBounds()
        => throw new ArgumentOutOfRangeException("yEnd", "Rectangle bounds exceed destination buffer length.");

    /// <summary>
    /// 零邊界檢查 AVX-512 / AVX2 純色 SrcOver 掃描段混合：
    /// 不透明目標走定點整數快取路徑、全透明目標直寫、混合半透明目標走 8 像素 AVX2 浮點 SrcOver，絕不因單一透明像素退回純量迴圈。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void BlendSolidSpan(byte[] buffer, int rowByteOffset, int xStart, int xEnd, Color src)
    {
        int count = xEnd - xStart;
        if (count <= 0 || src.A == 0) return;
        if ((xStart | rowByteOffset) < 0 || (uint)rowByteOffset + ((ulong)(uint)xEnd << 2) > (uint)buffer.Length)
            ThrowInvalidSpanBounds();

        BlendSolidSpanCore(buffer, rowByteOffset, xStart, count, src);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void BlendSolidSpanCore(byte[] buffer, int rowByteOffset, int xStart, int count, Color src)
    {
        int startByte = rowByteOffset + (xStart << 2);
        uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), startByte);

        if (src.A == 255)
        {
            if (BitConverter.IsLittleEndian)
            {
                if (Avx512F.IsSupported && count >= 16)
                {
                    Vector512<uint> vFill = Vector512.Create(srcPacked);
                    int i = 0;
                    int simdEnd = count - 15;
                    for (; i < simdEnd; i += 16)
                    {
                        vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, i << 2)));
                    }
                    if (i < count)
                    {
                        vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, (count - 16) << 2)));
                    }
                    return;
                }
                if (Avx2.IsSupported && count >= 8)
                {
                    Vector256<uint> vFill = Vector256.Create(srcPacked);
                    int i = 0;
                    int simdEnd = count - 7;
                    for (; i < simdEnd; i += 8)
                    {
                        vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, i << 2)));
                    }
                    if (i < count)
                    {
                        vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, (count - 8) << 2)));
                    }
                    return;
                }
                if (Vector128.IsHardwareAccelerated && count >= 4)
                {
                    FillOpaqueSpanVector128(ref dstRef, count, srcPacked);
                    return;
                }
            }
            for (int i = 0; i < count; i++)
            {
                int di = i << 2;
                Unsafe.Add(ref dstRef, di) = src.R;
                Unsafe.Add(ref dstRef, di + 1) = src.G;
                Unsafe.Add(ref dstRef, di + 2) = src.B;
                Unsafe.Add(ref dstRef, di + 3) = 255;
            }
            return;
        }

        int sa = src.A;
        int inv = 255 - sa;
        int sr = (src.R * sa) + 128;
        int sg = (src.G * sa) + 128;
        int sb = (src.B * sa) + 128;
        int idx = 0;

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && count >= 16)
        {
            Vector512<uint> vAlphaMask512 = Vector512.Create(0xFF000000u);
            Vector512<byte> vZero512 = Vector512<byte>.Zero;
            Vector512<byte> vSrcPacked512 = Vector512.Create(srcPacked).AsByte();
            ulong q512 = (uint)sr | ((uint)sg << 16) | ((ulong)(uint)sb << 32);
            Vector512<ushort> vSrcPremul512 = Vector512.Create(q512).AsUInt16();
            Vector512<ushort> vInv512 = Vector512.Create((ushort)inv);

            int simdEnd32 = count - 31;
            for (; idx < simdEnd32; idx += 32)
            {
                ref byte p0 = ref Unsafe.Add(ref dstRef, idx << 2);
                ref byte p1 = ref Unsafe.Add(ref p0, 64);
                Vector512<byte> dst0 = Vector512.LoadUnsafe(ref p0);
                Vector512<byte> dst1 = Vector512.LoadUnsafe(ref p1);

                if (Vector512.EqualsAll(
                        Avx512F.And(Avx512F.And(dst0.AsUInt32(), dst1.AsUInt32()), vAlphaMask512),
                        vAlphaMask512))
                {
                    BlendOpaque16Avx512(ref p0, dst0, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                    BlendOpaque16Avx512(ref p1, dst1, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                }
                else
                {
                    BlendMixed16Avx512(ref p0, dst0, src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                    BlendMixed16Avx512(ref p1, dst1, src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                }
            }

            int simdEnd16 = count - 15;
            for (; idx < simdEnd16; idx += 16)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref p);
                BlendMixed16Avx512(ref p, dst, src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
            }
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && count - idx >= 8)
        {
            Vector256<byte> vAlphaMask = Vector256.Create(0xFF000000u).AsByte();
            Vector256<byte> vRgbMask = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> vAllFF = Vector256.Create((byte)0xFF);
            Vector256<byte> vZero = Vector256<byte>.Zero;
            Vector256<byte> vSrcPacked = Vector256.Create(srcPacked).AsByte();
            ulong q = (uint)sr | ((uint)sg << 16) | ((ulong)(uint)sb << 32);
            Vector256<ushort> vSrcPremul = Vector256.Create(q).AsUInt16();
            Vector256<ushort> vInv = Vector256.Create((ushort)inv);

            int simdEnd = count - 7;
            for (; idx < simdEnd; idx += 8)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                Vector256<byte> dst = Vector256.LoadUnsafe(ref p);

                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, vRgbMask), vAllFF)) == -1)
                {
                    Vector256<ushort> lo = Avx2.Add(vSrcPremul, Avx2.MultiplyLow(Avx2.UnpackLow(dst, vZero).AsUInt16(), vInv));
                    lo = Avx2.ShiftRightLogical(Avx2.Add(lo, Avx2.ShiftRightLogical(lo, 8)), 8);
                    Vector256<ushort> hi = Avx2.Add(vSrcPremul, Avx2.MultiplyLow(Avx2.UnpackHigh(dst, vZero).AsUInt16(), vInv));
                    hi = Avx2.ShiftRightLogical(Avx2.Add(hi, Avx2.ShiftRightLogical(hi, 8)), 8);
                    Avx2.Or(Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()), vAlphaMask).StoreUnsafe(ref p);
                }
                else if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dst, vAlphaMask), vZero)) == -1)
                {
                    vSrcPacked.StoreUnsafe(ref p);
                }
                else
                {
                    BlendSrcOverTranslucent8Cold(ref p, dst, src);
                }
            }
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count - idx >= 4)
        {
            idx += BlendSolidSpanVector128(buffer, ref dstRef, startByte, idx, count - idx, src, srcPacked, sr, sg, sb, inv);
        }

        for (; idx < count; idx++)
        {
            int di = startByte + (idx << 2);
            byte da = buffer[di + 3];
            if (da == 255)
            {
                int r = sr + (buffer[di] * inv);
                int g = sg + (buffer[di + 1] * inv);
                int b = sb + (buffer[di + 2] * inv);
                buffer[di] = (byte)((r + (r >> 8)) >> 8);
                buffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
                buffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
            }
            else if (da == 0)
            {
                buffer[di] = src.R;
                buffer[di + 1] = src.G;
                buffer[di + 2] = src.B;
                buffer[di + 3] = src.A;
            }
            else
            {
                BlendPixelSlow(buffer, di, src);
            }
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 不透明純色填滿（4 像素／次，重疊收尾寫入）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillOpaqueSpanVector128(ref byte dstRef, int count, uint srcPacked)
    {
        Vector128<uint> vFill = Vector128.Create(srcPacked);
        int i = 0;
        int simdEnd = count - 3;
        for (; i < simdEnd; i += 4)
        {
            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, i << 2)));
        }
        if (i < count)
        {
            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, (count - 4) << 2)));
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 半透明純色 SrcOver 掃描段混合（4 像素／次，支援全不透明、全透明與混合目標）。
    /// 回傳已處理的像素數（4 的倍數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int BlendSolidSpanVector128(
        byte[] buffer,
        ref byte dstBaseRef,
        int startByte,
        int startIdx,
        int remaining,
        Color src,
        uint srcPacked,
        int sr,
        int sg,
        int sb,
        int inv)
    {
        Vector128<uint> vAlphaMaskU = Vector128.Create(0xFF000000u);
        Vector128<byte> vAlphaMask = vAlphaMaskU.AsByte();
        Vector128<byte> vSrcPacked = Vector128.Create(srcPacked).AsByte();
        ulong q = (uint)sr | ((uint)sg << 16) | ((ulong)(uint)sb << 32);
        Vector128<ushort> vSrcPremul = Vector128.Create(q).AsUInt16();
        Vector128<ushort> vInv = Vector128.Create((ushort)inv);

        int processed = 0;
        int simdEnd = remaining - 3;
        for (; processed < simdEnd; processed += 4)
        {
            int curIdx = startIdx + processed;
            ref byte p = ref Unsafe.Add(ref dstBaseRef, curIdx << 2);
            Vector128<byte> dst = Vector128.LoadUnsafe(ref p);
            Vector128<uint> alpha = dst.AsUInt32() & vAlphaMaskU;
            if (Vector128.EqualsAll(alpha, vAlphaMaskU))
            {
                // Guaranteed [0..255]: max = (255*sa + 128 + 255*(255-sa)) = 65153 -> (65153 + 254) >> 8 = 255.
                Vector128<ushort> lo = vSrcPremul + (Vector128.WidenLower(dst) * vInv);
                lo = (lo + (lo >> 8)) >> 8;
                Vector128<ushort> hi = vSrcPremul + (Vector128.WidenUpper(dst) * vInv);
                hi = (hi + (hi >> 8)) >> 8;
                (Vector128.Narrow(lo, hi) | vAlphaMask).StoreUnsafe(ref p);
            }
            else if (Vector128.EqualsAll(alpha, Vector128<uint>.Zero))
            {
                vSrcPacked.StoreUnsafe(ref p);
            }
            else
            {
                int baseDi = startByte + (curIdx << 2);
                for (int k = 0; k < 4; k++)
                {
                    int di = baseDi + (k << 2);
                    byte da = buffer[di + 3];
                    if (da == 255)
                    {
                        int r = sr + (buffer[di] * inv);
                        int g = sg + (buffer[di + 1] * inv);
                        int b = sb + (buffer[di + 2] * inv);
                        buffer[di] = (byte)((r + (r >> 8)) >> 8);
                        buffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
                        buffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
                    }
                    else if (da == 0)
                    {
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref p, k << 2), srcPacked);
                    }
                    else
                    {
                        BlendPixelSlow(buffer, di, src);
                    }
                }
            }
        }

        return processed;
    }

    /// <summary>
    /// 2D 軸對齊純色矩形整塊混合：將 SIMD 常數廣播外提至全矩形一次，消除逐列函式呼叫與暫存器重建開銷。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendSolidRectRows(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src)
    {
        int count = xEnd - xStart;
        if (count <= 0 || yEnd <= yStart || src.A == 0 || stridePx <= 0) return;
        if ((xStart | yStart | (stridePx - xEnd)) < 0 || (ulong)(uint)yEnd * (uint)stridePx > (uint)(buffer.Length >> 2))
            ThrowInvalidRectBounds();

        int rowStrideBytes = stridePx << 2;
        uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        if (src.A == 255)
        {
            if (BitConverter.IsLittleEndian)
            {
                if (Avx512F.IsSupported && count >= 16)
                {
                    Vector512<uint> vFill = Vector512.Create(srcPacked);
                    int simdEnd32 = count - 31;
                    int simdEnd16 = count - 15;
                    int tailOff = (count - 16) << 2;
                    for (int py = yStart; py < yEnd; py++)
                    {
                        ref byte rowRef = ref Unsafe.Add(ref bufBase, (py * rowStrideBytes) + (xStart << 2));
                        int i = 0;
                        for (; i < simdEnd32; i += 32)
                        {
                            ref uint u = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, i << 2));
                            vFill.StoreUnsafe(ref u);
                            vFill.StoreUnsafe(ref Unsafe.Add(ref u, 16));
                        }
                        for (; i < simdEnd16; i += 16)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, i << 2)));
                        if (i < count)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, tailOff)));
                    }
                    return;
                }

                if (Avx2.IsSupported && count >= 8)
                {
                    Vector256<uint> vFill = Vector256.Create(srcPacked);
                    int simdEnd8 = count - 7;
                    int tailOff = (count - 8) << 2;
                    for (int py = yStart; py < yEnd; py++)
                    {
                        ref byte rowRef = ref Unsafe.Add(ref bufBase, (py * rowStrideBytes) + (xStart << 2));
                        int i = 0;
                        for (; i < simdEnd8; i += 8)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, i << 2)));
                        if (i < count)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, tailOff)));
                    }
                    return;
                }

                if (Vector128.IsHardwareAccelerated && count >= 4)
                {
                    Vector128<uint> vFill = Vector128.Create(srcPacked);
                    int simdEnd4 = count - 3;
                    int tailOff = (count - 4) << 2;
                    for (int py = yStart; py < yEnd; py++)
                    {
                        ref byte rowRef = ref Unsafe.Add(ref bufBase, (py * rowStrideBytes) + (xStart << 2));
                        int i = 0;
                        for (; i < simdEnd4; i += 4)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, i << 2)));
                        if (i < count)
                            vFill.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref rowRef, tailOff)));
                    }
                    return;
                }
            }

            for (int py = yStart; py < yEnd; py++)
                BlendSolidSpanCore(buffer, py * rowStrideBytes, xStart, count, src);
            return;
        }

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && count >= 16)
        {
            int sa = src.A;
            int inv = 255 - sa;
            int sr = (src.R * sa) + 128;
            int sg = (src.G * sa) + 128;
            int sb = (src.B * sa) + 128;
            Vector512<uint> vAlphaMask512 = Vector512.Create(0xFF000000u);
            Vector512<byte> vZero512 = Vector512<byte>.Zero;
            Vector512<byte> vSrcPacked512 = Vector512.Create(srcPacked).AsByte();
            ulong q512 = (uint)sr | ((uint)sg << 16) | ((ulong)(uint)sb << 32);
            Vector512<ushort> vSrcPremul512 = Vector512.Create(q512).AsUInt16();
            Vector512<ushort> vInv512 = Vector512.Create((ushort)inv);
            int simdEnd32 = count - 31;
            int simdEnd16 = count - 15;

            for (int py = yStart; py < yEnd; py++)
            {
                int rowByteOffset = py * rowStrideBytes;
                ref byte dstRef = ref Unsafe.Add(ref bufBase, rowByteOffset + (xStart << 2));
                int idx = 0;
                for (; idx < simdEnd32; idx += 32)
                {
                    ref byte p0 = ref Unsafe.Add(ref dstRef, idx << 2);
                    ref byte p1 = ref Unsafe.Add(ref p0, 64);
                    Vector512<byte> dst0 = Vector512.LoadUnsafe(ref p0);
                    Vector512<byte> dst1 = Vector512.LoadUnsafe(ref p1);
                    if (Vector512.EqualsAll(
                            Avx512F.And(Avx512F.And(dst0.AsUInt32(), dst1.AsUInt32()), vAlphaMask512),
                            vAlphaMask512))
                    {
                        BlendOpaque16Avx512(ref p0, dst0, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                        BlendOpaque16Avx512(ref p1, dst1, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                    }
                    else
                    {
                        BlendMixed16Avx512(ref p0, dst0, src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                        BlendMixed16Avx512(ref p1, dst1, src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                    }
                }
                for (; idx < simdEnd16; idx += 16)
                {
                    ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                    BlendMixed16Avx512(ref p, Vector512.LoadUnsafe(ref p), src, vSrcPacked512, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
                }
                if (idx < count)
                    BlendSolidSpanCore(buffer, rowByteOffset, xStart + idx, xEnd - (xStart + idx), src);
            }
            return;
        }

        for (int py = yStart; py < yEnd; py++)
            BlendSolidSpanCore(buffer, py * rowStrideBytes, xStart, count, src);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendOpaque16Avx512(
        ref byte p,
        Vector512<byte> dst,
        Vector512<ushort> vSrcPremul512,
        Vector512<ushort> vInv512,
        Vector512<byte> vZero512,
        Vector512<uint> vAlphaMask512)
    {
        Vector512<ushort> lo = Avx512BW.Add(vSrcPremul512, Avx512BW.MultiplyLow(Avx512BW.UnpackLow(dst, vZero512).AsUInt16(), vInv512));
        lo = Avx512BW.ShiftRightLogical(Avx512BW.Add(lo, Avx512BW.ShiftRightLogical(lo, 8)), 8);
        Vector512<ushort> hi = Avx512BW.Add(vSrcPremul512, Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(dst, vZero512).AsUInt16(), vInv512));
        hi = Avx512BW.ShiftRightLogical(Avx512BW.Add(hi, Avx512BW.ShiftRightLogical(hi, 8)), 8);
        Avx512F.Or(Avx512BW.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).AsUInt32(), vAlphaMask512).AsByte().StoreUnsafe(ref p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendMixed16Avx512(
        ref byte p,
        Vector512<byte> dst,
        Color src,
        Vector512<byte> vSrcPacked512,
        Vector512<ushort> vSrcPremul512,
        Vector512<ushort> vInv512,
        Vector512<byte> vZero512,
        Vector512<uint> vAlphaMask512)
    {
        Vector512<uint> alpha = Avx512F.And(dst.AsUInt32(), vAlphaMask512);
        if (Vector512.EqualsAll(alpha, vAlphaMask512))
            BlendOpaque16Avx512(ref p, dst, vSrcPremul512, vInv512, vZero512, vAlphaMask512);
        else if (Vector512.EqualsAll(alpha, Vector512<uint>.Zero))
            vSrcPacked512.StoreUnsafe(ref p);
        else
            BlendSrcOverTranslucent16Cold(ref p, dst, src);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BlendSrcOverTranslucent16Cold(ref byte p, Vector512<byte> dst, Color src)
    {
        float saF = src.A * (1f / 255f);
        Vector512<float> vSaF = Vector512.Create(saF);
        Vector512<float> vInvSaF = Vector512.Create(1f - saF);
        Vector512<float> vSrSaF = Vector512.Create(src.R * saF);
        Vector512<float> vSgSaF = Vector512.Create(src.G * saF);
        Vector512<float> vSbSaF = Vector512.Create(src.B * saF);
        Vector512<int> maskFF = Vector512.Create(0xFF);
        Vector512<float> inv255 = Vector512.Create(1f / 255f);
        Vector512<float> v255 = Vector512.Create(255f);
        Vector512<float> vEps = Vector512.Create(1e-6f);

        Vector512<uint> dstU = dst.AsUInt32();
        Vector512<float> dr = Avx512F.ConvertToVector512Single(Avx512F.And(dstU.AsInt32(), maskFF));
        Vector512<float> dg = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dstU, 8).AsInt32(), maskFF));
        Vector512<float> db = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dstU, 16).AsInt32(), maskFF));
        Vector512<float> da = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(dstU, 24).AsInt32()), inv255);
        Vector512<float> daInvSa = Avx512F.Multiply(da, vInvSaF);
        Vector512<float> outA = Avx512F.Add(vSaF, daInvSa);
        Vector512<float> invOutA = Avx512F.Reciprocal14(Avx512F.Max(outA, vEps));
        Vector512<float> r = Avx512F.Min(Avx512F.Multiply(Avx512F.Add(vSrSaF, Avx512F.Multiply(dr, daInvSa)), invOutA), v255);
        Vector512<float> g = Avx512F.Min(Avx512F.Multiply(Avx512F.Add(vSgSaF, Avx512F.Multiply(dg, daInvSa)), invOutA), v255);
        Vector512<float> b = Avx512F.Min(Avx512F.Multiply(Avx512F.Add(vSbSaF, Avx512F.Multiply(db, daInvSa)), invOutA), v255);
        Vector512<float> a = Avx512F.Min(Avx512F.Multiply(outA, v255), v255);
        Vector512<uint> ir = Avx512F.ConvertToVector512Int32WithTruncation(r).AsUInt32();
        Vector512<uint> ig = Avx512F.ConvertToVector512Int32WithTruncation(g).AsUInt32();
        Vector512<uint> ib = Avx512F.ConvertToVector512Int32WithTruncation(b).AsUInt32();
        Vector512<uint> ia = Avx512F.ConvertToVector512Int32WithTruncation(a).AsUInt32();
        Avx512F.Or(
            Avx512F.Or(ir, Avx512F.ShiftLeftLogical(ig, 8)),
            Avx512F.Or(Avx512F.ShiftLeftLogical(ib, 16), Avx512F.ShiftLeftLogical(ia, 24))).AsByte().StoreUnsafe(ref p);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BlendSrcOverTranslucent8Cold(ref byte p, Vector256<byte> dstBytes, Color src)
    {
        float saF = src.A * (1f / 255f);
        Vector256<float> vSaF = Vector256.Create(saF);
        Vector256<float> vInvSaF = Vector256.Create(1f - saF);
        Vector256<float> vSrSaF = Vector256.Create(src.R * saF);
        Vector256<float> vSgSaF = Vector256.Create(src.G * saF);
        Vector256<float> vSbSaF = Vector256.Create(src.B * saF);
        Vector256<int> maskFF = Vector256.Create(0xFF);
        Vector256<float> inv255 = Vector256.Create(1f / 255f);
        Vector256<float> v255 = Vector256.Create(255f);
        Vector256<float> vTwo = Vector256.Create(2f);
        Vector256<float> vEps = Vector256.Create(1e-6f);

        Vector256<uint> dstU = dstBytes.AsUInt32();
        Vector256<float> dr = Avx.ConvertToVector256Single(Avx2.And(dstU.AsInt32(), maskFF));
        Vector256<float> dg = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 8).AsInt32(), maskFF));
        Vector256<float> db = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 16).AsInt32(), maskFF));
        Vector256<float> da = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(dstU, 24).AsInt32()), inv255);

        Vector256<float> daInvSa = Avx.Multiply(da, vInvSaF);
        Vector256<float> outA = Avx.Add(vSaF, daInvSa);
        Vector256<float> safeOutA = Avx.Max(outA, vEps);
        Vector256<float> invOutA = Avx.Reciprocal(safeOutA);
        invOutA = Avx.Multiply(invOutA, Avx.Subtract(vTwo, Avx.Multiply(safeOutA, invOutA)));

        Vector256<float> r = Avx.Min(Avx.Multiply(Avx.Add(vSrSaF, Avx.Multiply(dr, daInvSa)), invOutA), v255);
        Vector256<float> g = Avx.Min(Avx.Multiply(Avx.Add(vSgSaF, Avx.Multiply(dg, daInvSa)), invOutA), v255);
        Vector256<float> b = Avx.Min(Avx.Multiply(Avx.Add(vSbSaF, Avx.Multiply(db, daInvSa)), invOutA), v255);
        Vector256<float> a = Avx.Min(Avx.Multiply(outA, v255), v255);

        Vector256<uint> ir = Avx.ConvertToVector256Int32WithTruncation(r).AsUInt32();
        Vector256<uint> ig = Avx.ConvertToVector256Int32WithTruncation(g).AsUInt32();
        Vector256<uint> ib = Avx.ConvertToVector256Int32WithTruncation(b).AsUInt32();
        Vector256<uint> ia = Avx.ConvertToVector256Int32WithTruncation(a).AsUInt32();

        Vector256<uint> packed = Avx2.Or(
            Avx2.Or(ir, Avx2.ShiftLeftLogical(ig, 8)),
            Avx2.Or(Avx2.ShiftLeftLogical(ib, 16), Avx2.ShiftLeftLogical(ia, 24)));
        packed.AsByte().StoreUnsafe(ref p);
    }

    /// <summary>
    /// 2D 軸對齊純色矩形解析覆蓋率快速路徑：邊緣以 1D <c>min(covX, covY)</c> 直接計算（與 <c>SdfRoundRect(r=0)</c> 完全等價），
    /// 內部整塊委派給 <see cref="BlendSolidRectRows"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void FillAxisAlignedSolidRectFast(
        byte[] buffer, int w, RectF bounds, Color color, float opacity, int x0, int y0, int x1, int y1)
    {
        if (color.A == 0) return;
        float left = bounds.Left;
        float top = bounds.Top;
        float right = bounds.Right;
        float bottom = bounds.Bottom;

        int solidX0 = Math.Clamp((int)MathF.Ceiling(left + 0.5f), x0, x1);
        int solidX1 = Math.Clamp((int)MathF.Floor(right - 0.5f), solidX0, x1);
        int solidY0 = Math.Clamp((int)MathF.Ceiling(top + 0.5f), y0, y1);
        int solidY1 = Math.Clamp((int)MathF.Floor(bottom - 0.5f), solidY0, y1);
        Color solidClr = opacity >= 0.999f ? color : color.ScaleAlpha(opacity);
        int rowStrideBytes = w << 2;

        // Top fringe rows
        for (int py = y0; py < solidY0; py++)
        {
            float yc = py + 0.5f;
            float covY = Math.Clamp(MathF.Min(yc - top, bottom - yc) + 0.5f, 0f, 1f);
            if (covY <= 0f) continue;
            FillSolidRectFringeRow(buffer, py * rowStrideBytes, x0, x1, left, right, covY, color, opacity);
        }

        // Interior rows (single outer constant broadcast)
        if (solidY1 > solidY0)
        {
            if (solidX1 > solidX0 && solidClr.A > 0)
                BlendSolidRectRows(buffer, w, solidX0, solidX1, solidY0, solidY1, solidClr);

            if (solidX0 > x0 || x1 > solidX1)
            {
                for (int py = solidY0; py < solidY1; py++)
                {
                    int rowOff = py * rowStrideBytes;
                    for (int px = x0; px < solidX0; px++)
                    {
                        float xc = px + 0.5f;
                        float cov = Math.Clamp(MathF.Min(xc - left, right - xc) + 0.5f, 0f, 1f);
                        if (cov <= 0f) continue;
                        Color c = color.ScaleAlpha(cov * opacity);
                        if (c.A > 0) BlendPixel(buffer, rowOff + (px << 2), c);
                    }
                    for (int px = solidX1; px < x1; px++)
                    {
                        float xc = px + 0.5f;
                        float cov = Math.Clamp(MathF.Min(xc - left, right - xc) + 0.5f, 0f, 1f);
                        if (cov <= 0f) continue;
                        Color c = color.ScaleAlpha(cov * opacity);
                        if (c.A > 0) BlendPixel(buffer, rowOff + (px << 2), c);
                    }
                }
            }
        }

        // Bottom fringe rows
        for (int py = solidY1; py < y1; py++)
        {
            float yc = py + 0.5f;
            float covY = Math.Clamp(MathF.Min(yc - top, bottom - yc) + 0.5f, 0f, 1f);
            if (covY <= 0f) continue;
            FillSolidRectFringeRow(buffer, py * rowStrideBytes, x0, x1, left, right, covY, color, opacity);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillSolidRectFringeRow(
        byte[] buffer, int rowOff, int x0, int x1, float left, float right, float covY, Color color, float opacity)
    {
        float effY = covY * opacity;
        Color rowClr = color.ScaleAlpha(effY);
        int solidX0 = Math.Clamp((int)MathF.Ceiling(left + 0.5f), x0, x1);
        int solidX1 = Math.Clamp((int)MathF.Floor(right - 0.5f), solidX0, x1);
        for (int px = x0; px < solidX0; px++)
        {
            float xc = px + 0.5f;
            float covX = Math.Clamp(MathF.Min(xc - left, right - xc) + 0.5f, 0f, 1f);
            float cov = MathF.Min(covX, covY);
            if (cov <= 0f) continue;
            Color c = color.ScaleAlpha(cov * opacity);
            if (c.A > 0) BlendPixel(buffer, rowOff + (px << 2), c);
        }
        if (solidX1 > solidX0 && rowClr.A > 0)
            BlendSolidSpan(buffer, rowOff, solidX0, solidX1, rowClr);
        for (int px = solidX1; px < x1; px++)
        {
            float xc = px + 0.5f;
            float covX = Math.Clamp(MathF.Min(xc - left, right - xc) + 0.5f, 0f, 1f);
            float cov = MathF.Min(covX, covY);
            if (cov <= 0f) continue;
            Color c = color.ScaleAlpha(cov * opacity);
            if (c.A > 0) BlendPixel(buffer, rowOff + (px << 2), c);
        }
    }
}
