// Ported from dav1d 1.4.1 src/mc_tmpl.c & src/wedge.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC; see THIRD-PARTY-NOTICES.txt).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 複合預測混合（Avg / WAvg / DiffWtd / Wedge）、InterIntra 遮罩與 OBMC 重疊區塊混合
/// （移植自 <c>dav1d 1.4.1 src/mc_tmpl.c</c> 與 <c>src/wedge.c</c>）。
/// </summary>
internal static partial class Av1MotionComp
{
    public static void Avg<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, int bitDepth)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int sh = interBits + 1;
        int rnd = (1 << interBits) + (prepBias * 2);
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr))
                fixed (short* p1 = tmp1, p2 = tmp2)
                {
                    Vector256<short> vRnd = Vector256.Create((short)rnd);
                    for (int y = 0; y < h; y++)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        short* aRow = p1 + (y * w);
                        short* bRow = p2 + (y * w);
                        int x = 0;
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx.LoadVector256(aRow + x), Avx.LoadVector256(bRow + x)), vRnd), 5);
                            Sse2.Store(dRow + x, PackBytes16(s));
                        }
                        for (; x + 8 <= w; x += 8)
                        {
                            Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.LoadVector128(aRow + x), Sse2.LoadVector128(bRow + x)), vRnd.GetLower()), 5);
                            Unsafe.WriteUnaligned(dRow + x, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
                        }
                        for (; x < w; x++)
                            dRow[x] = (byte)Math.Clamp((aRow[x] + bRow[x] + rnd) >> sh, 0, 255);
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Vector128.IsHardwareAccelerated)
        {
            AvgByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, tmp1, tmp2, w, h, rnd, sh);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int tRow = y * w;
            for (int x = 0; x < w; x++)
                WritePixel(arr, row + x, Math.Clamp((tmp1[tRow + x] + tmp2[tRow + x] + rnd) >> sh, 0, maxSample));
        }
    }

    public static void WAvg<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, int weight, int bitDepth)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int sh = interBits + 4;
        int rnd = (8 << interBits) + (prepBias * 16);
        int w2 = 16 - weight;
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr))
                fixed (short* p1 = tmp1, p2 = tmp2)
                {
                    Vector256<short> vW = Vector256.Create((weight & 0xFFFF) | (w2 << 16)).AsInt16();
                    Vector256<int> vRnd = Vector256.Create(rnd);
                    for (int y = 0; y < h; y++)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        short* aRow = p1 + (y * w);
                        short* bRow = p2 + (y * w);
                        int x = 0;
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<short> a = Avx.LoadVector256(aRow + x);
                            Vector256<short> b = Avx.LoadVector256(bRow + x);
                            Vector256<int> lo = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), vW), vRnd), 8);
                            Vector256<int> hi = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), vW), vRnd), 8);
                            Sse2.Store(dRow + x, PackBytes16(Avx2.PackSignedSaturate(lo, hi)));
                        }
                        for (; x + 8 <= w; x += 8)
                        {
                            Vector128<short> a = Sse2.LoadVector128(aRow + x);
                            Vector128<short> b = Sse2.LoadVector128(bRow + x);
                            Vector128<int> lo = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(a, b), vW.GetLower()), vRnd.GetLower()), 8);
                            Vector128<int> hi = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(a, b), vW.GetLower()), vRnd.GetLower()), 8);
                            Vector128<short> s16 = Sse2.PackSignedSaturate(lo, hi);
                            Unsafe.WriteUnaligned(dRow + x, Sse2.PackUnsignedSaturate(s16, s16).AsUInt64().ToScalar());
                        }
                        for (; x < w; x++)
                            dRow[x] = (byte)Math.Clamp(((aRow[x] * weight) + (bRow[x] * w2) + rnd) >> sh, 0, 255);
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Vector128.IsHardwareAccelerated)
        {
            WAvgByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, tmp1, tmp2, w, h, weight, w2, rnd, sh);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int tRow = y * w;
            for (int x = 0; x < w; x++)
                WritePixel(arr, row + x, Math.Clamp(((tmp1[tRow + x] * weight) + (tmp2[tRow + x] * w2) + rnd) >> sh, 0, maxSample));
        }
    }

    public static void MaskBlend<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, ReadOnlySpan<byte> mask, int bitDepth)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int sh = interBits + 6;
        int rnd = (32 << interBits) + (prepBias * 64);
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr), pMask = mask)
                fixed (short* p1 = tmp1, p2 = tmp2)
                {
                    Vector256<short> v64 = Vector256.Create((short)64);
                    Vector256<int> vRnd = Vector256.Create(rnd);
                    for (int y = 0; y < h; y++)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        short* aRow = p1 + (y * w);
                        short* bRow = p2 + (y * w);
                        byte* mRow = pMask + (y * w);
                        int x = 0;
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<short> a = Avx.LoadVector256(aRow + x);
                            Vector256<short> b = Avx.LoadVector256(bRow + x);
                            Vector256<short> m = Avx2.ConvertToVector256Int16(mRow + x);
                            Vector256<short> m2 = Avx2.Subtract(v64, m);
                            Vector256<int> lo = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), Avx2.UnpackLow(m, m2)), vRnd), 10);
                            Vector256<int> hi = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), Avx2.UnpackHigh(m, m2)), vRnd), 10);
                            Sse2.Store(dRow + x, PackBytes16(Avx2.PackSignedSaturate(lo, hi)));
                        }
                        for (; x < w; x++)
                        {
                            int m = mRow[x];
                            dRow[x] = (byte)Math.Clamp(((aRow[x] * m) + (bRow[x] * (64 - m)) + rnd) >> sh, 0, 255);
                        }
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Vector128.IsHardwareAccelerated)
        {
            MaskBlendByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, tmp1, tmp2, w, h, mask, rnd, sh);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int tRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int m = mask[tRow + x];
                WritePixel(arr, row + x, Math.Clamp(((tmp1[tRow + x] * m) + (tmp2[tRow + x] * (64 - m)) + rnd) >> sh, 0, maxSample));
            }
        }
    }

    public static void DiffWtdMask<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h,
        byte[] mask, int sign, int ssHor, int ssVer, int bitDepth)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int sh = interBits + 6;
        int rnd = (32 << interBits) + (prepBias * 64);
        int maskSh = bitDepth + interBits - 4;
        int maskRnd = 1 << (maskSh - 5);
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;
        int mRowOff = 0;
        int mw = w >> ssHor;

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr), pMask = mask)
                fixed (short* p1 = tmp1, p2 = tmp2)
                {
                    Vector256<short> v38 = Vector256.Create((short)38);
                    Vector256<short> v64 = Vector256.Create((short)64);
                    Vector256<short> vMaskRnd = Vector256.Create((short)maskRnd);
                    Vector256<int> vRnd = Vector256.Create(rnd);

                    for (int y = 0, hRem = h; y < h; y++, hRem--)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        short* aRow = p1 + (y * w);
                        short* bRow = p2 + (y * w);
                        byte* mOut = pMask + mRowOff;

                        if (ssHor == 0)
                        {
                            int x = 0;
                            for (; x + 16 <= w; x += 16)
                            {
                                Vector256<short> a = Avx.LoadVector256(aRow + x);
                                Vector256<short> b = Avx.LoadVector256(bRow + x);
                                Vector256<short> diff = Avx2.Abs(Avx2.Subtract(a, b)).AsInt16();
                                Vector256<short> m = Avx2.Min(v64, Avx2.Add(v38, Avx2.ShiftRightArithmetic(Avx2.Add(diff, vMaskRnd), 8)));
                                Vector256<short> m2 = Avx2.Subtract(v64, m);
                                Vector256<int> lo = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), Avx2.UnpackLow(m, m2)), vRnd), 10);
                                Vector256<int> hi = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), Avx2.UnpackHigh(m, m2)), vRnd), 10);
                                Sse2.Store(dRow + x, PackBytes16(Avx2.PackSignedSaturate(lo, hi)));
                                Sse2.Store(mOut + x, PackBytes16(m));
                            }
                            for (; x < w; x++)
                            {
                                int m = Math.Min(38 + ((Math.Abs(aRow[x] - bRow[x]) + maskRnd) >> maskSh), 64);
                                dRow[x] = (byte)Math.Clamp(((aRow[x] * m) + (bRow[x] * (64 - m)) + rnd) >> sh, 0, 255);
                                mOut[x] = (byte)m;
                            }
                        }
                        else
                        {
                            int x = 0;
                            Vector256<short> vBiasH = Vector256.Create((short)(1 - sign));
                            Vector256<short> vBiasV = Vector256.Create((short)(2 - sign));
                            bool verAccum = (hRem & ssVer) != 0;
                            for (; x + 16 <= w; x += 16)
                            {
                                Vector256<short> a = Avx.LoadVector256(aRow + x);
                                Vector256<short> b = Avx.LoadVector256(bRow + x);
                                Vector256<short> diff = Avx2.Abs(Avx2.Subtract(a, b)).AsInt16();
                                Vector256<short> m = Avx2.Min(v64, Avx2.Add(v38, Avx2.ShiftRightArithmetic(Avx2.Add(diff, vMaskRnd), 8)));
                                Vector256<short> m2 = Avx2.Subtract(v64, m);
                                Vector256<int> lo = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), Avx2.UnpackLow(m, m2)), vRnd), 10);
                                Vector256<int> hi = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), Avx2.UnpackHigh(m, m2)), vRnd), 10);
                                Sse2.Store(dRow + x, PackBytes16(Avx2.PackSignedSaturate(lo, hi)));

                                // Pairwise sum adjacent 16 shorts -> 8 shorts in-order: [m0+m1, m2+m3, ..., m14+m15]
                                Vector256<short> pair256 = Avx2.HorizontalAdd(m, m);
                                Vector128<short> sum8 = Avx2.Permute4x64(pair256.AsInt64(), 0xD8).AsInt16().GetLower();
                                byte* mDst = mOut + (x >> 1);
                                if (verAccum)
                                {
                                    Vector128<short> prev = Sse41.ConvertToVector128Int16(mDst);
                                    Vector128<short> res = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(sum8, prev), vBiasV.GetLower()), 2);
                                    Unsafe.WriteUnaligned(mDst, Sse2.PackUnsignedSaturate(res, res).AsUInt64().ToScalar());
                                }
                                else if (ssVer != 0)
                                {
                                    Unsafe.WriteUnaligned(mDst, Sse2.PackUnsignedSaturate(sum8, sum8).AsUInt64().ToScalar());
                                }
                                else
                                {
                                    Vector128<short> res = Sse2.ShiftRightArithmetic(Sse2.Add(sum8, vBiasH.GetLower()), 1);
                                    Unsafe.WriteUnaligned(mDst, Sse2.PackUnsignedSaturate(res, res).AsUInt64().ToScalar());
                                }
                            }
                            for (; x < w; x += 2)
                            {
                                int m = Math.Min(38 + ((Math.Abs(aRow[x] - bRow[x]) + maskRnd) >> maskSh), 64);
                                int n = Math.Min(38 + ((Math.Abs(aRow[x + 1] - bRow[x + 1]) + maskRnd) >> maskSh), 64);
                                dRow[x] = (byte)Math.Clamp(((aRow[x] * m) + (bRow[x] * (64 - m)) + rnd) >> sh, 0, 255);
                                dRow[x + 1] = (byte)Math.Clamp(((aRow[x + 1] * n) + (bRow[x + 1] * (64 - n)) + rnd) >> sh, 0, 255);
                                int mx = x >> 1;
                                if ((hRem & ssVer) != 0)
                                    mOut[mx] = (byte)((m + n + mOut[mx] + 2 - sign) >> 2);
                                else if (ssVer != 0)
                                    mOut[mx] = (byte)(m + n);
                                else
                                    mOut[mx] = (byte)((m + n + 1 - sign) >> 1);
                            }
                        }
                        if (ssVer == 0 || (hRem & 1) != 0)
                            mRowOff += mw;
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Vector128.IsHardwareAccelerated)
        {
            DiffWtdMaskByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, tmp1, tmp2, w, h, mask, sign, ssHor, ssVer, maskSh, maskRnd, rnd, sh);
            return;
        }

        for (int y = 0, hRem = h; y < h; y++, hRem--)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int tRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int m = Math.Min(38 + ((Math.Abs(tmp1[tRow + x] - tmp2[tRow + x]) + maskRnd) >> maskSh), 64);
                WritePixel(arr, row + x, Math.Clamp(((tmp1[tRow + x] * m) + (tmp2[tRow + x] * (64 - m)) + rnd) >> sh, 0, maxSample));
                if (ssHor != 0)
                {
                    x++;
                    int n = Math.Min(38 + ((Math.Abs(tmp1[tRow + x] - tmp2[tRow + x]) + maskRnd) >> maskSh), 64);
                    WritePixel(arr, row + x, Math.Clamp(((tmp1[tRow + x] * n) + (tmp2[tRow + x] * (64 - n)) + rnd) >> sh, 0, maxSample));
                    int mx = x >> 1;
                    if ((hRem & ssVer) != 0)
                        mask[mRowOff + mx] = (byte)((m + n + mask[mRowOff + mx] + 2 - sign) >> 2);
                    else if (ssVer != 0)
                        mask[mRowOff + mx] = (byte)(m + n);
                    else
                        mask[mRowOff + mx] = (byte)((m + n + 1 - sign) >> 1);
                }
                else
                {
                    mask[mRowOff + x] = (byte)m;
                }
            }
            if (ssVer == 0 || (hRem & 1) != 0)
                mRowOff += mw;
        }
    }

    public static void InterIntraBlend<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        TPixel[] intraTmp, int w, int h, ReadOnlySpan<byte> mask, int tmpStride = -1)
        where TPixel : unmanaged
    {
        int tStride = tmpStride < 0 ? w : tmpStride;
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;
        if (typeof(TPixel) == typeof(byte) && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr),
                             pTmp = Unsafe.As<TPixel[], byte[]>(ref intraTmp),
                             pMask = mask)
                {
                    Vector256<short> v64 = Vector256.Create((short)64);
                    Vector256<short> v32 = Vector256.Create((short)32);
                    for (int y = 0; y < h; y++)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        byte* tRow = pTmp + (y * tStride);
                        byte* mRow = pMask + (y * w);
                        int x = 0;
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<short> a = Avx2.ConvertToVector256Int16(dRow + x);
                            Vector256<short> b = Avx2.ConvertToVector256Int16(tRow + x);
                            Vector256<short> m = Avx2.ConvertToVector256Int16(mRow + x);
                            Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, Avx2.Subtract(v64, m)), Avx2.MultiplyLow(b, m)), v32), 6);
                            Sse2.Store(dRow + x, PackBytes16(s));
                        }
                        for (; x < w; x++)
                        {
                            int m = mRow[x];
                            dRow[x] = (byte)(((dRow[x] * (64 - m)) + (tRow[x] * m) + 32) >> 6);
                        }
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && Vector128.IsHardwareAccelerated)
        {
            InterIntraBlendByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, Unsafe.As<TPixel[], byte[]>(ref intraTmp), tStride, w, h, mask);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int tRow = y * tStride;
            int mRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int a = ReadPixel(arr, row + x);
                int b = ReadPixel(intraTmp, tRow + x);
                int m = mask[mRow + x];
                WritePixel(arr, row + x, ((a * (64 - m)) + (b * m) + 32) >> 6);
            }
        }
    }

    public static void ObmcBlendH<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        TPixel[] lap, int w, int h, int lapStride = -1)
        where TPixel : unmanaged
    {
        ReadOnlySpan<byte> obmc = Av1Tables.ObmcMasks;
        int blendH = (h * 3) >> 2;
        int lStride = lapStride < 0 ? w : lapStride;
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;
        if (typeof(TPixel) == typeof(byte) && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr),
                             pLap = Unsafe.As<TPixel[], byte[]>(ref lap))
                {
                    Vector256<short> v32 = Vector256.Create((short)32);
                    for (int y = 0; y < blendH; y++)
                    {
                        int m = obmc[h + y];
                        Vector256<short> vM = Vector256.Create((short)m);
                        Vector256<short> vInv = Vector256.Create((short)(64 - m));
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        byte* lRow = pLap + (y * lStride);
                        int x = 0;
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<short> a = Avx2.ConvertToVector256Int16(dRow + x);
                            Vector256<short> b = Avx2.ConvertToVector256Int16(lRow + x);
                            Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, vInv), Avx2.MultiplyLow(b, vM)), v32), 6);
                            Sse2.Store(dRow + x, PackBytes16(s));
                        }
                        for (; x < w; x++)
                            dRow[x] = (byte)(((dRow[x] * (64 - m)) + (lRow[x] * m) + 32) >> 6);
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && Vector128.IsHardwareAccelerated)
        {
            ObmcBlendHByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, Unsafe.As<TPixel[], byte[]>(ref lap), lStride, w, h, blendH);
            return;
        }

        for (int y = 0; y < blendH; y++)
        {
            int m = obmc[h + y];
            int row = origin + ((dstY + y) * stride) + dstX;
            int lRow = y * lStride;
            for (int x = 0; x < w; x++)
            {
                int a = ReadPixel(arr, row + x);
                int b = ReadPixel(lap, lRow + x);
                WritePixel(arr, row + x, ((a * (64 - m)) + (b * m) + 32) >> 6);
            }
        }
    }

    public static void ObmcBlendV<TPixel>(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY,
        TPixel[] lap, int w, int h, int lapStride = -1)
        where TPixel : unmanaged
    {
        ReadOnlySpan<byte> obmc = Av1Tables.ObmcMasks;
        int blendW = (w * 3) >> 2;
        int lStride = lapStride < 0 ? w : lapStride;
        TPixel[] arr = dst.RawArray;
        int stride = dst.Stride;
        int origin = dst.OriginOffset;
        if (typeof(TPixel) == typeof(byte) && Avx2.IsSupported)
        {
            unsafe
            {
                fixed (byte* pDst = Unsafe.As<TPixel[], byte[]>(ref arr),
                             pLap = Unsafe.As<TPixel[], byte[]>(ref lap),
                             pObmc = obmc)
                {
                    Vector256<short> v64 = Vector256.Create((short)64);
                    Vector256<short> v32 = Vector256.Create((short)32);
                    for (int y = 0; y < h; y++)
                    {
                        byte* dRow = pDst + origin + ((dstY + y) * stride) + dstX;
                        byte* lRow = pLap + (y * lStride);
                        int x = 0;
                        for (; x + 16 <= blendW; x += 16)
                        {
                            Vector256<short> a = Avx2.ConvertToVector256Int16(dRow + x);
                            Vector256<short> b = Avx2.ConvertToVector256Int16(lRow + x);
                            Vector256<short> m = Avx2.ConvertToVector256Int16(pObmc + w + x);
                            Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, Avx2.Subtract(v64, m)), Avx2.MultiplyLow(b, m)), v32), 6);
                            Sse2.Store(dRow + x, PackBytes16(s));
                        }
                        for (; x < blendW; x++)
                        {
                            int m = pObmc[w + x];
                            dRow[x] = (byte)(((dRow[x] * (64 - m)) + (lRow[x] * m) + 32) >> 6);
                        }
                    }
                }
            }
            return;
        }
        if (typeof(TPixel) == typeof(byte) && Vector128.IsHardwareAccelerated)
        {
            ObmcBlendVByteVector128(Unsafe.As<TPixel[], byte[]>(ref arr), origin, stride, dstX, dstY, Unsafe.As<TPixel[], byte[]>(ref lap), lStride, w, h, blendW);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int row = origin + ((dstY + y) * stride) + dstX;
            int lRow = y * lStride;
            for (int x = 0; x < blendW; x++)
            {
                int m = obmc[w + x];
                int a = ReadPixel(arr, row + x);
                int b = ReadPixel(lap, lRow + x);
                WritePixel(arr, row + x, ((a * (64 - m)) + (b * m) + 32) >> 6);
            }
        }
    }
}

