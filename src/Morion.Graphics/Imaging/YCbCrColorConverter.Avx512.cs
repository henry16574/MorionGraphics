using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class YCbCrColorConverter
{
    /// <summary>
    /// AVX-512BW 32-像素/迭代 4:4:4 YCbCr → RGBA（與 AVX2／純量使用完全相同之定點係數與捨入，100% 位元級一致）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Convert444RowToRgbaAvx512(
        int width,
        ref byte yRowRef, ref byte cbRowRef, ref byte crRowRef, ref byte dstRowRef)
    {
        Vector512<short> v128 = Vector512.Create((short)128);
        Vector512<short> vR22970 = Vector512.Create((short)22970);
        Vector512<short> vGcbNeg5638 = Vector512.Create((short)-5638);
        Vector512<short> vGcrNeg11700 = Vector512.Create((short)-11700);
        Vector512<short> vB29032 = Vector512.Create((short)29032);
        Vector512<short> v8 = Vector512.Create((short)8);
        Vector128<byte> vAlpha = Vector128.Create((byte)255);

        int x = 0;
        for (; x + 32 <= width; x += 32)
        {
            Vector512<short> cb32 = Avx512BW.Subtract(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref Unsafe.Add(ref cbRowRef, x))), v128);
            Vector512<short> cr32 = Avx512BW.Subtract(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref Unsafe.Add(ref crRowRef, x))), v128);
            Store32YCbCrToRgbaAvx512(
                ref yRowRef, x, cb32, cr32, ref dstRowRef,
                vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8, vAlpha);
        }
        return x;
    }

    /// <summary>
    /// AVX-512BW 32-像素/迭代（16 色度樣本）4:2:0 IJG fancy upsample → RGBA（與 AVX2／純量 100% 位元級一致）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Convert420RowToRgbaAvx512(
        int width, int cw, int cbMaxRow, int crMaxRow, int cbLen, int crLen,
        ref byte yRowRef, ref byte cb0Ref, ref byte cb1Ref, ref byte cr0Ref, ref byte cr1Ref, ref byte dstRowRef)
    {
        int kMax = Math.Min(
            Math.Min(cw - 17, (width - 32) >> 1),
            Math.Min((cbLen - cbMaxRow) - 18, (crLen - crMaxRow) - 18));
        if (kMax < 1) return 0;

        Convert420PixelScalar(0, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
        Convert420PixelScalar(1, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);

        Vector256<short> v7 = Vector256.Create((short)7);
        Vector256<short> v8_256 = Vector256.Create((short)8);
        Vector256<short> v128_256 = Vector256.Create((short)128);
        Vector512<short> v8 = Vector512.Create((short)8);
        Vector512<short> vR22970 = Vector512.Create((short)22970);
        Vector512<short> vGcbNeg5638 = Vector512.Create((short)-5638);
        Vector512<short> vGcrNeg11700 = Vector512.Create((short)-11700);
        Vector512<short> vB29032 = Vector512.Create((short)29032);
        Vector128<byte> vAlpha = Vector128.Create((byte)255);

        int k = 1;
        for (; k <= kMax; k += 16)
        {
            Vector256<short> u0L = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb0Ref, k - 1)));
            Vector256<short> u0C = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb0Ref, k)));
            Vector256<short> u0R = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb0Ref, k + 1)));
            Vector256<short> u1L = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb1Ref, k - 1)));
            Vector256<short> u1C = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb1Ref, k)));
            Vector256<short> u1R = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cb1Ref, k + 1)));

            Vector256<short> vuL = (u0L + u0L + u0L) + u1L;
            Vector256<short> vuC = (u0C + u0C + u0C) + u1C;
            Vector256<short> vuR = (u0R + u0R + u0R) + u1R;
            Vector256<short> vuC3 = vuC + vuC + vuC;
            Vector256<short> uEven = Avx2.ShiftRightArithmetic(vuC3 + vuL + v8_256, 4) - v128_256;
            Vector256<short> uOdd = Avx2.ShiftRightArithmetic(vuC3 + vuR + v7, 4) - v128_256;

            Vector256<short> v0L = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr0Ref, k - 1)));
            Vector256<short> v0C = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr0Ref, k)));
            Vector256<short> v0R = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr0Ref, k + 1)));
            Vector256<short> v1L = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr1Ref, k - 1)));
            Vector256<short> v1C = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr1Ref, k)));
            Vector256<short> v1R = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cr1Ref, k + 1)));

            Vector256<short> vvL = (v0L + v0L + v0L) + v1L;
            Vector256<short> vvC = (v0C + v0C + v0C) + v1C;
            Vector256<short> vvR = (v0R + v0R + v0R) + v1R;
            Vector256<short> vvC3 = vvC + vvC + vvC;
            Vector256<short> vEven = Avx2.ShiftRightArithmetic(vvC3 + vvL + v8_256, 4) - v128_256;
            Vector256<short> vOdd = Avx2.ShiftRightArithmetic(vvC3 + vvR + v7, 4) - v128_256;

            Vector256<short> cbLo = Vector256.Create(
                Sse2.UnpackLow(uEven.GetLower(), uOdd.GetLower()),
                Sse2.UnpackHigh(uEven.GetLower(), uOdd.GetLower()));
            Vector256<short> cbHi = Vector256.Create(
                Sse2.UnpackLow(uEven.GetUpper(), uOdd.GetUpper()),
                Sse2.UnpackHigh(uEven.GetUpper(), uOdd.GetUpper()));
            Vector256<short> crLo = Vector256.Create(
                Sse2.UnpackLow(vEven.GetLower(), vOdd.GetLower()),
                Sse2.UnpackHigh(vEven.GetLower(), vOdd.GetLower()));
            Vector256<short> crHi = Vector256.Create(
                Sse2.UnpackLow(vEven.GetUpper(), vOdd.GetUpper()),
                Sse2.UnpackHigh(vEven.GetUpper(), vOdd.GetUpper()));

            Store32YCbCrToRgbaAvx512(
                ref yRowRef, k * 2,
                Vector512.Create(cbLo, cbHi), Vector512.Create(crLo, crHi),
                ref dstRowRef, vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8, vAlpha);
        }

        return k * 2;
    }

    /// <summary>
    /// AVX-512BW 32-像素/迭代（16 色度樣本）4:2:2 IJG fancy upsample → RGBA（與 AVX2／純量 100% 位元級一致）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Convert422RowToRgbaAvx512(
        int width, int cw, int cbRow, int crRow, int cbLen, int crLen,
        ref byte yRowRef, ref byte cbRef, ref byte crRef, ref byte dstRowRef)
    {
        int kMax = Math.Min(
            Math.Min(cw - 17, (width - 32) >> 1),
            Math.Min((cbLen - cbRow) - 18, (crLen - crRow) - 18));
        if (kMax < 1) return 0;

        Convert422PixelScalar(0, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
        Convert422PixelScalar(1, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);

        Vector256<short> v1 = Vector256.Create((short)1);
        Vector256<short> v2 = Vector256.Create((short)2);
        Vector256<short> v128_256 = Vector256.Create((short)128);
        Vector512<short> v8 = Vector512.Create((short)8);
        Vector512<short> vR22970 = Vector512.Create((short)22970);
        Vector512<short> vGcbNeg5638 = Vector512.Create((short)-5638);
        Vector512<short> vGcrNeg11700 = Vector512.Create((short)-11700);
        Vector512<short> vB29032 = Vector512.Create((short)29032);
        Vector128<byte> vAlpha = Vector128.Create((byte)255);

        int k = 1;
        for (; k <= kMax; k += 16)
        {
            Vector256<short> uL = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRef, k - 1)));
            Vector256<short> uC = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRef, k)));
            Vector256<short> uR = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRef, k + 1)));
            Vector256<short> uC3 = uC + uC + uC;
            Vector256<short> uEven = Avx2.ShiftRightArithmetic(uC3 + uL + v1, 2) - v128_256;
            Vector256<short> uOdd = Avx2.ShiftRightArithmetic(uC3 + uR + v2, 2) - v128_256;

            Vector256<short> vL = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRef, k - 1)));
            Vector256<short> vC = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRef, k)));
            Vector256<short> vR = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRef, k + 1)));
            Vector256<short> vC3 = vC + vC + vC;
            Vector256<short> vEven = Avx2.ShiftRightArithmetic(vC3 + vL + v1, 2) - v128_256;
            Vector256<short> vOdd = Avx2.ShiftRightArithmetic(vC3 + vR + v2, 2) - v128_256;

            Vector256<short> cbLo = Vector256.Create(
                Sse2.UnpackLow(uEven.GetLower(), uOdd.GetLower()),
                Sse2.UnpackHigh(uEven.GetLower(), uOdd.GetLower()));
            Vector256<short> cbHi = Vector256.Create(
                Sse2.UnpackLow(uEven.GetUpper(), uOdd.GetUpper()),
                Sse2.UnpackHigh(uEven.GetUpper(), uOdd.GetUpper()));
            Vector256<short> crLo = Vector256.Create(
                Sse2.UnpackLow(vEven.GetLower(), vOdd.GetLower()),
                Sse2.UnpackHigh(vEven.GetLower(), vOdd.GetLower()));
            Vector256<short> crHi = Vector256.Create(
                Sse2.UnpackLow(vEven.GetUpper(), vOdd.GetUpper()),
                Sse2.UnpackHigh(vEven.GetUpper(), vOdd.GetUpper()));

            Store32YCbCrToRgbaAvx512(
                ref yRowRef, k * 2,
                Vector512.Create(cbLo, cbHi), Vector512.Create(crLo, crHi),
                ref dstRowRef, vR22970, vGcbNeg5638, vGcrNeg11700, vB29032, v8, vAlpha);
        }

        return k * 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store32YCbCrToRgbaAvx512(
        ref byte yRowRef, int px,
        Vector512<short> cb32, Vector512<short> cr32,
        ref byte dstRowRef,
        Vector512<short> vR22970, Vector512<short> vGcbNeg5638, Vector512<short> vGcrNeg11700,
        Vector512<short> vB29032, Vector512<short> v8, Vector128<byte> vAlpha)
    {
        Vector512<short> y32 = Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px)));
        Vector512<short> cbS = Avx512BW.ShiftLeftLogical(cb32, 6);
        Vector512<short> crS = Avx512BW.ShiftLeftLogical(cr32, 6);

        Vector512<short> r32 = y32 + Avx512BW.ShiftRightArithmetic(Avx512BW.MultiplyHigh(crS, vR22970) + v8, 4);
        Vector512<short> g32 = y32 + Avx512BW.ShiftRightArithmetic(Avx512BW.MultiplyHigh(cbS, vGcbNeg5638) + Avx512BW.MultiplyHigh(crS, vGcrNeg11700) + v8, 4);
        Vector512<short> b32 = y32 + Avx512BW.ShiftRightArithmetic(Avx512BW.MultiplyHigh(cbS, vB29032) + v8, 4);

        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        PackAndStore16Rgba(r32.GetLower(), g32.GetLower(), b32.GetLower(), vAlpha, ref outPtr, 0);
        PackAndStore16Rgba(r32.GetUpper(), g32.GetUpper(), b32.GetUpper(), vAlpha, ref outPtr, 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PackAndStore16Rgba(
        Vector256<short> r16, Vector256<short> g16, Vector256<short> b16,
        Vector128<byte> vAlpha, ref byte outPtr, int byteOffset)
    {
        Vector128<byte> r8 = Sse2.PackUnsignedSaturate(r16.GetLower(), r16.GetUpper());
        Vector128<byte> g8 = Sse2.PackUnsignedSaturate(g16.GetLower(), g16.GetUpper());
        Vector128<byte> b8 = Sse2.PackUnsignedSaturate(b16.GetLower(), b16.GetUpper());

        Vector128<byte> rgLo = Sse2.UnpackLow(r8, g8);
        Vector128<byte> rgHi = Sse2.UnpackHigh(r8, g8);
        Vector128<byte> baLo = Sse2.UnpackLow(b8, vAlpha);
        Vector128<byte> baHi = Sse2.UnpackHigh(b8, vAlpha);

        Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, (nuint)byteOffset);
        Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, (nuint)(byteOffset + 16));
        Sse2.UnpackLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, (nuint)(byteOffset + 32));
        Sse2.UnpackHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, (nuint)(byteOffset + 48));
    }
}
