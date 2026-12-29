using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private static readonly byte[] IdentityLut256 = CreateIdentityLut256();

    private static byte[] CreateIdentityLut256()
    {
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)i;
        return lut;
    }

    /// <summary>
    /// 零分支 4-pixel 展開查表色彩濾鏡（以 Identity LUT 取代逐通道 null 檢查，並單遍追蹤 Alpha 不透明性）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool ApplyTableLutFast(
        byte[] s, byte[] dst, byte[]? lutA, byte[]? lutR, byte[]? lutG, byte[]? lutB) =>
        ApplyTableLutFast(s, dst, s.Length, lutA, lutR, lutG, lutB);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool ApplyTableLutFast(
        byte[] s, byte[] dst, int len, byte[]? lutA, byte[]? lutR, byte[]? lutG, byte[]? lutB)
    {
        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        ref byte rLut = ref MemoryMarshal.GetArrayDataReference(lutR ?? IdentityLut256);
        ref byte gLut = ref MemoryMarshal.GetArrayDataReference(lutG ?? IdentityLut256);
        ref byte bLut = ref MemoryMarshal.GetArrayDataReference(lutB ?? IdentityLut256);
        ref byte aLut = ref MemoryMarshal.GetArrayDataReference(lutA ?? IdentityLut256);

        int alphaAnd = 0xFF;
        int i = 0;
        int end16 = len - 15;

        for (; i < end16; i += 16)
        {
            byte r0 = Unsafe.Add(ref rLut, Unsafe.Add(ref sRef, i));
            byte g0 = Unsafe.Add(ref gLut, Unsafe.Add(ref sRef, i + 1));
            byte b0 = Unsafe.Add(ref bLut, Unsafe.Add(ref sRef, i + 2));
            byte a0 = Unsafe.Add(ref aLut, Unsafe.Add(ref sRef, i + 3));

            byte r1 = Unsafe.Add(ref rLut, Unsafe.Add(ref sRef, i + 4));
            byte g1 = Unsafe.Add(ref gLut, Unsafe.Add(ref sRef, i + 5));
            byte b1 = Unsafe.Add(ref bLut, Unsafe.Add(ref sRef, i + 6));
            byte a1 = Unsafe.Add(ref aLut, Unsafe.Add(ref sRef, i + 7));

            byte r2 = Unsafe.Add(ref rLut, Unsafe.Add(ref sRef, i + 8));
            byte g2 = Unsafe.Add(ref gLut, Unsafe.Add(ref sRef, i + 9));
            byte b2 = Unsafe.Add(ref bLut, Unsafe.Add(ref sRef, i + 10));
            byte a2 = Unsafe.Add(ref aLut, Unsafe.Add(ref sRef, i + 11));

            byte r3 = Unsafe.Add(ref rLut, Unsafe.Add(ref sRef, i + 12));
            byte g3 = Unsafe.Add(ref gLut, Unsafe.Add(ref sRef, i + 13));
            byte b3 = Unsafe.Add(ref bLut, Unsafe.Add(ref sRef, i + 14));
            byte a3 = Unsafe.Add(ref aLut, Unsafe.Add(ref sRef, i + 15));

            Unsafe.Add(ref dRef, i) = r0;
            Unsafe.Add(ref dRef, i + 1) = g0;
            Unsafe.Add(ref dRef, i + 2) = b0;
            Unsafe.Add(ref dRef, i + 3) = a0;

            Unsafe.Add(ref dRef, i + 4) = r1;
            Unsafe.Add(ref dRef, i + 5) = g1;
            Unsafe.Add(ref dRef, i + 6) = b1;
            Unsafe.Add(ref dRef, i + 7) = a1;

            Unsafe.Add(ref dRef, i + 8) = r2;
            Unsafe.Add(ref dRef, i + 9) = g2;
            Unsafe.Add(ref dRef, i + 10) = b2;
            Unsafe.Add(ref dRef, i + 11) = a2;

            Unsafe.Add(ref dRef, i + 12) = r3;
            Unsafe.Add(ref dRef, i + 13) = g3;
            Unsafe.Add(ref dRef, i + 14) = b3;
            Unsafe.Add(ref dRef, i + 15) = a3;

            alphaAnd &= a0 & a1 & a2 & a3;
        }

        for (; i < len; i += 4)
        {
            byte da = Unsafe.Add(ref aLut, Unsafe.Add(ref sRef, i + 3));
            Unsafe.Add(ref dRef, i) = Unsafe.Add(ref rLut, Unsafe.Add(ref sRef, i));
            Unsafe.Add(ref dRef, i + 1) = Unsafe.Add(ref gLut, Unsafe.Add(ref sRef, i + 1));
            Unsafe.Add(ref dRef, i + 2) = Unsafe.Add(ref bLut, Unsafe.Add(ref sRef, i + 2));
            Unsafe.Add(ref dRef, i + 3) = da;
            alphaAnd &= da;
        }

        return alphaAnd != 0xFF;
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidColorMatrixArgs() =>
        throw new ArgumentOutOfRangeException("pixelCount", "ColorMatrix buffer range exceeds source or destination length.");

    /// <summary>
    /// AVX-512F 16-px / AVX2+FMA 8-px / 跨平台 Vector128 4-px 4×5 色彩矩陣濾鏡，單遍同步追蹤 Alpha 不透明性。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ApplyColorMatrixSimd(
        byte[] s, byte[] dst, int rowStart, int pixelCount, float[] m, out bool hasNonOpaqueAlpha)
    {
        if (pixelCount <= 0)
        {
            hasNonOpaqueAlpha = false;
            return;
        }
        long endByte = (long)rowStart + ((long)pixelCount << 2);
        if (m.Length < 20 || rowStart < 0 || endByte > s.Length || endByte > dst.Length)
            ThrowInvalidColorMatrixArgs();

        float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = (m[4] * 255f) + 0.5f;
        float m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8], m9 = (m[9] * 255f) + 0.5f;
        float m10 = m[10], m11 = m[11], m12 = m[12], m13 = m[13], m14 = (m[14] * 255f) + 0.5f;
        float m15 = m[15], m16 = m[16], m17 = m[17], m18 = m[18], m19 = (m[19] * 255f) + 0.5f;

        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), rowStart);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowStart);
        int alphaAnd = 0xFF;
        int i = 0;

        if (BitConverter.IsLittleEndian && Avx512F.IsSupported && pixelCount >= 16)
        {
            Vector512<int> maskFF = Vector512.Create(0xFF);
            Vector512<float> vZero = Vector512<float>.Zero;
            Vector512<float> v255 = Vector512.Create(255f);
            Vector512<uint> vAlphaAnd = Vector512.Create(0xFFu);

            Vector512<float> vm0 = Vector512.Create(m0), vm1 = Vector512.Create(m1), vm2 = Vector512.Create(m2), vm3 = Vector512.Create(m3), vm4 = Vector512.Create(m4);
            Vector512<float> vm5 = Vector512.Create(m5), vm6 = Vector512.Create(m6), vm7 = Vector512.Create(m7), vm8 = Vector512.Create(m8), vm9 = Vector512.Create(m9);
            Vector512<float> vm10 = Vector512.Create(m10), vm11 = Vector512.Create(m11), vm12 = Vector512.Create(m12), vm13 = Vector512.Create(m13), vm14 = Vector512.Create(m14);
            Vector512<float> vm15 = Vector512.Create(m15), vm16 = Vector512.Create(m16), vm17 = Vector512.Create(m17), vm18 = Vector512.Create(m18), vm19 = Vector512.Create(m19);

            int end16 = pixelCount - 15;
            for (; i < end16; i += 16)
            {
                nuint off = (nuint)(i << 2);
                Vector512<uint> px = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sRef, off)));
                Vector512<float> r = Avx512F.ConvertToVector512Single(Avx512F.And(px.AsInt32(), maskFF));
                Vector512<float> g = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(px, 8).AsInt32(), maskFF));
                Vector512<float> b = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(px, 16).AsInt32(), maskFF));
                Vector512<float> a = Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(px, 24).AsInt32());

                Vector512<float> nr = Avx512F.FusedMultiplyAdd(a, vm3, Avx512F.FusedMultiplyAdd(b, vm2, Avx512F.FusedMultiplyAdd(g, vm1, Avx512F.FusedMultiplyAdd(r, vm0, vm4))));
                Vector512<float> ng = Avx512F.FusedMultiplyAdd(a, vm8, Avx512F.FusedMultiplyAdd(b, vm7, Avx512F.FusedMultiplyAdd(g, vm6, Avx512F.FusedMultiplyAdd(r, vm5, vm9))));
                Vector512<float> nb = Avx512F.FusedMultiplyAdd(a, vm13, Avx512F.FusedMultiplyAdd(b, vm12, Avx512F.FusedMultiplyAdd(g, vm11, Avx512F.FusedMultiplyAdd(r, vm10, vm14))));
                Vector512<float> na = Avx512F.FusedMultiplyAdd(a, vm18, Avx512F.FusedMultiplyAdd(b, vm17, Avx512F.FusedMultiplyAdd(g, vm16, Avx512F.FusedMultiplyAdd(r, vm15, vm19))));

                Vector512<uint> ir = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.Max(nr, vZero), v255)).AsUInt32();
                Vector512<uint> ig = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.Max(ng, vZero), v255)).AsUInt32();
                Vector512<uint> ib = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.Max(nb, vZero), v255)).AsUInt32();
                Vector512<uint> ia = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.Max(na, vZero), v255)).AsUInt32();

                vAlphaAnd = Avx512F.And(vAlphaAnd, ia);
                Vector512<uint> packed = Avx512F.Or(
                    Avx512F.Or(ir, Avx512F.ShiftLeftLogical(ig, 8)),
                    Avx512F.Or(Avx512F.ShiftLeftLogical(ib, 16), Avx512F.ShiftLeftLogical(ia, 24)));
                packed.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dRef, off)));
            }

            if (!Vector512.EqualsAll(vAlphaAnd, Vector512.Create(0xFFu)))
                alphaAnd = 0;
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount - i >= 8)
        {
            Vector256<int> maskFF = Vector256.Create(0xFF);
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> v255 = Vector256.Create(255f);
            Vector256<uint> vAlphaAnd = Vector256.Create(0xFFu);

            Vector256<float> vm0 = Vector256.Create(m0), vm1 = Vector256.Create(m1), vm2 = Vector256.Create(m2), vm3 = Vector256.Create(m3), vm4 = Vector256.Create(m4);
            Vector256<float> vm5 = Vector256.Create(m5), vm6 = Vector256.Create(m6), vm7 = Vector256.Create(m7), vm8 = Vector256.Create(m8), vm9 = Vector256.Create(m9);
            Vector256<float> vm10 = Vector256.Create(m10), vm11 = Vector256.Create(m11), vm12 = Vector256.Create(m12), vm13 = Vector256.Create(m13), vm14 = Vector256.Create(m14);
            Vector256<float> vm15 = Vector256.Create(m15), vm16 = Vector256.Create(m16), vm17 = Vector256.Create(m17), vm18 = Vector256.Create(m18), vm19 = Vector256.Create(m19);

            int end8 = pixelCount - 7;
            for (; i < end8; i += 8)
            {
                nuint off = (nuint)(i << 2);
                Vector256<uint> px = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sRef, off)));
                Vector256<float> r = Avx.ConvertToVector256Single(Avx2.And(px.AsInt32(), maskFF));
                Vector256<float> g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 8).AsInt32(), maskFF));
                Vector256<float> b = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 16).AsInt32(), maskFF));
                Vector256<float> a = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(px, 24).AsInt32());

                Vector256<float> nr, ng, nb, na;
                if (Fma.IsSupported)
                {
                    nr = Fma.MultiplyAdd(a, vm3, Fma.MultiplyAdd(b, vm2, Fma.MultiplyAdd(g, vm1, Fma.MultiplyAdd(r, vm0, vm4))));
                    ng = Fma.MultiplyAdd(a, vm8, Fma.MultiplyAdd(b, vm7, Fma.MultiplyAdd(g, vm6, Fma.MultiplyAdd(r, vm5, vm9))));
                    nb = Fma.MultiplyAdd(a, vm13, Fma.MultiplyAdd(b, vm12, Fma.MultiplyAdd(g, vm11, Fma.MultiplyAdd(r, vm10, vm14))));
                    na = Fma.MultiplyAdd(a, vm18, Fma.MultiplyAdd(b, vm17, Fma.MultiplyAdd(g, vm16, Fma.MultiplyAdd(r, vm15, vm19))));
                }
                else
                {
                    nr = Avx.Add(Avx.Add(Avx.Multiply(r, vm0), Avx.Multiply(g, vm1)), Avx.Add(Avx.Multiply(b, vm2), Avx.Add(Avx.Multiply(a, vm3), vm4)));
                    ng = Avx.Add(Avx.Add(Avx.Multiply(r, vm5), Avx.Multiply(g, vm6)), Avx.Add(Avx.Multiply(b, vm7), Avx.Add(Avx.Multiply(a, vm8), vm9)));
                    nb = Avx.Add(Avx.Add(Avx.Multiply(r, vm10), Avx.Multiply(g, vm11)), Avx.Add(Avx.Multiply(b, vm12), Avx.Add(Avx.Multiply(a, vm13), vm14)));
                    na = Avx.Add(Avx.Add(Avx.Multiply(r, vm15), Avx.Multiply(g, vm16)), Avx.Add(Avx.Multiply(b, vm17), Avx.Add(Avx.Multiply(a, vm18), vm19)));
                }

                Vector256<uint> ir = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(nr, vZero), v255)).AsUInt32();
                Vector256<uint> ig = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(ng, vZero), v255)).AsUInt32();
                Vector256<uint> ib = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(nb, vZero), v255)).AsUInt32();
                Vector256<uint> ia = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(na, vZero), v255)).AsUInt32();

                vAlphaAnd = Avx2.And(vAlphaAnd, ia);
                Vector256<uint> packed = Avx2.Or(
                    Avx2.Or(ir, Avx2.ShiftLeftLogical(ig, 8)),
                    Avx2.Or(Avx2.ShiftLeftLogical(ib, 16), Avx2.ShiftLeftLogical(ia, 24)));
                packed.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dRef, off)));
            }

            if (!Vector256.EqualsAll(vAlphaAnd, Vector256.Create(0xFFu)))
                alphaAnd = 0;
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount - i >= 4)
        {
            i = ApplyColorMatrixVector128Tail(
                ref sRef, ref dRef, i, pixelCount, m,
                m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11, m12, m13, m14, m15, m16, m17, m18, m19,
                ref alphaAnd);
        }

        for (; i < pixelCount; i++)
        {
            int o = i << 2;
            float r0 = Unsafe.Add(ref sRef, o), g0 = Unsafe.Add(ref sRef, o + 1), b0 = Unsafe.Add(ref sRef, o + 2), a0 = Unsafe.Add(ref sRef, o + 3);
            float nr = (m0 * r0) + (m1 * g0) + (m2 * b0) + (m3 * a0) + m4;
            float ng = (m5 * r0) + (m6 * g0) + (m7 * b0) + (m8 * a0) + m9;
            float nb = (m10 * r0) + (m11 * g0) + (m12 * b0) + (m13 * a0) + m14;
            float na = (m15 * r0) + (m16 * g0) + (m17 * b0) + (m18 * a0) + m19;
            byte da = (byte)Math.Clamp(na, 0f, 255f);
            Unsafe.Add(ref dRef, o) = (byte)Math.Clamp(nr, 0f, 255f);
            Unsafe.Add(ref dRef, o + 1) = (byte)Math.Clamp(ng, 0f, 255f);
            Unsafe.Add(ref dRef, o + 2) = (byte)Math.Clamp(nb, 0f, 255f);
            Unsafe.Add(ref dRef, o + 3) = da;
            alphaAnd &= da;
        }

        hasNonOpaqueAlpha = alphaAnd != 0xFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AreColorMatrixArrayTermsBounded(float[] m)
    {
        const uint maxAbsBits = 0x77800000u; // 2^112 ~= 5.19e33f; rejects NaN, +/-Inf, and values whose scaled sum could overflow.
        ref uint uRef = ref Unsafe.As<float, uint>(ref MemoryMarshal.GetArrayDataReference(m));
        Vector128<uint> absMask = Vector128.Create(0x7FFFFFFFu);
        Vector128<uint> limit = Vector128.Create(maxAbsBits);
        Vector128<uint> v0 = Vector128.LoadUnsafe(ref uRef, 0) & absMask;
        Vector128<uint> v1 = Vector128.LoadUnsafe(ref uRef, 4) & absMask;
        Vector128<uint> v2 = Vector128.LoadUnsafe(ref uRef, 8) & absMask;
        Vector128<uint> v3 = Vector128.LoadUnsafe(ref uRef, 12) & absMask;
        Vector128<uint> v4 = Vector128.LoadUnsafe(ref uRef, 16) & absMask;
        Vector128<uint> mx = Vector128.Max(Vector128.Max(v0, v1), Vector128.Max(v2, v3));
        mx = Vector128.Max(mx, v4);
        return Vector128.LessThanAll(mx, limit);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ApplyColorMatrixVector128Tail(
        ref byte sRef, ref byte dRef, int startIndex, int pixelCount, float[] m,
        float m0, float m1, float m2, float m3, float m4,
        float m5, float m6, float m7, float m8, float m9,
        float m10, float m11, float m12, float m13, float m14,
        float m15, float m16, float m17, float m18, float m19,
        ref int alphaAnd)
    {
        if (!AreColorMatrixArrayTermsBounded(m))
            return startIndex;
        return ApplyColorMatrixVector128Core(
            ref sRef, ref dRef, startIndex, pixelCount,
            m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11, m12, m13, m14, m15, m16, m17, m18, m19,
            ref alphaAnd);
    }

    /// <summary>跨平台 4-px <see cref="Vector128{T}"/> 4×5 色彩矩陣核心（供直接測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ApplyColorMatrixVector128(
        byte[] s, byte[] dst, int rowStart, int pixelCount, float[] m, out bool hasNonOpaqueAlpha)
    {
        if (pixelCount <= 0)
        {
            hasNonOpaqueAlpha = false;
            return;
        }
        long endByte = (long)rowStart + ((long)pixelCount << 2);
        if (m.Length < 20 || rowStart < 0 || endByte > s.Length || endByte > dst.Length)
            ThrowInvalidColorMatrixArgs();

        float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = (m[4] * 255f) + 0.5f;
        float m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8], m9 = (m[9] * 255f) + 0.5f;
        float m10 = m[10], m11 = m[11], m12 = m[12], m13 = m[13], m14 = (m[14] * 255f) + 0.5f;
        float m15 = m[15], m16 = m[16], m17 = m[17], m18 = m[18], m19 = (m[19] * 255f) + 0.5f;

        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), rowStart);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowStart);
        int alphaAnd = 0xFF;
        int i = 0;

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4 && AreColorMatrixArrayTermsBounded(m))
        {
            i = ApplyColorMatrixVector128Core(
                ref sRef, ref dRef, 0, pixelCount,
                m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11, m12, m13, m14, m15, m16, m17, m18, m19,
                ref alphaAnd);
        }

        for (; i < pixelCount; i++)
        {
            int o = i << 2;
            float r0 = Unsafe.Add(ref sRef, o), g0 = Unsafe.Add(ref sRef, o + 1), b0 = Unsafe.Add(ref sRef, o + 2), a0 = Unsafe.Add(ref sRef, o + 3);
            byte da = (byte)Math.Clamp((m15 * r0) + (m16 * g0) + (m17 * b0) + (m18 * a0) + m19, 0f, 255f);
            Unsafe.Add(ref dRef, o) = (byte)Math.Clamp((m0 * r0) + (m1 * g0) + (m2 * b0) + (m3 * a0) + m4, 0f, 255f);
            Unsafe.Add(ref dRef, o + 1) = (byte)Math.Clamp((m5 * r0) + (m6 * g0) + (m7 * b0) + (m8 * a0) + m9, 0f, 255f);
            Unsafe.Add(ref dRef, o + 2) = (byte)Math.Clamp((m10 * r0) + (m11 * g0) + (m12 * b0) + (m13 * a0) + m14, 0f, 255f);
            Unsafe.Add(ref dRef, o + 3) = da;
            alphaAnd &= da;
        }

        hasNonOpaqueAlpha = alphaAnd != 0xFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ApplyColorMatrixVector128Core(
        ref byte sRef, ref byte dRef, int startIndex, int pixelCount,
        float m0, float m1, float m2, float m3, float m4,
        float m5, float m6, float m7, float m8, float m9,
        float m10, float m11, float m12, float m13, float m14,
        float m15, float m16, float m17, float m18, float m19,
        ref int alphaAnd)
    {
        Vector128<uint> maskFF = Vector128.Create(0xFFu);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<uint> vAlphaAnd = Vector128.Create(0xFFu);

        Vector128<float> vm0 = Vector128.Create(m0), vm1 = Vector128.Create(m1), vm2 = Vector128.Create(m2), vm3 = Vector128.Create(m3), vm4 = Vector128.Create(m4);
        Vector128<float> vm5 = Vector128.Create(m5), vm6 = Vector128.Create(m6), vm7 = Vector128.Create(m7), vm8 = Vector128.Create(m8), vm9 = Vector128.Create(m9);
        Vector128<float> vm10 = Vector128.Create(m10), vm11 = Vector128.Create(m11), vm12 = Vector128.Create(m12), vm13 = Vector128.Create(m13), vm14 = Vector128.Create(m14);
        Vector128<float> vm15 = Vector128.Create(m15), vm16 = Vector128.Create(m16), vm17 = Vector128.Create(m17), vm18 = Vector128.Create(m18), vm19 = Vector128.Create(m19);

        int i = startIndex;
        int end4 = pixelCount - 3;
        for (; i < end4; i += 4)
        {
            nuint off = (nuint)(i << 2);
            Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sRef, off)));
            Vector128<float> r = Vector128.ConvertToSingle((px & maskFF).AsInt32());
            Vector128<float> g = Vector128.ConvertToSingle(((px >>> 8) & maskFF).AsInt32());
            Vector128<float> b = Vector128.ConvertToSingle(((px >>> 16) & maskFF).AsInt32());
            Vector128<float> a = Vector128.ConvertToSingle((px >>> 24).AsInt32());

            Vector128<float> nr = Vector128.MultiplyAddEstimate(a, vm3, Vector128.MultiplyAddEstimate(b, vm2, Vector128.MultiplyAddEstimate(g, vm1, Vector128.MultiplyAddEstimate(r, vm0, vm4))));
            Vector128<float> ng = Vector128.MultiplyAddEstimate(a, vm8, Vector128.MultiplyAddEstimate(b, vm7, Vector128.MultiplyAddEstimate(g, vm6, Vector128.MultiplyAddEstimate(r, vm5, vm9))));
            Vector128<float> nb = Vector128.MultiplyAddEstimate(a, vm13, Vector128.MultiplyAddEstimate(b, vm12, Vector128.MultiplyAddEstimate(g, vm11, Vector128.MultiplyAddEstimate(r, vm10, vm14))));
            Vector128<float> na = Vector128.MultiplyAddEstimate(a, vm18, Vector128.MultiplyAddEstimate(b, vm17, Vector128.MultiplyAddEstimate(g, vm16, Vector128.MultiplyAddEstimate(r, vm15, vm19))));

            Vector128<uint> ir = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(nr, vZero), v255)).AsUInt32();
            Vector128<uint> ig = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(ng, vZero), v255)).AsUInt32();
            Vector128<uint> ib = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(nb, vZero), v255)).AsUInt32();
            Vector128<uint> ia = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(na, vZero), v255)).AsUInt32();

            vAlphaAnd &= ia;
            Vector128<uint> packed = ir | (ig << 8) | (ib << 16) | (ia << 24);
            packed.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dRef, off)));
        }

        if (!Vector128.EqualsAll(vAlphaAnd, maskFF))
            alphaAnd = 0;

        return i;
    }
}
