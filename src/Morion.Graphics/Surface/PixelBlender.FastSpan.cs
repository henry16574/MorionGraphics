using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

public static partial class PixelBlender
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool SupportsFastSolidSpan(BlendMode mode) => mode is
        BlendMode.Clear or BlendMode.Src or BlendMode.Dst or BlendMode.SrcOver or
        BlendMode.Plus or BlendMode.Modulate or
        BlendMode.Multiply or BlendMode.Screen or BlendMode.Overlay or BlendMode.HardLight or
        BlendMode.Darken or BlendMode.Lighten or BlendMode.Difference or BlendMode.Exclusion;

    /// <summary>
    /// 以 AVX2／固定點整數管線對連續水平掃描段執行純色混合，維持 W3C 合成語意與精度。
    /// </summary>
    internal static void BlendSolidSpan(
        byte[] buffer,
        int rowByteOffset,
        int xStart,
        int xEnd,
        Color src,
        BlendMode mode)
    {
        int count = xEnd - xStart;
        if (count <= 0) return;

        switch (mode)
        {
            case BlendMode.Dst:
                return;

            case BlendMode.SrcOver:
                SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOffset, xStart, xEnd, src);
                return;

            case BlendMode.Clear:
                buffer.AsSpan(rowByteOffset + (xStart << 2), count << 2).Clear();
                return;

            case BlendMode.Src:
            {
                uint packed = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
                Span<uint> dstU32 = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(rowByteOffset + (xStart << 2), count << 2));
                dstU32.Fill(packed);
                return;
            }
        }

        if (src.A == 0)
        {
            if (mode == BlendMode.Modulate)
            {
                buffer.AsSpan(rowByteOffset + (xStart << 2), count << 2).Clear();
            }
            return;
        }

        int baseByte = rowByteOffset + (xStart << 2);
        if (mode == BlendMode.Plus)
        {
            BlendPlusSpan(buffer, baseByte, count, src);
            return;
        }

        if (mode == BlendMode.Modulate)
        {
            BlendModulateSpan(buffer, baseByte, count, src);
            return;
        }

        BlendW3CSeparableSpan(buffer, baseByte, count, src, mode);
    }

    private static void BlendPlusSpan(byte[] buffer, int baseByte, int count, Color src)
    {
        int sa = src.A;
        byte psr = (byte)Div255Scalar(src.R * sa);
        byte psg = (byte)Div255Scalar(src.G * sa);
        byte psb = (byte)Div255Scalar(src.B * sa);

        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), baseByte);
        int i = 0;

        if (Avx2.IsSupported && count >= 8)
        {
            uint premulU32 = psr | ((uint)psg << 8) | ((uint)psb << 16); // alpha lane 0 so opaque da stays 255
            Vector256<byte> addVec = Vector256.Create(premulU32).AsByte();
            Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);

            int simdEnd = count - 7;
            bool hasTv = false;
            TranslucentBlendVectors tv = default;
            for (; i < simdEnd; i += 8)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
                Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) == -1)
                {
                    Vector256<byte> res = Avx2.AddSaturate(dst, addVec);
                    res.StoreUnsafe(ref p);
                }
                else
                {
                    if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                    BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Plus);
                }
            }
        }

        else if (AdvSimd.Arm64.IsSupported && count >= 4)
        {
            uint premulU32 = psr | ((uint)psg << 8) | ((uint)psb << 16);
            Vector128<byte> addVec = Vector128.Create(premulU32).AsByte();
            int simdEnd = count - 3;
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
                Vector128<byte> dst = Vector128.LoadUnsafe(ref p);
                Vector128<uint> dU = dst.AsUInt32();
                if ((dU.GetElement(0) & dU.GetElement(1) & dU.GetElement(2) & dU.GetElement(3) & 0xFF000000u) == 0xFF000000u)
                {
                    AdvSimd.AddSaturate(dst, addVec).StoreUnsafe(ref p);
                }
                else
                {
                    break;
                }
            }
        }

        for (; i < count; i++)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            if (Unsafe.Add(ref p, 3) == 255)
            {
                p = (byte)Math.Min(255, p + psr);
                Unsafe.Add(ref p, 1) = (byte)Math.Min(255, Unsafe.Add(ref p, 1) + psg);
                Unsafe.Add(ref p, 2) = (byte)Math.Min(255, Unsafe.Add(ref p, 2) + psb);
            }
            else
            {
                BlendRgba8888(buffer, baseByte + (i << 2), src, BlendMode.Plus);
            }
        }
    }

    private static void BlendModulateSpan(byte[] buffer, int baseByte, int count, Color src)
    {
        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), baseByte);
        int i = 0;

        if (Avx2.IsSupported && count >= 8)
        {
            Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, src.A);
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);
            Vector256<ushort> v128 = Vector256.Create((ushort)128);

            int simdEnd = count - 7;
            bool hasTv = false;
            TranslucentBlendVectors tv = default;
            for (; i < simdEnd; i += 8)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
                Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) == -1)
                {
                    Vector256<ushort> lo = Div255Avx2(Avx2.MultiplyLow(Avx2.UnpackLow(dst, zero).AsUInt16(), sVec), v128);
                    Vector256<ushort> hi = Div255Avx2(Avx2.MultiplyLow(Avx2.UnpackHigh(dst, zero).AsUInt16(), sVec), v128);
                    Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).StoreUnsafe(ref p);
                }
                else
                {
                    if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                    BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Modulate);
                }
            }
        }

        else if (AdvSimd.Arm64.IsSupported && count >= 4)
        {
            ulong q = (uint)src.R | ((uint)src.G << 16) | ((ulong)(uint)src.B << 32) | ((ulong)(uint)src.A << 48);
            Vector128<ushort> sVec = Vector128.Create(q).AsUInt16();
            Vector128<ushort> v128 = Vector128.Create((ushort)128);
            int simdEnd = count - 3;
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
                Vector128<byte> dst = Vector128.LoadUnsafe(ref p);
                Vector128<uint> dU = dst.AsUInt32();
                if ((dU.GetElement(0) & dU.GetElement(1) & dU.GetElement(2) & dU.GetElement(3) & 0xFF000000u) == 0xFF000000u)
                {
                    Vector128<ushort> lo = AdvSimd.Add(AdvSimd.Multiply(AdvSimd.ZeroExtendWideningLower(dst.GetLower()), sVec), v128);
                    lo = AdvSimd.ShiftRightLogical(AdvSimd.Add(lo, AdvSimd.ShiftRightLogical(lo, 8)), 8);
                    Vector128<ushort> hi = AdvSimd.Add(AdvSimd.Multiply(AdvSimd.ZeroExtendWideningUpper(dst), sVec), v128);
                    hi = AdvSimd.ShiftRightLogical(AdvSimd.Add(hi, AdvSimd.ShiftRightLogical(hi, 8)), 8);
                    Vector128.Create(
                        AdvSimd.ExtractNarrowingSaturateLower(lo.AsInt16()).AsByte(),
                        AdvSimd.ExtractNarrowingSaturateLower(hi.AsInt16()).AsByte()).StoreUnsafe(ref p);
                }
                else
                {
                    break;
                }
            }
        }

        int sr = src.R, sg = src.G, sb = src.B, sa = src.A;
        for (; i < count; i++)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            if (Unsafe.Add(ref p, 3) == 255)
            {
                p = (byte)Div255Scalar(p * sr);
                Unsafe.Add(ref p, 1) = (byte)Div255Scalar(Unsafe.Add(ref p, 1) * sg);
                Unsafe.Add(ref p, 2) = (byte)Div255Scalar(Unsafe.Add(ref p, 2) * sb);
                Unsafe.Add(ref p, 3) = (byte)sa;
            }
            else
            {
                BlendRgba8888(buffer, baseByte + (i << 2), src, BlendMode.Modulate);
            }
        }
    }

    private static void BlendW3CSeparableSpan(byte[] buffer, int baseByte, int count, Color src, BlendMode mode)
    {
        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), baseByte);
        int i = 0;

        if (Avx2.IsSupported && count >= 8)
        {
            i = mode switch
            {
                BlendMode.Multiply => BlendW3CAvx2Multiply(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Screen => BlendW3CAvx2Screen(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Overlay => BlendW3CAvx2Overlay(buffer, ref dstRef, baseByte, count, src),
                BlendMode.HardLight => BlendW3CAvx2HardLight(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Darken => BlendW3CAvx2Darken(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Lighten => BlendW3CAvx2Lighten(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Difference => BlendW3CAvx2Difference(buffer, ref dstRef, baseByte, count, src),
                BlendMode.Exclusion => BlendW3CAvx2Exclusion(buffer, ref dstRef, baseByte, count, src),
                _ => 0
            };
        }

        int sr = src.R, sg = src.G, sb = src.B, sa = src.A;
        int invSa = 255 - sa;
        for (; i < count; i++)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            if (Unsafe.Add(ref p, 3) == 255)
            {
                int dr = p, dg = Unsafe.Add(ref p, 1), db = Unsafe.Add(ref p, 2);
                int br = BlendChannelInt(dr, sr, mode);
                int bg = BlendChannelInt(dg, sg, mode);
                int bb = BlendChannelInt(db, sb, mode);
                if (sa == 255)
                {
                    p = (byte)br;
                    Unsafe.Add(ref p, 1) = (byte)bg;
                    Unsafe.Add(ref p, 2) = (byte)bb;
                }
                else
                {
                    p = (byte)Div255Scalar(dr * invSa + br * sa);
                    Unsafe.Add(ref p, 1) = (byte)Div255Scalar(dg * invSa + bg * sa);
                    Unsafe.Add(ref p, 2) = (byte)Div255Scalar(db * invSa + bb * sa);
                }
            }
            else
            {
                BlendRgba8888(buffer, baseByte + (i << 2), src, mode);
            }
        }
    }

    private static int BlendW3CAvx2Multiply(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Multiply);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Div255Avx2(Avx2.MultiplyLow(dLo, sVec), v128);
            Vector256<ushort> bHi = Div255Avx2(Avx2.MultiplyLow(dHi, sVec), v128);

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Screen(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Screen);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Avx2.Subtract(Avx2.Add(dLo, sVec), Div255Avx2(Avx2.MultiplyLow(dLo, sVec), v128));
            Vector256<ushort> bHi = Avx2.Subtract(Avx2.Add(dHi, sVec), Div255Avx2(Avx2.MultiplyLow(dHi, sVec), v128));

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Overlay(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> invSVec = CreateRgbaU16Vector(255 - src.R, 255 - src.G, 255 - src.B, 0);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<ushort> v255 = Vector256.Create((ushort)255);
        Vector256<short> v127 = Vector256.Create((short)127);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Overlay);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();

            Vector256<ushort> lo1 = Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(dLo, 1), sVec), v128);
            Vector256<ushort> lo2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(Avx2.Subtract(v255, dLo), 1), invSVec), v128));
            Vector256<byte> mLo = Avx2.CompareGreaterThan(dLo.AsInt16(), v127).AsByte();
            Vector256<ushort> bLo = Avx2.BlendVariable(lo1.AsByte(), lo2.AsByte(), mLo).AsUInt16();

            Vector256<ushort> hi1 = Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(dHi, 1), sVec), v128);
            Vector256<ushort> hi2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.ShiftLeftLogical(Avx2.Subtract(v255, dHi), 1), invSVec), v128));
            Vector256<byte> mHi = Avx2.CompareGreaterThan(dHi.AsInt16(), v127).AsByte();
            Vector256<ushort> bHi = Avx2.BlendVariable(hi1.AsByte(), hi2.AsByte(), mHi).AsUInt16();

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2HardLight(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> s2Vec = Avx2.ShiftLeftLogical(sVec, 1);
        Vector256<ushort> invS2Vec = Avx2.ShiftLeftLogical(CreateRgbaU16Vector(255 - src.R, 255 - src.G, 255 - src.B, 0), 1);
        Vector256<byte> mS = Avx2.CompareGreaterThan(sVec.AsInt16(), Vector256.Create((short)127)).AsByte();
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<ushort> v255 = Vector256.Create((ushort)255);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.HardLight);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();

            Vector256<ushort> lo1 = Div255Avx2(Avx2.MultiplyLow(dLo, s2Vec), v128);
            Vector256<ushort> lo2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.Subtract(v255, dLo), invS2Vec), v128));
            Vector256<ushort> bLo = Avx2.BlendVariable(lo1.AsByte(), lo2.AsByte(), mS).AsUInt16();

            Vector256<ushort> hi1 = Div255Avx2(Avx2.MultiplyLow(dHi, s2Vec), v128);
            Vector256<ushort> hi2 = Avx2.Subtract(v255, Div255Avx2(Avx2.MultiplyLow(Avx2.Subtract(v255, dHi), invS2Vec), v128));
            Vector256<ushort> bHi = Avx2.BlendVariable(hi1.AsByte(), hi2.AsByte(), mS).AsUInt16();

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Darken(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Darken);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Avx2.Min(dLo, sVec);
            Vector256<ushort> bHi = Avx2.Min(dHi, sVec);

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Lighten(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Lighten);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Avx2.Max(dLo, sVec);
            Vector256<ushort> bHi = Avx2.Max(dHi, sVec);

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Difference(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Difference);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Avx2.Subtract(Avx2.Max(dLo, sVec), Avx2.Min(dLo, sVec));
            Vector256<ushort> bHi = Avx2.Subtract(Avx2.Max(dHi, sVec), Avx2.Min(dHi, sVec));

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    private static int BlendW3CAvx2Exclusion(byte[] buffer, ref byte dstRef, int baseByte, int count, Color src)
    {
        Vector256<ushort> sVec = CreateRgbaU16Vector(src.R, src.G, src.B, 255);
        Vector256<ushort> vSa = Vector256.Create((ushort)src.A);
        Vector256<ushort> vInvSa = Vector256.Create((ushort)(255 - src.A));
        Vector256<ushort> v128 = Vector256.Create((ushort)128);
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> maskRgb255 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> allFF = Vector256.Create((byte)0xFF);
        Vector256<byte> alphaFF = Vector256.Create(0xFF000000u).AsByte();
        bool fullAlpha = src.A == 255;

        int i = 0, simdEnd = count - 7;
        bool hasTv = false;
        TranslucentBlendVectors tv = default;
        for (; i < simdEnd; i += 8)
        {
            ref byte p = ref Unsafe.Add(ref dstRef, i << 2);
            Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, maskRgb255), allFF)) != -1)
            {
                if (!hasTv) { tv = new TranslucentBlendVectors(src); hasTv = true; }
                BlendW3CAvx2Translucent8(ref p, dst, in tv, BlendMode.Exclusion);
                continue;
            }

            Vector256<ushort> dLo = Avx2.UnpackLow(dst, zero).AsUInt16();
            Vector256<ushort> dHi = Avx2.UnpackHigh(dst, zero).AsUInt16();
            Vector256<ushort> bLo = Avx2.SubtractSaturate(Avx2.Add(dLo, sVec), Avx2.ShiftLeftLogical(Div255Avx2(Avx2.MultiplyLow(dLo, sVec), v128), 1));
            Vector256<ushort> bHi = Avx2.SubtractSaturate(Avx2.Add(dHi, sVec), Avx2.ShiftLeftLogical(Div255Avx2(Avx2.MultiplyLow(dHi, sVec), v128), 1));

            if (!fullAlpha)
            {
                bLo = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dLo, vInvSa), Avx2.MultiplyLow(bLo, vSa)), v128);
                bHi = Div255Avx2(Avx2.Add(Avx2.MultiplyLow(dHi, vInvSa), Avx2.MultiplyLow(bHi, vSa)), v128);
            }
            Avx2.Or(Avx2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()), alphaFF).StoreUnsafe(ref p);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> CreateRgbaU16Vector(int r, int g, int b, int a)
    {
        ulong pixel = (ushort)r | ((ulong)(ushort)g << 16) | ((ulong)(ushort)b << 32) | ((ulong)(ushort)a << 48);
        return Vector256.Create(pixel).AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Div255Avx2(Vector256<ushort> x, Vector256<ushort> v128)
    {
        Vector256<ushort> t = Avx2.Add(x, v128);
        return Avx2.ShiftRightLogical(Avx2.Add(t, Avx2.ShiftRightLogical(t, 8)), 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Div255Scalar(int x)
    {
        int t = x + 128;
        return (t + (t >> 8)) >> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BlendChannelInt(int d, int s, BlendMode mode) => mode switch
    {
        BlendMode.Multiply => Div255Scalar(d * s),
        BlendMode.Screen => d + s - Div255Scalar(d * s),
        BlendMode.Overlay => d <= 127 ? Div255Scalar((d << 1) * s) : 255 - Div255Scalar(((255 - d) << 1) * (255 - s)),
        BlendMode.HardLight => s <= 127 ? Div255Scalar(d * (s << 1)) : 255 - Div255Scalar((255 - d) * ((255 - s) << 1)),
        BlendMode.Darken => Math.Min(d, s),
        BlendMode.Lighten => Math.Max(d, s),
        BlendMode.Difference => Math.Abs(d - s),
        BlendMode.Exclusion => Math.Max(0, d + s - (Div255Scalar(d * s) << 1)),
        _ => s
    };
}
