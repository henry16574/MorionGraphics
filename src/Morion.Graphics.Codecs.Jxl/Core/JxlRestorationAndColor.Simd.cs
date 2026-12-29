using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlRestorationAndColor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float CbrtPositiveFast(float x)
    {
        if (x <= 1e-30f) return 0f;
        uint bits = BitConverter.SingleToUInt32Bits(x);
        uint div3 = (uint)(((ulong)bits * 0x55555556UL) >> 32);
        float r = BitConverter.Int32BitsToSingle(0x54a21d2a - (int)div3);
        float negThirdX = (-1.0f / 3.0f) * x;
        const float fourThirds = 4.0f / 3.0f;

        float r2 = r * r;
        r *= MathF.FusedMultiplyAdd(negThirdX, r2 * r, fourThirds);
        r2 = r * r;
        r *= MathF.FusedMultiplyAdd(negThirdX, r2 * r, fourThirds);
        r2 = r * r;
        r *= MathF.FusedMultiplyAdd(negThirdX, r2 * r, fourThirds);
        return (x * r) * r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> CbrtAndAddAvx2(Vector256<float> x, Vector256<float> addend)
    {
        Vector256<uint> uBits = x.AsUInt32();
        Vector256<uint> vMagic = Vector256.Create(0x55555556u);
        Vector256<ulong> even64 = Avx2.ShiftRightLogical(Avx2.Multiply(uBits, vMagic), 32);
        Vector256<ulong> odd64 = Avx2.Multiply(Avx2.ShiftRightLogical(uBits.AsUInt64(), 32).AsUInt32(), vMagic);
        Vector256<int> div3 = Avx2.Blend(even64.AsInt32(), odd64.AsInt32(), 0b1010_1010);

        Vector256<float> r = Avx2.Subtract(Vector256.Create(0x54a21d2a), div3).AsSingle();
        Vector256<float> negThirdX = Avx.Multiply(x, Vector256.Create(-1.0f / 3.0f));
        Vector256<float> vFourThirds = Vector256.Create(4.0f / 3.0f);

        Vector256<float> r2 = Avx.Multiply(r, r);
        r = Avx.Multiply(r, Fma.MultiplyAdd(negThirdX, Avx.Multiply(r2, r), vFourThirds));
        r2 = Avx.Multiply(r, r);
        r = Avx.Multiply(r, Fma.MultiplyAdd(negThirdX, Avx.Multiply(r2, r), vFourThirds));
        r2 = Avx.Multiply(r, r);
        r = Avx.Multiply(r, Fma.MultiplyAdd(negThirdX, Avx.Multiply(r2, r), vFourThirds));

        return Fma.MultiplyAdd(Avx.Multiply(x, r), r, addend);
    }

    private static int Rgba8ToXybRowSimd(
        ReadOnlySpan<byte> rgba, int srcRow, int width, int dstRow,
        float[] px, float[] py, float[] pb, byte[]? alpha, bool writeAlpha, int alphaRow,
        float[] lut, float negCbrtBias)
    {
        if (!Avx2.IsSupported || !Fma.IsSupported)
        {
            return Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 4
                ? ColorRestRgba8ToXybRowVector128(rgba, srcRow, width, dstRow, px, py, pb, alpha, writeAlpha, alphaRow, lut, negCbrtBias)
                : 0;
        }
        if (width < 8)
            return 0;

        Vector256<float> vBias = Vector256.Create(OpsinBiasVal);
        Vector256<float> vNegCbrt = Vector256.Create(negCbrtBias);
        Vector256<float> vHalf = Vector256.Create(0.5f);
        Vector256<float> vMinPos = Vector256.Create(1e-30f);
        Vector256<float> vm00 = Vector256.Create(M00), vm01 = Vector256.Create(M01), vm02 = Vector256.Create(M02);
        Vector256<float> vm10 = Vector256.Create(M10), vm11 = Vector256.Create(M11), vm12 = Vector256.Create(M12);
        Vector256<float> vm20 = Vector256.Create(M20), vm21 = Vector256.Create(M21), vm22 = Vector256.Create(M22);

        ref byte srcRef = ref MemoryMarshal.GetReference(rgba);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(lut);
        ref float pxRef = ref MemoryMarshal.GetArrayDataReference(px);
        ref float pyRef = ref MemoryMarshal.GetArrayDataReference(py);
        ref float pbRef = ref MemoryMarshal.GetArrayDataReference(pb);

        int x = 0;
        for (; x + 8 <= width; x += 8)
        {
            int o = srcRow + (x * 4);
            Vector256<float> r = Vector256.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 4)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 8)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 12)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 16)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 20)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 24)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 28)));
            Vector256<float> g = Vector256.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 1)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 5)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 9)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 13)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 17)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 21)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 25)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 29)));
            Vector256<float> b = Vector256.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 2)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 6)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 10)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 14)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 18)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 22)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 26)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 30)));

            Vector256<float> mix0 = Avx.Max(vMinPos, Fma.MultiplyAdd(vm02, b, Fma.MultiplyAdd(vm01, g, Fma.MultiplyAdd(vm00, r, vBias))));
            Vector256<float> mix1 = Avx.Max(vMinPos, Fma.MultiplyAdd(vm12, b, Fma.MultiplyAdd(vm11, g, Fma.MultiplyAdd(vm10, r, vBias))));
            Vector256<float> mix2 = Avx.Max(vMinPos, Fma.MultiplyAdd(vm22, b, Fma.MultiplyAdd(vm21, g, Fma.MultiplyAdd(vm20, r, vBias))));

            Vector256<float> c0 = CbrtAndAddAvx2(mix0, vNegCbrt);
            Vector256<float> c1 = CbrtAndAddAvx2(mix1, vNegCbrt);
            Vector256<float> c2 = CbrtAndAddAvx2(mix2, vNegCbrt);

            nuint dstIdx = (nuint)(dstRow + x);
            Avx.Multiply(vHalf, Avx.Subtract(c0, c1)).StoreUnsafe(ref pxRef, dstIdx);
            Avx.Multiply(vHalf, Avx.Add(c0, c1)).StoreUnsafe(ref pyRef, dstIdx);
            c2.StoreUnsafe(ref pbRef, dstIdx);

            if (writeAlpha)
            {
                for (int k = 0; k < 8; k++)
                    alpha![alphaRow + x + k] = Unsafe.Add(ref srcRef, o + (k * 4) + 3);
            }
        }
        return x;
    }

    public static void LinearToRgba8Into(
        float[][] rgb, float[]? alpha, int w, int h, JxlColourEncoding ce, bool alphaAssociated,
        Span<byte> rgba, out bool hasNonOpaqueAlpha)
    {
        int n = w * h;
        bool nonOpaque = false;
        for (int i = 0; i < n; i++)
        {
            float r = rgb[0][i];
            float g = rgb[1][i];
            float b = rgb[2][i];
            float a = alpha is not null ? Math.Clamp(alpha[i], 0f, 1f) : 1f;
            if (alphaAssociated && a > 1e-6f && a < 1f)
            {
                r /= a; g /= a; b /= a;
            }
            r = ApplyTransferEncode(Math.Clamp(r, 0f, 1f), ce);
            g = ApplyTransferEncode(Math.Clamp(g, 0f, 1f), ce);
            b = ApplyTransferEncode(Math.Clamp(b, 0f, 1f), ce);
            byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            if (ab != 255) nonOpaque = true;
            int o = i * 4;
            rgba[o] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            rgba[o + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
            rgba[o + 2] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
            rgba[o + 3] = ab;
        }
        hasNonOpaqueAlpha = nonOpaque;
    }

    public static void OpsinToRgba8Into(
        float[][] xyb, float[]? alpha, int w, int h,
        JxlOpsinInverseMatrix opsin, JxlColourEncoding ce, bool alphaAssociated,
        Span<byte> rgba, out bool hasNonOpaqueAlpha)
    {
        if (ce.HaveGamma || ce.TransferFunction != JxlTransferFunction.Srgb || alphaAssociated)
        {
            OpsinToLinearRgb(xyb, w, h, opsin, 255f);
            LinearToRgba8Into(xyb, alpha, w, h, ce, alphaAssociated, rgba, out hasNonOpaqueAlpha);
            return;
        }

        float[] m = opsin.InvMat;
        float[] bias = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(bias[0]), cb1 = (float)Math.Cbrt(bias[1]), cb2 = (float)Math.Cbrt(bias[2]);
        float b0 = bias[0], b1 = bias[1], b2 = bias[2];
        float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8];
        float[] x0 = xyb[0], x1 = xyb[1], x2 = xyb[2];
        int n = checked(w * h);
        int neededBytes = checked(n * 4);
        if (rgba.Length < neededBytes)
            throw new ArgumentOutOfRangeException(nameof(rgba), $"Expected at least {neededBytes} bytes, got {rgba.Length}.");
        int i = 0;
        bool hasAlpha = alpha is not null;
        bool nonOpaque = false;

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && Fma.IsSupported && n >= 8)
        {
            Vector256<float> vcb0 = Vector256.Create(cb0), vcb1 = Vector256.Create(cb1), vcb2 = Vector256.Create(cb2);
            Vector256<float> vb0 = Vector256.Create(b0), vb1 = Vector256.Create(b1), vb2 = Vector256.Create(b2);
            Vector256<float> vm0 = Vector256.Create(m0), vm1 = Vector256.Create(m1), vm2 = Vector256.Create(m2);
            Vector256<float> vm3 = Vector256.Create(m3), vm4 = Vector256.Create(m4), vm5 = Vector256.Create(m5);
            Vector256<float> vm6 = Vector256.Create(m6), vm7 = Vector256.Create(m7), vm8 = Vector256.Create(m8);
            Vector256<float> vZero = Vector256<float>.Zero, vOne = Vector256.Create(1f), v255 = Vector256.Create(255f);
            Vector256<int> vOpaqueA = Vector256.Create(unchecked((int)0xFF000000u));

            ref float x0Ref = ref MemoryMarshal.GetArrayDataReference(x0);
            ref float x1Ref = ref MemoryMarshal.GetArrayDataReference(x1);
            ref float x2Ref = ref MemoryMarshal.GetArrayDataReference(x2);
            ref byte rgbaRef = ref MemoryMarshal.GetReference(rgba);
            ref float alphaRef = ref hasAlpha ? ref MemoryMarshal.GetArrayDataReference(alpha!) : ref Unsafe.NullRef<float>();

            for (; i + 8 <= n; i += 8)
            {
                nuint fi = (nuint)i;
                Vector256<float> vx = Vector256.LoadUnsafe(ref x0Ref, fi);
                Vector256<float> vy = Vector256.LoadUnsafe(ref x1Ref, fi);
                Vector256<float> vb = Vector256.LoadUnsafe(ref x2Ref, fi);

                Vector256<float> l = Avx.Subtract(Avx.Add(vy, vx), vcb0);
                Vector256<float> mv = Avx.Subtract(Avx.Subtract(vy, vx), vcb1);
                Vector256<float> s = Avx.Subtract(vb, vcb2);
                l = Fma.MultiplyAdd(Avx.Multiply(l, l), l, vb0);
                mv = Fma.MultiplyAdd(Avx.Multiply(mv, mv), mv, vb1);
                s = Fma.MultiplyAdd(Avx.Multiply(s, s), s, vb2);

                Vector256<float> r = Fma.MultiplyAdd(vm2, s, Fma.MultiplyAdd(vm1, mv, Avx.Multiply(vm0, l)));
                Vector256<float> g = Fma.MultiplyAdd(vm5, s, Fma.MultiplyAdd(vm4, mv, Avx.Multiply(vm3, l)));
                Vector256<float> b = Fma.MultiplyAdd(vm8, s, Fma.MultiplyAdd(vm7, mv, Avx.Multiply(vm6, l)));

                r = Avx.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAvx(Avx.Min(Avx.Max(r, vZero), vOne)), v255);
                g = Avx.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAvx(Avx.Min(Avx.Max(g, vZero), vOne)), v255);
                b = Avx.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAvx(Avx.Min(Avx.Max(b, vZero), vOne)), v255);

                Vector256<int> rI = Avx.ConvertToVector256Int32(r);
                Vector256<int> gI = Avx.ConvertToVector256Int32(g);
                Vector256<int> bI = Avx.ConvertToVector256Int32(b);
                Vector256<int> packed = Avx2.Or(Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)), Avx2.ShiftLeftLogical(bI, 16));
                if (hasAlpha)
                {
                    Vector256<float> a = Avx.Multiply(Avx.Min(Avx.Max(Vector256.LoadUnsafe(ref alphaRef, fi), vZero), vOne), v255);
                    Vector256<int> aI = Avx.ConvertToVector256Int32(a);
                    if (Avx2.MoveMask(Avx2.CompareEqual(aI, Vector256.Create(255)).AsByte()) != -1) nonOpaque = true;
                    packed = Avx2.Or(packed, Avx2.ShiftLeftLogical(aI, 24));
                }
                else
                {
                    packed = Avx2.Or(packed, vOpaqueA);
                }
                packed.AsByte().StoreUnsafe(ref rgbaRef, fi * 4);
            }
        }
        else if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && n >= 4)
        {
            i = ColorRestOpsinToRgba8IntoVector128(
                x0, x1, x2, alpha, rgba, i, n,
                cb0, cb1, cb2, b0, b1, b2, m0, m1, m2, m3, m4, m5, m6, m7, m8,
                out bool vecNonOpaque);
            if (vecNonOpaque) nonOpaque = true;
        }

        for (; i < n; i++)
        {
            float vx = x0[i], vy = x1[i], vb = x2[i];
            float l = (vy + vx) - cb0, mv = (vy - vx) - cb1, s = vb - cb2;
            l = MathF.FusedMultiplyAdd(l * l, l, b0);
            mv = MathF.FusedMultiplyAdd(mv * mv, mv, b1);
            s = MathF.FusedMultiplyAdd(s * s, s, b2);
            float r = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(MathF.FusedMultiplyAdd(m2, s, MathF.FusedMultiplyAdd(m1, mv, m0 * l)), 0f, 1f));
            float g = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(MathF.FusedMultiplyAdd(m5, s, MathF.FusedMultiplyAdd(m4, mv, m3 * l)), 0f, 1f));
            float b = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(MathF.FusedMultiplyAdd(m8, s, MathF.FusedMultiplyAdd(m7, mv, m6 * l)), 0f, 1f));
            byte ab = hasAlpha ? (byte)Math.Clamp((int)MathF.Round(Math.Clamp(alpha![i], 0f, 1f) * 255f), 0, 255) : (byte)255;
            if (ab != 255) nonOpaque = true;
            int o = i * 4;
            rgba[o] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            rgba[o + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
            rgba[o + 2] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
            rgba[o + 3] = ab;
        }
        hasNonOpaqueAlpha = nonOpaque;
    }
}
