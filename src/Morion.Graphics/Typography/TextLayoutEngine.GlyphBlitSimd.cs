using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    private static Vector512<byte> AlphaShufLo512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(
        0x8000_8000_8000_8000UL, 0x8001_8001_8001_8001UL,
        0x8004_8004_8004_8004UL, 0x8005_8005_8005_8005UL,
        0x8008_8008_8008_8008UL, 0x8009_8009_8009_8009UL,
        0x800C_800C_800C_800CUL, 0x800D_800D_800D_800DUL).AsByte(); }

    private static Vector512<byte> AlphaShufHi512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(
        0x8002_8002_8002_8002UL, 0x8003_8003_8003_8003UL,
        0x8006_8006_8006_8006UL, 0x8007_8007_8007_8007UL,
        0x800A_800A_800A_800AUL, 0x800B_800B_800B_800BUL,
        0x800E_800E_800E_800EUL, 0x800F_800F_800F_800FUL).AsByte(); }

    private static Vector256<byte> AlphaShufLo256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(
        0x8000_8000_8000_8000UL, 0x8001_8001_8001_8001UL,
        0x8004_8004_8004_8004UL, 0x8005_8005_8005_8005UL).AsByte(); }

    private static Vector256<byte> AlphaShufHi256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(
        0x8002_8002_8002_8002UL, 0x8003_8003_8003_8003UL,
        0x8006_8006_8006_8006UL, 0x8007_8007_8007_8007UL).AsByte(); }

    // Byte 4 of saB is guaranteed 0 via Vector128.CreateScalar(g4), keeping ShuffleNative indices strictly in [0..4] on all ISAs.
    private static Vector128<byte> AlphaShufLo128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        0x0400_0400_0400_0400UL, 0x0401_0401_0401_0401UL).AsByte(); }

    private static Vector128<byte> AlphaShufHi128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        0x0402_0402_0402_0402UL, 0x0403_0403_0403_0403UL).AsByte(); }

    /// <summary>
    /// 不透明前景文字遮罩 SIMD 混合（AVX-512BW+VBMI 16-px / AVX-512BW 16-px / AVX2 8-px / 可攜式 Vector128 4-px）：
    /// 全零覆蓋率區塊單週期跳過；目標像素皆不透明時以展開之 <c>ushort</c> RGBA 通道直接執行等價公式
    /// <c>(((dst * 255 + 128) + (src - dst) * sa) + (...) &gt;&gt; 8) &gt;&gt; 8</c>（模 2^16 精確等同純量公式，零縮窄至 128-bit）。
    /// </summary>
    /// <remarks>
    /// 前置條件：<paramref name="gammaLut"/> 必須指向至少 256 個連續可讀位元組（例如 <see cref="GlyphClarityAndGamma.GetCoverageLutRef"/>），
    /// 且 <paramref name="alphaMask"/> 與 <paramref name="rgbaBuffer"/> 必須涵蓋 <c>[x0, x1) × [y0, y1)</c> 裁剪矩形。
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlitGlyphMaskOpaqueColorSimd(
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
        if (count <= 0 || y0 >= y1 || alphaMask.Length == 0 || rgbaBuffer.Length == 0) return;

        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(alphaMask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgbaBuffer);

        if (BitConverter.IsLittleEndian && !ReferenceEquals(rgbaBuffer, alphaMask))
        {
            if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
            {
                if (Avx512Vbmi.IsSupported)
                {
                    BlitGlyphMaskOpaqueColorAvx512Vbmi(
                        rgbaBuffer, ref srcBase, ref dstBase, count, maskW, maskStartX, gx, gy, x0, y0, y1,
                        dstRowStride, colorR, colorG, colorB, ref gammaLut);
                }
                else
                {
                    BlitGlyphMaskOpaqueColorAvx512ScalarLut(
                        rgbaBuffer, ref srcBase, ref dstBase, count, maskW, maskStartX, gx, gy, x0, y0, y1,
                        dstRowStride, colorR, colorG, colorB, ref gammaLut);
                }
                return;
            }

            if (Avx2.IsSupported && count >= 8)
            {
                BlitGlyphMaskOpaqueColorAvx2(
                    rgbaBuffer, ref srcBase, ref dstBase, count, maskW, maskStartX, gx, gy, x0, y0, y1,
                    dstRowStride, colorR, colorG, colorB, ref gammaLut);
                return;
            }

            if (Vector128.IsHardwareAccelerated && count >= 4)
            {
                BlitGlyphMaskOpaqueColorVector128(
                    rgbaBuffer, ref srcBase, ref dstBase, count, maskW, maskStartX, gx, gy, x0, y0, y1,
                    dstRowStride, colorR, colorG, colorB, ref gammaLut);
                return;
            }
        }

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, 0, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlitGlyphMaskOpaqueColorAvx512Vbmi(
        byte[] rgbaBuffer,
        ref byte srcBase,
        ref byte dstBase,
        int count,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        ulong srcQ = (uint)(byte)colorR | ((uint)(byte)colorG << 16) | ((ulong)(byte)colorB << 32) | (255UL << 48);
        Vector512<ushort> vSrc512 = Vector512.Create(srcQ).AsUInt16();
        Vector512<ushort> v128_512 = Vector512.Create((ushort)128);
        Vector512<byte> vZero512 = Vector512<byte>.Zero;
        Vector512<uint> vAlphaMask512 = Vector512.Create(0xFF000000u);
        Vector512<byte> shufLo512 = AlphaShufLo512;
        Vector512<byte> shufHi512 = AlphaShufHi512;

        // 256-byte Gamma LUT 預載入 4 個 ZMM 暫存器，以 vpermi2b 批次查表免除純量 L1 負載瓶頸。
        Vector512<byte> lut0 = Vector512.LoadUnsafe(ref gammaLut);
        Vector512<byte> lut1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref gammaLut, 64));
        Vector512<byte> lut2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref gammaLut, 128));
        Vector512<byte> lut3 = Vector512.LoadUnsafe(ref Unsafe.Add(ref gammaLut, 192));

        Vector256<ushort> vSrc256 = vSrc512.GetLower();
        Vector256<ushort> v128_256 = Vector256.Create((ushort)128);
        Vector256<byte> vZero256 = Vector256<byte>.Zero;
        Vector256<uint> vAlphaMask256 = Vector256.Create(0xFF000000u);
        Vector256<byte> shufLo256 = AlphaShufLo256;
        Vector256<byte> shufHi256 = AlphaShufHi256;

        Vector128<ushort> vSrc128 = vSrc256.GetLower();
        Vector128<ushort> v128_128 = Vector128.Create((ushort)128);
        Vector128<byte> vZero128 = Vector128<byte>.Zero;
        Vector128<uint> vAlphaMask128 = Vector128.Create(0xFF000000u);
        Vector128<byte> shufLo128 = AlphaShufLo128;
        Vector128<byte> shufHi128 = AlphaShufHi128;

        int lim16 = count - 15;

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            int i = 0;

            for (; i < lim16; i += 16)
            {
                Vector128<byte> cov16 = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, i));
                if (Vector128.EqualsAll(cov16, vZero128)) continue;

                ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref dPtr);
                if (Vector512.EqualsAll(Avx512F.And(dst.AsUInt32(), vAlphaMask512), vAlphaMask512))
                {
                    Vector512<byte> covB = Broadcast128To512(cov16);
                    Vector512<byte> saLo128 = Avx512Vbmi.PermuteVar64x8x2(lut0, covB, lut1);
                    Vector512<byte> saHi128 = Avx512Vbmi.PermuteVar64x8x2(lut2, covB, lut3);
                    Vector512<byte> hiMask = Vector512.LessThan(covB.AsSByte(), Vector512<sbyte>.Zero).AsByte();
                    Vector512<byte> saB = Vector512.ConditionalSelect(hiMask, saHi128, saLo128);
                    // 與純量路徑 cov == 0 直接略過保持 100% 一致（即使自訂 LUT 的 lut[0] != 0）。
                    saB = Vector512.AndNot(saB, Vector512.Equals(covB, vZero512));

                    BlendOpaque16Avx512(ref dPtr, dst, saB, vSrc512, v128_512, vZero512, shufLo512, shufHi512);
                    continue;
                }

                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 16, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }

            if (i + 8 <= count)
            {
                ulong cov8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRow, i));
                if (cov8 != 0UL)
                {
                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector256<byte> dst = Vector256.LoadUnsafe(ref dPtr);
                    if (Avx.TestC(dst.AsUInt32(), vAlphaMask256))
                    {
                        BlendOpaque8Avx2(ref dPtr, dst, cov8, ref gammaLut, vSrc256, v128_256, vZero256, shufLo256, shufHi256);
                    }
                    else
                    {
                        BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 8, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                    }
                }
                i += 8;
            }

            if (i + 4 <= count)
            {
                uint cov4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, i));
                if (cov4 != 0u)
                {
                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector128<byte> dst = Vector128.LoadUnsafe(ref dPtr);
                    if (AllAlphaOpaque128(dst.AsUInt32(), vAlphaMask128))
                    {
                        BlendOpaque4Vector128(ref dPtr, dst, cov4, ref gammaLut, vSrc128, v128_128, vZero128, shufLo128, shufHi128);
                    }
                    else
                    {
                        BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 4, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                    }
                }
                i += 4;
            }

            if (i < count)
            {
                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlitGlyphMaskOpaqueColorAvx512ScalarLut(
        byte[] rgbaBuffer,
        ref byte srcBase,
        ref byte dstBase,
        int count,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        ulong srcQ = (uint)(byte)colorR | ((uint)(byte)colorG << 16) | ((ulong)(byte)colorB << 32) | (255UL << 48);
        Vector512<ushort> vSrc512 = Vector512.Create(srcQ).AsUInt16();
        Vector512<ushort> v128_512 = Vector512.Create((ushort)128);
        Vector512<byte> vZero512 = Vector512<byte>.Zero;
        Vector512<uint> vAlphaMask512 = Vector512.Create(0xFF000000u);
        Vector512<byte> shufLo512 = AlphaShufLo512;
        Vector512<byte> shufHi512 = AlphaShufHi512;

        Vector256<ushort> vSrc256 = vSrc512.GetLower();
        Vector256<ushort> v128_256 = Vector256.Create((ushort)128);
        Vector256<byte> vZero256 = Vector256<byte>.Zero;
        Vector256<uint> vAlphaMask256 = Vector256.Create(0xFF000000u);
        Vector256<byte> shufLo256 = AlphaShufLo256;
        Vector256<byte> shufHi256 = AlphaShufHi256;

        Vector128<ushort> vSrc128 = vSrc256.GetLower();
        Vector128<ushort> v128_128 = Vector128.Create((ushort)128);
        Vector128<byte> vZero128 = Vector128<byte>.Zero;
        Vector128<uint> vAlphaMask128 = Vector128.Create(0xFF000000u);
        Vector128<byte> shufLo128 = AlphaShufLo128;
        Vector128<byte> shufHi128 = AlphaShufHi128;

        int lim16 = count - 15;

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            int i = 0;

            for (; i < lim16; i += 16)
            {
                ref byte sPtr = ref Unsafe.Add(ref sRow, i);
                ulong covLo = Unsafe.ReadUnaligned<ulong>(ref sPtr);
                ulong covHi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sPtr, 8));
                if ((covLo | covHi) == 0UL) continue;

                ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref dPtr);
                if (Vector512.EqualsAll(Avx512F.And(dst.AsUInt32(), vAlphaMask512), vAlphaMask512))
                {
                    ulong gLo = Lookup8GammaBytes(covLo, ref gammaLut);
                    ulong gHi = Lookup8GammaBytes(covHi, ref gammaLut);
                    Vector512<byte> covB = Broadcast128To512(Vector128.Create(covLo, covHi).AsByte());
                    Vector512<byte> saB = Broadcast128To512(Vector128.Create(gLo, gHi).AsByte());
                    saB = Vector512.AndNot(saB, Vector512.Equals(covB, vZero512));

                    BlendOpaque16Avx512(ref dPtr, dst, saB, vSrc512, v128_512, vZero512, shufLo512, shufHi512);
                    continue;
                }

                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 16, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }

            if (i + 8 <= count)
            {
                ulong cov8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRow, i));
                if (cov8 != 0UL)
                {
                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector256<byte> dst = Vector256.LoadUnsafe(ref dPtr);
                    if (Avx.TestC(dst.AsUInt32(), vAlphaMask256))
                    {
                        BlendOpaque8Avx2(ref dPtr, dst, cov8, ref gammaLut, vSrc256, v128_256, vZero256, shufLo256, shufHi256);
                    }
                    else
                    {
                        BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 8, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                    }
                }
                i += 8;
            }

            if (i + 4 <= count)
            {
                uint cov4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, i));
                if (cov4 != 0u)
                {
                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector128<byte> dst = Vector128.LoadUnsafe(ref dPtr);
                    if (AllAlphaOpaque128(dst.AsUInt32(), vAlphaMask128))
                    {
                        BlendOpaque4Vector128(ref dPtr, dst, cov4, ref gammaLut, vSrc128, v128_128, vZero128, shufLo128, shufHi128);
                    }
                    else
                    {
                        BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 4, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                    }
                }
                i += 4;
            }

            if (i < count)
            {
                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlitGlyphMaskOpaqueColorAvx2(
        byte[] rgbaBuffer,
        ref byte srcBase,
        ref byte dstBase,
        int count,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        ulong srcQ = (uint)(byte)colorR | ((uint)(byte)colorG << 16) | ((ulong)(byte)colorB << 32) | (255UL << 48);
        Vector256<ushort> vSrc256 = Vector256.Create(srcQ).AsUInt16();
        Vector256<ushort> v128_256 = Vector256.Create((ushort)128);
        Vector256<byte> vZero256 = Vector256<byte>.Zero;
        Vector256<uint> vAlphaMask256 = Vector256.Create(0xFF000000u);
        Vector256<byte> shufLo256 = AlphaShufLo256;
        Vector256<byte> shufHi256 = AlphaShufHi256;

        Vector128<ushort> vSrc128 = vSrc256.GetLower();
        Vector128<ushort> v128_128 = Vector128.Create((ushort)128);
        Vector128<byte> vZero128 = Vector128<byte>.Zero;
        Vector128<uint> vAlphaMask128 = Vector128.Create(0xFF000000u);
        Vector128<byte> shufLo128 = AlphaShufLo128;
        Vector128<byte> shufHi128 = AlphaShufHi128;

        int lim8 = count - 7;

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
                Vector256<byte> dst = Vector256.LoadUnsafe(ref dPtr);
                if (Avx.TestC(dst.AsUInt32(), vAlphaMask256))
                {
                    BlendOpaque8Avx2(ref dPtr, dst, cov8, ref gammaLut, vSrc256, v128_256, vZero256, shufLo256, shufHi256);
                    continue;
                }

                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 8, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }

            if (i + 4 <= count)
            {
                uint cov4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, i));
                if (cov4 != 0u)
                {
                    ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                    Vector128<byte> dst = Vector128.LoadUnsafe(ref dPtr);
                    if (AllAlphaOpaque128(dst.AsUInt32(), vAlphaMask128))
                    {
                        BlendOpaque4Vector128(ref dPtr, dst, cov4, ref gammaLut, vSrc128, v128_128, vZero128, shufLo128, shufHi128);
                    }
                    else
                    {
                        BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 4, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
                    }
                }
                i += 4;
            }

            if (i < count)
            {
                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }
        }
    }

    /// <summary>
    /// 保留予既有測試呼叫之相容轉發入口，實際委派至跨平台 <see cref="BlitGlyphMaskOpaqueColorVector128"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void BlitGlyphMaskOpaqueColorSse41(
        byte[] rgbaBuffer,
        ref byte srcBase,
        ref byte dstBase,
        int count,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
        => BlitGlyphMaskOpaqueColorVector128(
            rgbaBuffer, ref srcBase, ref dstBase, count, maskW, maskStartX, gx, gy, x0, y0, y1,
            dstRowStride, colorR, colorG, colorB, ref gammaLut);

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 4-像素不透明文字遮罩混合核心（涵蓋 SSE2/SSE4.1、ARM64 AdvSimd 與 WASM SIMD）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlitGlyphMaskOpaqueColorVector128(
        byte[] rgbaBuffer,
        ref byte srcBase,
        ref byte dstBase,
        int count,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        ulong srcQ = (uint)(byte)colorR | ((uint)(byte)colorG << 16) | ((ulong)(byte)colorB << 32) | (255UL << 48);
        Vector128<ushort> vSrc128 = Vector128.Create(srcQ).AsUInt16();
        Vector128<ushort> v128_128 = Vector128.Create((ushort)128);
        Vector128<byte> vZero128 = Vector128<byte>.Zero;
        Vector128<uint> vAlphaMask128 = Vector128.Create(0xFF000000u);
        Vector128<byte> shufLo128 = AlphaShufLo128;
        Vector128<byte> shufHi128 = AlphaShufHi128;

        int lim4 = count - 3;

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            int i = 0;

            for (; i < lim4; i += 4)
            {
                uint cov4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, i));
                if (cov4 == 0u) continue;

                ref byte dPtr = ref Unsafe.Add(ref dRow, i << 2);
                Vector128<byte> dst = Vector128.LoadUnsafe(ref dPtr);
                if (AllAlphaOpaque128(dst.AsUInt32(), vAlphaMask128))
                {
                    BlendOpaque4Vector128(ref dPtr, dst, cov4, ref gammaLut, vSrc128, v128_128, vZero128, shufLo128, shufHi128);
                    continue;
                }

                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, i + 4, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }

            if (i < count)
            {
                BlitOpaqueScalarSpan(rgbaBuffer, ref sRow, ref dRow, i, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendOpaque16Avx512(
        ref byte dPtr,
        Vector512<byte> dst,
        Vector512<byte> saBroadcast,
        Vector512<ushort> vSrc512,
        Vector512<ushort> v128_512,
        Vector512<byte> vZero512,
        Vector512<byte> shufLo512,
        Vector512<byte> shufHi512)
    {
        Vector512<ushort> dstLo = Avx512BW.UnpackLow(dst, vZero512).AsUInt16();
        Vector512<ushort> dstHi = Avx512BW.UnpackHigh(dst, vZero512).AsUInt16();

        Vector512<ushort> vSaLo = Avx512BW.Shuffle(saBroadcast, shufLo512).AsUInt16();
        Vector512<ushort> vSaHi = Avx512BW.Shuffle(saBroadcast, shufHi512).AsUInt16();

        // ((dst * 255 + 128) + (src - dst) * sa) mod 65536 == src*sa + dst*(255-sa) + 128（值域 [128, 65153]）。
        Vector512<ushort> baseLo = Avx512BW.Add(Avx512BW.Subtract(Avx512BW.ShiftLeftLogical(dstLo, 8), dstLo), v128_512);
        Vector512<ushort> outLo = Avx512BW.Add(baseLo, Avx512BW.MultiplyLow(Avx512BW.Subtract(vSrc512, dstLo), vSaLo));
        outLo = Avx512BW.ShiftRightLogical(Avx512BW.Add(outLo, Avx512BW.ShiftRightLogical(outLo, 8)), 8);

        Vector512<ushort> baseHi = Avx512BW.Add(Avx512BW.Subtract(Avx512BW.ShiftLeftLogical(dstHi, 8), dstHi), v128_512);
        Vector512<ushort> outHi = Avx512BW.Add(baseHi, Avx512BW.MultiplyLow(Avx512BW.Subtract(vSrc512, dstHi), vSaHi));
        outHi = Avx512BW.ShiftRightLogical(Avx512BW.Add(outHi, Avx512BW.ShiftRightLogical(outHi, 8)), 8);

        Avx512BW.PackUnsignedSaturate(outLo.AsInt16(), outHi.AsInt16()).StoreUnsafe(ref dPtr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendOpaque8Avx2(
        ref byte dPtr,
        Vector256<byte> dst,
        ulong cov8,
        ref byte gammaLut,
        Vector256<ushort> vSrc256,
        Vector256<ushort> v128_256,
        Vector256<byte> vZero256,
        Vector256<byte> shufLo256,
        Vector256<byte> shufHi256)
    {
        Vector256<ushort> dstLo = Avx2.UnpackLow(dst, vZero256).AsUInt16();
        Vector256<ushort> dstHi = Avx2.UnpackHigh(dst, vZero256).AsUInt16();

        Vector256<ushort> baseLo = Avx2.Add(Avx2.Subtract(Avx2.ShiftLeftLogical(dstLo, 8), dstLo), v128_256);
        Vector256<ushort> diffLo = Avx2.Subtract(vSrc256, dstLo);
        Vector256<ushort> baseHi = Avx2.Add(Avx2.Subtract(Avx2.ShiftLeftLogical(dstHi, 8), dstHi), v128_256);
        Vector256<ushort> diffHi = Avx2.Subtract(vSrc256, dstHi);

        ulong g8 = Lookup8GammaBytes(cov8, ref gammaLut);
        Vector256<byte> covB = Vector256.Create(cov8).AsByte();
        Vector256<byte> saB = Avx2.AndNot(Avx2.CompareEqual(covB, vZero256), Vector256.Create(g8).AsByte());

        Vector256<ushort> vSaLo = Avx2.Shuffle(saB, shufLo256).AsUInt16();
        Vector256<ushort> vSaHi = Avx2.Shuffle(saB, shufHi256).AsUInt16();

        Vector256<ushort> outLo = Avx2.Add(baseLo, Avx2.MultiplyLow(diffLo, vSaLo));
        outLo = Avx2.ShiftRightLogical(Avx2.Add(outLo, Avx2.ShiftRightLogical(outLo, 8)), 8);

        Vector256<ushort> outHi = Avx2.Add(baseHi, Avx2.MultiplyLow(diffHi, vSaHi));
        outHi = Avx2.ShiftRightLogical(Avx2.Add(outHi, Avx2.ShiftRightLogical(outHi, 8)), 8);

        Avx2.PackUnsignedSaturate(outLo.AsInt16(), outHi.AsInt16()).StoreUnsafe(ref dPtr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AllAlphaOpaque128(Vector128<uint> dstU, Vector128<uint> vAlphaMask128) =>
        Sse41.IsSupported
            ? Sse41.TestC(dstU, vAlphaMask128)
            : Vector128.EqualsAll(dstU & vAlphaMask128, vAlphaMask128);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendOpaque4Vector128(
        ref byte dPtr,
        Vector128<byte> dst,
        uint cov4,
        ref byte gammaLut,
        Vector128<ushort> vSrc128,
        Vector128<ushort> v128_128,
        Vector128<byte> vZero128,
        Vector128<byte> shufLo128,
        Vector128<byte> shufHi128)
    {
        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            // x64 SSE2/SSSE3 快路徑：避開 RyuJIT 對 Vector128.WidenUpper 的 psrldq 與 Narrow(ushort) 的 2x pand 0x00FF。
            Vector128<ushort> dstLo = Sse2.UnpackLow(dst, vZero128).AsUInt16();
            Vector128<ushort> dstHi = Sse2.UnpackHigh(dst, vZero128).AsUInt16();

            Vector128<ushort> baseLo = Sse2.Add(Sse2.Subtract(Sse2.ShiftLeftLogical(dstLo, 8), dstLo), v128_128);
            Vector128<ushort> diffLo = Sse2.Subtract(vSrc128, dstLo);
            Vector128<ushort> baseHi = Sse2.Add(Sse2.Subtract(Sse2.ShiftLeftLogical(dstHi, 8), dstHi), v128_128);
            Vector128<ushort> diffHi = Sse2.Subtract(vSrc128, dstHi);

            uint g4 = Lookup4GammaBytes(cov4, ref gammaLut);
            Vector128<byte> covB = Vector128.CreateScalar(cov4).AsByte();
            Vector128<byte> saB = Sse2.AndNot(Sse2.CompareEqual(covB, vZero128), Vector128.CreateScalar(g4).AsByte());

            Vector128<ushort> vSaLo = Ssse3.Shuffle(saB, shufLo128).AsUInt16();
            Vector128<ushort> vSaHi = Ssse3.Shuffle(saB, shufHi128).AsUInt16();

            Vector128<ushort> outLo = Sse2.Add(baseLo, Sse2.MultiplyLow(diffLo, vSaLo));
            outLo = Sse2.ShiftRightLogical(Sse2.Add(outLo, Sse2.ShiftRightLogical(outLo, 8)), 8);

            Vector128<ushort> outHi = Sse2.Add(baseHi, Sse2.MultiplyLow(diffHi, vSaHi));
            outHi = Sse2.ShiftRightLogical(Sse2.Add(outHi, Sse2.ShiftRightLogical(outHi, 8)), 8);

            // 結果嚴格介於 [0..255]，直接以單一 packuswb 輸出。
            Sse2.PackUnsignedSaturate(outLo.AsInt16(), outHi.AsInt16()).StoreUnsafe(ref dPtr);
            return;
        }

        Vector128<ushort> pDstLo = Vector128.WidenLower(dst);
        Vector128<ushort> pDstHi = Vector128.WidenUpper(dst);

        Vector128<ushort> pBaseLo = ((pDstLo << 8) - pDstLo) + v128_128;
        Vector128<ushort> pDiffLo = vSrc128 - pDstLo;
        Vector128<ushort> pBaseHi = ((pDstHi << 8) - pDstHi) + v128_128;
        Vector128<ushort> pDiffHi = vSrc128 - pDstHi;

        uint pg4 = Lookup4GammaBytes(cov4, ref gammaLut);
        Vector128<byte> pCovB = Vector128.CreateScalar(cov4).AsByte();
        Vector128<byte> pSaB = Vector128.AndNot(Vector128.CreateScalar(pg4).AsByte(), Vector128.Equals(pCovB, vZero128));

        Vector128<ushort> pSaLo = Vector128.ShuffleNative(pSaB, shufLo128).AsUInt16();
        Vector128<ushort> pSaHi = Vector128.ShuffleNative(pSaB, shufHi128).AsUInt16();

        Vector128<ushort> pOutLo = pBaseLo + (pDiffLo * pSaLo);
        pOutLo = (pOutLo + (pOutLo >>> 8)) >>> 8;

        Vector128<ushort> pOutHi = pBaseHi + (pDiffHi * pSaHi);
        pOutHi = (pOutHi + (pOutHi >>> 8)) >>> 8;

        Vector128.Narrow(pOutLo, pOutHi).StoreUnsafe(ref dPtr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Broadcast128To512(Vector128<byte> v)
    {
        Vector256<byte> v256 = Vector256.Create(v, v);
        return Vector512.Create(v256, v256);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Lookup4GammaBytes(uint cov4, ref byte gammaLut)
    {
        uint a0 = Unsafe.Add(ref gammaLut, (byte)cov4);
        uint a1 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 8));
        uint a2 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 16));
        uint a3 = Unsafe.Add(ref gammaLut, (byte)(cov4 >> 24));
        return (a0 | (a1 << 8)) | ((a2 | (a3 << 8)) << 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Lookup8GammaBytes(ulong cov8, ref byte gammaLut)
    {
        return Lookup4GammaBytes((uint)cov8, ref gammaLut)
            | ((ulong)Lookup4GammaBytes((uint)(cov8 >> 32), ref gammaLut) << 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void BlitOpaqueScalarSpan(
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
