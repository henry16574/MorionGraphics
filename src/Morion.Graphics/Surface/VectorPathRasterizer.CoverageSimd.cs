using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    private static Vector128<byte> AlphaRepFromInt32Mask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create((byte)0, 0, 0, 0, 4, 4, 4, 4, 8, 8, 8, 8, 12, 12, 12, 12); }

    /// <summary>
    /// 路徑抗鋸齒覆蓋率純色 SrcOver 掃描段著色（桌面 AVX2/SSSE3 快路徑不變，跨平台平台與無 AVX2 環境自動分派至
    /// <see cref="ShadeSolidSrcOverSpanVector128"/>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ShadeSolidSrcOverSpan(
        byte[] buffer,
        int rowByteOffset,
        int x0,
        int rw,
        ref float covRef,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale)
    {
        if (rw <= 0) return;

        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), rowByteOffset + (x0 << 2));
        byte sr = baseColor.R, sg = baseColor.G, sb = baseColor.B;

        int rx = 0;
        if (Avx2.IsSupported && Ssse3.IsSupported && rw >= 4)
        {
            Vector128<float> vMinCov = Vector128.Create(0.002f);
            Vector128<float> vFullCov = Vector128.Create(0.998f);
            Vector128<float> vScale = Vector128.Create(baseAlphaScale);
            Vector128<float> vZero = Vector128<float>.Zero;
            Vector128<float> v255f = Vector128.Create(255f);
            Vector128<byte> vAll255 = Vector128.Create((byte)255);
            Vector128<byte> vRepMask = Vector128.Create(
                (byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
            Vector256<ushort> vSrc16 = Vector256.Create(
                (ushort)sr, sg, sb, 255, sr, sg, sb, 255,
                sr, sg, sb, 255, sr, sg, sb, 255);
            Vector256<ushort> v255u16 = Vector256.Create((ushort)255);
            Vector256<ushort> v128u16 = Vector256.Create((ushort)128);

            while (rx <= rw - 4)
            {
                Vector128<float> vCov = Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx));
                int gtMinMask = Sse.MoveMask(Sse.CompareGreaterThan(vCov, vMinCov));
                if (gtMinMask == 0)
                {
                    rx += 4;
                    continue;
                }

                if (Sse.MoveMask(Sse.CompareGreaterThanOrEqual(vCov, vFullCov)) == 0xF)
                {
                    int spanStart = rx;
                    rx += 4;
                    while (rx <= rw - 4 && Sse.MoveMask(Sse.CompareGreaterThanOrEqual(
                        Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx)), vFullCov)) == 0xF)
                    {
                        rx += 4;
                    }
                    while (rx < rw && Unsafe.Add(ref covRef, rx) >= 0.998f) rx++;
                    PixelBlender.BlendSolidSpan(buffer, rowByteOffset, x0 + spanStart, x0 + rx, solidOpacityColor, BlendMode.SrcOver);
                    continue;
                }

                ref byte pxRef = ref Unsafe.Add(ref dstRowRef, rx << 2);
                Vector128<byte> dstBytes = Vector128.LoadUnsafe(ref pxRef);
                if ((Sse2.MoveMask(Sse2.CompareEqual(dstBytes, vAll255)) & 0x8888) == 0x8888)
                {
                    Vector128<float> vScaled = Sse.Min(Sse.Max(Sse.Multiply(vCov, vScale), vZero), v255f);
                    Vector128<int> vSa32 = Sse2.ConvertToVector128Int32(vScaled);
                    Vector128<short> vSa16Packed = Sse2.PackSignedSaturate(vSa32, vSa32);
                    Vector128<byte> vSaBytes = Sse2.PackUnsignedSaturate(vSa16Packed, Vector128<short>.Zero);
                    Vector128<byte> vSaRep = Ssse3.Shuffle(vSaBytes, vRepMask);
                    Vector256<ushort> vSa16 = Avx2.ConvertToVector256Int16(vSaRep).AsUInt16();
                    Vector256<ushort> vInv16 = Avx2.Subtract(v255u16, vSa16);
                    Vector256<ushort> vDst16 = Avx2.ConvertToVector256Int16(dstBytes).AsUInt16();
                    Vector256<ushort> prod = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(vSrc16, vSa16), Avx2.MultiplyLow(vDst16, vInv16)),
                        v128u16);
                    Vector256<ushort> res16 = Avx2.ShiftRightLogical(Avx2.Add(prod, Avx2.ShiftRightLogical(prod, 8)), 8);
                    Vector128<byte> packed = Sse2.PackUnsignedSaturate(res16.GetLower().AsInt16(), res16.GetUpper().AsInt16());
                    Vector128<int> vActive = Sse.CompareGreaterThan(vCov, vMinCov).AsInt32();
                    Vector128.ConditionalSelect(vActive, packed.AsInt32(), dstBytes.AsInt32()).AsByte().StoreUnsafe(ref pxRef);
                    rx += 4;
                    continue;
                }

                Vector128<byte> alphaOnlyMask = Vector128.Create(0xFF000000u).AsByte();
                if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(dstBytes, alphaOnlyMask), Vector128<byte>.Zero)) == 0xFFFF)
                {
                    Vector128<float> vScaled = Sse.Min(Sse.Max(Sse.Multiply(vCov, vScale), vZero), v255f);
                    Vector128<int> vSa32 = Sse2.ConvertToVector128Int32(vScaled);
                    Vector128<int> vActive = Sse2.And(
                        Sse2.CompareGreaterThan(vSa32, Vector128<int>.Zero),
                        Sse.CompareGreaterThan(vCov, vMinCov).AsInt32());
                    Vector128<int> vRgb = Vector128.Create((int)(sr | ((uint)sg << 8) | ((uint)sb << 16)));
                    Vector128<int> vPacked = Sse2.Or(vRgb, Sse2.ShiftLeftLogical(vSa32, 24));
                    Vector128.ConditionalSelect(vActive, vPacked, dstBytes.AsInt32()).AsByte().StoreUnsafe(ref pxRef);
                    rx += 4;
                    continue;
                }

                for (int k = 0; k < 4; k++, rx++)
                {
                    BlendCoveragePixelScalar(buffer, rowByteOffset, x0 + rx, Unsafe.Add(ref covRef, rx), sr, sg, sb, baseAlphaScale);
                }
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && rw >= 4)
        {
            rx = ShadeSolidSrcOverSpanVector128(buffer, rowByteOffset, x0, rw, ref covRef, baseColor, solidOpacityColor, baseAlphaScale);
        }

        while (rx < rw)
        {
            float cov = Unsafe.Add(ref covRef, rx);
            if (cov <= 0.002f) { rx++; continue; }
            if (cov >= 0.998f)
            {
                int spanStart = rx;
                rx++;
                while (rx < rw && Unsafe.Add(ref covRef, rx) >= 0.998f) rx++;
                PixelBlender.BlendSolidSpan(buffer, rowByteOffset, x0 + spanStart, x0 + rx, solidOpacityColor, BlendMode.SrcOver);
                continue;
            }
            BlendCoveragePixelScalar(buffer, rowByteOffset, x0 + rx, cov, sr, sg, sb, baseAlphaScale);
            rx++;
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 路徑覆蓋率純色 SrcOver 掃描段著色（4 像素／次，
    /// 支援全零覆蓋率跳躍、滿覆蓋率合併、全不透明目標快路徑與全透明目標直寫）。
    /// 回傳已處理之像素數。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ShadeSolidSrcOverSpanVector128(
        byte[] buffer,
        int rowByteOffset,
        int x0,
        int rw,
        ref float covRef,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || rw < 4 || !float.IsFinite(baseAlphaScale))
            return 0;
        if (x0 < 0 || rowByteOffset < 0 || (uint)rowByteOffset + ((ulong)(uint)(x0 + rw) << 2) > (uint)buffer.Length)
            return 0;

        byte sr = baseColor.R, sg = baseColor.G, sb = baseColor.B;
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), rowByteOffset + (x0 << 2));

        Vector128<float> vMinCov = Vector128.Create(0.002f);
        Vector128<float> vFullCov = Vector128.Create(0.998f);
        Vector128<float> vScale = Vector128.Create(baseAlphaScale);
        Vector128<float> vZeroF = Vector128<float>.Zero;
        Vector128<float> v255f = Vector128.Create(255f);
        Vector128<uint> vAlphaMaskU32 = Vector128.Create(0xFF000000u);
        Vector128<byte> vZeroB = Vector128<byte>.Zero;
        Vector128<byte> vRepFromInt32 = AlphaRepFromInt32Mask128;
        Vector128<ushort> vSrc16 = Vector128.Create((ushort)sr, sg, sb, 255, sr, sg, sb, 255);
        Vector128<ushort> v255u16 = Vector128.Create((ushort)255);
        Vector128<ushort> v128u16 = Vector128.Create((ushort)128);
        Vector128<int> vRgb = Vector128.Create((int)(sr | ((uint)sg << 8) | ((uint)sb << 16)));

        int rx = 0;
        int simdEnd = rw - 4;
        while (rx <= simdEnd)
        {
            Vector128<float> vCov = Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx));
            if (Vector128.LessThanOrEqualAll(vCov, vMinCov))
            {
                rx += 4;
                continue;
            }

            if (Vector128.GreaterThanOrEqualAll(vCov, vFullCov))
            {
                int spanStart = rx;
                rx += 4;
                while (rx <= simdEnd && Vector128.GreaterThanOrEqualAll(
                    Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx)), vFullCov))
                {
                    rx += 4;
                }
                while (rx < rw && Unsafe.Add(ref covRef, rx) >= 0.998f) rx++;
                PixelBlender.BlendSolidSpan(buffer, rowByteOffset, x0 + spanStart, x0 + rx, solidOpacityColor, BlendMode.SrcOver);
                continue;
            }

            ref byte pxRef = ref Unsafe.Add(ref dstRowRef, rx << 2);
            Vector128<byte> dstBytes = Vector128.LoadUnsafe(ref pxRef);
            Vector128<uint> dstAlpha = dstBytes.AsUInt32() & vAlphaMaskU32;
            if (Vector128.EqualsAll(dstAlpha, vAlphaMaskU32))
            {
                // Operand order keeps 0f/255f second so NaN maps deterministically to 0 on x86/ARM64.
                Vector128<float> vScaled = Vector128.Min(Vector128.Max(vCov * vScale, vZeroF), v255f);
                Vector128<int> vSa32 = Sse2.IsSupported
                    ? Sse2.ConvertToVector128Int32(vScaled)
                    : Vector128.ConvertToInt32(Vector128.Round(vScaled));
                Vector128<byte> packed;
                if (Sse2.IsSupported && Ssse3.IsSupported)
                {
                    Vector128<byte> vSaRep = Ssse3.Shuffle(vSa32.AsByte(), vRepFromInt32);
                    Vector128<ushort> saLo = Sse2.UnpackLow(vSaRep, vZeroB).AsUInt16();
                    Vector128<ushort> saHi = Sse2.UnpackHigh(vSaRep, vZeroB).AsUInt16();
                    Vector128<ushort> dLo = Sse2.UnpackLow(dstBytes, vZeroB).AsUInt16();
                    Vector128<ushort> dHi = Sse2.UnpackHigh(dstBytes, vZeroB).AsUInt16();
                    Vector128<ushort> prodLo = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrc16, saLo), Sse2.MultiplyLow(dLo, Sse2.Subtract(v255u16, saLo))), v128u16);
                    Vector128<ushort> prodHi = Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vSrc16, saHi), Sse2.MultiplyLow(dHi, Sse2.Subtract(v255u16, saHi))), v128u16);
                    Vector128<ushort> resLo = Sse2.ShiftRightLogical(Sse2.Add(prodLo, Sse2.ShiftRightLogical(prodLo, 8)), 8);
                    Vector128<ushort> resHi = Sse2.ShiftRightLogical(Sse2.Add(prodHi, Sse2.ShiftRightLogical(prodHi, 8)), 8);
                    packed = Sse2.PackUnsignedSaturate(resLo.AsInt16(), resHi.AsInt16());
                }
                else
                {
                    Vector128<byte> vSaRep = Vector128.ShuffleNative(vSa32.AsByte(), vRepFromInt32);
                    Vector128<ushort> saLo = Vector128.WidenLower(vSaRep);
                    Vector128<ushort> saHi = Vector128.WidenUpper(vSaRep);
                    Vector128<ushort> prodLo = (vSrc16 * saLo) + (Vector128.WidenLower(dstBytes) * (v255u16 - saLo)) + v128u16;
                    Vector128<ushort> prodHi = (vSrc16 * saHi) + (Vector128.WidenUpper(dstBytes) * (v255u16 - saHi)) + v128u16;
                    Vector128<ushort> resLo = (prodLo + (prodLo >>> 8)) >>> 8;
                    Vector128<ushort> resHi = (prodHi + (prodHi >>> 8)) >>> 8;
                    // Guaranteed [0..255]: max = 255*255 + 128 = 65153 -> (65153 + 254) >> 8 = 255.
                    packed = Vector128.Narrow(resLo, resHi);
                }

                Vector128<int> vActive = Vector128.GreaterThan(vCov, vMinCov).AsInt32();
                Vector128.ConditionalSelect(vActive, packed.AsInt32(), dstBytes.AsInt32()).AsByte().StoreUnsafe(ref pxRef);
                rx += 4;
                continue;
            }

            if (Vector128.EqualsAll(dstAlpha, Vector128<uint>.Zero))
            {
                Vector128<float> vScaled = Vector128.Min(Vector128.Max(vCov * vScale, vZeroF), v255f);
                Vector128<int> vSa32 = Sse2.IsSupported
                    ? Sse2.ConvertToVector128Int32(vScaled)
                    : Vector128.ConvertToInt32(Vector128.Round(vScaled));
                Vector128<int> vActive = Vector128.GreaterThan(vSa32, Vector128<int>.Zero) & Vector128.GreaterThan(vCov, vMinCov).AsInt32();
                Vector128<int> vPacked = vRgb | (vSa32 << 24);
                Vector128.ConditionalSelect(vActive, vPacked, dstBytes.AsInt32()).AsByte().StoreUnsafe(ref pxRef);
                rx += 4;
                continue;
            }

            for (int k = 0; k < 4; k++, rx++)
            {
                BlendCoveragePixelScalar(buffer, rowByteOffset, x0 + rx, Unsafe.Add(ref covRef, rx), sr, sg, sb, baseAlphaScale);
            }
        }

        return rx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendCoveragePixelScalar(
        byte[] buffer, int rowByteOffset, int px, float cov, byte sr, byte sg, byte sb, float baseAlphaScale)
    {
        if (cov <= 0.002f) return;
        int sa = (int)((cov * baseAlphaScale) + 0.5f);
        if (sa <= 0) return;
        if (sa > 255) sa = 255;

        int di = rowByteOffset + (px << 2);
        if (sa == 255)
        {
            buffer[di] = sr; buffer[di + 1] = sg; buffer[di + 2] = sb; buffer[di + 3] = 255;
            return;
        }
        byte da = buffer[di + 3];
        if (da == 255)
        {
            int inv = 255 - sa;
            int r = (sr * sa) + (buffer[di] * inv) + 128;
            int g = (sg * sa) + (buffer[di + 1] * inv) + 128;
            int b = (sb * sa) + (buffer[di + 2] * inv) + 128;
            buffer[di] = (byte)((r + (r >> 8)) >> 8);
            buffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
            buffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
            return;
        }
        if (da == 0)
        {
            buffer[di] = sr; buffer[di + 1] = sg; buffer[di + 2] = sb; buffer[di + 3] = (byte)sa;
            return;
        }
        SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(sr, sg, sb, (byte)sa));
    }
}
