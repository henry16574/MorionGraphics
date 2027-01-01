using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class YuvPixelConverter
{
    private readonly struct YuvCoefficients(
        int yr, int yg, int yb, int yOffset,
        int ur, int ug, int ub,
        int vr, int vg, int vb,
        int cScale, int cSub,
        int rFromV, int gFromU, int gFromV, int bFromU)
    {
        public readonly int Yr = yr, Yg = yg, Yb = yb, YOffset = yOffset;
        public readonly int Ur = ur, Ug = ug, Ub = ub;
        public readonly int Vr = vr, Vg = vg, Vb = vb;
        public readonly int CScale = cScale, CSub = cSub;
        public readonly int RFromV = rFromV, GFromU = gFromU, GFromV = gFromV, BFromU = bFromU;
    }

    private static YuvCoefficients SelectCoefficients(YuvColorMatrix matrix) => matrix switch
    {
        YuvColorMatrix.Bt601Full => new(77, 150, 29, 0, -43, -85, 128, 128, -107, -21, 256, 0, 359, -88, -183, 454),
        YuvColorMatrix.Bt709Limited => new(47, 157, 16, 16, -26, -87, 112, 112, -102, -10, 298, 16, 459, -55, -136, 541),
        YuvColorMatrix.Bt709Full => new(54, 183, 19, 0, -29, -99, 128, 128, -116, -12, 256, 0, 403, -48, -120, 475),
        _ => new(66, 129, 25, 16, -38, -74, 112, 112, -94, -18, 298, 16, 409, -100, -208, 516)
    };

    private static void ConvertSemiPlanarToPackedCore(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format,
        in YuvCoefficients c, bool swapUv)
    {
        int bpp = GetBpp(format);
        if (bpp == 4 && BitConverter.IsLittleEndian)
        {
            bool swapRb = format == PixelFormat.Bgra8888;
            if (Avx2.IsSupported)
            {
                ConvertSemiPlanarTo4BppAvx2(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, in c, swapRb, swapUv);
                return;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                ConvertSemiPlanarTo4BppVector128(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, in c, swapRb, swapUv);
                return;
            }
        }
        ConvertSemiPlanarToPackedScalar(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, in c, swapUv);
    }

    private static void ConvertPackedToSemiPlanar420Core(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        in YuvCoefficients c, bool swapUv)
    {
        int bpp = GetBpp(format);
        if (bpp == 4 && BitConverter.IsLittleEndian)
        {
            bool swapRb = format == PixelFormat.Bgra8888;
            if (Avx2.IsSupported && Sse41.IsSupported)
            {
                Convert4BppToSemiPlanar420Avx2(src, srcRowBytes, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapRb, swapUv);
                return;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Convert4BppToSemiPlanar420Vector128(src, srcRowBytes, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapRb, swapUv);
                return;
            }
        }
        ConvertPackedToSemiPlanar420Scalar(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapUv);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Convert4BppToSemiPlanar420Avx2(
        ReadOnlySpan<byte> src, int srcRowBytes, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        Vector256<int> vYr = Vector256.Create(c.Yr);
        Vector256<int> vYg = Vector256.Create(c.Yg);
        Vector256<int> vYb = Vector256.Create(c.Yb);
        Vector256<int> vYOff = Vector256.Create(c.YOffset);
        Vector256<int> v128 = Vector256.Create(128);
        Vector256<int> vMask = Vector256.Create(0xFF);
        Vector256<int> vZero = Vector256<int>.Zero;
        Vector256<int> v255 = Vector256.Create(255);

        Vector128<int> vUr = Vector128.Create(c.Ur);
        Vector128<int> vUg = Vector128.Create(c.Ug);
        Vector128<int> vUb = Vector128.Create(c.Ub);
        Vector128<int> vVr = Vector128.Create(c.Vr);
        Vector128<int> vVg = Vector128.Create(c.Vg);
        Vector128<int> vVb = Vector128.Create(c.Vb);
        Vector128<int> v128_4 = Vector128.Create(128);
        Vector128<int> v2_4 = Vector128.Create(2);
        Vector128<int> vZero_4 = Vector128<int>.Zero;
        Vector128<int> v255_4 = Vector128.Create(255);

        int ySimdEnd = width & ~7;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<uint> srcRow = MemoryMarshal.Cast<byte, uint>(src.Slice(y * srcRowBytes, width * 4));
            Span<byte> yRow = dstY.Slice(y * dstYStride, width);
            ref uint srcRef = ref MemoryMarshal.GetReference(srcRow);
            ref byte yRef = ref MemoryMarshal.GetReference(yRow);

            int x = 0;
            for (; x < ySimdEnd; x += 8)
            {
                Vector256<int> px = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, x)).AsInt32();
                Vector256<int> c0 = Avx2.And(px, vMask);
                Vector256<int> g = Avx2.And(Avx2.ShiftRightLogical(px, 8), vMask);
                Vector256<int> c2 = Avx2.And(Avx2.ShiftRightLogical(px, 16), vMask);
                Vector256<int> r = swapRb ? c2 : c0;
                Vector256<int> b = swapRb ? c0 : c2;
                Vector256<int> yVal = Avx2.Add(
                    Avx2.ShiftRightArithmetic(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vYr, r), Avx2.MultiplyLow(vYg, g)), Avx2.Add(Avx2.MultiplyLow(vYb, b), v128)),
                        8),
                    vYOff);
                yVal = Avx2.Min(Avx2.Max(yVal, vZero), v255);
                Vector128<short> p16 = Sse2.PackSignedSaturate(yVal.GetLower(), yVal.GetUpper());
                Vector128<byte> p8 = Sse2.PackUnsignedSaturate(p16, p16);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref yRef, x), p8.AsUInt64().ToScalar());
            }
            if (x < width)
                ConvertYRowTail4Bpp(srcRow, yRow, x, width, in c, swapRb);
        }

        int uvWidth = (width + 1) >> 1;
        int uvHeight = (height + 1) >> 1;
        int uvSimdPairs = (width >> 3) * 4;
        for (int cy = 0; cy < uvHeight; cy++)
        {
            int y0 = cy << 1;
            int y1 = y0 + 1 < height ? y0 + 1 : y0;
            ReadOnlySpan<uint> row0 = MemoryMarshal.Cast<byte, uint>(src.Slice(y0 * srcRowBytes, width * 4));
            ReadOnlySpan<uint> row1 = MemoryMarshal.Cast<byte, uint>(src.Slice(y1 * srcRowBytes, width * 4));
            Span<byte> uvRow = dstUv.Slice(cy * dstUvStride, uvWidth * 2);
            ref uint r0 = ref MemoryMarshal.GetReference(row0);
            ref uint r1 = ref MemoryMarshal.GetReference(row1);
            ref byte uvRef = ref MemoryMarshal.GetReference(uvRow);

            int cx = 0;
            for (; cx < uvSimdPairs; cx += 4)
            {
                int x = cx << 1;
                Vector256<int> p0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r0, x)).AsInt32();
                Vector256<int> p1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r1, x)).AsInt32();

                Vector256<int> c0Sum = Avx2.Add(Avx2.And(p0, vMask), Avx2.And(p1, vMask));
                Vector256<int> gSum = Avx2.Add(
                    Avx2.And(Avx2.ShiftRightLogical(p0, 8), vMask),
                    Avx2.And(Avx2.ShiftRightLogical(p1, 8), vMask));
                Vector256<int> c2Sum = Avx2.Add(
                    Avx2.And(Avx2.ShiftRightLogical(p0, 16), vMask),
                    Avx2.And(Avx2.ShiftRightLogical(p1, 16), vMask));
                Vector256<int> rSum = swapRb ? c2Sum : c0Sum;
                Vector256<int> bSum = swapRb ? c0Sum : c2Sum;

                Vector128<int> rAvg = Sse2.ShiftRightArithmetic(Sse2.Add(HorizontalPairSum8To4(rSum), v2_4), 2);
                Vector128<int> gAvg = Sse2.ShiftRightArithmetic(Sse2.Add(HorizontalPairSum8To4(gSum), v2_4), 2);
                Vector128<int> bAvg = Sse2.ShiftRightArithmetic(Sse2.Add(HorizontalPairSum8To4(bSum), v2_4), 2);

                Vector128<int> uVal = Sse2.Add(
                    Sse2.ShiftRightArithmetic(
                        Sse2.Add(Sse2.Add(Sse41.MultiplyLow(vUr, rAvg), Sse41.MultiplyLow(vUg, gAvg)), Sse2.Add(Sse41.MultiplyLow(vUb, bAvg), v128_4)),
                        8),
                    v128_4);
                Vector128<int> vVal = Sse2.Add(
                    Sse2.ShiftRightArithmetic(
                        Sse2.Add(Sse2.Add(Sse41.MultiplyLow(vVr, rAvg), Sse41.MultiplyLow(vVg, gAvg)), Sse2.Add(Sse41.MultiplyLow(vVb, bAvg), v128_4)),
                        8),
                    v128_4);

                uVal = Vector128.Min(Vector128.Max(uVal, vZero_4), v255_4);
                vVal = Vector128.Min(Vector128.Max(vVal, vZero_4), v255_4);

                Vector128<byte> u8 = Sse2.PackUnsignedSaturate(Sse2.PackSignedSaturate(uVal, uVal), Vector128<short>.Zero);
                Vector128<byte> v8 = Sse2.PackUnsignedSaturate(Sse2.PackSignedSaturate(vVal, vVal), Vector128<short>.Zero);
                Vector128<byte> interleaved = swapUv ? Sse2.UnpackLow(v8, u8) : Sse2.UnpackLow(u8, v8);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref uvRef, cx << 1), interleaved.AsUInt64().ToScalar());
            }
            if (cx < uvWidth)
                ConvertUvRowTail4Bpp(row0, row1, uvRow, cx, uvWidth, width, in c, swapRb, swapUv);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> HorizontalPairSum8To4(Vector256<int> v)
    {
        Vector128<float> lo = v.GetLower().AsSingle();
        Vector128<float> hi = v.GetUpper().AsSingle();
        return Sse2.Add(
            Sse.Shuffle(lo, hi, 0b10_00_10_00).AsInt32(),
            Sse.Shuffle(lo, hi, 0b11_01_11_01).AsInt32());
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Convert4BppToSemiPlanar420Vector128(
        ReadOnlySpan<byte> src, int srcRowBytes, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        Vector128<int> vYr = Vector128.Create(c.Yr);
        Vector128<int> vYg = Vector128.Create(c.Yg);
        Vector128<int> vYb = Vector128.Create(c.Yb);
        Vector128<int> vYOff = Vector128.Create(c.YOffset);
        Vector128<int> v128 = Vector128.Create(128);
        Vector128<int> vMask = Vector128.Create(0xFF);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        int rShift = swapRb ? 16 : 0;
        int bShift = swapRb ? 0 : 16;

        int ySimdEnd = width & ~3;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<uint> srcRow = MemoryMarshal.Cast<byte, uint>(src.Slice(y * srcRowBytes, width * 4));
            Span<byte> yRow = dstY.Slice(y * dstYStride, width);
            ref uint srcRef = ref MemoryMarshal.GetReference(srcRow);
            ref byte yRef = ref MemoryMarshal.GetReference(yRow);

            int x = 0;
            for (; x < ySimdEnd; x += 4)
            {
                Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, x));
                Vector128<int> r = (Vector128.ShiftRightLogical(px, rShift) & vMask.AsUInt32()).AsInt32();
                Vector128<int> g = (Vector128.ShiftRightLogical(px, 8) & vMask.AsUInt32()).AsInt32();
                Vector128<int> b = (Vector128.ShiftRightLogical(px, bShift) & vMask.AsUInt32()).AsInt32();
                Vector128<int> yVal = Vector128.Min(Vector128.Max(((vYr * r + vYg * g + vYb * b + v128) >>> 8) + vYOff, vZero), v255);
                Unsafe.Add(ref yRef, x) = (byte)yVal.GetElement(0);
                Unsafe.Add(ref yRef, x + 1) = (byte)yVal.GetElement(1);
                Unsafe.Add(ref yRef, x + 2) = (byte)yVal.GetElement(2);
                Unsafe.Add(ref yRef, x + 3) = (byte)yVal.GetElement(3);
            }
            if (x < width)
                ConvertYRowTail4Bpp(srcRow, yRow, x, width, in c, swapRb);
        }

        int uvWidth = (width + 1) >> 1;
        int uvHeight = (height + 1) >> 1;
        int uvSimdPairs = (width >> 2) * 2;
        int uOff = swapUv ? 1 : 0;
        int vOff = swapUv ? 0 : 1;
        for (int cy = 0; cy < uvHeight; cy++)
        {
            int y0 = cy << 1;
            int y1 = y0 + 1 < height ? y0 + 1 : y0;
            ReadOnlySpan<uint> row0 = MemoryMarshal.Cast<byte, uint>(src.Slice(y0 * srcRowBytes, width * 4));
            ReadOnlySpan<uint> row1 = MemoryMarshal.Cast<byte, uint>(src.Slice(y1 * srcRowBytes, width * 4));
            Span<byte> uvRow = dstUv.Slice(cy * dstUvStride, uvWidth * 2);
            ref uint r0 = ref MemoryMarshal.GetReference(row0);
            ref uint r1 = ref MemoryMarshal.GetReference(row1);
            ref byte uvRef = ref MemoryMarshal.GetReference(uvRow);

            int cx = 0;
            for (; cx < uvSimdPairs; cx += 2)
            {
                int x = cx << 1;
                Vector128<uint> p0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref r0, x));
                Vector128<uint> p1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref r1, x));
                Vector128<int> rSum = (Vector128.ShiftRightLogical(p0, rShift) & vMask.AsUInt32()).AsInt32() + (Vector128.ShiftRightLogical(p1, rShift) & vMask.AsUInt32()).AsInt32();
                Vector128<int> gSum = (Vector128.ShiftRightLogical(p0, 8) & vMask.AsUInt32()).AsInt32() + (Vector128.ShiftRightLogical(p1, 8) & vMask.AsUInt32()).AsInt32();
                Vector128<int> bSum = (Vector128.ShiftRightLogical(p0, bShift) & vMask.AsUInt32()).AsInt32() + (Vector128.ShiftRightLogical(p1, bShift) & vMask.AsUInt32()).AsInt32();

                int r0A = (rSum.GetElement(0) + rSum.GetElement(1) + 2) >> 2;
                int g0A = (gSum.GetElement(0) + gSum.GetElement(1) + 2) >> 2;
                int b0A = (bSum.GetElement(0) + bSum.GetElement(1) + 2) >> 2;
                int r1A = (rSum.GetElement(2) + rSum.GetElement(3) + 2) >> 2;
                int g1A = (gSum.GetElement(2) + gSum.GetElement(3) + 2) >> 2;
                int b1A = (bSum.GetElement(2) + bSum.GetElement(3) + 2) >> 2;

                int uvOff = cx << 1;
                Unsafe.Add(ref uvRef, uvOff + uOff) = ClampByte(((c.Ur * r0A + c.Ug * g0A + c.Ub * b0A + 128) >> 8) + 128);
                Unsafe.Add(ref uvRef, uvOff + vOff) = ClampByte(((c.Vr * r0A + c.Vg * g0A + c.Vb * b0A + 128) >> 8) + 128);
                Unsafe.Add(ref uvRef, uvOff + 2 + uOff) = ClampByte(((c.Ur * r1A + c.Ug * g1A + c.Ub * b1A + 128) >> 8) + 128);
                Unsafe.Add(ref uvRef, uvOff + 2 + vOff) = ClampByte(((c.Vr * r1A + c.Vg * g1A + c.Vb * b1A + 128) >> 8) + 128);
            }
            if (cx < uvWidth)
                ConvertUvRowTail4Bpp(row0, row1, uvRow, cx, uvWidth, width, in c, swapRb, swapUv);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertSemiPlanarTo4BppAvx2(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes,
        in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        Vector256<int> vCScale = Vector256.Create(c.CScale);
        Vector256<int> vCSub = Vector256.Create(c.CSub);
        Vector256<int> vRFromV = Vector256.Create(c.RFromV);
        Vector256<int> vGFromU = Vector256.Create(c.GFromU);
        Vector256<int> vGFromV = Vector256.Create(c.GFromV);
        Vector256<int> vBFromU = Vector256.Create(c.BFromU);
        Vector256<int> v128 = Vector256.Create(128);
        Vector256<int> vZero = Vector256<int>.Zero;
        Vector256<int> v255 = Vector256.Create(255);
        Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));
        Vector256<int> vDupIdx = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3);
        Vector256<int> vUvMask = Vector256.Create(0xFF);

        int simdEnd = width & ~7;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> yRow = srcY.Slice(y * srcYStride, width);
            ReadOnlySpan<byte> uvRow = srcUv.Slice((y >> 1) * srcUvStride, ((width + 1) >> 1) * 2);
            Span<uint> dstRow = MemoryMarshal.Cast<byte, uint>(dst.Slice(y * dstRowBytes, width * 4));
            ref byte yRef = ref MemoryMarshal.GetReference(yRow);
            ref byte uvRef = ref MemoryMarshal.GetReference(uvRow);
            ref uint dstRef = ref MemoryMarshal.GetReference(dstRow);

            int x = 0;
            for (; x < simdEnd; x += 8)
            {
                Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRef, x))).AsByte();
                Vector256<int> yVec = Avx2.ConvertToVector256Int32(yBytes);
                Vector128<ushort> uvWords = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref uvRef, x))).AsUInt16();
                Vector256<int> uvPairs = Avx2.ConvertToVector256Int32(uvWords);
                Vector256<int> uvDup = Avx2.PermuteVar8x32(uvPairs, vDupIdx);
                Vector256<int> ch0 = Avx2.Subtract(Avx2.And(uvDup, vUvMask), v128);
                Vector256<int> ch1 = Avx2.Subtract(Avx2.And(Avx2.ShiftRightLogical(uvDup, 8), vUvMask), v128);
                Vector256<int> dVec = swapUv ? ch1 : ch0;
                Vector256<int> eVec = swapUv ? ch0 : ch1;

                Vector256<int> ySub = Avx2.Max(Avx2.Subtract(yVec, vCSub), vZero);
                Vector256<int> cTerm = Avx2.Add(Avx2.MultiplyLow(vCScale, ySub), v128);
                Vector256<int> rVec = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(Avx2.Add(cTerm, Avx2.MultiplyLow(vRFromV, eVec)), 8), vZero), v255);
                Vector256<int> gVec = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(cTerm, Avx2.MultiplyLow(vGFromU, dVec)), Avx2.MultiplyLow(vGFromV, eVec)), 8), vZero), v255);
                Vector256<int> bVec = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(Avx2.Add(cTerm, Avx2.MultiplyLow(vBFromU, dVec)), 8), vZero), v255);

                Vector256<int> packed = swapRb
                    ? Avx2.Or(Avx2.Or(bVec, Avx2.ShiftLeftLogical(gVec, 8)), Avx2.Or(Avx2.ShiftLeftLogical(rVec, 16), vAlpha))
                    : Avx2.Or(Avx2.Or(rVec, Avx2.ShiftLeftLogical(gVec, 8)), Avx2.Or(Avx2.ShiftLeftLogical(bVec, 16), vAlpha));
                Vector256.StoreUnsafe(packed.AsUInt32(), ref Unsafe.Add(ref dstRef, x));
            }
            if (x < width)
                ConvertSemiPlanarRowTail4Bpp(yRow, uvRow, dstRow, x, width, in c, swapRb, swapUv);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ConvertSemiPlanarTo4BppVector128(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes,
        in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        Vector128<int> vCScale = Vector128.Create(c.CScale);
        Vector128<int> vCSub = Vector128.Create(c.CSub);
        Vector128<int> vRFromV = Vector128.Create(c.RFromV);
        Vector128<int> vGFromU = Vector128.Create(c.GFromU);
        Vector128<int> vGFromV = Vector128.Create(c.GFromV);
        Vector128<int> vBFromU = Vector128.Create(c.BFromU);
        Vector128<int> v128 = Vector128.Create(128);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);
        int uOff = swapUv ? 1 : 0;
        int vOff = swapUv ? 0 : 1;

        int simdEnd = width & ~3;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> yRow = srcY.Slice(y * srcYStride, width);
            ReadOnlySpan<byte> uvRow = srcUv.Slice((y >> 1) * srcUvStride, ((width + 1) >> 1) * 2);
            Span<uint> dstRow = MemoryMarshal.Cast<byte, uint>(dst.Slice(y * dstRowBytes, width * 4));
            ref byte yRef = ref MemoryMarshal.GetReference(yRow);
            ref byte uvRef = ref MemoryMarshal.GetReference(uvRow);
            ref uint dstRef = ref MemoryMarshal.GetReference(dstRow);

            int x = 0;
            for (; x < simdEnd; x += 4)
            {
                Vector128<int> yVec = Vector128.Create(
                    (int)Unsafe.Add(ref yRef, x), Unsafe.Add(ref yRef, x + 1),
                    Unsafe.Add(ref yRef, x + 2), Unsafe.Add(ref yRef, x + 3));
                int u0 = Unsafe.Add(ref uvRef, x + uOff) - 128;
                int v0 = Unsafe.Add(ref uvRef, x + vOff) - 128;
                int u1 = Unsafe.Add(ref uvRef, x + 2 + uOff) - 128;
                int v1 = Unsafe.Add(ref uvRef, x + 2 + vOff) - 128;
                Vector128<int> dVec = Vector128.Create(u0, u0, u1, u1);
                Vector128<int> eVec = Vector128.Create(v0, v0, v1, v1);

                Vector128<int> cTerm = vCScale * Vector128.Max(yVec - vCSub, vZero) + v128;
                Vector128<int> rVec = Vector128.Min(Vector128.Max((cTerm + vRFromV * eVec) >> 8, vZero), v255);
                Vector128<int> gVec = Vector128.Min(Vector128.Max((cTerm + vGFromU * dVec + vGFromV * eVec) >> 8, vZero), v255);
                Vector128<int> bVec = Vector128.Min(Vector128.Max((cTerm + vBFromU * dVec) >> 8, vZero), v255);

                Vector128<uint> packed = swapRb
                    ? bVec.AsUInt32() | Vector128.ShiftLeft(gVec.AsUInt32(), 8) | Vector128.ShiftLeft(rVec.AsUInt32(), 16) | vAlpha
                    : rVec.AsUInt32() | Vector128.ShiftLeft(gVec.AsUInt32(), 8) | Vector128.ShiftLeft(bVec.AsUInt32(), 16) | vAlpha;
                Vector128.StoreUnsafe(packed, ref Unsafe.Add(ref dstRef, x));
            }
            if (x < width)
                ConvertSemiPlanarRowTail4Bpp(yRow, uvRow, dstRow, x, width, in c, swapRb, swapUv);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertYRowTail4Bpp(ReadOnlySpan<uint> srcRow, Span<byte> yRow, int startX, int width, in YuvCoefficients c, bool swapRb)
    {
        for (int x = startX; x < width; x++)
        {
            uint px = srcRow[x];
            int r = (int)(swapRb ? (px >> 16) & 0xFF : px & 0xFF);
            int g = (int)((px >> 8) & 0xFF);
            int b = (int)(swapRb ? px & 0xFF : (px >> 16) & 0xFF);
            yRow[x] = ClampByte(((c.Yr * r + c.Yg * g + c.Yb * b + 128) >> 8) + c.YOffset);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertUvRowTail4Bpp(
        ReadOnlySpan<uint> row0, ReadOnlySpan<uint> row1, Span<byte> uvRow,
        int startCx, int uvWidth, int width, in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        int uOff = swapUv ? 1 : 0;
        int vOff = swapUv ? 0 : 1;
        for (int cx = startCx; cx < uvWidth; cx++)
        {
            int x0 = cx << 1;
            int x1 = x0 + 1 < width ? x0 + 1 : x0;
            uint p00 = row0[x0], p10 = row0[x1], p01 = row1[x0], p11 = row1[x1];
            int r = ((int)ExtractR(p00, swapRb) + (int)ExtractR(p10, swapRb) + (int)ExtractR(p01, swapRb) + (int)ExtractR(p11, swapRb) + 2) >> 2;
            int g = ((int)((p00 >> 8) & 0xFF) + (int)((p10 >> 8) & 0xFF) + (int)((p01 >> 8) & 0xFF) + (int)((p11 >> 8) & 0xFF) + 2) >> 2;
            int b = ((int)ExtractB(p00, swapRb) + (int)ExtractB(p10, swapRb) + (int)ExtractB(p01, swapRb) + (int)ExtractB(p11, swapRb) + 2) >> 2;
            int uvOff = cx << 1;
            uvRow[uvOff + uOff] = ClampByte(((c.Ur * r + c.Ug * g + c.Ub * b + 128) >> 8) + 128);
            uvRow[uvOff + vOff] = ClampByte(((c.Vr * r + c.Vg * g + c.Vb * b + 128) >> 8) + 128);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertSemiPlanarRowTail4Bpp(
        ReadOnlySpan<byte> yRow, ReadOnlySpan<byte> uvRow, Span<uint> dstRow,
        int startX, int width, in YuvCoefficients c, bool swapRb, bool swapUv)
    {
        int uOff = swapUv ? 1 : 0;
        int vOff = swapUv ? 0 : 1;
        for (int x = startX; x < width; x++)
        {
            int uvOff = (x >> 1) << 1;
            int cVal = c.CScale * Math.Max(0, yRow[x] - c.CSub) + 128;
            int d = uvRow[uvOff + uOff] - 128;
            int e = uvRow[uvOff + vOff] - 128;
            uint r = ClampByte((cVal + c.RFromV * e) >> 8);
            uint g = ClampByte((cVal + c.GFromU * d + c.GFromV * e) >> 8);
            uint b = ClampByte((cVal + c.BFromU * d) >> 8);
            dstRow[x] = swapRb ? b | (g << 8) | (r << 16) | 0xFF000000u : r | (g << 8) | (b << 16) | 0xFF000000u;
        }
    }

    private static void ConvertSemiPlanarToPackedScalar(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format, in YuvCoefficients c, bool swapUv)
    {
        int bpp = GetBpp(format);
        bool swapRb = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        int rOff = swapRb ? 2 : 0, bOff = swapRb ? 0 : 2;
        bool writeAlpha = bpp == 4;
        int uOff = swapUv ? 1 : 0, vOff = swapUv ? 0 : 1;

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> yRow = srcY.Slice(y * srcYStride, width);
            ReadOnlySpan<byte> uvRow = srcUv.Slice((y >> 1) * srcUvStride, ((width + 1) >> 1) * 2);
            Span<byte> dstRow = dst.Slice(y * dstRowBytes, width * bpp);
            for (int x = 0; x < width; x++)
            {
                int uvOff = (x >> 1) << 1;
                WriteYuvPixel(dstRow, x * bpp, yRow[x], uvRow[uvOff + uOff], uvRow[uvOff + vOff], rOff, bOff, writeAlpha, in c);
            }
        }
    }

    private static void ConvertPlanar420ToPackedScalar(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcU, int srcUStride, ReadOnlySpan<byte> srcV, int srcVStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format, in YuvCoefficients c)
    {
        int bpp = GetBpp(format);
        bool swapRb = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        int rOff = swapRb ? 2 : 0, bOff = swapRb ? 0 : 2;
        bool writeAlpha = bpp == 4;
        int uvW = (width + 1) >> 1;

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> yRow = srcY.Slice(y * srcYStride, width);
            ReadOnlySpan<byte> uRow = srcU.Slice((y >> 1) * srcUStride, uvW);
            ReadOnlySpan<byte> vRow = srcV.Slice((y >> 1) * srcVStride, uvW);
            Span<byte> dstRow = dst.Slice(y * dstRowBytes, width * bpp);
            for (int x = 0; x < width; x++)
            {
                int cx = x >> 1;
                WriteYuvPixel(dstRow, x * bpp, yRow[x], uRow[cx], vRow[cx], rOff, bOff, writeAlpha, in c);
            }
        }
    }

    private static void ConvertPacked422ToPackedScalar(
        ReadOnlySpan<byte> src, int srcRowBytes, int width, int height,
        Span<byte> dst, int dstRowBytes, PixelFormat format, in YuvCoefficients c, bool uyvy)
    {
        int bpp = GetBpp(format);
        bool swapRb = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        int rOff = swapRb ? 2 : 0, bOff = swapRb ? 0 : 2;
        bool writeAlpha = bpp == 4;

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> sRow = src.Slice(y * srcRowBytes, width * 2);
            Span<byte> dRow = dst.Slice(y * dstRowBytes, width * bpp);
            for (int x = 0; x < width; x += 2)
            {
                int si = x * 2;
                int y0 = uyvy ? sRow[si + 1] : sRow[si];
                int u = uyvy ? sRow[si] : sRow[si + 1];
                int y1 = uyvy ? sRow[si + 3] : sRow[si + 2];
                int v = uyvy ? sRow[si + 2] : sRow[si + 3];
                WriteYuvPixel(dRow, x * bpp, y0, u, v, rOff, bOff, writeAlpha, in c);
                WriteYuvPixel(dRow, (x + 1) * bpp, y1, u, v, rOff, bOff, writeAlpha, in c);
            }
        }
    }

    private static void ConvertPackedToSemiPlanar420Scalar(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride, in YuvCoefficients c, bool swapUv)
    {
        int bpp = GetBpp(format);
        bool swapRb = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        int rOff = swapRb ? 2 : 0, bOff = swapRb ? 0 : 2;
        int uOff = swapUv ? 1 : 0, vOff = swapUv ? 0 : 1;

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = src.Slice(y * srcRowBytes, width * bpp);
            Span<byte> yRow = dstY.Slice(y * dstYStride, width);
            for (int x = 0; x < width; x++)
            {
                int off = x * bpp;
                yRow[x] = ClampByte(((c.Yr * row[off + rOff] + c.Yg * row[off + 1] + c.Yb * row[off + bOff] + 128) >> 8) + c.YOffset);
            }
        }

        int uvW = (width + 1) >> 1, uvH = (height + 1) >> 1;
        for (int cy = 0; cy < uvH; cy++)
        {
            int y0 = cy << 1;
            int y1 = y0 + 1 < height ? y0 + 1 : y0;
            ReadOnlySpan<byte> row0 = src.Slice(y0 * srcRowBytes, width * bpp);
            ReadOnlySpan<byte> row1 = src.Slice(y1 * srcRowBytes, width * bpp);
            Span<byte> uvRow = dstUv.Slice(cy * dstUvStride, uvW * 2);
            for (int cx = 0; cx < uvW; cx++)
            {
                int x0 = cx << 1, x1 = x0 + 1 < width ? x0 + 1 : x0;
                int o0 = x0 * bpp, o1 = x1 * bpp;
                int r = (row0[o0 + rOff] + row0[o1 + rOff] + row1[o0 + rOff] + row1[o1 + rOff] + 2) >> 2;
                int g = (row0[o0 + 1] + row0[o1 + 1] + row1[o0 + 1] + row1[o1 + 1] + 2) >> 2;
                int b = (row0[o0 + bOff] + row0[o1 + bOff] + row1[o0 + bOff] + row1[o1 + bOff] + 2) >> 2;
                int uvOff = cx << 1;
                uvRow[uvOff + uOff] = ClampByte(((c.Ur * r + c.Ug * g + c.Ub * b + 128) >> 8) + 128);
                uvRow[uvOff + vOff] = ClampByte(((c.Vr * r + c.Vg * g + c.Vb * b + 128) >> 8) + 128);
            }
        }
    }

    private static void ConvertPackedToPlanar420Scalar(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstU, int dstUStride, Span<byte> dstV, int dstVStride, in YuvCoefficients c)
    {
        int bpp = GetBpp(format);
        bool swapRb = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        int rOff = swapRb ? 2 : 0, bOff = swapRb ? 0 : 2;

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = src.Slice(y * srcRowBytes, width * bpp);
            Span<byte> yRow = dstY.Slice(y * dstYStride, width);
            for (int x = 0; x < width; x++)
            {
                int off = x * bpp;
                yRow[x] = ClampByte(((c.Yr * row[off + rOff] + c.Yg * row[off + 1] + c.Yb * row[off + bOff] + 128) >> 8) + c.YOffset);
            }
        }

        int uvW = (width + 1) >> 1, uvH = (height + 1) >> 1;
        for (int cy = 0; cy < uvH; cy++)
        {
            int y0 = cy << 1;
            int y1 = y0 + 1 < height ? y0 + 1 : y0;
            ReadOnlySpan<byte> row0 = src.Slice(y0 * srcRowBytes, width * bpp);
            ReadOnlySpan<byte> row1 = src.Slice(y1 * srcRowBytes, width * bpp);
            Span<byte> uRow = dstU.Slice(cy * dstUStride, uvW);
            Span<byte> vRow = dstV.Slice(cy * dstVStride, uvW);
            for (int cx = 0; cx < uvW; cx++)
            {
                int x0 = cx << 1, x1 = x0 + 1 < width ? x0 + 1 : x0;
                int o0 = x0 * bpp, o1 = x1 * bpp;
                int r = (row0[o0 + rOff] + row0[o1 + rOff] + row1[o0 + rOff] + row1[o1 + rOff] + 2) >> 2;
                int g = (row0[o0 + 1] + row0[o1 + 1] + row1[o0 + 1] + row1[o1 + 1] + 2) >> 2;
                int b = (row0[o0 + bOff] + row0[o1 + bOff] + row1[o0 + bOff] + row1[o1 + bOff] + 2) >> 2;
                uRow[cx] = ClampByte(((c.Ur * r + c.Ug * g + c.Ub * b + 128) >> 8) + 128);
                vRow[cx] = ClampByte(((c.Vr * r + c.Vg * g + c.Vb * b + 128) >> 8) + 128);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteYuvPixel(Span<byte> dst, int off, int yVal, int uVal, int vVal, int rOff, int bOff, bool writeAlpha, in YuvCoefficients c)
    {
        int cVal = c.CScale * Math.Max(0, yVal - c.CSub) + 128;
        int d = uVal - 128;
        int e = vVal - 128;
        dst[off + rOff] = ClampByte((cVal + c.RFromV * e) >> 8);
        dst[off + 1] = ClampByte((cVal + c.GFromU * d + c.GFromV * e) >> 8);
        dst[off + bOff] = ClampByte((cVal + c.BFromU * d) >> 8);
        if (writeAlpha) dst[off + 3] = 255;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExtractR(uint px, bool swapRb) => swapRb ? (px >> 16) & 0xFF : px & 0xFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExtractB(uint px, bool swapRb) => swapRb ? px & 0xFF : (px >> 16) & 0xFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int v) => (uint)v <= 255u ? (byte)v : (v < 0 ? (byte)0 : (byte)255);
}
