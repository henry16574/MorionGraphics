using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
            outA = Avx.Multiply(da, tv.VSa);
            Vector256<float> valid = Avx.CompareGreaterThan(outA, tv.VEps);
            outR = Avx.BlendVariable(tv.VZero, Avx.Multiply(dr, tv.VSr), valid);
            outG = Avx.BlendVariable(tv.VZero, Avx.Multiply(dg, tv.VSg), valid);
            outB = Avx.BlendVariable(tv.VZero, Avx.Multiply(db, tv.VSb), valid);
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

    /// <summary>
    /// 預計算之單一掃描段跨平台 <see cref="Vector128{T}"/> 半透明混合來源常數集合（僅保留 6 個來源相關向量 = 96 B，以 <c>in</c> 零防禦複製傳遞）。
    /// </summary>
    internal readonly struct TranslucentBlendVectors128
    {
        public readonly Vector128<float> VSr;
        public readonly Vector128<float> VSg;
        public readonly Vector128<float> VSb;
        public readonly Vector128<float> VSa;
        public readonly Vector128<float> VInvSa;
        public readonly Vector128<byte> VSrcPacked;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TranslucentBlendVectors128(Color src)
        {
            const float inv = 1f / 255f;
            float sa = src.A * inv;
            VSr = Vector128.Create(src.R * inv);
            VSg = Vector128.Create(src.G * inv);
            VSb = Vector128.Create(src.B * inv);
            VSa = Vector128.Create(sa);
            VInvSa = Vector128.Create(1f - sa);
            uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
            VSrcPacked = Vector128.Create(srcPacked).AsByte();
        }
    }

    /// <summary>
    /// 針對半透明或混合不透明目標（<c>0 &lt;= dstA &lt;= 255</c>）之 4 像素跨平台 <see cref="Vector128{T}"/> 浮點 W3C 可分離混合核心。
    /// 採單一倒數計算（免除 3 次 <c>vdivps</c>）與 <see cref="Vector128.Round(Vector128{float})"/>（ToEven）對齊 <c>BlendCore</c> / <c>ColorF.ToColor()</c>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void BlendW3CVector128Translucent4(
        ref byte p, Vector128<byte> dstBytes, in TranslucentBlendVectors128 tv, BlendMode mode)
    {
        Vector128<uint> alphaFF = Vector128.Create(0xFF000000u);
        Vector128<uint> dstU = dstBytes.AsUInt32();
        if (Vector128.EqualsAll(dstU & alphaFF, Vector128<uint>.Zero))
        {
            if (mode == BlendMode.Modulate)
            {
                Vector128<byte>.Zero.StoreUnsafe(ref p);
            }
            else
            {
                tv.VSrcPacked.StoreUnsafe(ref p);
            }
            return;
        }

        Vector128<int> maskFF = Vector128.Create(0xFF);
        Vector128<float> inv255 = Vector128.Create(1f / 255f);
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<float> vEps = Vector128.Create(1e-6f);

        Vector128<float> dr = Vector128.ConvertToSingle(dstU.AsInt32() & maskFF) * inv255;
        Vector128<float> dg = Vector128.ConvertToSingle((dstU >>> 8).AsInt32() & maskFF) * inv255;
        Vector128<float> db = Vector128.ConvertToSingle((dstU >>> 16).AsInt32() & maskFF) * inv255;
        Vector128<float> da = Vector128.ConvertToSingle((dstU >>> 24).AsInt32()) * inv255;

        Vector128<float> outR, outG, outB, outA;
        if (mode == BlendMode.Plus)
        {
            outA = Vector128.MinNative(vOne, da + tv.VSa);
            Vector128<float> safeOutA = Vector128.MaxNative(outA, vEps);
            Vector128<float> invOutA = vOne / safeOutA;
            outR = Vector128.MinNative(vOne, Vector128.MultiplyAddEstimate(tv.VSr, tv.VSa, dr * da) * invOutA);
            outG = Vector128.MinNative(vOne, Vector128.MultiplyAddEstimate(tv.VSg, tv.VSa, dg * da) * invOutA);
            outB = Vector128.MinNative(vOne, Vector128.MultiplyAddEstimate(tv.VSb, tv.VSa, db * da) * invOutA);
            Vector128<float> valid = Vector128.GreaterThan(outA, vEps);
            outR = Vector128.ConditionalSelect(valid, outR, vZero);
            outG = Vector128.ConditionalSelect(valid, outG, vZero);
            outB = Vector128.ConditionalSelect(valid, outB, vZero);
        }
        else if (mode == BlendMode.Modulate)
        {
            outA = da * tv.VSa;
            Vector128<float> valid = Vector128.GreaterThan(outA, vEps);
            outR = Vector128.ConditionalSelect(valid, dr * tv.VSr, vZero);
            outG = Vector128.ConditionalSelect(valid, dg * tv.VSg, vZero);
            outB = Vector128.ConditionalSelect(valid, db * tv.VSb, vZero);
        }
        else
        {
            Vector128<float> br = EvalSeparableChannelVector128(dr, tv.VSr, mode);
            Vector128<float> bg = EvalSeparableChannelVector128(dg, tv.VSg, mode);
            Vector128<float> bb = EvalSeparableChannelVector128(db, tv.VSb, mode);

            Vector128<float> invDa = vOne - da;
            outA = Vector128.MultiplyAddEstimate(da, tv.VInvSa, tv.VSa);
            Vector128<float> safeOutA = Vector128.MaxNative(outA, vEps);
            Vector128<float> invOutA = vOne / safeOutA;
            Vector128<float> wS = tv.VSa * invDa;
            Vector128<float> wD = da * tv.VInvSa;
            Vector128<float> wB = tv.VSa * da;

            outR = Vector128.MultiplyAddEstimate(wB, br, Vector128.MultiplyAddEstimate(wD, dr, wS * tv.VSr)) * invOutA;
            outG = Vector128.MultiplyAddEstimate(wB, bg, Vector128.MultiplyAddEstimate(wD, dg, wS * tv.VSg)) * invOutA;
            outB = Vector128.MultiplyAddEstimate(wB, bb, Vector128.MultiplyAddEstimate(wD, db, wS * tv.VSb)) * invOutA;

            Vector128<float> valid = Vector128.GreaterThan(outA, vEps);
            outR = Vector128.ConditionalSelect(valid, Vector128.MinNative(Vector128.MaxNative(outR, vZero), vOne), vZero);
            outG = Vector128.ConditionalSelect(valid, Vector128.MinNative(Vector128.MaxNative(outG, vZero), vOne), vZero);
            outB = Vector128.ConditionalSelect(valid, Vector128.MinNative(Vector128.MaxNative(outB, vZero), vOne), vZero);
        }

        Vector128<uint> ir = Vector128.ConvertToInt32(Vector128.Round(outR * v255)).AsUInt32();
        Vector128<uint> ig = Vector128.ConvertToInt32(Vector128.Round(outG * v255)).AsUInt32();
        Vector128<uint> ib = Vector128.ConvertToInt32(Vector128.Round(outB * v255)).AsUInt32();
        Vector128<uint> ia = Vector128.ConvertToInt32(Vector128.Round(outA * v255)).AsUInt32();

        ((ir | (ig << 8)) | ((ib << 16) | (ia << 24))).AsByte().StoreUnsafe(ref p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> EvalSeparableChannelVector128(
        Vector128<float> d, Vector128<float> s, BlendMode mode)
    {
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<float> vTwo = Vector128.Create(2f);
        Vector128<float> vNegZero = Vector128.Create(-0.0f);

        return mode switch
        {
            BlendMode.Multiply => d * s,
            BlendMode.Screen => (d + s) - (d * s),
            BlendMode.Overlay => Vector128.ConditionalSelect(
                Vector128.LessThanOrEqual(d, vHalf),
                (vTwo * d) * s,
                vOne - ((vTwo * (vOne - d)) * (vOne - s))),
            BlendMode.HardLight => Vector128.ConditionalSelect(
                Vector128.LessThanOrEqual(s, vHalf),
                (vTwo * d) * s,
                vOne - ((vTwo * (vOne - d)) * (vOne - s))),
            BlendMode.Darken => Vector128.MinNative(d, s),
            BlendMode.Lighten => Vector128.MaxNative(d, s),
            BlendMode.Difference => Vector128.AndNot(d - s, vNegZero),
            BlendMode.Exclusion => Vector128.MaxNative(vZero, (d + s) - (vTwo * (d * s))),
            _ => s
        };
    }

    /// <summary>
    /// 直接對連續半透明掃描段執行跨平台 <see cref="Vector128{T}"/> 4 像素 W3C 可分離混合（含尾端純量回退）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendW3CTranslucentSpanVector128(byte[] buffer, int baseByte, int count, Color src, BlendMode mode)
    {
        if (count <= 0) return;
        long endByte = baseByte + ((long)count << 2);
        if (baseByte < 0 || endByte > buffer.Length)
        {
            ThrowInvalidSpanArgs();
        }
        if (src.A == 0)
        {
            if (mode == BlendMode.Modulate)
            {
                buffer.AsSpan(baseByte, count << 2).Clear();
            }
            return;
        }

        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), baseByte);
        int i = 0;

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && count >= 4)
        {
            var tv = new TranslucentBlendVectors128(src);
            int simdEnd = count - 3;
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
                BlendW3CVector128Translucent4(ref p, Vector128.LoadUnsafe(ref p), in tv, mode);
            }
        }

        for (; i < count; i++)
        {
            BlendRgba8888(buffer, baseByte + (i << 2), src, mode);
        }
    }
}
