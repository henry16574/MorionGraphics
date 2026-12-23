using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcColorConverter
{
    private static readonly Vector256<int> DupPairs256 = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3);

    /// <summary>AVX2+FMA / ARM64 AdvSimd YCbCr（8/10/12-bit、4:2:0 / 4:4:4、full/limited）→ RGBA。</summary>
    internal static int ConvertYCbCrRowSimd(
        int outW, int cropX, int subW, int chromaW,
        ref ushort yRow, ref ushort cbRow, ref ushort crRow, ref byte dstRow,
        bool fullRange, float scaleY, float scaleC, float midC, int yOff, float yLimScale, float cLimScale,
        float rv, float gu, float gv, float bu)
    {
        if (subW is not (1 or 2) || (subW == 2 && (cropX & 1) != 0))
            return 0;

        int x = 0;
        float effScaleY = fullRange ? scaleY : yLimScale;
        float effBiasY = fullRange ? 0f : -yOff * yLimScale;
        float effScaleC = fullRange ? scaleC : cLimScale;
        float effBiasC = -midC * effScaleC;

        if (Avx2.IsSupported && Fma.IsSupported && Sse41.IsSupported && BitConverter.IsLittleEndian && outW >= 8)
        {
            Vector256<float> vScaleY = Vector256.Create(effScaleY);
            Vector256<float> vBiasY = Vector256.Create(effBiasY);
            Vector256<float> vScaleC = Vector256.Create(effScaleC);
            Vector256<float> vBiasC = Vector256.Create(effBiasC);
            Vector256<float> vRv = Vector256.Create(rv);
            Vector256<float> vGu = Vector256.Create(gu);
            Vector256<float> vGv = Vector256.Create(gv);
            Vector256<float> vBu = Vector256.Create(bu);
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> v255 = Vector256.Create(255);
            Vector256<int> vOpaque = Vector256.Create(unchecked((int)0xFF000000u));
            Vector256<int> vDup = DupPairs256;

            int sxBase = cropX;
            int cxLimit = subW == 2 ? chromaW - 4 : chromaW - 8;
            for (; x + 8 <= outW; x += 8)
            {
                int sx = sxBase + x;
                int cx = subW == 2 ? (sx >> 1) : sx;
                if (cx > cxLimit) break;

                Vector256<float> yf = Fma.MultiplyAdd(
                    Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref yRow, sx)))),
                    vScaleY, vBiasY);

                Vector256<int> cbI, crI;
                if (subW == 2)
                {
                    ulong cb4 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref cbRow, cx)));
                    ulong cr4 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref crRow, cx)));
                    cbI = Avx2.PermuteVar8x32(Avx2.ConvertToVector256Int32(Vector128.CreateScalar(cb4).AsUInt16()), vDup);
                    crI = Avx2.PermuteVar8x32(Avx2.ConvertToVector256Int32(Vector128.CreateScalar(cr4).AsUInt16()), vDup);
                }
                else
                {
                    cbI = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref cbRow, cx)));
                    crI = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref crRow, cx)));
                }

                Vector256<float> cb = Fma.MultiplyAdd(Avx.ConvertToVector256Single(cbI), vScaleC, vBiasC);
                Vector256<float> cr = Fma.MultiplyAdd(Avx.ConvertToVector256Single(crI), vScaleC, vBiasC);

                Vector256<int> r = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(Fma.MultiplyAdd(vRv, cr, yf))));
                Vector256<int> g = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(Fma.MultiplyAdd(vGv, cr, Fma.MultiplyAdd(vGu, cb, yf)))));
                Vector256<int> b = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(Fma.MultiplyAdd(vBu, cb, yf))));

                Vector256<int> packed = Avx2.Or(Avx2.Or(r, Avx2.ShiftLeftLogical(g, 8)), Avx2.Or(Avx2.ShiftLeftLogical(b, 16), vOpaque));
                packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
            }
            return x;
        }

        if (AdvSimd.Arm64.IsSupported && BitConverter.IsLittleEndian && outW >= 4)
        {
            Vector128<float> vScaleY = Vector128.Create(effScaleY);
            Vector128<float> vBiasY = Vector128.Create(effBiasY);
            Vector128<float> vScaleC = Vector128.Create(effScaleC);
            Vector128<float> vBiasC = Vector128.Create(effBiasC);
            Vector128<float> vRv = Vector128.Create(rv);
            Vector128<float> vGu = Vector128.Create(gu);
            Vector128<float> vGv = Vector128.Create(gv);
            Vector128<float> vBu = Vector128.Create(bu);
            Vector128<int> vZero = Vector128<int>.Zero;
            Vector128<int> v255 = Vector128.Create(255);
            Vector128<int> vOpaque = Vector128.Create(unchecked((int)0xFF000000u));

            int sxBase = cropX;
            int cxLimit = subW == 2 ? chromaW - 2 : chromaW - 4;
            for (; x + 4 <= outW; x += 4)
            {
                int sx = sxBase + x;
                int cx = subW == 2 ? (sx >> 1) : sx;
                if (cx > cxLimit) break;

                Vector128<uint> yU = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref yRow, sx)));
                Vector128<float> yf = AdvSimd.FusedMultiplyAdd(vBiasY, AdvSimd.ConvertToSingle(yU.AsInt32()), vScaleY);

                Vector128<int> cbI, crI;
                if (subW == 2)
                {
                    ushort u0 = Unsafe.Add(ref cbRow, cx), u1 = Unsafe.Add(ref cbRow, cx + 1);
                    ushort v0 = Unsafe.Add(ref crRow, cx), v1 = Unsafe.Add(ref crRow, cx + 1);
                    cbI = Vector128.Create((int)u0, u0, u1, u1);
                    crI = Vector128.Create((int)v0, v0, v1, v1);
                }
                else
                {
                    cbI = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref cbRow, cx))).AsInt32();
                    crI = AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref crRow, cx))).AsInt32();
                }

                Vector128<float> cb = AdvSimd.FusedMultiplyAdd(vBiasC, AdvSimd.ConvertToSingle(cbI), vScaleC);
                Vector128<float> cr = AdvSimd.FusedMultiplyAdd(vBiasC, AdvSimd.ConvertToSingle(crI), vScaleC);

                Vector128<float> rf = AdvSimd.FusedMultiplyAdd(yf, vRv, cr);
                Vector128<float> gf = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(yf, vGu, cb), vGv, cr);
                Vector128<float> bf = AdvSimd.FusedMultiplyAdd(yf, vBu, cb);

                Vector128<int> r = Vector128.Min(v255, Vector128.Max(vZero, AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(rf))));
                Vector128<int> g = Vector128.Min(v255, Vector128.Max(vZero, AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(gf))));
                Vector128<int> b = Vector128.Min(v255, Vector128.Max(vZero, AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(bf))));

                Vector128<int> packed = r | Vector128.ShiftLeft(g, 8) | Vector128.ShiftLeft(b, 16) | vOpaque;
                packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
            }
            return x;
        }

        return 0;
    }

    /// <summary>AVX2 Identity GBR（<c>matrix_coefficients == 0</c>）→ RGBA。</summary>
    internal static int ConvertIdentityGbrRowSimd(
        int outW, int cropX, int subW, int chromaW,
        ref ushort gRow, ref ushort bRow, ref ushort rRow, ref byte dstRow,
        bool fullRange, float scaleY, float scaleC, int yOff, float yLimScale)
    {
        if (subW != 1 || !Avx2.IsSupported || !Fma.IsSupported || !Sse41.IsSupported || !BitConverter.IsLittleEndian || outW < 8)
            return 0;

        float effY = fullRange ? scaleY : yLimScale;
        float effC = fullRange ? scaleC : yLimScale;
        float biasY = fullRange ? 0f : -yOff * yLimScale;
        float biasC = fullRange ? 0f : -yOff * yLimScale;

        Vector256<float> vSY = Vector256.Create(effY), vSC = Vector256.Create(effC);
        Vector256<float> vBY = Vector256.Create(biasY), vBC = Vector256.Create(biasC);
        Vector256<int> vZero = Vector256<int>.Zero, v255 = Vector256.Create(255);
        Vector256<int> vOpaque = Vector256.Create(unchecked((int)0xFF000000u));

        int x = 0;
        int limit = Math.Min(outW, chromaW - cropX);
        for (; x + 8 <= limit; x += 8)
        {
            int sx = cropX + x;
            Vector256<float> gF = Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref gRow, sx)))), vSY, vBY);
            Vector256<float> bF = Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref bRow, sx)))), vSC, vBC);
            Vector256<float> rF = Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.Add(ref rRow, sx)))), vSC, vBC);

            Vector256<int> r = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(rF)));
            Vector256<int> g = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(gF)));
            Vector256<int> b = Avx2.Min(v255, Avx2.Max(vZero, Avx.ConvertToVector256Int32(bF)));

            Vector256<int> packed = Avx2.Or(Avx2.Or(r, Avx2.ShiftLeftLogical(g, 8)), Avx2.Or(Avx2.ShiftLeftLogical(b, 16), vOpaque));
            packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
        }
        return x;
    }
}
