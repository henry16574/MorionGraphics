using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

public static partial class PixelBlender
{
    /// <summary>
    /// 2D 軸對齊矩形混合快速路徑：將 SIMD 常數廣播外提至全矩形一次，
    /// 並對 <see cref="BlendMode.Multiply"/>、<see cref="BlendMode.Screen"/> 與 <see cref="BlendMode.Overlay"/>
    /// 啟用 AVX-512BW 16-像素／AVX2 8-像素／跨平台 <see cref="Vector128{T}"/> 4-像素高速整數向量化。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendSolidRectRows(
        byte[] buffer,
        int stridePx,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        Color src,
        BlendMode mode)
    {
        int count = xEnd - xStart;
        if (count <= 0 || yEnd <= yStart) return;

        long spanEndBytes = (long)xEnd << 2;
        if (stridePx < 0 || xStart < 0 || yStart < 0 || spanEndBytes > buffer.Length)
        {
            ThrowInvalidSpanArgs();
        }
        long rowStrideLong = (long)stridePx << 2;
        if (rowStrideLong == 0)
        {
            if (yEnd > 1) ThrowInvalidSpanArgs();
        }
        else if (yEnd - 1 > (buffer.Length - spanEndBytes) / rowStrideLong)
        {
            ThrowInvalidSpanArgs();
        }

        switch (mode)
        {
            case BlendMode.Dst:
                return;

            case BlendMode.SrcOver:
                SoftwareGraphicsRasterizer.BlendSolidRectRows(buffer, stridePx, xStart, xEnd, yStart, yEnd, src);
                return;

            case BlendMode.Clear:
            {
                int rowStride = stridePx << 2;
                int xOff = xStart << 2;
                int spanBytes = count << 2;
                for (int py = yStart; py < yEnd; py++)
                    buffer.AsSpan((py * rowStride) + xOff, spanBytes).Clear();
                return;
            }

            case BlendMode.Src:
            {
                int rowStride = stridePx << 2;
                int xOff = xStart << 2;
                int spanBytes = count << 2;
                if (BitConverter.IsLittleEndian)
                {
                    uint packed = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
                    for (int py = yStart; py < yEnd; py++)
                        MemoryMarshal.Cast<byte, uint>(buffer.AsSpan((py * rowStride) + xOff, spanBytes)).Fill(packed);
                }
                else
                {
                    for (int py = yStart; py < yEnd; py++)
                    {
                        Span<byte> rowSpan = buffer.AsSpan((py * rowStride) + xOff, spanBytes);
                        for (int k = 0; k < rowSpan.Length; k += 4)
                        {
                            rowSpan[k] = src.R;
                            rowSpan[k + 1] = src.G;
                            rowSpan[k + 2] = src.B;
                            rowSpan[k + 3] = src.A;
                        }
                    }
                }
                return;
            }
        }

        if (src.A == 0)
        {
            if (mode == BlendMode.Modulate)
            {
                int rowStride = stridePx << 2;
                int xOff = xStart << 2;
                int spanBytes = count << 2;
                for (int py = yStart; py < yEnd; py++)
                    buffer.AsSpan((py * rowStride) + xOff, spanBytes).Clear();
            }
            return;
        }

        if (Avx512BW.IsSupported && BitConverter.IsLittleEndian && count >= 16)
        {
            switch (mode)
            {
                case BlendMode.Multiply:
                    BlendRectAvx512Multiply(buffer, stridePx, xStart, xEnd, yStart, yEnd, src);
                    return;
                case BlendMode.Screen:
                    BlendRectAvx512Screen(buffer, stridePx, xStart, xEnd, yStart, yEnd, src);
                    return;
                case BlendMode.Overlay:
                    BlendRectAvx512Overlay(buffer, stridePx, xStart, xEnd, yStart, yEnd, src);
                    return;
            }
        }

        if (Avx2.IsSupported && BitConverter.IsLittleEndian && count >= 8)
        {
            switch (mode)
            {
                case BlendMode.Multiply:
                    BlendRectAvx2Hoisted(buffer, stridePx, xStart, xEnd, yStart, yEnd, src, BlendMode.Multiply);
                    return;
                case BlendMode.Screen:
                    BlendRectAvx2Hoisted(buffer, stridePx, xStart, xEnd, yStart, yEnd, src, BlendMode.Screen);
                    return;
                case BlendMode.Overlay:
                    BlendRectAvx2Hoisted(buffer, stridePx, xStart, xEnd, yStart, yEnd, src, BlendMode.Overlay);
                    return;
            }
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && count >= 4 &&
            mode is BlendMode.Multiply or BlendMode.Screen or BlendMode.Overlay)
        {
            BlendRectVector128Hoisted(buffer, stridePx, xStart, xEnd, yStart, yEnd, src, mode);
            return;
        }

        int strideBytes = stridePx << 2;
        for (int py = yStart; py < yEnd; py++)
            BlendSolidSpan(buffer, py * strideBytes, xStart, xEnd, src, mode);
    }

    private static void BlendRectAvx512Multiply(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src)
    {
        int count = xEnd - xStart;
        int rowStride = stridePx << 2;
        int xByteOff = xStart << 2;
        int simdEnd = count - 15;
        bool fullAlpha = src.A == 255;

        Vector512<ushort> sVec = CreateRgbaU16Vector512(src.R, src.G, src.B, 255);
        Vector512<ushort> vSa = Vector512.Create((ushort)src.A);
        Vector512<ushort> vInvSa = Vector512.Create((ushort)(255 - src.A));
        Vector512<ushort> v128 = Vector512.Create((ushort)128);
        Vector512<byte> zero = Vector512<byte>.Zero;
        Vector512<byte> maskRgb255 = Vector512.Create(0x00FFFFFFu).AsByte();
        Vector512<byte> allFF = Vector512.Create((byte)0xFF);
        Vector512<byte> alphaFF = Vector512.Create(0xFF000000u).AsByte();
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = yStart; py < yEnd; py++)
        {
            int rowOff = py * rowStride;
            ref byte rowRef = ref Unsafe.Add(ref bufBase, rowOff + xByteOff);
            int i = 0;
            for (; i < simdEnd; i += 16)
            {
                ref byte p = ref Unsafe.Add(ref rowRef, i << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref p);
                if (Avx512BW.CompareEqual(Avx512BW.Or(dst, maskRgb255), allFF).ExtractMostSignificantBits() != ulong.MaxValue)
                {
                    BlendSolidSpan(buffer, rowOff, xStart + i, xStart + i + 16, src, BlendMode.Multiply);
                    continue;
                }

                Vector512<ushort> dLo = Avx512BW.UnpackLow(dst, zero).AsUInt16();
                Vector512<ushort> dHi = Avx512BW.UnpackHigh(dst, zero).AsUInt16();
                Vector512<ushort> bLo = Div255Avx512(Avx512BW.MultiplyLow(dLo, sVec), v128);
                Vector512<ushort> bHi = Div255Avx512(Avx512BW.MultiplyLow(dHi, sVec), v128);
                if (!fullAlpha)
                {
                    bLo = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dLo, vInvSa), Avx512BW.MultiplyLow(bLo, vSa)), v128);
                    bHi = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dHi, vInvSa), Avx512BW.MultiplyLow(bHi, vSa)), v128);
                }
                Avx512BW.Or(Avx512BW.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
            }
            if (i < count)
                BlendSolidSpan(buffer, rowOff, xStart + i, xEnd, src, BlendMode.Multiply);
        }
    }

    private static void BlendRectAvx512Screen(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src)
    {
        int count = xEnd - xStart;
        int rowStride = stridePx << 2;
        int xByteOff = xStart << 2;
        int simdEnd = count - 15;
        bool fullAlpha = src.A == 255;

        Vector512<ushort> sVec = CreateRgbaU16Vector512(src.R, src.G, src.B, 255);
        Vector512<ushort> vSa = Vector512.Create((ushort)src.A);
        Vector512<ushort> vInvSa = Vector512.Create((ushort)(255 - src.A));
        Vector512<ushort> v128 = Vector512.Create((ushort)128);
        Vector512<byte> zero = Vector512<byte>.Zero;
        Vector512<byte> maskRgb255 = Vector512.Create(0x00FFFFFFu).AsByte();
        Vector512<byte> allFF = Vector512.Create((byte)0xFF);
        Vector512<byte> alphaFF = Vector512.Create(0xFF000000u).AsByte();
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = yStart; py < yEnd; py++)
        {
            int rowOff = py * rowStride;
            ref byte rowRef = ref Unsafe.Add(ref bufBase, rowOff + xByteOff);
            int i = 0;
            for (; i < simdEnd; i += 16)
            {
                ref byte p = ref Unsafe.Add(ref rowRef, i << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref p);
                if (Avx512BW.CompareEqual(Avx512BW.Or(dst, maskRgb255), allFF).ExtractMostSignificantBits() != ulong.MaxValue)
                {
                    BlendSolidSpan(buffer, rowOff, xStart + i, xStart + i + 16, src, BlendMode.Screen);
                    continue;
                }

                Vector512<ushort> dLo = Avx512BW.UnpackLow(dst, zero).AsUInt16();
                Vector512<ushort> dHi = Avx512BW.UnpackHigh(dst, zero).AsUInt16();
                Vector512<ushort> bLo = Avx512BW.Subtract(Avx512BW.Add(dLo, sVec), Div255Avx512(Avx512BW.MultiplyLow(dLo, sVec), v128));
                Vector512<ushort> bHi = Avx512BW.Subtract(Avx512BW.Add(dHi, sVec), Div255Avx512(Avx512BW.MultiplyLow(dHi, sVec), v128));
                if (!fullAlpha)
                {
                    bLo = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dLo, vInvSa), Avx512BW.MultiplyLow(bLo, vSa)), v128);
                    bHi = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dHi, vInvSa), Avx512BW.MultiplyLow(bHi, vSa)), v128);
                }
                Avx512BW.Or(Avx512BW.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
            }
            if (i < count)
                BlendSolidSpan(buffer, rowOff, xStart + i, xEnd, src, BlendMode.Screen);
        }
    }

    private static void BlendRectAvx512Overlay(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src)
    {
        int count = xEnd - xStart;
        int rowStride = stridePx << 2;
        int xByteOff = xStart << 2;
        int simdEnd = count - 15;
        bool fullAlpha = src.A == 255;

        Vector512<ushort> sVec = CreateRgbaU16Vector512(src.R, src.G, src.B, 255);
        Vector512<ushort> invSVec = CreateRgbaU16Vector512(255 - src.R, 255 - src.G, 255 - src.B, 0);
        Vector512<ushort> vSa = Vector512.Create((ushort)src.A);
        Vector512<ushort> vInvSa = Vector512.Create((ushort)(255 - src.A));
        Vector512<ushort> v128 = Vector512.Create((ushort)128);
        Vector512<ushort> v255 = Vector512.Create((ushort)255);
        Vector512<short> v127 = Vector512.Create((short)127);
        Vector512<byte> zero = Vector512<byte>.Zero;
        Vector512<byte> maskRgb255 = Vector512.Create(0x00FFFFFFu).AsByte();
        Vector512<byte> allFF = Vector512.Create((byte)0xFF);
        Vector512<byte> alphaFF = Vector512.Create(0xFF000000u).AsByte();
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = yStart; py < yEnd; py++)
        {
            int rowOff = py * rowStride;
            ref byte rowRef = ref Unsafe.Add(ref bufBase, rowOff + xByteOff);
            int i = 0;
            for (; i < simdEnd; i += 16)
            {
                ref byte p = ref Unsafe.Add(ref rowRef, i << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref p);
                if (Avx512BW.CompareEqual(Avx512BW.Or(dst, maskRgb255), allFF).ExtractMostSignificantBits() != ulong.MaxValue)
                {
                    BlendSolidSpan(buffer, rowOff, xStart + i, xStart + i + 16, src, BlendMode.Overlay);
                    continue;
                }

                Vector512<ushort> dLo = Avx512BW.UnpackLow(dst, zero).AsUInt16();
                Vector512<ushort> dHi = Avx512BW.UnpackHigh(dst, zero).AsUInt16();

                Vector512<ushort> lo1 = Div255Avx512(Avx512BW.MultiplyLow(Avx512BW.ShiftLeftLogical(dLo, 1), sVec), v128);
                Vector512<ushort> lo2 = Avx512BW.Subtract(v255, Div255Avx512(Avx512BW.MultiplyLow(Avx512BW.ShiftLeftLogical(Avx512BW.Subtract(v255, dLo), 1), invSVec), v128));
                Vector512<ushort> bLo = Vector512.ConditionalSelect(Avx512BW.CompareGreaterThan(dLo.AsInt16(), v127).AsUInt16(), lo2, lo1);

                Vector512<ushort> hi1 = Div255Avx512(Avx512BW.MultiplyLow(Avx512BW.ShiftLeftLogical(dHi, 1), sVec), v128);
                Vector512<ushort> hi2 = Avx512BW.Subtract(v255, Div255Avx512(Avx512BW.MultiplyLow(Avx512BW.ShiftLeftLogical(Avx512BW.Subtract(v255, dHi), 1), invSVec), v128));
                Vector512<ushort> bHi = Vector512.ConditionalSelect(Avx512BW.CompareGreaterThan(dHi.AsInt16(), v127).AsUInt16(), hi2, hi1);

                if (!fullAlpha)
                {
                    bLo = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dLo, vInvSa), Avx512BW.MultiplyLow(bLo, vSa)), v128);
                    bHi = Div255Avx512(Avx512BW.Add(Avx512BW.MultiplyLow(dHi, vInvSa), Avx512BW.MultiplyLow(bHi, vSa)), v128);
                }
                Avx512BW.Or(Avx512BW.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
            }
            if (i < count)
                BlendSolidSpan(buffer, rowOff, xStart + i, xEnd, src, BlendMode.Overlay);
        }
    }

    private static void BlendRectAvx2Hoisted(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src, BlendMode mode)
    {
        int count = xEnd - xStart;
        int rowStride = stridePx << 2;
        int xByteOff = xStart << 2;
        int simdEnd = count - 7;
        bool fullAlpha = src.A == 255;

        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> invSVec = CreateRgbaU16Vector(255 - src.R, 255 - src.G, 255 - src.B, 0);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<ushort> v255 = Vector256.Create((ushort)255);
        Vector256<short> v127 = Vector256.Create((short)127);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (int py = yStart; py < yEnd; py++)
        {
            int rowOff = py * rowStride;
            ref byte rowRef = ref Unsafe.Add(ref bufBase, rowOff + xByteOff);
            int i = 0;
            for (; i < simdEnd; i += 8)
            {
                ref byte p = ref Unsafe.Add(ref rowRef, i << 2);
                Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
                {
                    if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                    BlendW3CAvx2Translucent8(ref p, dst, in tv, mode);
                    continue;
                }

                Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
                Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
                Vector256<ushort> bLo, bHi;
                if (mode == BlendMode.Multiply)
                {
                    bLo = Div255Avx2(Avx2.MultiplyLow(dLo, sVec), v128);
                    bHi = Div255Avx2(Avx2.MultiplyLow(dHi, sVec), v128);
                }
                else if (mode == BlendMode.Screen)
                {
                    bLo = Avx2.Subtract(Avx2.Add(dLo, sVec), Div255Avx2(Avx2.MultiplyLow(dLo, sVec), v128));
                    bHi = Avx2.Subtract(Avx2.Add(dHi, sVec), Div255Avx2(Avx2.MultiplyLow(dHi, sVec), v128));
                }
                else
                {
                    Vector256<ushort> lo1 = Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(dLo, 1), sVec), v128);
                    Vector256<ushort> lo2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(Avx2.Subtract(v255, dLo), 1), invSVec), v128));
                    bLo = Avx2.BlendVariable(lo1.AsByte(), lo2.AsByte(), Avx2.CompareGreaterThan(dLo.AsInt16(), v127).AsByte()).AsUInt16();

                    Vector256<ushort> hi1 = Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(dHi, 1), sVec), v128);
                    Vector256<ushort> hi2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(Avx2.Subtract(v255, dHi), 1), invSVec), v128));
                    bHi = Avx2.BlendVariable(hi1.AsByte(), hi2.AsByte(), Avx2.CompareGreaterThan(dHi.AsInt16(), v127).AsByte()).AsUInt16();
                }

                if (!fullAlpha)
                {
                    bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                    bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
                }
                Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
            }
            if (i < count)
                BlendSolidSpan(buffer, rowOff, xStart + i, xEnd, src, mode);
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 4-像素外提矩形混合快速路徑（Multiply / Screen / Overlay）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendRectVector128Hoisted(
        byte[] buffer, int stridePx, int xStart, int xEnd, int yStart, int yEnd, Color src, BlendMode mode)
    {
        int count = xEnd - xStart;
        int rowStride = stridePx << 2;
        int xByteOff = xStart << 2;
        int simdEnd = count - 3;
        bool fullAlpha = src.A == 255;

        Vector128<ushort> sVec = CreateRgbaU16Vector128(src.R, src.G, src.B, 255);
        Vector128<ushort> invSVec = CreateRgbaU16Vector128(255 - src.R, 255 - src.G, 255 - src.B, 0);
        Vector128<ushort> vSa = Vector128.Create((ushort)src.A);
        Vector128<ushort> vInvSa = Vector128.Create((ushort)(255 - src.A));
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Vector128<ushort> v255 = Vector128.Create((ushort)255);
        Vector128<short> v127 = Vector128.Create((short)127);
        Vector128<uint> alphaFF = Vector128.Create(0xFF000000u);
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = yStart; py < yEnd; py++)
        {
            int rowOff = py * rowStride;
            ref byte rowRef = ref Unsafe.Add(ref bufBase, rowOff + xByteOff);
            int i = 0;
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref rowRef, i << 2);
                Vector128<byte> dst = Vector128.LoadUnsafe(ref p);
                if (!Vector128.EqualsAll(dst.AsUInt32() & alphaFF, alphaFF))
                {
                    BlendW3CScalarRange(buffer, ref rowRef, rowOff + xByteOff, i, i + 4, src, mode);
                    continue;
                }

                Vector128<ushort> dLo = Vector128.WidenLower(dst);
                Vector128<ushort> dHi = Vector128.WidenUpper(dst);
                Vector128<ushort> bLo, bHi;
                if (mode == BlendMode.Multiply)
                {
                    bLo = Div255Vec128(dLo * sVec, v128);
                    bHi = Div255Vec128(dHi * sVec, v128);
                }
                else if (mode == BlendMode.Screen)
                {
                    bLo = (dLo + sVec) - Div255Vec128(dLo * sVec, v128);
                    bHi = (dHi + sVec) - Div255Vec128(dHi * sVec, v128);
                }
                else
                {
                    Vector128<ushort> lo1 = Div255Vec128((dLo << 1) * sVec, v128);
                    Vector128<ushort> lo2 = v255 - Div255Vec128(((v255 - dLo) << 1) * invSVec, v128);
                    bLo = Vector128.ConditionalSelect(Vector128.GreaterThan(dLo.AsInt16(), v127).AsUInt16(), lo2, lo1);

                    Vector128<ushort> hi1 = Div255Vec128((dHi << 1) * sVec, v128);
                    Vector128<ushort> hi2 = v255 - Div255Vec128(((v255 - dHi) << 1) * invSVec, v128);
                    bHi = Vector128.ConditionalSelect(Vector128.GreaterThan(dHi.AsInt16(), v127).AsUInt16(), hi2, hi1);
                }

                if (!fullAlpha)
                {
                    bLo = Div255Vec128((dLo * vInvSa) + (bLo * vSa), v128);
                    bHi = Div255Vec128((dHi * vInvSa) + (bHi * vSa), v128);
                }
                (Vector128.Narrow(bLo, bHi).AsUInt32() | alphaFF).AsByte().StoreUnsafe(ref p);
            }
            if (i < count)
                BlendW3CScalarRange(buffer, ref rowRef, rowOff + xByteOff, i, count, src, mode);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> CreateRgbaU16Vector512(int r, int g, int b, int a)
    {
        ulong pixel = (ushort)r | ((ulong)(ushort)g << 16) | ((ulong)(ushort)b << 32) | ((ulong)(ushort)a << 48);
        return Vector512.Create(pixel).AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Div255Avx512(Vector512<ushort> x, Vector512<ushort> v128)
    {
        Vector512<ushort> t = Avx512BW.Add(x, v128);
        return Avx512BW.ShiftRightLogical(Avx512BW.Add(t, Avx512BW.ShiftRightLogical(t, 8)), 8);
    }
}
