using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Decoder
{
    /// <summary>
    /// RFC 6386 / libwebp BT.601 Limited-Range (TV range) YUV420 → RGBA8 批次列轉換：
    /// 採用單次 16-byte 色度視窗載入 + SSSE3 <c>AlignRight</c> + AVX2 <c>vpmaddwd</c>（1-μop 32-bit 精確乘加，
    /// 零 <c>vpmulld</c>、零 <c>vpermq</c> 跨通道重排），維持與標量 [9,3,3,1]/16 雙線性色度升採樣 100% 位元級一致。
    /// </summary>
    internal static void ConvertVp8Yuv420RowsToRgba(
        int startY, int endY, int width, int height,
        ReadOnlySpan<byte> yPlane, int yStride,
        ReadOnlySpan<byte> uPlane, int uStride,
        ReadOnlySpan<byte> vPlane, int vStride,
        Span<byte> rgba,
        bool hasTailPadding = false)
    {
        if (startY >= endY) return;

        int cw = (width + 1) >> 1;
        int ch = (height + 1) >> 1;
        ref byte yBase = ref MemoryMarshal.GetReference(yPlane);
        ref byte uBase = ref MemoryMarshal.GetReference(uPlane);
        ref byte vBase = ref MemoryMarshal.GetReference(vPlane);
        ref byte dstBase = ref MemoryMarshal.GetReference(rgba);

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && Sse41.IsSupported && Ssse3.IsSupported && width >= 34 && cw >= 18)
        {
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector128<short> v128 = Vector128.Create((short)128);
            Vector512<short> v16_512 = Vector512.Create((short)16);
            Vector512<short> vOne512 = Vector512.Create((short)1);
            Vector512<short> vYBias512 = Vector512.Create(
                (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192);
            Vector512<short> vRCoef512 = Vector512.Create(
                (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149);
            Vector512<short> vGCoef512 = Vector512.Create(
                (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320);
            Vector512<short> vBCoef512 = Vector512.Create(
                (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525);
            Vector512<int> v8192_512 = Vector512.Create(8192);
            Vector128<byte> vAlpha = Vector128.Create((byte)255);
            int kMax32 = hasTailPadding
                ? Math.Min(cw - 17, (width - 34) >> 1)
                : Math.Min(cw - 23, (width - 32) >> 1);
            int kMax16 = hasTailPadding
                ? Math.Min(cw - 9, (width - 18) >> 1)
                : Math.Min(cw - 15, (width - 16) >> 1);
            int rowBytes = width * 4;

            for (int y = startY; y < endY; y++)
            {
                int cy = y >> 1;
                int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
                ref byte yRowRef = ref Unsafe.Add(ref yBase, y * yStride);
                ref byte u0Ref = ref Unsafe.Add(ref uBase, cy * uStride);
                ref byte u1Ref = ref Unsafe.Add(ref uBase, cyAdj * uStride);
                ref byte v0Ref = ref Unsafe.Add(ref vBase, cy * vStride);
                ref byte v1Ref = ref Unsafe.Add(ref vBase, cyAdj * vStride);
                ref byte dstRowRef = ref Unsafe.Add(ref dstBase, y * rowBytes);

                ConvertScalarPixel(0, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
                ConvertScalarPixel(1, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);

                int k = 1;
                for (; k <= kMax32; k += 16)
                {
                    Convert32PixelsAvx512(
                        k, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                        v8, v128, v16_512, vOne512, vYBias512, vRCoef512, vGCoef512, vBCoef512, v8192_512, vAlpha);
                }

                for (; k <= kMax16; k += 8)
                {
                    Convert16PixelsAvx2(
                        k, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                        v8, v128, v16_512.GetLower(), vOne512.GetLower(),
                        vYBias512.GetLower(), vRCoef512.GetLower(), vGCoef512.GetLower(), vBCoef512.GetLower(),
                        v8192_512.GetLower(), vAlpha);
                }

                int tailStartX = k * 2;
                if (hasTailPadding && kMax16 >= 1 && (k - 8) < kMax16)
                {
                    Convert16PixelsAvx2(
                        kMax16, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                        v8, v128, v16_512.GetLower(), vOne512.GetLower(),
                        vYBias512.GetLower(), vRCoef512.GetLower(), vGCoef512.GetLower(), vBCoef512.GetLower(),
                        v8192_512.GetLower(), vAlpha);
                    tailStartX = (kMax16 + 8) * 2;
                }

                for (int x = tailStartX; x < width; x++)
                {
                    ConvertScalarPixel(x, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
                }
            }
            return;
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && Sse41.IsSupported && Ssse3.IsSupported && width >= 18 && cw >= 10)
        {
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector128<short> v128 = Vector128.Create((short)128);
            Vector256<short> v16 = Vector256.Create((short)16);
            Vector256<short> vOne = Vector256.Create((short)1);
            Vector256<short> vYBias = Vector256.Create(
                (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192,
                (short)19077, (short)8192, (short)19077, (short)8192);
            Vector256<short> vRCoef = Vector256.Create(
                (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149,
                (short)19077, (short)26149, (short)19077, (short)26149);
            Vector256<short> vGCoef = Vector256.Create(
                (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320,
                (short)-6419, (short)-13320, (short)-6419, (short)-13320);
            Vector256<short> vBCoef = Vector256.Create(
                (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525,
                (short)19077, (short)16525, (short)19077, (short)16525);
            Vector256<int> v8192 = Vector256.Create(8192);
            Vector128<byte> vAlpha = Vector128.Create((byte)255);
            int kMax = hasTailPadding
                ? Math.Min(cw - 9, (width - 18) >> 1)
                : Math.Min(cw - 15, (width - 16) >> 1);
            int rowBytes = width * 4;

            for (int y = startY; y < endY; y++)
            {
                int cy = y >> 1;
                int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
                ref byte yRowRef = ref Unsafe.Add(ref yBase, y * yStride);
                ref byte u0Ref = ref Unsafe.Add(ref uBase, cy * uStride);
                ref byte u1Ref = ref Unsafe.Add(ref uBase, cyAdj * uStride);
                ref byte v0Ref = ref Unsafe.Add(ref vBase, cy * vStride);
                ref byte v1Ref = ref Unsafe.Add(ref vBase, cyAdj * vStride);
                ref byte dstRowRef = ref Unsafe.Add(ref dstBase, y * rowBytes);

                ConvertScalarPixel(0, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
                ConvertScalarPixel(1, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);

                int k = 1;
                for (; k <= kMax; k += 8)
                {
                    Convert16PixelsAvx2(
                        k, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                        v8, v128, v16, vOne, vYBias, vRCoef, vGCoef, vBCoef, v8192, vAlpha);
                }

                int tailStartX = k * 2;
                if (hasTailPadding && kMax >= 1 && (k - 8) < kMax)
                {
                    // 尾端重疊 16 像素 AVX2 向量（依賴 planeBuf 尾端 16-byte 安全墊片），將標量尾端減少 4×
                    Convert16PixelsAvx2(
                        kMax, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                        v8, v128, v16, vOne, vYBias, vRCoef, vGCoef, vBCoef, v8192, vAlpha);
                    tailStartX = (kMax + 8) * 2;
                }

                for (int x = tailStartX; x < width; x++)
                {
                    ConvertScalarPixel(x, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
                }
            }
            return;
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 10 && cw >= 6)
        {
            int kMax = hasTailPadding
                ? Math.Min(cw - 5, (width - 10) >> 1)
                : Math.Min(cw - 7, (width - 8) >> 1);
            if (kMax >= 1)
            {
                ConvertVp8Yuv420RowsVector128(startY, endY, width, cw, ch, kMax, hasTailPadding,
                    ref yBase, yStride, ref uBase, uStride, ref vBase, vStride, ref dstBase);
                return;
            }
        }

        ConvertVp8Yuv420RowsScalar(startY, endY, width, cw, ch,
            ref yBase, yStride, ref uBase, uStride, ref vBase, vStride, ref dstBase);
    }

    internal static void ConvertVp8Yuv420RowsScalarForTest(
        int startY, int endY, int width, int height,
        ReadOnlySpan<byte> yPlane, int yStride,
        ReadOnlySpan<byte> uPlane, int uStride,
        ReadOnlySpan<byte> vPlane, int vStride,
        Span<byte> rgba)
    {
        if (startY >= endY) return;
        int cw = (width + 1) >> 1;
        int ch = (height + 1) >> 1;
        ConvertVp8Yuv420RowsScalar(startY, endY, width, cw, ch,
            ref MemoryMarshal.GetReference(yPlane), yStride,
            ref MemoryMarshal.GetReference(uPlane), uStride,
            ref MemoryMarshal.GetReference(vPlane), vStride,
            ref MemoryMarshal.GetReference(rgba));
    }

    private static void ConvertVp8Yuv420RowsScalar(
        int startY, int endY, int width, int cw, int ch,
        ref byte yBase, int yStride,
        ref byte uBase, int uStride,
        ref byte vBase, int vStride,
        ref byte dstBase)
    {
        int fallbackRowBytes = width * 4;
        for (int y = startY; y < endY; y++)
        {
            int cy = y >> 1;
            int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
            ref byte yRowRef = ref Unsafe.Add(ref yBase, y * yStride);
            ref byte u0Ref = ref Unsafe.Add(ref uBase, cy * uStride);
            ref byte u1Ref = ref Unsafe.Add(ref uBase, cyAdj * uStride);
            ref byte v0Ref = ref Unsafe.Add(ref vBase, cy * vStride);
            ref byte v1Ref = ref Unsafe.Add(ref vBase, cyAdj * vStride);
            ref byte dstRowRef = ref Unsafe.Add(ref dstBase, y * fallbackRowBytes);
            for (int x = 0; x < width; x++)
            {
                ConvertScalarPixel(x, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert32PixelsAvx512(
        int k,
        ref byte yRowRef, ref byte u0Ref, ref byte u1Ref, ref byte v0Ref, ref byte v1Ref, ref byte dstRowRef,
        Vector128<short> v8, Vector128<short> v128,
        Vector512<short> v16, Vector512<short> vOne,
        Vector512<short> vYBias, Vector512<short> vRCoef, Vector512<short> vGCoef, Vector512<short> vBCoef,
        Vector512<int> v8192, Vector128<byte> vAlpha)
    {
        // First 8 chroma pairs → 16 pixels (low 256-bit lane)
        Vector256<short> cbLo = ComputeChromaPair16(k, ref u0Ref, ref u1Ref, v8, v128);
        Vector256<short> crLo = ComputeChromaPair16(k, ref v0Ref, ref v1Ref, v8, v128);
        // Second 8 chroma pairs → 16 pixels (high 256-bit lane)
        Vector256<short> cbHi = ComputeChromaPair16(k + 8, ref u0Ref, ref u1Ref, v8, v128);
        Vector256<short> crHi = ComputeChromaPair16(k + 8, ref v0Ref, ref v1Ref, v8, v128);

        Vector512<short> cb32 = Vector512.Create(cbLo, cbHi);
        Vector512<short> cr32 = Vector512.Create(crLo, crHi);

        int px = k * 2;
        Vector512<short> y32 = Avx512BW.Subtract(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px))), v16);
        Vector512<short> cb2 = Avx512BW.Add(cb32, cb32);

        Vector512<int> lumaLo = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(y32, vOne), vYBias);
        Vector512<int> lumaHi = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(y32, vOne), vYBias);
        Vector512<int> rLo = Avx512F.ShiftRightArithmetic(Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(y32, cr32), vRCoef), v8192), 14);
        Vector512<int> rHi = Avx512F.ShiftRightArithmetic(Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(y32, cr32), vRCoef), v8192), 14);
        Vector512<int> gLo = Avx512F.ShiftRightArithmetic(Avx512F.Add(lumaLo, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(cb32, cr32), vGCoef)), 14);
        Vector512<int> gHi = Avx512F.ShiftRightArithmetic(Avx512F.Add(lumaHi, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(cb32, cr32), vGCoef)), 14);
        Vector512<int> bLo = Avx512F.ShiftRightArithmetic(Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(y32, cb2), vBCoef), v8192), 14);
        Vector512<int> bHi = Avx512F.ShiftRightArithmetic(Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(y32, cb2), vBCoef), v8192), 14);

        Vector512<short> r16 = Avx512BW.PackSignedSaturate(rLo, rHi);
        Vector512<short> g16 = Avx512BW.PackSignedSaturate(gLo, gHi);
        Vector512<short> b16 = Avx512BW.PackSignedSaturate(bLo, bHi);

        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        StoreRgba16FromInt16(r16.GetLower(), g16.GetLower(), b16.GetLower(), vAlpha, ref outPtr);
        StoreRgba16FromInt16(r16.GetUpper(), g16.GetUpper(), b16.GetUpper(), vAlpha, ref Unsafe.Add(ref outPtr, 64));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ComputeChromaPair16(
        int k, ref byte c0Ref, ref byte c1Ref, Vector128<short> v8, Vector128<short> v128)
    {
        Vector256<short> c0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref c0Ref, k - 1)));
        Vector256<short> c1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref c1Ref, k - 1)));
        Vector256<short> vc = (c0 + c0 + c0) + c1;
        Vector128<short> vcL = vc.GetLower();
        Vector128<short> vcHi = vc.GetUpper();
        Vector128<short> vcC = Ssse3.AlignRight(vcHi.AsByte(), vcL.AsByte(), 2).AsInt16();
        Vector128<short> vcR = Ssse3.AlignRight(vcHi.AsByte(), vcL.AsByte(), 4).AsInt16();
        Vector128<short> vcC3 = vcC + vcC + vcC;
        Vector128<short> cEven = Sse2.ShiftRightArithmetic(vcC3 + vcL + v8, 4) - v128;
        Vector128<short> cOdd = Sse2.ShiftRightArithmetic(vcC3 + vcR + v8, 4) - v128;
        return Vector256.Create(Sse2.UnpackLow(cEven, cOdd), Sse2.UnpackHigh(cEven, cOdd));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRgba16FromInt16(
        Vector256<short> r16, Vector256<short> g16, Vector256<short> b16, Vector128<byte> vAlpha, ref byte outPtr)
    {
        Vector128<byte> rBytes = Sse2.PackUnsignedSaturate(r16.GetLower(), r16.GetUpper());
        Vector128<byte> gBytes = Sse2.PackUnsignedSaturate(g16.GetLower(), g16.GetUpper());
        Vector128<byte> bBytes = Sse2.PackUnsignedSaturate(b16.GetLower(), b16.GetUpper());
        Vector128<byte> rgLo = Sse2.UnpackLow(rBytes, gBytes);
        Vector128<byte> baLo = Sse2.UnpackLow(bBytes, vAlpha);
        Vector128<byte> rgHi = Sse2.UnpackHigh(rBytes, gBytes);
        Vector128<byte> baHi = Sse2.UnpackHigh(bBytes, vAlpha);
        Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 0);
        Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 16);
        Sse2.UnpackLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 32);
        Sse2.UnpackHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert16PixelsAvx2(
        int k,
        ref byte yRowRef, ref byte u0Ref, ref byte u1Ref, ref byte v0Ref, ref byte v1Ref, ref byte dstRowRef,
        Vector128<short> v8, Vector128<short> v128, Vector256<short> v16, Vector256<short> vOne,
        Vector256<short> vYBias, Vector256<short> vRCoef, Vector256<short> vGCoef, Vector256<short> vBCoef,
        Vector256<int> v8192, Vector128<byte> vAlpha)
    {
        Vector256<short> u0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref u0Ref, k - 1)));
        Vector256<short> u1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref u1Ref, k - 1)));
        Vector256<short> vu = (u0 + u0 + u0) + u1;
        Vector128<short> vuL = vu.GetLower();
        Vector128<short> vuHi = vu.GetUpper();
        Vector128<short> vuC = Ssse3.AlignRight(vuHi.AsByte(), vuL.AsByte(), 2).AsInt16();
        Vector128<short> vuR = Ssse3.AlignRight(vuHi.AsByte(), vuL.AsByte(), 4).AsInt16();
        Vector128<short> vuC3 = vuC + vuC + vuC;
        Vector128<short> uEven = Sse2.ShiftRightArithmetic(vuC3 + vuL + v8, 4) - v128;
        Vector128<short> uOdd = Sse2.ShiftRightArithmetic(vuC3 + vuR + v8, 4) - v128;
        Vector256<short> cb16 = Vector256.Create(Sse2.UnpackLow(uEven, uOdd), Sse2.UnpackHigh(uEven, uOdd));

        Vector256<short> v0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref v0Ref, k - 1)));
        Vector256<short> v1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref v1Ref, k - 1)));
        Vector256<short> vv = (v0 + v0 + v0) + v1;
        Vector128<short> vvL = vv.GetLower();
        Vector128<short> vvHi = vv.GetUpper();
        Vector128<short> vvC = Ssse3.AlignRight(vvHi.AsByte(), vvL.AsByte(), 2).AsInt16();
        Vector128<short> vvR = Ssse3.AlignRight(vvHi.AsByte(), vvL.AsByte(), 4).AsInt16();
        Vector128<short> vvC3 = vvC + vvC + vvC;
        Vector128<short> vEven = Sse2.ShiftRightArithmetic(vvC3 + vvL + v8, 4) - v128;
        Vector128<short> vOdd = Sse2.ShiftRightArithmetic(vvC3 + vvR + v8, 4) - v128;
        Vector256<short> cr16 = Vector256.Create(Sse2.UnpackLow(vEven, vOdd), Sse2.UnpackHigh(vEven, vOdd));

        int px = k * 2;
        Vector256<short> y16 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px))) - v16;
        Vector256<short> cb2 = cb16 + cb16;

        // UnpackLow 產生像素 [0..3 | 8..11]，UnpackHigh 產生 [4..7 | 12..15]；
        // 隨後 Avx2.PackSignedSaturate 自動還原為自然順序 [0..7 | 8..15]，完全省去 Permute4x64。
        Vector256<int> lumaLo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(y16, vOne), vYBias);
        Vector256<int> lumaHi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(y16, vOne), vYBias);
        Vector256<int> rLo = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(y16, cr16), vRCoef) + v8192, 14);
        Vector256<int> rHi = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(y16, cr16), vRCoef) + v8192, 14);
        Vector256<int> gLo = Avx2.ShiftRightArithmetic(lumaLo + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(cb16, cr16), vGCoef), 14);
        Vector256<int> gHi = Avx2.ShiftRightArithmetic(lumaHi + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(cb16, cr16), vGCoef), 14);
        Vector256<int> bLo = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(y16, cb2), vBCoef) + v8192, 14);
        Vector256<int> bHi = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(y16, cb2), vBCoef) + v8192, 14);

        Vector256<short> r16 = Avx2.PackSignedSaturate(rLo, rHi);
        Vector256<short> g16 = Avx2.PackSignedSaturate(gLo, gHi);
        Vector256<short> b16 = Avx2.PackSignedSaturate(bLo, bHi);
        Vector128<byte> rBytes = Sse2.PackUnsignedSaturate(r16.GetLower(), r16.GetUpper());
        Vector128<byte> gBytes = Sse2.PackUnsignedSaturate(g16.GetLower(), g16.GetUpper());
        Vector128<byte> bBytes = Sse2.PackUnsignedSaturate(b16.GetLower(), b16.GetUpper());

        Vector128<byte> rgLo = Sse2.UnpackLow(rBytes, gBytes);
        Vector128<byte> baLo = Sse2.UnpackLow(bBytes, vAlpha);
        Vector128<byte> rgHi = Sse2.UnpackHigh(rBytes, gBytes);
        Vector128<byte> baHi = Sse2.UnpackHigh(bBytes, vAlpha);

        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 0);
        Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 16);
        Sse2.UnpackLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 32);
        Sse2.UnpackHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 48);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertVp8Yuv420RowsVector128(
        int startY, int endY, int width, int cw, int ch, int kMax, bool hasTailPadding,
        ref byte yBase, int yStride,
        ref byte uBase, int uStride,
        ref byte vBase, int vStride,
        ref byte dstBase)
    {
        if (Sse2.IsSupported)
        {
            ConvertVp8Yuv420RowsSse2(startY, endY, width, cw, ch, kMax, hasTailPadding,
                ref yBase, yStride, ref uBase, uStride, ref vBase, vStride, ref dstBase);
        }
        else
        {
            ConvertVp8Yuv420RowsPortableVector128(startY, endY, width, cw, ch, kMax, hasTailPadding,
                ref yBase, yStride, ref uBase, uStride, ref vBase, vStride, ref dstBase);
        }
    }

    private static void ConvertVp8Yuv420RowsSse2(
        int startY, int endY, int width, int cw, int ch, int kMax, bool hasTailPadding,
        ref byte yBase, int yStride,
        ref byte uBase, int uStride,
        ref byte vBase, int vStride,
        ref byte dstBase)
    {
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<short> v16 = Vector128.Create((short)16);
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector128<short> vOne = Vector128.Create((short)1);
        Vector128<short> vYBias = Vector128.Create((short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192, (short)19077, (short)8192);
        Vector128<short> vRCoef = Vector128.Create((short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149, (short)19077, (short)26149);
        Vector128<short> vGCoef = Vector128.Create((short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320, (short)-6419, (short)-13320);
        Vector128<short> vBCoef = Vector128.Create((short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525, (short)19077, (short)16525);
        Vector128<int> v8192 = Vector128.Create(8192);
        Vector128<byte> vAlpha = Vector128.Create((byte)255);
        int rowBytes = width * 4;

        for (int y = startY; y < endY; y++)
        {
            int cy = y >> 1;
            int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
            ref byte yRowRef = ref Unsafe.Add(ref yBase, y * yStride);
            ref byte u0Ref = ref Unsafe.Add(ref uBase, cy * uStride);
            ref byte u1Ref = ref Unsafe.Add(ref uBase, cyAdj * uStride);
            ref byte v0Ref = ref Unsafe.Add(ref vBase, cy * vStride);
            ref byte v1Ref = ref Unsafe.Add(ref vBase, cyAdj * vStride);
            ref byte dstRowRef = ref Unsafe.Add(ref dstBase, y * rowBytes);

            ConvertScalarPixel(0, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
            ConvertScalarPixel(1, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);

            int k = 1;
            for (; k <= kMax; k += 4)
            {
                Convert8PixelsSse2(k, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                    v8, v16, v128, vOne, vYBias, vRCoef, vGCoef, vBCoef, v8192, vAlpha);
            }

            int tailStartX = k * 2;
            if (hasTailPadding && kMax >= 1 && (k - 4) < kMax)
            {
                Convert8PixelsSse2(kMax, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                    v8, v16, v128, vOne, vYBias, vRCoef, vGCoef, vBCoef, v8192, vAlpha);
                tailStartX = (kMax + 4) * 2;
            }

            for (int x = tailStartX; x < width; x++)
                ConvertScalarPixel(x, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
        }
    }

    private static void ConvertVp8Yuv420RowsPortableVector128(
        int startY, int endY, int width, int cw, int ch, int kMax, bool hasTailPadding,
        ref byte yBase, int yStride,
        ref byte uBase, int uStride,
        ref byte vBase, int vStride,
        ref byte dstBase)
    {
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<short> v16 = Vector128.Create((short)16);
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector128<int> v19077 = Vector128.Create(19077);
        Vector128<int> v26149 = Vector128.Create(26149);
        Vector128<int> vNeg6419 = Vector128.Create(-6419);
        Vector128<int> vNeg13320 = Vector128.Create(-13320);
        Vector128<int> v33050 = Vector128.Create(33050);
        Vector128<int> v8192 = Vector128.Create(8192);
        Vector128<uint> vAlphaMask = Vector128.Create(0xFF000000u);
        Vector128<int> vZeroI = Vector128<int>.Zero;
        Vector128<int> v255I = Vector128.Create(255);
        Vector128<byte> shufR2 = Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15, 15);
        Vector128<byte> shufR4 = Vector128.Create((byte)4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15, 15, 15, 15);
        int rowBytes = width * 4;

        for (int y = startY; y < endY; y++)
        {
            int cy = y >> 1;
            int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
            ref byte yRowRef = ref Unsafe.Add(ref yBase, y * yStride);
            ref byte u0Ref = ref Unsafe.Add(ref uBase, cy * uStride);
            ref byte u1Ref = ref Unsafe.Add(ref uBase, cyAdj * uStride);
            ref byte v0Ref = ref Unsafe.Add(ref vBase, cy * vStride);
            ref byte v1Ref = ref Unsafe.Add(ref vBase, cyAdj * vStride);
            ref byte dstRowRef = ref Unsafe.Add(ref dstBase, y * rowBytes);

            ConvertScalarPixel(0, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
            ConvertScalarPixel(1, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);

            int k = 1;
            for (; k <= kMax; k += 4)
            {
                Convert8PixelsPortableVector128(k, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                    v8, v16, v128, v19077, v26149, vNeg6419, vNeg13320, v33050, v8192,
                    vAlphaMask, vZeroI, v255I, shufR2, shufR4);
            }

            int tailStartX = k * 2;
            if (hasTailPadding && kMax >= 1 && (k - 4) < kMax)
            {
                Convert8PixelsPortableVector128(kMax, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef,
                    v8, v16, v128, v19077, v26149, vNeg6419, vNeg13320, v33050, v8192,
                    vAlphaMask, vZeroI, v255I, shufR2, shufR4);
                tailStartX = (kMax + 4) * 2;
            }

            for (int x = tailStartX; x < width; x++)
                ConvertScalarPixel(x, cw, ref yRowRef, ref u0Ref, ref u1Ref, ref v0Ref, ref v1Ref, ref dstRowRef);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> UpsampleChroma8Sse2(
        int k, ref byte c0Ref, ref byte c1Ref, Vector128<short> v8, Vector128<short> v128)
    {
        Vector128<byte> raw0 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref c0Ref, k - 1))).AsByte();
        Vector128<byte> raw1 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref c1Ref, k - 1))).AsByte();
        Vector128<short> c0 = Sse2.UnpackLow(raw0, Vector128<byte>.Zero).AsInt16();
        Vector128<short> c1 = Sse2.UnpackLow(raw1, Vector128<byte>.Zero).AsInt16();
        Vector128<short> vc = (c0 + c0 + c0) + c1;
        Vector128<short> vcC = Sse2.ShiftRightLogical128BitLane(vc.AsByte(), 2).AsInt16();
        Vector128<short> vcR = Sse2.ShiftRightLogical128BitLane(vc.AsByte(), 4).AsInt16();
        Vector128<short> vcC3 = vcC + vcC + vcC;
        Vector128<short> cEven = Sse2.ShiftRightArithmetic(vcC3 + vc + v8, 4) - v128;
        Vector128<short> cOdd = Sse2.ShiftRightArithmetic(vcC3 + vcR + v8, 4) - v128;
        return Sse2.UnpackLow(cEven, cOdd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert8PixelsSse2(
        int k,
        ref byte yRowRef, ref byte u0Ref, ref byte u1Ref, ref byte v0Ref, ref byte v1Ref, ref byte dstRowRef,
        Vector128<short> v8, Vector128<short> v16, Vector128<short> v128, Vector128<short> vOne,
        Vector128<short> vYBias, Vector128<short> vRCoef, Vector128<short> vGCoef, Vector128<short> vBCoef,
        Vector128<int> v8192, Vector128<byte> vAlpha)
    {
        Vector128<short> cb8 = UpsampleChroma8Sse2(k, ref u0Ref, ref u1Ref, v8, v128);
        Vector128<short> cr8 = UpsampleChroma8Sse2(k, ref v0Ref, ref v1Ref, v8, v128);

        int px = k * 2;
        Vector128<byte> yRaw = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
        Vector128<short> y8 = Sse2.UnpackLow(yRaw, Vector128<byte>.Zero).AsInt16() - v16;
        Vector128<short> cb2 = cb8 + cb8;

        Vector128<int> lumaLo = Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(y8, vOne), vYBias);
        Vector128<int> lumaHi = Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(y8, vOne), vYBias);
        Vector128<int> rLo = Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(y8, cr8), vRCoef) + v8192, 14);
        Vector128<int> rHi = Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(y8, cr8), vRCoef) + v8192, 14);
        Vector128<int> gLo = Sse2.ShiftRightArithmetic(lumaLo + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(cb8, cr8), vGCoef), 14);
        Vector128<int> gHi = Sse2.ShiftRightArithmetic(lumaHi + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(cb8, cr8), vGCoef), 14);
        Vector128<int> bLo = Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(y8, cb2), vBCoef) + v8192, 14);
        Vector128<int> bHi = Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(y8, cb2), vBCoef) + v8192, 14);

        Vector128<short> r16 = Sse2.PackSignedSaturate(rLo, rHi);
        Vector128<short> g16 = Sse2.PackSignedSaturate(gLo, gHi);
        Vector128<short> b16 = Sse2.PackSignedSaturate(bLo, bHi);
        Vector128<byte> rBytes = Sse2.PackUnsignedSaturate(r16, r16);
        Vector128<byte> gBytes = Sse2.PackUnsignedSaturate(g16, g16);
        Vector128<byte> bBytes = Sse2.PackUnsignedSaturate(b16, b16);

        Vector128<byte> rgLo = Sse2.UnpackLow(rBytes, gBytes);
        Vector128<byte> baLo = Sse2.UnpackLow(bBytes, vAlpha);
        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 0);
        Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte().StoreUnsafe(ref outPtr, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> UpsampleChroma8PortableVector128(
        int k, ref byte c0Ref, ref byte c1Ref,
        Vector128<short> v8, Vector128<short> v128,
        Vector128<byte> shufR2, Vector128<byte> shufR4)
    {
        Vector128<byte> raw0 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref c0Ref, k - 1))).AsByte();
        Vector128<byte> raw1 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref c1Ref, k - 1))).AsByte();
        Vector128<short> c0 = Vector128.WidenLower(raw0).AsInt16();
        Vector128<short> c1 = Vector128.WidenLower(raw1).AsInt16();
        Vector128<short> vc = (c0 + c0 + c0) + c1;
        Vector128<short> vcC = Vector128.ShuffleNative(vc.AsByte(), shufR2).AsInt16();
        Vector128<short> vcR = Vector128.ShuffleNative(vc.AsByte(), shufR4).AsInt16();
        Vector128<short> vcC3 = vcC + vcC + vcC;
        Vector128<short> cEven = ((vcC3 + vc + v8) >> 4) - v128;
        Vector128<short> cOdd = ((vcC3 + vcR + v8) >> 4) - v128;
        return Vector128.Create(
            cEven.GetElement(0), cOdd.GetElement(0),
            cEven.GetElement(1), cOdd.GetElement(1),
            cEven.GetElement(2), cOdd.GetElement(2),
            cEven.GetElement(3), cOdd.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert8PixelsPortableVector128(
        int k,
        ref byte yRowRef, ref byte u0Ref, ref byte u1Ref, ref byte v0Ref, ref byte v1Ref, ref byte dstRowRef,
        Vector128<short> v8, Vector128<short> v16, Vector128<short> v128,
        Vector128<int> v19077, Vector128<int> v26149, Vector128<int> vNeg6419, Vector128<int> vNeg13320,
        Vector128<int> v33050, Vector128<int> v8192,
        Vector128<uint> vAlphaMask, Vector128<int> vZeroI, Vector128<int> v255I,
        Vector128<byte> shufR2, Vector128<byte> shufR4)
    {
        Vector128<short> cb8 = UpsampleChroma8PortableVector128(k, ref u0Ref, ref u1Ref, v8, v128, shufR2, shufR4);
        Vector128<short> cr8 = UpsampleChroma8PortableVector128(k, ref v0Ref, ref v1Ref, v8, v128, shufR2, shufR4);

        int px = k * 2;
        Vector128<byte> yRaw = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
        Vector128<short> y8 = Vector128.WidenLower(yRaw).AsInt16() - v16;
        (Vector128<int> yLo16, Vector128<int> yHi16) = Vector128.Widen(y8);
        (Vector128<int> cbLo, Vector128<int> cbHi) = Vector128.Widen(cb8);
        (Vector128<int> crLo, Vector128<int> crHi) = Vector128.Widen(cr8);
        Vector128<int> yLo = (yLo16 * v19077) + v8192;
        Vector128<int> yHi = (yHi16 * v19077) + v8192;

        Vector128<int> rLo = Vector128.Min(Vector128.Max((yLo + (crLo * v26149)) >> 14, vZeroI), v255I);
        Vector128<int> gLo = Vector128.Min(Vector128.Max((yLo + (cbLo * vNeg6419) + (crLo * vNeg13320)) >> 14, vZeroI), v255I);
        Vector128<int> bLo = Vector128.Min(Vector128.Max((yLo + (cbLo * v33050)) >> 14, vZeroI), v255I);

        Vector128<int> rHi = Vector128.Min(Vector128.Max((yHi + (crHi * v26149)) >> 14, vZeroI), v255I);
        Vector128<int> gHi = Vector128.Min(Vector128.Max((yHi + (cbHi * vNeg6419) + (crHi * vNeg13320)) >> 14, vZeroI), v255I);
        Vector128<int> bHi = Vector128.Min(Vector128.Max((yHi + (cbHi * v33050)) >> 14, vZeroI), v255I);

        ref byte outPtr = ref Unsafe.Add(ref dstRowRef, px * 4);
        (rLo.AsUInt32() | (gLo.AsUInt32() << 8) | (bLo.AsUInt32() << 16) | vAlphaMask).AsByte().StoreUnsafe(ref outPtr, 0);
        (rHi.AsUInt32() | (gHi.AsUInt32() << 8) | (bHi.AsUInt32() << 16) | vAlphaMask).AsByte().StoreUnsafe(ref outPtr, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConvertScalarPixel(
        int x, int cw,
        ref byte yRowRef, ref byte u0Ref, ref byte u1Ref, ref byte v0Ref, ref byte v1Ref, ref byte dstRowRef)
    {
        int cx = x >> 1;
        int cxAdj = (x & 1) == 0 ? Math.Max(0, cx - 1) : Math.Min(cw - 1, cx + 1);
        int u = ((9 * Unsafe.Add(ref u0Ref, cx)) + (3 * Unsafe.Add(ref u0Ref, cxAdj)) + (3 * Unsafe.Add(ref u1Ref, cx)) + Unsafe.Add(ref u1Ref, cxAdj) + 8) >> 4;
        int v = ((9 * Unsafe.Add(ref v0Ref, cx)) + (3 * Unsafe.Add(ref v0Ref, cxAdj)) + (3 * Unsafe.Add(ref v1Ref, cx)) + Unsafe.Add(ref v1Ref, cxAdj) + 8) >> 4;
        int luma = (19077 * (Unsafe.Add(ref yRowRef, x) - 16)) + 8192;
        int cb = u - 128;
        int cr = v - 128;
        uint rgba32 = (uint)ClampByte((luma + (26149 * cr)) >> 14)
            | ((uint)ClampByte((luma - (6419 * cb) - (13320 * cr)) >> 14) << 8)
            | ((uint)ClampByte((luma + (33050 * cb)) >> 14) << 16)
            | 0xFF000000u;
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRowRef, x * 4), rgba32);
    }
}
