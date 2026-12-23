using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    /// <summary>
    /// 不透明前景文字遮罩 SIMD 混合（AVX2 8-px / SSE4.1 4-px）：
    /// 全零覆蓋率區塊單週期跳過；目標像素皆不透明時執行整數 <c>((src*sa + dst*inv + 128) + ((...)>>8))>>8</c>，
    /// 與純量公式 100% 位元一致。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlitGlyphMaskOpaqueColorSimd(
        byte[] rgbaBuffer,
        byte[] alphaMask,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int x1,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        int count = x1 - x0;
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(alphaMask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgbaBuffer);

        if (Avx2.IsSupported && count >= 4)
        {
            Vector128<ushort> vSrcR128 = Vector128.Create((ushort)colorR);
            Vector128<ushort> vSrcG128 = Vector128.Create((ushort)colorG);
            Vector128<ushort> vSrcB128 = Vector128.Create((ushort)colorB);
            Vector128<ushort> v255_128 = Vector128.Create((ushort)255);
            Vector128<ushort> v128_128 = Vector128.Create((ushort)128);
            Vector128<uint> vAlphaMask128 = Vector128.Create(0xFF000000u);
            Vector128<uint> vMaskFF128 = Vector128.Create(0xFFu);
            Vector128<byte> vOpaqueA = Vector128.Create((byte)255);
            Vector256<uint> vAlphaMask256 = Vector256.Create(0xFF000000u);
            Vector256<uint> vMaskFF256 = Vector256.Create(0xFFu);

            int lim8 = count - 7;
            int lim4 = count - 3;

            for (int py = y0; py < y1; py++)
            {
                ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
                ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
                int i = 0;

                for (; i < lim8; i += 8)
                {
                    ulong cov8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRow, i));
                    if (cov8 == 0UL) continue;

                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector256<uint> dstU = Vector256.LoadUnsafe(ref dPtr).AsUInt32();
                    if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dstU, vAlphaMask256), vAlphaMask256).AsByte()) == -1)
                    {
                        ushort a0 = Unsafe.Add(ref gammaLut, (byte)cov8);
                        ushort a1 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 8));
                        ushort a2 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 16));
                        ushort a3 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 24));
                        ushort a4 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 32));
                        ushort a5 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 40));
                        ushort a6 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 48));
                        ushort a7 = Unsafe.Add(ref gammaLut, (byte)(cov8 >> 56));

                        Vector128<ushort> vSa128 = Vector128.Create(a0, a1, a2, a3, a4, a5, a6, a7);
                        Vector128<ushort> vInv128 = Sse2.Subtract(v255_128, vSa128);

                        Vector256<uint> dr = Avx2.And(dstU, vMaskFF256);
                        Vector256<uint> dg = Avx2.And(Avx2.ShiftRightLogical(dstU, 8), vMaskFF256);
                        Vector256<uint> db = Avx2.And(Avx2.ShiftRightLogical(dstU, 16), vMaskFF256);

                        Vector128<ushort> r16 = Sse2.PackSignedSaturate(dr.GetLower().AsInt32(), dr.GetUpper().AsInt32()).AsUInt16();
                        Vector128<ushort> g16 = Sse2.PackSignedSaturate(dg.GetLower().AsInt32(), dg.GetUpper().AsInt32()).AsUInt16();
                        Vector128<ushort> b16 = Sse2.PackSignedSaturate(db.GetLower().AsInt32(), db.GetUpper().AsInt32()).AsUInt16();

                        Vector128<ushort> outR = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcR128, vSa128), Sse2.MultiplyLow(r16, vInv128)), v128_128);
                        outR = Sse2.ShiftRightLogical(Sse2.Add(outR, Sse2.ShiftRightLogical(outR, 8)), 8);
                        Vector128<ushort> outG = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcG128, vSa128), Sse2.MultiplyLow(g16, vInv128)), v128_128);
                        outG = Sse2.ShiftRightLogical(Sse2.Add(outG, Sse2.ShiftRightLogical(outG, 8)), 8);
                        Vector128<ushort> outB = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcB128, vSa128), Sse2.MultiplyLow(b16, vInv128)), v128_128);
                        outB = Sse2.ShiftRightLogical(Sse2.Add(outB, Sse2.ShiftRightLogical(outB, 8)), 8);

                        Vector128<byte> rb = Sse2.PackUnsignedSaturate(outR.AsInt16(), outR.AsInt16());
                        Vector128<byte> gb = Sse2.PackUnsignedSaturate(outG.AsInt16(), outG.AsInt16());
                        Vector128<byte> bb = Sse2.PackUnsignedSaturate(outB.AsInt16(), outB.AsInt16());
                        Vector128<byte> rg = Sse2.UnpackLow(rb, gb);
                        Vector128<byte> ba = Sse2.UnpackLow(bb, vOpaqueA);
                        Sse2.UnpackLow(rg.AsUInt16(), ba.AsUInt16()).AsByte().StoreUnsafe(ref dPtr);
                        Sse2.UnpackHigh(rg.AsUInt16(), ba.AsUInt16()).AsByte().StoreUnsafe(ref Unsafe.Add(ref dPtr, 16));
                        continue;
                    }

                    BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 8, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                }

                for (; i < lim4; i += 4)
                {
                    uint cov4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, i));
                    if (cov4 == 0u) continue;

                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector128<uint> dstU = Vector128.LoadUnsafe(ref dPtr).AsUInt32();
                    if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(dstU, vAlphaMask128), vAlphaMask128).AsByte()) == 0xFFFF)
                    {
                        ushort a0 = Unsafe.Add(ref gammaLut, (byte)cov4);
                        ushort a1 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 8));
                        ushort a2 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 16));
                        ushort a3 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 24));
                        Vector128<ushort> vSa128 = Vector128.Create(a0, a1, a2, a3, 0, 0, 0, 0);
                        Vector128<ushort> vInv128 = Sse2.Subtract(v255_128, vSa128);

                        Vector128<uint> dr = Sse2.And(dstU, vMaskFF128);
                        Vector128<uint> dg = Sse2.And(Sse2.ShiftRightLogical(dstU, 8), vMaskFF128);
                        Vector128<uint> db = Sse2.And(Sse2.ShiftRightLogical(dstU, 16), vMaskFF128);
                        Vector128<ushort> r16 = Sse2.PackSignedSaturate(dr.AsInt32(), dr.AsInt32()).AsUInt16();
                        Vector128<ushort> g16 = Sse2.PackSignedSaturate(dg.AsInt32(), dg.AsInt32()).AsUInt16();
                        Vector128<ushort> b16 = Sse2.PackSignedSaturate(db.AsInt32(), db.AsInt32()).AsUInt16();

                        Vector128<ushort> outR = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcR128, vSa128), Sse2.MultiplyLow(r16, vInv128)), v128_128);
                        outR = Sse2.ShiftRightLogical(Sse2.Add(outR, Sse2.ShiftRightLogical(outR, 8)), 8);
                        Vector128<ushort> outG = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcG128, vSa128), Sse2.MultiplyLow(g16, vInv128)), v128_128);
                        outG = Sse2.ShiftRightLogical(Sse2.Add(outG, Sse2.ShiftRightLogical(outG, 8)), 8);
                        Vector128<ushort> outB = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrcB128, vSa128), Sse2.MultiplyLow(b16, vInv128)), v128_128);
                        outB = Sse2.ShiftRightLogical(Sse2.Add(outB, Sse2.ShiftRightLogical(outB, 8)), 8);

                        Vector128<byte> rb = Sse2.PackUnsignedSaturate(outR.AsInt16(), outR.AsInt16());
                        Vector128<byte> gb = Sse2.PackUnsignedSaturate(outG.AsInt16(), outG.AsInt16());
                        Vector128<byte> bb = Sse2.PackUnsignedSaturate(outB.AsInt16(), outB.AsInt16());
                        Vector128<byte> rg = Sse2.UnpackLow(rb, gb);
                        Vector128<byte> ba = Sse2.UnpackLow(bb, vOpaqueA);
                        Sse2.UnpackLow(rg.AsUInt16(), ba.AsUInt16()).AsByte().StoreUnsafe(ref dPtr);
                        continue;
                    }

                    BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 4, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                }

                if (i < count)
                    BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }
            return;
        }

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, 0, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlitOpaqueScalarSpan(
        byte[] rgbaBuffer,
        ref byte sRow,
        ref byte dRow,
        int start,
        int end,
        int py,
        int x0,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        for (int i = start; i < end; i++)
        {
            int cov = Unsafe.Add(ref sRow, i);
            if (cov == 0) continue;
            int sa = Unsafe.Add(ref gammaLut, cov);
            ref byte d = ref Unsafe.Add(ref dRow, i << 2);
            if (sa == 255)
            {
                d = (byte)colorR;
                Unsafe.Add(ref d, 1) = (byte)colorG;
                Unsafe.Add(ref d, 2) = (byte)colorB;
                Unsafe.Add(ref d, 3) = 255;
            }
            else if (Unsafe.Add(ref d, 3) == 255)
            {
                int inv = 255 - sa;
                int r = (colorR * sa) + (d * inv) + 128;
                int g = (colorG * sa) + (Unsafe.Add(ref d, 1) * inv) + 128;
                int b = (colorB * sa) + (Unsafe.Add(ref d, 2) * inv) + 128;
                d = (byte)((r + (r >> 8)) >> 8);
                Unsafe.Add(ref d, 1) = (byte)((g + (g >> 8)) >> 8);
                Unsafe.Add(ref d, 2) = (byte)((b + (b >> 8)) >> 8);
            }
            else
            {
                int di = (py * dstRowStride) + ((x0 + i) << 2);
                SoftwareGraphicsRasterizer.BlendPixel(rgbaBuffer, di, new Color((byte)colorR, (byte)colorG, (byte)colorB, (byte)sa));
            }
        }
    }
}