/// <summary>AV1 Wedge 與 InterIntra 預測權重遮罩快取（延遲初始化，移植自 <c>dav1d 1.4.1 src/wedge.c</c>）。</summary>
internal static class Av1WedgeMasks
{
    private static readonly Lazy<MaskSet> Instance = new(BuildAll);

    private static int GetWedgeBlockIndex(Av1BlockSize bs) => bs switch
    {
        Av1BlockSize.Block32x32 => 0,
        Av1BlockSize.Block32x16 => 1,
        Av1BlockSize.Block32x8 => 2,
        Av1BlockSize.Block16x32 => 3,
        Av1BlockSize.Block16x16 => 4,
        Av1BlockSize.Block16x8 => 5,
        Av1BlockSize.Block8x32 => 6,
        Av1BlockSize.Block8x16 => 7,
        Av1BlockSize.Block8x8 => 8,
        _ => -1
    };

    public static ReadOnlySpan<byte> GetWedgeMask(int layoutIdx, Av1BlockSize bs, int sign, int wedgeIdx)
    {
        int bsIdx = GetWedgeBlockIndex(bs);
        if ((uint)bsIdx >= 9 || (uint)wedgeIdx >= 16) return [];
        MaskSet set = Instance.Value;
        return layoutIdx switch
        {
            0 => set.Wedge444[bsIdx, wedgeIdx],
            1 => set.Wedge422[bsIdx, sign & 1, wedgeIdx],
            _ => set.Wedge420[bsIdx, sign & 1, wedgeIdx]
        };
    }

