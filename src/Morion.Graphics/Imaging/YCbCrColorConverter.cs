using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>AVX2 / ARM64 AdvSimd 定點 YCbCr 4:4:4 / 4:2:0 / 4:2:2 雙線性色度升採樣 (IJG fancy upsample) → RGBA 色彩轉換核心。</summary>
internal static partial class YCbCrColorConverter
{
    public static void Convert444RowToRgba(
        int y, int width,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        int dstRow = y * width * 4;
        int yRow = y * yStride;
        int cbRow = y * cbStride;
        int crRow = y * crStride;
        int x = 0;

        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), yRow);
        ref byte cbRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), cbRow);
        ref byte crRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), crRow);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow);

        if (Avx512BW.IsSupported && width >= 32)
        {
            x = Convert444RowToRgbaAvx512(width, ref yRowRef, ref cbRowRef, ref crRowRef, ref dstRowRef);
        }
        else if (Avx2.IsSupported && Sse41.IsSupported && width >= 16)
        {
            Vector256<short> v128 = Vector256.Create((short)128);
            Vector256<short> vR22970 = Vector256.Create((short)22970);
            Vector256<short> vGcbNeg5638 = Vector256.Create((short)-5638);
            Vector256<short> vGcrNeg11700 = Vector256.Create((short)-11700);
            Vector256<short> vB29032 = Vector256.Create((short)29032);
            Vector256<short> v8_256 = Vector256.Create((short)8);
            Vector128<byte> vAlpha = Vector128.Create((byte)255);

            for (; x + 16 <= width; x += 16)
            {
                Vector256<short> cb16 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRowRef, x))) - v128;
                Vector256<short> cr16 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRowRef, x))) - v128;
                Store16YCbCrToRgbaAvx2(
                    ref yRowRef, x, cb16, cr16, ref dstRowRef,
                    vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8_256, vAlpha);
            }
        }
        else if (AdvSimd.Arm64.IsSupported && width >= 8)
        {
            x = Convert444RowToRgbaAdvSimd(width, ref yRowRef, ref cbRowRef, ref crRowRef, ref dstRowRef);
        }
        else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 8)
        {
            x = Convert444RowToRgbaVector128(width, ref yRowRef, ref cbRowRef, ref crRowRef, ref dstRowRef);
        }

        for (; x < width; x++)
        {
            ConvertPixelScalar(
                Unsafe.Add(ref yRowRef, x),
                Unsafe.Add(ref cbRowRef, x),
                Unsafe.Add(ref crRowRef, x),
                ref Unsafe.Add(ref dstRowRef, x * 4));
        }
    }

    public static void Convert420RowToRgba(
        int y, int width, int height,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        int dstRow = y * width * 4;
        int yRow = y * yStride;
        int cw = (width + 1) >> 1;
        int ch = (height + 1) >> 1;
        int cy = y >> 1;
        int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
        int cbRow0 = cy * cbStride;
        int cbRow1 = cyAdj * cbStride;
        int crRow0 = cy * crStride;
        int crRow1 = cyAdj * crStride;
        int x = 0;

        if (Avx512BW.IsSupported && width >= 34 && cw >= 18)
        {
            int cbMaxRow = Math.Max(cbRow0, cbRow1);
            int crMaxRow = Math.Max(crRow0, crRow1);
            x = Convert420RowToRgbaAvx512(
                width, cw, cbMaxRow, crMaxRow, cbPlane.Length, crPlane.Length,
                ref yPlane[yRow], ref cbPlane[cbRow0], ref cbPlane[cbRow1],
                ref crPlane[crRow0], ref crPlane[crRow1], ref rgba[dstRow]);
        }

        if (x == 0 && Avx2.IsSupported && Sse41.IsSupported && Ssse3.IsSupported && width >= 18 && cw >= 10)
        {
            int cbMaxRow = Math.Max(cbRow0, cbRow1);
            int crMaxRow = Math.Max(crRow0, crRow1);
            int kMax = Math.Min(
                Math.Min(cw - 9, (width - 16) >> 1),
                Math.Min((cbPlane.Length - cbMaxRow) - 15, (crPlane.Length - crMaxRow) - 15));

            if (kMax >= 1)
            {
                ref byte yRowRef = ref yPlane[yRow];
                ref byte cb0Ref = ref cbPlane[cbRow0];
                ref byte cb1Ref = ref cbPlane[cbRow1];
                ref byte cr0Ref = ref crPlane[crRow0];
                ref byte cr1Ref = ref crPlane[crRow1];
                ref byte dstRowRef = ref rgba[dstRow];

                Convert420PixelScalar(0, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
                Convert420PixelScalar(1, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);

                Vector128<short> v7 = Vector128.Create((short)7);
                Vector128<short> v8 = Vector128.Create((short)8);
                Vector128<short> v128 = Vector128.Create((short)128);
                Vector256<short> vR22970 = Vector256.Create((short)22970);
                Vector256<short> vGcbNeg5638 = Vector256.Create((short)-5638);
                Vector256<short> vGcrNeg11700 = Vector256.Create((short)-11700);
                Vector256<short> vB29032 = Vector256.Create((short)29032);
                Vector256<short> v8_256 = Vector256.Create((short)8);
                Vector128<byte> vAlpha = Vector128.Create((byte)255);

                int k = 1;
                for (; k <= kMax; k += 8)
                {
                    Vector256<short> u0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb0Ref, k - 1)));
                    Vector256<short> u1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb1Ref, k - 1)));
                    Vector256<short> vu = (u0 + u0 + u0) + u1;
                    Vector128<short> vuL = vu.GetLower();
                    Vector128<short> vuHi = vu.GetUpper();
                    Vector128<short> vuC = Ssse3.AlignRight(vuHi.AsByte(), vuL.AsByte(), 2).AsInt16();
                    Vector128<short> vuR = Ssse3.AlignRight(vuHi.AsByte(), vuL.AsByte(), 4).AsInt16();
                    Vector128<short> vuC3 = vuC + vuC + vuC;
                    Vector128<short> uEven = Sse2.ShiftRightArithmetic(vuC3 + vuL + v8, 4) - v128;
                    Vector128<short> uOdd = Sse2.ShiftRightArithmetic(vuC3 + vuR + v7, 4) - v128;
                    Vector256<short> cb16 = Vector256.Create(Sse2.UnpackLow(uEven, uOdd), Sse2.UnpackHigh(uEven, uOdd));

                    Vector256<short> v0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr0Ref, k - 1)));
                    Vector256<short> v1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr1Ref, k - 1)));
                    Vector256<short> vv = (v0 + v0 + v0) + v1;
                    Vector128<short> vvL = vv.GetLower();
                    Vector128<short> vvHi = vv.GetUpper();
                    Vector128<short> vvC = Ssse3.AlignRight(vvHi.AsByte(), vvL.AsByte(), 2).AsInt16();
                    Vector128<short> vvR = Ssse3.AlignRight(vvHi.AsByte(), vvL.AsByte(), 4).AsInt16();
                    Vector128<short> vvC3 = vvC + vvC + vvC;
                    Vector128<short> vEven = Sse2.ShiftRightArithmetic(vvC3 + vvL + v8, 4) - v128;
                    Vector128<short> vOdd = Sse2.ShiftRightArithmetic(vvC3 + vvR + v7, 4) - v128;
                    Vector256<short> cr16 = Vector256.Create(Sse2.UnpackLow(vEven, vOdd), Sse2.UnpackHigh(vEven, vOdd));

                    Store16YCbCrToRgbaAvx2(
                        ref yRowRef, k * 2, cb16, cr16, ref dstRowRef,
                        vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8_256, vAlpha);
                }

                x = k * 2;
            }
        }

        if (x == 0 && AdvSimd.Arm64.IsSupported && width >= 18 && cw >= 10)
        {
            x = Convert420RowToRgbaAdvSimd(y, width, height, yPlane, yStride, cbPlane, cbStride, crPlane, crStride, rgba);
        }

        if (x == 0 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 10 && cw >= 6)
        {
            x = Convert420RowToRgbaVector128(y, width, height, yPlane, yStride, cbPlane, cbStride, crPlane, crStride, rgba);
        }

        if (x < width)
        {
            ref byte yRowRef = ref yPlane[yRow];
            ref byte cb0Ref = ref cbPlane[cbRow0];
            ref byte cb1Ref = ref cbPlane[cbRow1];
            ref byte cr0Ref = ref crPlane[crRow0];
            ref byte cr1Ref = ref crPlane[crRow1];
            ref byte dstRowRef = ref rgba[dstRow];
            for (; x < width; x++)
            {
                Convert420PixelScalar(x, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
            }
        }
    }

    public static void Convert422RowToRgba(
        int y, int width,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        int dstRow = y * width * 4;
        int yRow = y * yStride;
        int cw = (width + 1) >> 1;
        int cbRow = y * cbStride;
        int crRow = y * crStride;
        int x = 0;

        if (Avx512BW.IsSupported && width >= 34 && cw >= 18)
        {
            x = Convert422RowToRgbaAvx512(
                width, cw, cbRow, crRow, cbPlane.Length, crPlane.Length,
                ref yPlane[yRow], ref cbPlane[cbRow], ref crPlane[crRow], ref rgba[dstRow]);
        }

        if (x == 0 && Avx2.IsSupported && Sse41.IsSupported && Ssse3.IsSupported && width >= 18 && cw >= 10)
        {
            int kMax = Math.Min(
                Math.Min(cw - 9, (width - 16) >> 1),
                Math.Min((cbPlane.Length - cbRow) - 15, (crPlane.Length - crRow) - 15));

            if (kMax >= 1)
            {
                ref byte yRowRef = ref yPlane[yRow];
                ref byte cbRef = ref cbPlane[cbRow];
                ref byte crRef = ref crPlane[crRow];
                ref byte dstRowRef = ref rgba[dstRow];

                Convert422PixelScalar(0, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
                Convert422PixelScalar(1, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);

                Vector128<short> v1 = Vector128.Create((short)1);
                Vector128<short> v2 = Vector128.Create((short)2);
                Vector128<short> v128 = Vector128.Create((short)128);
                Vector256<short> vR22970 = Vector256.Create((short)22970);
                Vector256<short> vGcbNeg5638 = Vector256.Create((short)-5638);
                Vector256<short> vGcrNeg11700 = Vector256.Create((short)-11700);
                Vector256<short> vB29032 = Vector256.Create((short)29032);
                Vector256<short> v8_256 = Vector256.Create((short)8);
                Vector128<byte> vAlpha = Vector128.Create((byte)255);

                int k = 1;
                for (; k <= kMax; k += 8)
                {
                    Vector256<short> u0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRef, k - 1)));
                    Vector128<short> uL = u0.GetLower();
                    Vector128<short> uHi = u0.GetUpper();
                    Vector128<short> uC = Ssse3.AlignRight(uHi.AsByte(), uL.AsByte(), 2).AsInt16();
                    Vector128<short> uR = Ssse3.AlignRight(uHi.AsByte(), uL.AsByte(), 4).AsInt16();
                    Vector128<short> uC3 = uC + uC + uC;
                    Vector128<short> uEven = Sse2.ShiftRightArithmetic(uC3 + uL + v1, 2) - v128;
                    Vector128<short> uOdd = Sse2.ShiftRightArithmetic(uC3 + uR + v2, 2) - v128;
                    Vector256<short> cb16 = Vector256.Create(Sse2.UnpackLow(uEven, uOdd), Sse2.UnpackHigh(uEven, uOdd));

                    Vector256<short> v0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRef, k - 1)));
                    Vector128<short> vL = v0.GetLower();
                    Vector128<short> vHi = v0.GetUpper();
                    Vector128<short> vC = Ssse3.AlignRight(vHi.AsByte(), vL.AsByte(), 2).AsInt16();
                    Vector128<short> vR = Ssse3.AlignRight(vHi.AsByte(), vL.AsByte(), 4).AsInt16();
                    Vector128<short> vC3 = vC + vC + vC;
                    Vector128<short> vEven = Sse2.ShiftRightArithmetic(vC3 + vL + v1, 2) - v128;
                    Vector128<short> vOdd = Sse2.ShiftRightArithmetic(vC3 + vR + v2, 2) - v128;
                    Vector256<short> cr16 = Vector256.Create(Sse2.UnpackLow(vEven, vOdd), Sse2.UnpackHigh(vEven, vOdd));

                    Store16YCbCrToRgbaAvx2(
                        ref yRowRef, k * 2, cb16, cr16, ref dstRowRef,
                        vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8_256, vAlpha);
                }

                x = k * 2;
            }
        }

        if (x == 0 && AdvSimd.Arm64.IsSupported && width >= 18 && cw >= 10)
        {
            x = Convert422RowToRgbaAdvSimd(y, width, yPlane, yStride, cbPlane, cbStride, crPlane, crStride, rgba);
        }

        if (x == 0 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 10 && cw >= 6)
        {
            x = Convert422RowToRgbaVector128(y, width, yPlane, yStride, cbPlane, cbStride, crPlane, crStride, rgba);
        }

        if (x < width)
        {
            ref byte yRowRef = ref yPlane[yRow];
            ref byte cbRef = ref cbPlane[cbRow];
            ref byte crRef = ref crPlane[crRow];
            ref byte dstRowRef = ref rgba[dstRow];
            for (; x < width; x++)
            {
                Convert422PixelScalar(x, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16YCbCrToRgbaAvx2(
        ref byte yRowRef, int px,
        Vector256<short> cb16, Vector256<short> cr16,
        ref byte dstRowRef,
        Vector256<short> vR22970, Vector256<short> vGcbNeg5638, Vector256<short> vGcrNeg11700,
        Vector256<short> vB29032, Vector256<short> v8_256, Vector128<byte> vAlpha)
    {
        Vector256<short> y16 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px)));
        Vector256<short> cbS = Avx2.ShiftLeftLogical(cb16, 6);
        Vector256<short> crS = Avx2.ShiftLeftLogical(cr16, 6);

        Vector256<short> r16 = y16 + Avx2.ShiftRightArithmetic(Avx2.MultiplyHigh(crS, vR22970) + v8_256, 4);
        Vector256<short> g16 = y16 + Avx2.ShiftRightArithmetic(Avx2.MultiplyHigh(cbS, vGcbNeg5638) + Avx2.MultiplyHigh(crS, vGcrNeg11700) + v8_256, 4);
        Vector256<short> b16 = y16 + Avx2.ShiftRightArithmetic(Avx2.MultiplyHigh(cbS, vB29032) + v8_256, 4);

        Vector128<byte> r8 = Sse2.PackUnsignedSaturate(r16.GetLower(), r16.GetUpper());
        Vector128<byte> g8 = Sse2.PackUnsignedSaturate(g16.GetLower(), g16.GetUpper());
        Vector128<byte> b8 = Sse2.PackUnsignedSaturate(b16.GetLower(), b16.GetUpper());

        Vector128<byte> rgLo = Sse2.UnpackLow(r8, g8);
        Vector128<byte> rgHi = Sse2.UnpackHigh(r8, g8);
        Vector128<byte> baLo = Sse2.UnpackLow(b8, vAlpha);
        Vector128<byte> baHi = Sse2.UnpackHigh(b8, vAlpha);

        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 0);
        Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 16);
        Sse2.UnpackLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 32);
        Sse2.UnpackHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert420PixelScalar(
        int x, int cw,
        ref byte yRowRef, ref byte cb0Ref, ref byte cb1Ref, ref byte cr0Ref, ref byte cr1Ref, ref byte dstRowRef)
    {
        int cx = x >> 1;
        bool isEven = (x & 1) == 0;
        int cxAdj = isEven ? Math.Max(0, cx - 1) : Math.Min(cw - 1, cx + 1);
        int bias = isEven ? 8 : 7;
        int cbVal = ((9 * Unsafe.Add(ref cb0Ref, cx)) + (3 * Unsafe.Add(ref cb0Ref, cxAdj)) + (3 * Unsafe.Add(ref cb1Ref, cx)) + Unsafe.Add(ref cb1Ref, cxAdj) + bias) >> 4;
        int crVal = ((9 * Unsafe.Add(ref cr0Ref, cx)) + (3 * Unsafe.Add(ref cr0Ref, cxAdj)) + (3 * Unsafe.Add(ref cr1Ref, cx)) + Unsafe.Add(ref cr1Ref, cxAdj) + bias) >> 4;
        ConvertPixelScalar(Unsafe.Add(ref yRowRef, x), (byte)cbVal, (byte)crVal, ref Unsafe.Add(ref dstRowRef, x * 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert422PixelScalar(
        int x, int cw,
        ref byte yRowRef, ref byte cbRef, ref byte crRef, ref byte dstRowRef)
    {
        int cx = x >> 1;
        bool isEven = (x & 1) == 0;
        int cxAdj = isEven ? Math.Max(0, cx - 1) : Math.Min(cw - 1, cx + 1);
        int bias = isEven ? 1 : 2;
        int cbVal = ((3 * Unsafe.Add(ref cbRef, cx)) + Unsafe.Add(ref cbRef, cxAdj) + bias) >> 2;
        int crVal = ((3 * Unsafe.Add(ref crRef, cx)) + Unsafe.Add(ref crRef, cxAdj) + bias) >> 2;
        ConvertPixelScalar(Unsafe.Add(ref yRowRef, x), (byte)cbVal, (byte)crVal, ref Unsafe.Add(ref dstRowRef, x * 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConvertPixelScalar(byte yByte, byte cbByte, byte crByte, ref byte dst)
    {
        int y = yByte;
        int cb = cbByte - 128;
        int cr = crByte - 128;
        int r = y + ((91881 * cr + 32768) >> 16);
        int g = y + ((-22554 * cb - 46802 * cr + 32768) >> 16);
        int b = y + ((116130 * cb + 32768) >> 16);
        uint rgba32 = (uint)(r < 0 ? 0 : (r > 255 ? 255 : r))
            | ((uint)(g < 0 ? 0 : (g > 255 ? 255 : g)) << 8)
            | ((uint)(b < 0 ? 0 : (b > 255 ? 255 : b)) << 16)
            | 0xFF000000u;
        Unsafe.WriteUnaligned(ref dst, rgba32);
    }
}
