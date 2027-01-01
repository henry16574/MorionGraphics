using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class YCbCrColorConverter
{
    private static Vector128<byte> ShiftRight2BytesMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0); }

    private static Vector128<byte> ShiftRight4BytesMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0, 0, 0); }

    /// <summary>
    /// 跨平台 <c>Vector128</c> 4:4:4 YCbCr → RGBA 列轉換核心（獨立 <c>NoInlining</c> 以保護桌面 AVX-512/AVX2 入口）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Convert444RowToRgbaVector128(
        int width,
        ref byte yRowRef, ref byte cbRowRef, ref byte crRowRef, ref byte dstRowRef)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || width < 8)
            return 0;

        int x = 0;

        if (Sse2.IsSupported)
        {
            Vector128<byte> vZeroB = Vector128<byte>.Zero;
            Vector128<byte> vAlpha = Vector128.Create((byte)255);
            Vector128<short> v128 = Vector128.Create((short)128);
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector128<short> vR = Vector128.Create((short)22970);
            Vector128<short> vGcb = Vector128.Create((short)-5638);
            Vector128<short> vGcr = Vector128.Create((short)-11700);
            Vector128<short> vB = Vector128.Create((short)29032);

            for (; x + 16 <= width; x += 16)
            {
                Vector128<byte> cbBytes = Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRowRef, x));
                Vector128<byte> crBytes = Vector128.LoadUnsafe(ref Unsafe.Add(ref crRowRef, x));
                Vector128<short> cbLo = Sse2.Subtract(Sse2.UnpackLow(cbBytes, vZeroB).AsInt16(), v128);
                Vector128<short> cbHi = Sse2.Subtract(Sse2.UnpackHigh(cbBytes, vZeroB).AsInt16(), v128);
                Vector128<short> crLo = Sse2.Subtract(Sse2.UnpackLow(crBytes, vZeroB).AsInt16(), v128);
                Vector128<short> crHi = Sse2.Subtract(Sse2.UnpackHigh(crBytes, vZeroB).AsInt16(), v128);

                Store16YCbCrToRgbaSse2(
                    ref yRowRef, x, cbLo, cbHi, crLo, crHi, ref dstRowRef,
                    vZeroB, vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            for (; x + 8 <= width; x += 8)
            {
                Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, x))).AsByte();
                Vector128<byte> cbBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cbRowRef, x))).AsByte();
                Vector128<byte> crBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref crRowRef, x))).AsByte();
                Vector128<short> y16 = Sse2.UnpackLow(yBytes, vZeroB).AsInt16();
                Vector128<short> cb16 = Sse2.Subtract(Sse2.UnpackLow(cbBytes, vZeroB).AsInt16(), v128);
                Vector128<short> cr16 = Sse2.Subtract(Sse2.UnpackLow(crBytes, vZeroB).AsInt16(), v128);

                Store8YCbCrToRgbaSse2(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, x * 4), vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            return x;
        }

        Vector128<short> p128 = Vector128.Create((short)128);
        for (; x + 8 <= width; x += 8)
        {
            Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, x))).AsByte();
            Vector128<byte> cbBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cbRowRef, x))).AsByte();
            Vector128<byte> crBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref crRowRef, x))).AsByte();
            Vector128<short> y16 = Vector128.WidenLower(yBytes).AsInt16();
            Vector128<short> cb16 = Vector128.WidenLower(cbBytes).AsInt16() - p128;
            Vector128<short> cr16 = Vector128.WidenLower(crBytes).AsInt16() - p128;

            Store8YCbCrToRgbaPortable(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, x * 4));
        }

        return x;
    }

    /// <summary>
    /// 跨平台 <c>Vector128</c> 4:2:0 IJG fancy upsample → RGBA 列轉換核心（獨立 <c>NoInlining</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Convert420RowToRgbaVector128(
        int y, int width, int height,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || width < 10 || height <= 0 || y < 0)
            return 0;

        int cw = (width + 1) >> 1;
        if (cw < 6)
            return 0;

        int ch = (height + 1) >> 1;
        int cy = y >> 1;
        int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
        long yRowL = (long)y * yStride;
        long dstRowL = (long)y * width * 4;
        long cbRow0L = (long)cy * cbStride;
        long cbRow1L = (long)cyAdj * cbStride;
        long crRow0L = (long)cy * crStride;
        long crRow1L = (long)cyAdj * crStride;

        if (yRowL < 0 || dstRowL < 0 || cbRow0L < 0 || cbRow1L < 0 || crRow0L < 0 || crRow1L < 0)
            return 0;

        long cbMaxRowL = Math.Max(cbRow0L, cbRow1L);
        long crMaxRowL = Math.Max(crRow0L, crRow1L);
        if (cbMaxRowL >= cbPlane.Length || crMaxRowL >= crPlane.Length || yRowL + width > yPlane.Length || dstRowL + ((long)width * 4) > rgba.Length)
            return 0;

        int cbAvail = cbPlane.Length - (int)cbMaxRowL;
        int crAvail = crPlane.Length - (int)crMaxRowL;
        int kMax8 = Math.Min(Math.Min(cw - 5, (width - 8) >> 1), Math.Min(cbAvail - 7, crAvail - 7));
        if (kMax8 < 1)
            return 0;

        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), (int)yRowL);
        ref byte cb0Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), (int)cbRow0L);
        ref byte cb1Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), (int)cbRow1L);
        ref byte cr0Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), (int)crRow0L);
        ref byte cr1Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), (int)crRow1L);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), (int)dstRowL);

        Convert420PixelScalar(0, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
        Convert420PixelScalar(1, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);

        Vector128<short> v7 = Vector128.Create((short)7);
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<short> v128 = Vector128.Create((short)128);
        int k = 1;

        if (Sse2.IsSupported)
        {
            Vector128<byte> vZeroB = Vector128<byte>.Zero;
            Vector128<byte> vAlpha = Vector128.Create((byte)255);
            Vector128<short> vR = Vector128.Create((short)22970);
            Vector128<short> vGcb = Vector128.Create((short)-5638);
            Vector128<short> vGcr = Vector128.Create((short)-11700);
            Vector128<short> vB = Vector128.Create((short)29032);

            int kMax16 = Math.Min(Math.Min(cw - 9, (width - 16) >> 1), Math.Min(cbAvail - 15, crAvail - 15));
            for (; k <= kMax16; k += 8)
            {
                Upsample420Chroma16Sse2(ref cb0Ref, ref cb1Ref, k, vZeroB, v7, v8, v128, out Vector128<short> cbLo, out Vector128<short> cbHi);
                Upsample420Chroma16Sse2(ref cr0Ref, ref cr1Ref, k, vZeroB, v7, v8, v128, out Vector128<short> crLo, out Vector128<short> crHi);
                Store16YCbCrToRgbaSse2(
                    ref yRowRef, k * 2, cbLo, cbHi, crLo, crHi, ref dstRowRef,
                    vZeroB, vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            for (; k <= kMax8; k += 4)
            {
                Vector128<short> cb16 = Upsample420Chroma8Vector128(ref cb0Ref, ref cb1Ref, k, v7, v8, v128);
                Vector128<short> cr16 = Upsample420Chroma8Vector128(ref cr0Ref, ref cr1Ref, k, v7, v8, v128);
                int px = k * 2;
                Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
                Vector128<short> y16 = Sse2.UnpackLow(yBytes, vZeroB).AsInt16();
                Store8YCbCrToRgbaSse2(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4), vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            return k * 2;
        }

        for (; k <= kMax8; k += 4)
        {
            Vector128<short> cb16 = Upsample420Chroma8Vector128(ref cb0Ref, ref cb1Ref, k, v7, v8, v128);
            Vector128<short> cr16 = Upsample420Chroma8Vector128(ref cr0Ref, ref cr1Ref, k, v7, v8, v128);
            int px = k * 2;
            Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
            Vector128<short> y16 = Vector128.WidenLower(yBytes).AsInt16();
            Store8YCbCrToRgbaPortable(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4));
        }

        return k * 2;
    }

    /// <summary>
    /// 跨平台 <c>Vector128</c> 4:2:2 IJG fancy upsample → RGBA 列轉換核心（獨立 <c>NoInlining</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Convert422RowToRgbaVector128(
        int y, int width,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || width < 10 || y < 0)
            return 0;

        int cw = (width + 1) >> 1;
        if (cw < 6)
            return 0;

        long yRowL = (long)y * yStride;
        long dstRowL = (long)y * width * 4;
        long cbRowL = (long)y * cbStride;
        long crRowL = (long)y * crStride;

        if (yRowL < 0 || dstRowL < 0 || cbRowL < 0 || crRowL < 0)
            return 0;

        if (cbRowL >= cbPlane.Length || crRowL >= crPlane.Length || yRowL + width > yPlane.Length || dstRowL + ((long)width * 4) > rgba.Length)
            return 0;

        int cbAvail = cbPlane.Length - (int)cbRowL;
        int crAvail = crPlane.Length - (int)crRowL;
        int kMax8 = Math.Min(Math.Min(cw - 5, (width - 8) >> 1), Math.Min(cbAvail - 7, crAvail - 7));
        if (kMax8 < 1)
            return 0;

        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), (int)yRowL);
        ref byte cbRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), (int)cbRowL);
        ref byte crRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), (int)crRowL);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), (int)dstRowL);

        Convert422PixelScalar(0, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
        Convert422PixelScalar(1, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);

        Vector128<short> v1 = Vector128.Create((short)1);
        Vector128<short> v2 = Vector128.Create((short)2);
        Vector128<short> v128 = Vector128.Create((short)128);
        int k = 1;

        if (Sse2.IsSupported)
        {
            Vector128<byte> vZeroB = Vector128<byte>.Zero;
            Vector128<byte> vAlpha = Vector128.Create((byte)255);
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector128<short> vR = Vector128.Create((short)22970);
            Vector128<short> vGcb = Vector128.Create((short)-5638);
            Vector128<short> vGcr = Vector128.Create((short)-11700);
            Vector128<short> vB = Vector128.Create((short)29032);

            int kMax16 = Math.Min(Math.Min(cw - 9, (width - 16) >> 1), Math.Min(cbAvail - 15, crAvail - 15));
            for (; k <= kMax16; k += 8)
            {
                Upsample422Chroma16Sse2(ref cbRef, k, vZeroB, v1, v2, v128, out Vector128<short> cbLo, out Vector128<short> cbHi);
                Upsample422Chroma16Sse2(ref crRef, k, vZeroB, v1, v2, v128, out Vector128<short> crLo, out Vector128<short> crHi);
                Store16YCbCrToRgbaSse2(
                    ref yRowRef, k * 2, cbLo, cbHi, crLo, crHi, ref dstRowRef,
                    vZeroB, vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            for (; k <= kMax8; k += 4)
            {
                Vector128<short> cb16 = Upsample422Chroma8Vector128(ref cbRef, k, v1, v2, v128);
                Vector128<short> cr16 = Upsample422Chroma8Vector128(ref crRef, k, v1, v2, v128);
                int px = k * 2;
                Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
                Vector128<short> y16 = Sse2.UnpackLow(yBytes, vZeroB).AsInt16();
                Store8YCbCrToRgbaSse2(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4), vR, vGcb, vGcr, vB, v8, vAlpha);
            }

            return k * 2;
        }

        for (; k <= kMax8; k += 4)
        {
            Vector128<short> cb16 = Upsample422Chroma8Vector128(ref cbRef, k, v1, v2, v128);
            Vector128<short> cr16 = Upsample422Chroma8Vector128(ref crRef, k, v1, v2, v128);
            int px = k * 2;
            Vector128<byte> yBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref yRowRef, px))).AsByte();
            Vector128<short> y16 = Vector128.WidenLower(yBytes).AsInt16();
            Store8YCbCrToRgbaPortable(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4));
        }

        return k * 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample420Chroma16Sse2(
        ref byte row0Ref, ref byte row1Ref, int k,
        Vector128<byte> vZeroB, Vector128<short> v7, Vector128<short> v8, Vector128<short> v128,
        out Vector128<short> outLo, out Vector128<short> outHi)
    {
        Vector128<byte> b0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref row0Ref, k - 1));
        Vector128<byte> b1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref row1Ref, k - 1));
        Vector128<short> u0L = Sse2.UnpackLow(b0, vZeroB).AsInt16();
        Vector128<short> u0H = Sse2.UnpackHigh(b0, vZeroB).AsInt16();
        Vector128<short> u1L = Sse2.UnpackLow(b1, vZeroB).AsInt16();
        Vector128<short> u1H = Sse2.UnpackHigh(b1, vZeroB).AsInt16();

        Vector128<short> vL = Sse2.Add(Sse2.Add(Sse2.Add(u0L, u0L), u0L), u1L);
        Vector128<short> vH = Sse2.Add(Sse2.Add(Sse2.Add(u0H, u0H), u0H), u1H);
        Vector128<short> vC = Sse2.Or(Sse2.ShiftRightLogical128BitLane(vL, 2), Sse2.ShiftLeftLogical128BitLane(vH, 14));
        Vector128<short> vR = Sse2.Or(Sse2.ShiftRightLogical128BitLane(vL, 4), Sse2.ShiftLeftLogical128BitLane(vH, 12));
        Vector128<short> vC3 = Sse2.Add(Sse2.Add(vC, vC), vC);

        Vector128<short> even = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(vC3, vL), v8), 4), v128);
        Vector128<short> odd = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(vC3, vR), v7), 4), v128);
        outLo = Sse2.UnpackLow(even, odd);
        outHi = Sse2.UnpackHigh(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample422Chroma16Sse2(
        ref byte rowRef, int k,
        Vector128<byte> vZeroB, Vector128<short> v1, Vector128<short> v2, Vector128<short> v128,
        out Vector128<short> outLo, out Vector128<short> outHi)
    {
        Vector128<byte> b0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, k - 1));
        Vector128<short> vL = Sse2.UnpackLow(b0, vZeroB).AsInt16();
        Vector128<short> vH = Sse2.UnpackHigh(b0, vZeroB).AsInt16();
        Vector128<short> vC = Sse2.Or(Sse2.ShiftRightLogical128BitLane(vL, 2), Sse2.ShiftLeftLogical128BitLane(vH, 14));
        Vector128<short> vR = Sse2.Or(Sse2.ShiftRightLogical128BitLane(vL, 4), Sse2.ShiftLeftLogical128BitLane(vH, 12));
        Vector128<short> vC3 = Sse2.Add(Sse2.Add(vC, vC), vC);

        Vector128<short> even = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(vC3, vL), v1), 2), v128);
        Vector128<short> odd = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(vC3, vR), v2), 2), v128);
        outLo = Sse2.UnpackLow(even, odd);
        outHi = Sse2.UnpackHigh(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Upsample420Chroma8Vector128(
        ref byte row0Ref, ref byte row1Ref, int k,
        Vector128<short> v7, Vector128<short> v8, Vector128<short> v128)
    {
        Vector128<byte> b0 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref row0Ref, k - 1))).AsByte();
        Vector128<byte> b1 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref row1Ref, k - 1))).AsByte();
        Vector128<short> v0 = Sse2.IsSupported ? Sse2.UnpackLow(b0, Vector128<byte>.Zero).AsInt16() : Vector128.WidenLower(b0).AsInt16();
        Vector128<short> v1 = Sse2.IsSupported ? Sse2.UnpackLow(b1, Vector128<byte>.Zero).AsInt16() : Vector128.WidenLower(b1).AsInt16();
        Vector128<short> vv = (v0 + v0 + v0) + v1;
        Vector128<short> vvC = Sse2.IsSupported
            ? Sse2.ShiftRightLogical128BitLane(vv, 2)
            : Vector128.ShuffleNative(vv.AsByte(), ShiftRight2BytesMask).AsInt16();
        Vector128<short> vvR = Sse2.IsSupported
            ? Sse2.ShiftRightLogical128BitLane(vv, 4)
            : Vector128.ShuffleNative(vv.AsByte(), ShiftRight4BytesMask).AsInt16();
        Vector128<short> vvC3 = vvC + vvC + vvC;
        Vector128<short> even = ((vvC3 + vv + v8) >> 4) - v128;
        Vector128<short> odd = ((vvC3 + vvR + v7) >> 4) - v128;
        return InterleaveLowInt16(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Upsample422Chroma8Vector128(
        ref byte rowRef, int k,
        Vector128<short> v1, Vector128<short> v2, Vector128<short> v128)
    {
        Vector128<byte> b0 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rowRef, k - 1))).AsByte();
        Vector128<short> vv = Sse2.IsSupported ? Sse2.UnpackLow(b0, Vector128<byte>.Zero).AsInt16() : Vector128.WidenLower(b0).AsInt16();
        Vector128<short> vvC = Sse2.IsSupported
            ? Sse2.ShiftRightLogical128BitLane(vv, 2)
            : Vector128.ShuffleNative(vv.AsByte(), ShiftRight2BytesMask).AsInt16();
        Vector128<short> vvR = Sse2.IsSupported
            ? Sse2.ShiftRightLogical128BitLane(vv, 4)
            : Vector128.ShuffleNative(vv.AsByte(), ShiftRight4BytesMask).AsInt16();
        Vector128<short> vvC3 = vvC + vvC + vvC;
        Vector128<short> even = ((vvC3 + vv + v1) >> 2) - v128;
        Vector128<short> odd = ((vvC3 + vvR + v2) >> 2) - v128;
        return InterleaveLowInt16(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> InterleaveLowInt16(Vector128<short> even, Vector128<short> odd)
    {
        if (Sse2.IsSupported)
            return Sse2.UnpackLow(even, odd);
        if (AdvSimd.Arm64.IsSupported)
            return AdvSimd.Arm64.ZipLow(even, odd);
        return (Vector128.WidenLower(even.AsUInt16()) | (Vector128.WidenLower(odd.AsUInt16()) << 16)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16YCbCrToRgbaSse2(
        ref byte yRowRef, int px,
        Vector128<short> cbLo, Vector128<short> cbHi,
        Vector128<short> crLo, Vector128<short> crHi,
        ref byte dstRowRef,
        Vector128<byte> vZeroB,
        Vector128<short> vR, Vector128<short> vGcb, Vector128<short> vGcr, Vector128<short> vB,
        Vector128<short> v8, Vector128<byte> vAlpha)
    {
        Vector128<byte> yBytes = Vector128.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px));
        Vector128<short> yLo = Sse2.UnpackLow(yBytes, vZeroB).AsInt16();
        Vector128<short> yHi = Sse2.UnpackHigh(yBytes, vZeroB).AsInt16();

        Vector128<short> cbSLo = Sse2.ShiftLeftLogical(cbLo, 6);
        Vector128<short> crSLo = Sse2.ShiftLeftLogical(crLo, 6);
        Vector128<short> cbSHi = Sse2.ShiftLeftLogical(cbHi, 6);
        Vector128<short> crSHi = Sse2.ShiftLeftLogical(crHi, 6);

        Vector128<short> rLo = Sse2.Add(yLo, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(crSLo, vR), v8), 4));
        Vector128<short> rHi = Sse2.Add(yHi, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(crSHi, vR), v8), 4));
        Vector128<short> gLo = Sse2.Add(yLo, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.MultiplyHigh(cbSLo, vGcb), Sse2.MultiplyHigh(crSLo, vGcr)), v8), 4));
        Vector128<short> gHi = Sse2.Add(yHi, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.MultiplyHigh(cbSHi, vGcb), Sse2.MultiplyHigh(crSHi, vGcr)), v8), 4));
        Vector128<short> bLo = Sse2.Add(yLo, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(cbSLo, vB), v8), 4));
        Vector128<short> bHi = Sse2.Add(yHi, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(cbSHi, vB), v8), 4));

        Vector128<byte> r8 = Sse2.PackUnsignedSaturate(rLo, rHi);
        Vector128<byte> g8 = Sse2.PackUnsignedSaturate(gLo, gHi);
        Vector128<byte> b8 = Sse2.PackUnsignedSaturate(bLo, bHi);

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
    private static void Store8YCbCrToRgbaSse2(
        Vector128<short> y16, Vector128<short> cb16, Vector128<short> cr16,
        ref byte dst,
        Vector128<short> vR, Vector128<short> vGcb, Vector128<short> vGcr, Vector128<short> vB,
        Vector128<short> v8, Vector128<byte> vAlpha)
    {
        Vector128<short> cbS = Sse2.ShiftLeftLogical(cb16, 6);
        Vector128<short> crS = Sse2.ShiftLeftLogical(cr16, 6);

        Vector128<short> r16 = Sse2.Add(y16, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(crS, vR), v8), 4));
        Vector128<short> g16 = Sse2.Add(y16, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.MultiplyHigh(cbS, vGcb), Sse2.MultiplyHigh(crS, vGcr)), v8), 4));
        Vector128<short> b16 = Sse2.Add(y16, Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyHigh(cbS, vB), v8), 4));

        Vector128<byte> r8 = Sse2.PackUnsignedSaturate(r16, r16);
        Vector128<byte> g8 = Sse2.PackUnsignedSaturate(g16, g16);
        Vector128<byte> b8 = Sse2.PackUnsignedSaturate(b16, b16);

        Vector128<byte> rg = Sse2.UnpackLow(r8, g8);
        Vector128<byte> ba = Sse2.UnpackLow(b8, vAlpha);

        Sse2.UnpackLow(rg.AsUInt16(), ba.AsUInt16()).AsByte().StoreUnsafe(ref dst, 0);
        Sse2.UnpackHigh(rg.AsUInt16(), ba.AsUInt16()).AsByte().StoreUnsafe(ref dst, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8YCbCrToRgbaPortable(
        Vector128<short> y16, Vector128<short> cb16, Vector128<short> cr16,
        ref byte dst)
    {
        Vector128<int> yLo = Vector128.WidenLower(y16);
        Vector128<int> yHi = Vector128.WidenUpper(y16);
        Vector128<int> cbLo = Vector128.WidenLower(cb16);
        Vector128<int> cbHi = Vector128.WidenUpper(cb16);
        Vector128<int> crLo = Vector128.WidenLower(cr16);
        Vector128<int> crHi = Vector128.WidenUpper(cr16);

        Vector128<int> vR = Vector128.Create(91881);
        Vector128<int> vGcb = Vector128.Create(-22554);
        Vector128<int> vGcr = Vector128.Create(-46802);
        Vector128<int> vB = Vector128.Create(116130);
        Vector128<int> vHalf = Vector128.Create(32768);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);

        Vector128<int> rLo = Vector128.Min(Vector128.Max(yLo + (((crLo * vR) + vHalf) >> 16), vZero), v255);
        Vector128<int> gLo = Vector128.Min(Vector128.Max(yLo + (((cbLo * vGcb) + (crLo * vGcr) + vHalf) >> 16), vZero), v255);
        Vector128<int> bLo = Vector128.Min(Vector128.Max(yLo + (((cbLo * vB) + vHalf) >> 16), vZero), v255);
        Vector128<uint> rgbaLo = rLo.AsUInt32() | (gLo.AsUInt32() << 8) | (bLo.AsUInt32() << 16) | vAlpha;

        Vector128<int> rHi = Vector128.Min(Vector128.Max(yHi + (((crHi * vR) + vHalf) >> 16), vZero), v255);
        Vector128<int> gHi = Vector128.Min(Vector128.Max(yHi + (((cbHi * vGcb) + (crHi * vGcr) + vHalf) >> 16), vZero), v255);
        Vector128<int> bHi = Vector128.Min(Vector128.Max(yHi + (((cbHi * vB) + vHalf) >> 16), vZero), v255);
        Vector128<uint> rgbaHi = rHi.AsUInt32() | (gHi.AsUInt32() << 8) | (bHi.AsUInt32() << 16) | vAlpha;

        rgbaLo.AsByte().StoreUnsafe(ref dst, 0);
        rgbaHi.AsByte().StoreUnsafe(ref dst, 16);
    }

    internal static void Convert444RowToRgbaScalar(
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
        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), yRow);
        ref byte cbRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), cbRow);
        ref byte crRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), crRow);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow);
        for (int x = 0; x < width; x++)
        {
            ConvertPixelScalar(
                Unsafe.Add(ref yRowRef, x),
                Unsafe.Add(ref cbRowRef, x),
                Unsafe.Add(ref crRowRef, x),
                ref Unsafe.Add(ref dstRowRef, x * 4));
        }
    }

    internal static void Convert420RowToRgbaScalar(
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
        ref byte yRowRef = ref yPlane[yRow];
        ref byte cb0Ref = ref cbPlane[cy * cbStride];
        ref byte cb1Ref = ref cbPlane[cyAdj * cbStride];
        ref byte cr0Ref = ref crPlane[cy * crStride];
        ref byte cr1Ref = ref crPlane[cyAdj * crStride];
        ref byte dstRowRef = ref rgba[dstRow];
        for (int x = 0; x < width; x++)
        {
            Convert420PixelScalar(x, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
        }
    }

    internal static void Convert422RowToRgbaScalar(
        int y, int width,
        byte[] yPlane, int yStride,
        byte[] cbPlane, int cbStride,
        byte[] crPlane, int crStride,
        byte[] rgba)
    {
        int dstRow = y * width * 4;
        int yRow = y * yStride;
        int cw = (width + 1) >> 1;
        ref byte yRowRef = ref yPlane[yRow];
        ref byte cbRef = ref cbPlane[y * cbStride];
        ref byte crRef = ref crPlane[y * crStride];
        ref byte dstRowRef = ref rgba[dstRow];
        for (int x = 0; x < width; x++)
        {
            Convert422PixelScalar(x, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
        }
    }
}
