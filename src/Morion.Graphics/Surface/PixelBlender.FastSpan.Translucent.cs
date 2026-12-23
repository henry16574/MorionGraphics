using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

public static partial class PixelBlender
{
    /// <summary>
    /// 預計算之單一掃描段 AVX2 半透明混合常數集合，避免在 8 像素迴圈內重複廣播向量。
    /// </summary>
    private readonly struct TranslucentBlendVectors
    {
        public readonly Vector256<uint> AlphaFF;
        public readonly Vector256<uint> ZeroU;
        public readonly Vector256<int> MaskFF;
        public readonly Vector256<float> Inv255;
        public readonly Vector256<float> V255;
        public readonly Vector256<float> VHalf;
        public readonly Vector256<float> VTwo;
        public readonly Vector256<float> VZero;
        public readonly Vector256<float> VOne;
        public readonly Vector256<float> VEps;
        public readonly Vector256<float> VNegZero;
        public readonly Vector256<float> VSr;
        public readonly Vector256<float> VSg;
        public readonly Vector256<float> VSb;
        public readonly Vector256<float> VSa;
        public readonly Vector256<float> VInvSa;
        public readonly Vector256<byte> VSrcPacked;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TranslucentBlendVectors(Color src)
        {
            const float inv = 1f / 255f;
            float sa = src.A * inv;
            AlphaFF = Vector256.Create(0xFF000000u);
            ZeroU = Vector256<uint>.Zero;
            MaskFF = Vector256.Create(0xFF);
            Inv255 = Vector256.Create(inv);
            V255 = Vector256.Create(255f);
            VHalf = Vector256.Create(0.5f);
            VTwo = Vector256.Create(2f);
            VZero = Vector256<float>.Zero;
            VOne = Vector256.Create(1f);
            VEps = Vector256.Create(1e-6f);
            VNegZero = Vector256.Create(-0.0f);
            VSr = Vector256.Create(src.R * inv);
            VSg = Vector256.Create(src.G * inv);
            VSb = Vector256.Create(src.B * inv);
            VSa = Vector256.Create(sa);
            VInvSa = Vector256.Create(1f - sa);
            uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
            VSrcPacked = Vector256.Create(srcPacked).AsByte();
        }
    }