    public static ReadOnlySpan<byte> GetInterIntraMask(int layoutIdx, Av1BlockSize bs, int iiMode, bool isWedge, int wedgeIdx)
    {
        if (isWedge)
            return GetWedgeMask(layoutIdx, bs, 0, wedgeIdx);
        int bsIdx = GetWedgeBlockIndex(bs);
        if ((uint)bsIdx >= 9) return [];
        MaskSet set = Instance.Value;
        if (iiMode == 0)
            return set.IiDc;
        return set.IiNonDc[layoutIdx, bsIdx, iiMode - 1] ?? [];
    }

    private sealed class MaskSet
    {
        public readonly byte[,][] Wedge444 = new byte[9, 16][];
        public readonly byte[,,][] Wedge422 = new byte[9, 2, 16][];
        public readonly byte[,,][] Wedge420 = new byte[9, 2, 16][];
        public readonly byte[] IiDc = new byte[32 * 32];
        public readonly byte[,,][] IiNonDc = new byte[3, 9, 3][];
    }

    private static MaskSet BuildAll()
    {
        var set = new MaskSet();
        Array.Fill(set.IiDc, (byte)32);

        byte[][] master = new byte[6][];
        for (int i = 0; i < 6; i++) master[i] = new byte[64 * 64];

        ReadOnlySpan<byte> border = Av1Tables.WedgeMasterBorder;
        ReadOnlySpan<byte> bOdd = border.Slice(0, 8);
        ReadOnlySpan<byte> bEven = border.Slice(8, 8);
        ReadOnlySpan<byte> bVert = border.Slice(16, 8);

        for (int y = 0; y < 64; y++)
            InsertBorder(master[1].AsSpan(y * 64, 64), bVert, 32);
        for (int y = 0, ctr = 48; y < 64; y += 2, ctr--)
        {
            InsertBorder(master[3].AsSpan(y * 64, 64), bEven, ctr);
            InsertBorder(master[3].AsSpan((y + 1) * 64, 64), bOdd, ctr - 1);
        }
        Transpose(master[2], master[3]); // Oblique27
        Transpose(master[0], master[1]); // Horizontal
        HFlip(master[4], master[3]);     // Oblique117
        HFlip(master[5], master[2]);     // Oblique153

        ReadOnlySpan<byte> hgtw = Av1Tables.WedgeCodebookHgtw;
        ReadOnlySpan<byte> hltw = Av1Tables.WedgeCodebookHltw;
        ReadOnlySpan<byte> heqw = Av1Tables.WedgeCodebookHeqw;

        FillBlock(set, 0, 32, 32, master, heqw, 0x7BFBu);
        FillBlock(set, 1, 32, 16, master, hltw, 0x7BEBu);
        FillBlock(set, 2, 32, 8, master, hltw, 0x6BEBu);
        FillBlock(set, 3, 16, 32, master, hgtw, 0x7BEBu);
        FillBlock(set, 4, 16, 16, master, heqw, 0x7BFBu);
        FillBlock(set, 5, 16, 8, master, hltw, 0x7BEBu);
        FillBlock(set, 6, 8, 32, master, hgtw, 0x7AEBu);
        FillBlock(set, 7, 8, 16, master, hgtw, 0x7BEBu);
        FillBlock(set, 8, 8, 8, master, heqw, 0x7BFBu);

        BuildIiPair(set, 0, 32, 32, 16, 32, 16, 16);
        BuildIiPair(set, 1, 32, 16, 16, 16, 16, 8);
        BuildIiPair(set, 3, 16, 32, 8, 32, 8, 16);
        BuildIiPair(set, 4, 16, 16, 8, 16, 8, 8);
        BuildIiPair(set, 5, 16, 8, 8, 8, 8, 4);
        BuildIiPair(set, 7, 8, 16, 4, 16, 4, 8);
        BuildIiPair(set, 8, 8, 8, 4, 8, 4, 4);
        return set;
    }

