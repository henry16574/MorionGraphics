using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Morion.Graphics.Imaging;

internal static partial class YCbCrColorConverter
{
    private static int Convert444RowToRgbaAdvSimd(
        int width,
        ref byte yRowRef, ref byte cbRowRef, ref byte crRowRef, ref byte dstRowRef)
    {
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector64<byte> vAlpha = Vector64.Create((byte)255);
        int x = 0;

        for (; x + 8 <= width; x += 8)
        {
            Vector128<short> y16 = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref yRowRef, x))).AsInt16();
            Vector128<short> cb16 = AdvSimd.Subtract(AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref cbRowRef, x))).AsInt16(), v128);
            Vector128<short> cr16 = AdvSimd.Subtract(AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref crRowRef, x))).AsInt16(), v128);
            Store8YCbCrToRgbaAdvSimd(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, x * 4), v8, vAlpha);
        }
        return x;
    }

    private static int Convert420RowToRgbaAdvSimd(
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

        int cbMaxRow = Math.Max(cbRow0, cbRow1);
        int crMaxRow = Math.Max(crRow0, crRow1);
        int kMax = Math.Min(
            Math.Min(cw - 5, (width - 8) >> 1),
            Math.Min((cbPlane.Length - cbMaxRow) - 7, (crPlane.Length - crMaxRow) - 7));
        if (kMax < 1) return 0;

        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), yRow);
        ref byte cb0Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), cbRow0);
        ref byte cb1Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), cbRow1);
        ref byte cr0Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), crRow0);
        ref byte cr1Ref = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), crRow1);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow);

        Convert420PixelScalar(0, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);
        Convert420PixelScalar(1, cw, ref yRowRef, ref cb0Ref, ref cb1Ref, ref cr0Ref, ref cr1Ref, ref dstRowRef);

        Vector128<short> v7 = Vector128.Create((short)7);
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector64<byte> vAlpha = Vector64.Create((byte)255);

        int k = 1;
        for (; k <= kMax; k += 4)
        {
            Vector128<short> cb16 = Upsample420Chroma8AdvSimd(ref cb0Ref, ref cb1Ref, k, v7, v8, v128);
            Vector128<short> cr16 = Upsample420Chroma8AdvSimd(ref cr0Ref, ref cr1Ref, k, v7, v8, v128);
            int px = k * 2;
            Vector128<short> y16 = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px))).AsInt16();
            Store8YCbCrToRgbaAdvSimd(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4), v8, vAlpha);
        }

        return k * 2;
    }

    private static int Convert422RowToRgbaAdvSimd(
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

        int kMax = Math.Min(
            Math.Min(cw - 5, (width - 8) >> 1),
            Math.Min((cbPlane.Length - cbRow) - 7, (crPlane.Length - crRow) - 7));
        if (kMax < 1) return 0;

        ref byte yRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(yPlane), yRow);
        ref byte cbRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cbPlane), cbRow);
        ref byte crRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(crPlane), crRow);
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), dstRow);

        Convert422PixelScalar(0, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);
        Convert422PixelScalar(1, cw, ref yRowRef, ref cbRef, ref crRef, ref dstRowRef);

        Vector128<short> v1 = Vector128.Create((short)1);
        Vector128<short> v2 = Vector128.Create((short)2);
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector64<byte> vAlpha = Vector64.Create((byte)255);

        int k = 1;
        for (; k <= kMax; k += 4)
        {
            Vector128<short> cb16 = Upsample422Chroma8AdvSimd(ref cbRef, k, v1, v2, v128);
            Vector128<short> cr16 = Upsample422Chroma8AdvSimd(ref crRef, k, v1, v2, v128);
            int px = k * 2;
            Vector128<short> y16 = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref yRowRef, px))).AsInt16();
            Store8YCbCrToRgbaAdvSimd(y16, cb16, cr16, ref Unsafe.Add(ref dstRowRef, px * 4), v8, vAlpha);
        }

        return k * 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Upsample420Chroma8AdvSimd(
        ref byte row0Ref, ref byte row1Ref, int k,
        Vector128<short> v7, Vector128<short> v8, Vector128<short> v128)
    {
        Vector64<byte> b0 = Vector64.LoadUnsafe(ref Unsafe.Add(ref row0Ref, k - 1));
        Vector64<byte> b1 = Vector64.LoadUnsafe(ref Unsafe.Add(ref row1Ref, k - 1));
        Vector128<short> v0 = AdvSimd.ZeroExtendWideningLower(b0).AsInt16();
        Vector128<short> v1 = AdvSimd.ZeroExtendWideningLower(b1).AsInt16();
        Vector128<short> vv = AdvSimd.Add(AdvSimd.Add(AdvSimd.Add(v0, v0), v0), v1);
        Vector128<short> vvC = AdvSimd.ExtractVector128(vv.AsByte(), vv.AsByte(), 2).AsInt16();
        Vector128<short> vvR = AdvSimd.ExtractVector128(vv.AsByte(), vv.AsByte(), 4).AsInt16();
        Vector128<short> vvC3 = AdvSimd.Add(AdvSimd.Add(vvC, vvC), vvC);
        Vector128<short> even = AdvSimd.Subtract(AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(vvC3, vv), v8), 4), v128);
        Vector128<short> odd = AdvSimd.Subtract(AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(vvC3, vvR), v7), 4), v128);
        return AdvSimd.Arm64.ZipLow(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Upsample422Chroma8AdvSimd(
        ref byte rowRef, int k,
        Vector128<short> v1, Vector128<short> v2, Vector128<short> v128)
    {
        Vector64<byte> b0 = Vector64.LoadUnsafe(ref Unsafe.Add(ref rowRef, k - 1));
        Vector128<short> vv = AdvSimd.ZeroExtendWideningLower(b0).AsInt16();
        Vector128<short> vvC = AdvSimd.ExtractVector128(vv.AsByte(), vv.AsByte(), 2).AsInt16();
        Vector128<short> vvR = AdvSimd.ExtractVector128(vv.AsByte(), vv.AsByte(), 4).AsInt16();
        Vector128<short> vvC3 = AdvSimd.Add(AdvSimd.Add(vvC, vvC), vvC);
        Vector128<short> even = AdvSimd.Subtract(AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(vvC3, vv), v1), 2), v128);
        Vector128<short> odd = AdvSimd.Subtract(AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(vvC3, vvR), v2), 2), v128);
        return AdvSimd.Arm64.ZipLow(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8YCbCrToRgbaAdvSimd(
        Vector128<short> y16, Vector128<short> cb16, Vector128<short> cr16,
        ref byte dst, Vector128<short> v8, Vector64<byte> vAlpha)
    {
        Vector128<int> cb = AdvSimd.SignExtendWideningLower(cb16.GetLower());
        Vector128<int> cbH = AdvSimd.SignExtendWideningUpper(cb16);
        Vector128<int> cr = AdvSimd.SignExtendWideningLower(cr16.GetLower());
        Vector128<int> crH = AdvSimd.SignExtendWideningUpper(cr16);

        Vector128<int> vR = Vector128.Create(91881);
        Vector128<int> vGcb = Vector128.Create(-22554);
        Vector128<int> vGcr = Vector128.Create(-46802);
        Vector128<int> vB = Vector128.Create(116130);
        Vector128<int> vHalf = Vector128.Create(32768);
        _ = v8;

        Vector128<int> rLo = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Multiply(cr, vR), vHalf), 16);
        Vector128<int> rHi = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Multiply(crH, vR), vHalf), 16);
        Vector128<int> gLo = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(AdvSimd.Multiply(cb, vGcb), AdvSimd.Multiply(cr, vGcr)), vHalf), 16);
        Vector128<int> gHi = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Add(AdvSimd.Multiply(cbH, vGcb), AdvSimd.Multiply(crH, vGcr)), vHalf), 16);
        Vector128<int> bLo = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Multiply(cb, vB), vHalf), 16);
        Vector128<int> bHi = AdvSimd.ShiftRightArithmetic(AdvSimd.Add(AdvSimd.Multiply(cbH, vB), vHalf), 16);

        Vector128<short> r16 = AdvSimd.Add(y16, Vector128.Create(AdvSimd.ExtractNarrowingSaturateLower(rLo), AdvSimd.ExtractNarrowingSaturateLower(rHi)));
        Vector128<short> g16 = AdvSimd.Add(y16, Vector128.Create(AdvSimd.ExtractNarrowingSaturateLower(gLo), AdvSimd.ExtractNarrowingSaturateLower(gHi)));
        Vector128<short> b16 = AdvSimd.Add(y16, Vector128.Create(AdvSimd.ExtractNarrowingSaturateLower(bLo), AdvSimd.ExtractNarrowingSaturateLower(bHi)));

        Vector64<byte> r8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(r16);
        Vector64<byte> g8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(g16);
        Vector64<byte> b8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(b16);

        Vector64<byte> rg0 = AdvSimd.Arm64.ZipLow(r8, g8);
        Vector64<byte> rg1 = AdvSimd.Arm64.ZipHigh(r8, g8);
        Vector64<byte> ba0 = AdvSimd.Arm64.ZipLow(b8, vAlpha);
        Vector64<byte> ba1 = AdvSimd.Arm64.ZipHigh(b8, vAlpha);

        Vector128<byte> px0 = Vector128.Create(AdvSimd.Arm64.ZipLow(rg0.AsUInt16(), ba0.AsUInt16()).AsByte(),
                                               AdvSimd.Arm64.ZipHigh(rg0.AsUInt16(), ba0.AsUInt16()).AsByte());
        Vector128<byte> px1 = Vector128.Create(AdvSimd.Arm64.ZipLow(rg1.AsUInt16(), ba1.AsUInt16()).AsByte(),
                                               AdvSimd.Arm64.ZipHigh(rg1.AsUInt16(), ba1.AsUInt16()).AsByte());
        px0.StoreUnsafe(ref dst, 0);
        px1.StoreUnsafe(ref dst, 16);
    }
}