    /// <summary>
    /// 針對半透明或混合不透明目標（<c>0 &lt;= dstA &lt;= 255</c>）之 8 像素 AVX2 浮點 W3C 可分離混合核心。
    /// 採預提升常數向量與 <c>Avx.Reciprocal</c> + 1 次牛頓迭代替代高延遲浮點除法。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendW3CAvx2Translucent8(
        ref byte p, Vector256<byte> dstBytes, in TranslucentBlendVectors tv, BlendMode mode)
    {
        // Fast path: all 8 destination pixels are fully transparent -> direct Src overwrite for W3C separable & Plus
        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dstBytes.AsUInt32(), tv.AlphaFF), tv.ZeroU).AsByte()) == -1)
        {
            if (mode == BlendMode.Modulate)
            {
                Vector256<byte>.Zero.StoreUnsafe(ref p);
            }
            else
            {
                tv.VSrcPacked.StoreUnsafe(ref p);
            }
            return;
        }

        Vector256<uint> dstU = dstBytes.AsUInt32();
        Vector256<float> dr = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(dstU.AsInt32(), tv.MaskFF)), tv.Inv255);
        Vector256<float> dg = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 8).AsInt32(), tv.MaskFF)), tv.Inv255);
        Vector256<float> db = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 16).AsInt32(), tv.MaskFF)), tv.Inv255);
        Vector256<float> da = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(dstU, 24).AsInt32()), tv.Inv255);

        Vector256<float> outR, outG, outB, outA;
        if (mode == BlendMode.Plus)
        {
            outA = Avx.Min(tv.VOne, Avx.Add(da, tv.VSa));
            Vector256<float> safeOutA = Avx.Max(outA, tv.VEps);
            Vector256<float> invOutA = Avx.Reciprocal(safeOutA);
            invOutA = Avx.Multiply(invOutA, Avx.Subtract(tv.VTwo, Avx.Multiply(safeOutA, invOutA)));

            outR = Avx.Min(tv.VOne, Avx.Multiply(Avx.Add(Avx.Multiply(dr, da), Avx.Multiply(tv.VSr, tv.VSa)), invOutA));
            outG = Avx.Min(tv.VOne, Avx.Multiply(Avx.Add(Avx.Multiply(dg, da), Avx.Multiply(tv.VSg, tv.VSa)), invOutA));
            outB = Avx.Min(tv.VOne, Avx.Multiply(Avx.Add(Avx.Multiply(db, da), Avx.Multiply(tv.VSb, tv.VSa)), invOutA));
            Vector256<float> valid = Avx.CompareGreaterThan(outA, tv.VEps);
            outR = Avx.BlendVariable(tv.VZero, outR, valid);
            outG = Avx.BlendVariable(tv.VZero, outG, valid);
            outB = Avx.BlendVariable(tv.VZero, outB, valid);
        }
        else if (mode == BlendMode.Modulate)
        {
            outR = Avx.Multiply(dr, tv.VSr);
            outG = Avx.Multiply(dg, tv.VSg);
            outB = Avx.Multiply(db, tv.VSb);
            outA = Avx.Multiply(da, tv.VSa);
        }
        else
        {
            Vector256<float> br = EvalSeparableChannelAvx2(dr, tv.VSr, mode, in tv);
            Vector256<float> bg = EvalSeparableChannelAvx2(dg, tv.VSg, mode, in tv);
            Vector256<float> bb = EvalSeparableChannelAvx2(db, tv.VSb, mode, in tv);

            Vector256<float> invDa = Avx.Subtract(tv.VOne, da);
            outA = Avx.Add(tv.VSa, Avx.Multiply(da, tv.VInvSa));
            Vector256<float> safeOutA = Avx.Max(outA, tv.VEps);
            Vector256<float> invOutA = Avx.Reciprocal(safeOutA);
            invOutA = Avx.Multiply(invOutA, Avx.Subtract(tv.VTwo, Avx.Multiply(safeOutA, invOutA)));

            Vector256<float> wS = Avx.Multiply(tv.VSa, invDa);
            Vector256<float> wD = Avx.Multiply(da, tv.VInvSa);
            Vector256<float> wB = Avx.Multiply(tv.VSa, da);

            outR = Avx.Multiply(Avx.Add(Avx.Add(Avx.Multiply(wS, tv.VSr), Avx.Multiply(wD, dr)), Avx.Multiply(wB, br)), invOutA);
            outG = Avx.Multiply(Avx.Add(Avx.Add(Avx.Multiply(wS, tv.VSg), Avx.Multiply(wD, dg)), Avx.Multiply(wB, bg)), invOutA);
            outB = Avx.Multiply(Avx.Add(Avx.Add(Avx.Multiply(wS, tv.VSb), Avx.Multiply(wD, db)), Avx.Multiply(wB, bb)), invOutA);

            Vector256<float> valid = Avx.CompareGreaterThan(outA, tv.VEps);
            outR = Avx.BlendVariable(tv.VZero, Avx.Min(Avx.Max(outR, tv.VZero), tv.VOne), valid);
            outG = Avx.BlendVariable(tv.VZero, Avx.Min(Avx.Max(outG, tv.VZero), tv.VOne), valid);
            outB = Avx.BlendVariable(tv.VZero, Avx.Min(Avx.Max(outB, tv.VZero), tv.VOne), valid);
        }

        Vector256<uint> ir = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(outR, tv.V255), tv.VHalf)).AsUInt32();
        Vector256<uint> ig = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(outG, tv.V255), tv.VHalf)).AsUInt32();
        Vector256<uint> ib = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(outB, tv.V255), tv.VHalf)).AsUInt32();
        Vector256<uint> ia = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(outA, tv.V255), tv.VHalf)).AsUInt32();

        Vector256<uint> packed = Avx2.Or(
            Avx2.Or(ir, Avx2.ShiftLeftLogical(ig, 8)),
            Avx2.Or(Avx2.ShiftLeftLogical(ib, 16), Avx2.ShiftLeftLogical(ia, 24)));
        packed.AsByte().StoreUnsafe(ref p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> EvalSeparableChannelAvx2(
        Vector256<float> d, Vector256<float> s, BlendMode mode, in TranslucentBlendVectors tv)
    {
        return mode switch
        {
            BlendMode.Multiply => Avx.Multiply(d, s),
            BlendMode.Screen => Avx.Subtract(Avx.Add(d, s), Avx.Multiply(d, s)),
            BlendMode.Overlay => Avx.BlendVariable(
                Avx.Subtract(tv.VOne, Avx.Multiply(Avx.Multiply(tv.VTwo, Avx.Subtract(tv.VOne, d)), Avx.Subtract(tv.VOne, s))),
                Avx.Multiply(Avx.Multiply(tv.VTwo, d), s),
                Avx.CompareLessThanOrEqual(d, tv.VHalf)),
            BlendMode.HardLight => Avx.BlendVariable(
                Avx.Subtract(tv.VOne, Avx.Multiply(Avx.Multiply(tv.VTwo, Avx.Subtract(tv.VOne, d)), Avx.Subtract(tv.VOne, s))),
                Avx.Multiply(Avx.Multiply(tv.VTwo, d), s),
                Avx.CompareLessThanOrEqual(s, tv.VHalf)),
            BlendMode.Darken => Avx.Min(d, s),
            BlendMode.Lighten => Avx.Max(d, s),
            BlendMode.Difference => Avx.AndNot(tv.VNegZero, Avx.Subtract(d, s)),
            BlendMode.Exclusion => Avx.Max(tv.VZero, Avx.Subtract(Avx.Add(d, s), Avx.Multiply(tv.VTwo, Avx.Multiply(d, s)))),
            _ => s
        };
    }
}