    private static void BuildIiPair(MaskSet set, int bsIdx, int w444, int h444, int w422, int h422, int w420, int h420)
    {
        BuildIi(set, 0, bsIdx, w444, h444);
        BuildIi(set, 1, bsIdx, w422, h422);
        BuildIi(set, 2, bsIdx, w420, h420);
    }

    private static void BuildIi(MaskSet set, int layoutIdx, int bsIdx, int w, int h)
    {
        int step = 32 / Math.Max(w, h);
        // For BS_32x16 / BS_16x8, dav1d reuses the square mask stride of max(w, h) = w,
        // reading w*h entries (so row step is still w, identical to exact w*h generation).
        ReadOnlySpan<byte> wt = Av1Tables.InterIntraWeights1D;
        var mv = new byte[w * h];
        var mh = new byte[w * h];
        var ms = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int off = y * w;
            byte vy = wt[Math.Min(31, y * step)];
            for (int x = 0; x < w; x++)
            {
                mv[off + x] = vy;
                mh[off + x] = wt[Math.Min(31, x * step)];
                ms[off + x] = wt[Math.Min(31, Math.Min(x, y) * step)];
            }
        }
        set.IiNonDc[layoutIdx, bsIdx, 0] = mv; // II_V_PRED
        set.IiNonDc[layoutIdx, bsIdx, 1] = mh; // II_H_PRED
        set.IiNonDc[layoutIdx, bsIdx, 2] = ms; // II_SMOOTH_PRED
    }

    private static void FillBlock(MaskSet set, int bsIdx, int w, int h, byte[][] master, ReadOnlySpan<byte> cb, uint signs)
    {
        for (int n = 0; n < 16; n++)
        {
            int dir = cb[(n * 3) + 0];
            int xOff = 32 - ((w * cb[(n * 3) + 1]) >> 3);
            int yOff = 32 - ((h * cb[(n * 3) + 2]) >> 3);
            int sign = (int)(signs & 1u);
            signs >>= 1;

            var m444 = new byte[w * h];
            Copy2D(m444, master[dir], sign, w, h, xOff, yOff);
            set.Wedge444[bsIdx, n] = m444;

            set.Wedge422[bsIdx, sign, n] = InitChroma(m444, 0, w, h, ssVer: 0);
            set.Wedge422[bsIdx, 1 - sign, n] = InitChroma(m444, 1, w, h, ssVer: 0);
            set.Wedge420[bsIdx, sign, n] = InitChroma(m444, 0, w, h, ssVer: 1);
            set.Wedge420[bsIdx, 1 - sign, n] = InitChroma(m444, 1, w, h, ssVer: 1);
        }
    }

    private static byte[] InitChroma(byte[] luma, int sign, int w, int h, int ssVer)
    {
        int cw = w >> 1;
        int ch = h >> ssVer;
        var dst = new byte[cw * ch];
        for (int y = 0; y < h; y += 1 + ssVer)
        {
            int lRow = y * w;
            int dRow = (y >> ssVer) * cw;
            for (int x = 0; x < w; x += 2)
            {
                int sum = luma[lRow + x] + luma[lRow + x + 1] + 1;
                if (ssVer != 0)
                    sum += luma[lRow + w + x] + luma[lRow + w + x + 1] + 1;
                dst[dRow + (x >> 1)] = (byte)((sum - sign) >> (1 + ssVer));
            }
        }
        return dst;
    }

    private static void InsertBorder(Span<byte> dst, ReadOnlySpan<byte> src, int ctr)
    {
        if (ctr > 4) dst.Slice(0, ctr - 4).Clear();
        int dstOff = Math.Max(ctr, 4) - 4;
        int srcOff = Math.Max(4 - ctr, 0);
        int count = Math.Min(64 - ctr, 8);
        if (count > 0 && srcOff < src.Length)
            src.Slice(srcOff, Math.Min(count, src.Length - srcOff)).CopyTo(dst.Slice(dstOff));
        if (ctr < 60) dst.Slice(ctr + 4, 60 - ctr).Fill(64);
    }

    private static void Transpose(byte[] dst, byte[] src)
    {
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                dst[(x * 64) + y] = src[(y * 64) + x];
    }

    private static void HFlip(byte[] dst, byte[] src)
    {
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                dst[(y * 64) + 63 - x] = src[(y * 64) + x];
    }

    private static void Copy2D(byte[] dst, byte[] src, int sign, int w, int h, int xOff, int yOff)
    {
        for (int y = 0; y < h; y++)
        {
            int sRow = ((yOff + y) * 64) + xOff;
            int dRow = y * w;
            if (sign != 0)
            {
                for (int x = 0; x < w; x++)
                    dst[dRow + x] = (byte)(64 - src[sRow + x]);
            }
            else
            {
                src.AsSpan(sRow, w).CopyTo(dst.AsSpan(dRow, w));
            }
        }
    }
}
