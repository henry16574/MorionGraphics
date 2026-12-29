using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 8-bit 跨平台 <see cref="Vector128{T}"/> 複合預測混合、InterIntra 與 OBMC 核心
/// （零 <c>ShuffleNative</c>，支援 <c>x86-64-v2</c>、<c>x86-64-v1</c> 純 SSE2 與可攜式回退，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1MotionComp
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void AvgByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, int rnd, int sh)
    {
        fixed (byte* pDst = dstArr)
        fixed (short* p1 = tmp1, p2 = tmp2)
        {
            Vector128<short> vRnd = Vector128.Create((short)rnd);
            for (int y = 0; y < h; y++)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                short* aRow = p1 + ((long)y * w);
                short* bRow = p2 + ((long)y * w);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = (Vector128.LoadUnsafe(ref aRow[x]) + Vector128.LoadUnsafe(ref bRow[x]) + vRnd) >> sh;
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < w; x++)
                    dRow[x] = (byte)Math.Clamp((aRow[x] + bRow[x] + rnd) >> sh, 0, 255);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> WeightedPairBlend8Vector128(
        Vector128<short> a, Vector128<short> b, Vector128<short> m, Vector128<short> m2,
        Vector128<int> vRnd, int sh)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> lo = Sse2.Add(Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(a, b), Sse2.UnpackLow(m, m2)), vRnd) >> sh;
            Vector128<int> hi = Sse2.Add(Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(a, b), Sse2.UnpackHigh(m, m2)), vRnd) >> sh;
            return Sse2.PackSignedSaturate(lo, hi);
        }
        Vector128<int> loP = (((Vector128.WidenLower(a) * Vector128.WidenLower(m)) + (Vector128.WidenLower(b) * Vector128.WidenLower(m2))) + vRnd) >> sh;
        Vector128<int> hiP = (((Vector128.WidenUpper(a) * Vector128.WidenUpper(m)) + (Vector128.WidenUpper(b) * Vector128.WidenUpper(m2))) + vRnd) >> sh;
        Vector128<int> mn = Vector128.Create((int)short.MinValue), mx = Vector128.Create((int)short.MaxValue);
        return Vector128.Narrow(Vector128.Max(mn, Vector128.Min(mx, loP)), Vector128.Max(mn, Vector128.Min(mx, hiP)));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void WAvgByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, int weight, int w2, int rnd, int sh)
    {
        fixed (byte* pDst = dstArr)
        fixed (short* p1 = tmp1, p2 = tmp2)
        {
            Vector128<short> vW1 = Vector128.Create((short)weight);
            Vector128<short> vW2 = Vector128.Create((short)w2);
            Vector128<int> vRnd = Vector128.Create(rnd);
            for (int y = 0; y < h; y++)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                short* aRow = p1 + ((long)y * w);
                short* bRow = p2 + ((long)y * w);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = WeightedPairBlend8Vector128(
                        Vector128.LoadUnsafe(ref aRow[x]), Vector128.LoadUnsafe(ref bRow[x]), vW1, vW2, vRnd, sh);
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < w; x++)
                    dRow[x] = (byte)Math.Clamp(((aRow[x] * weight) + (bRow[x] * w2) + rnd) >> sh, 0, 255);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void MaskBlendByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h, ReadOnlySpan<byte> mask, int rnd, int sh)
    {
        fixed (byte* pDst = dstArr, pMask = mask)
        fixed (short* p1 = tmp1, p2 = tmp2)
        {
            Vector128<short> v64 = Vector128.Create((short)64);
            Vector128<int> vRnd = Vector128.Create(rnd);
            for (int y = 0; y < h; y++)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                short* aRow = p1 + ((long)y * w);
                short* bRow = p2 + ((long)y * w);
                byte* mRow = pMask + ((long)y * w);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> m = LoadU8ToI16Vec128(mRow + x);
                    Vector128<short> s = WeightedPairBlend8Vector128(
                        Vector128.LoadUnsafe(ref aRow[x]), Vector128.LoadUnsafe(ref bRow[x]), m, v64 - m, vRnd, sh);
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < w; x++)
                {
                    int m = mRow[x];
                    dRow[x] = (byte)Math.Clamp(((aRow[x] * m) + (bRow[x] * (64 - m)) + rnd) >> sh, 0, 255);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void DiffWtdMaskByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        short[] tmp1, short[] tmp2, int w, int h,
        byte[] mask, int sign, int ssHor, int ssVer, int maskSh, int maskRnd, int rnd, int sh)
    {
        int mw = w >> ssHor;
        int mRowOff = 0;
        fixed (byte* pDst = dstArr, pMask = mask)
        fixed (short* p1 = tmp1, p2 = tmp2)
        {
            Vector128<short> v38 = Vector128.Create((short)38);
            Vector128<short> v64 = Vector128.Create((short)64);
            Vector128<short> vMaskRnd = Vector128.Create((short)maskRnd);
            Vector128<int> vRnd = Vector128.Create(rnd);
            Vector128<short> vZero = Vector128<short>.Zero;
            Vector128<int> vLow16 = Vector128.Create(0xFFFF);
            Vector128<short> vBiasH = Vector128.Create((short)(1 - sign));
            Vector128<short> vBiasV = Vector128.Create((short)(2 - sign));

            for (int y = 0, hRem = h; y < h; y++, hRem--)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                short* aRow = p1 + ((long)y * w);
                short* bRow = p2 + ((long)y * w);
                byte* mOut = pMask + mRowOff;

                if (ssHor == 0)
                {
                    int x = 0;
                    for (; x + 8 <= w; x += 8)
                    {
                        Vector128<short> a = Vector128.LoadUnsafe(ref aRow[x]);
                        Vector128<short> b = Vector128.LoadUnsafe(ref bRow[x]);
                        Vector128<short> d = a - b;
                        Vector128<short> absD = Ssse3.IsSupported ? Ssse3.Abs(d).AsInt16() : Vector128.Max(d, vZero - d);
                        Vector128<short> m = Vector128.Min(v64, v38 + ((absD + vMaskRnd) >> maskSh));
                        Vector128<short> s = WeightedPairBlend8Vector128(a, b, m, v64 - m, vRnd, sh);
                        Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                        Unsafe.WriteUnaligned(mOut + x, PackBytes8Vector128(m));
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
                    bool verAccum = (hRem & ssVer) != 0;
                    int x = 0;
                    for (; x + 8 <= w; x += 8)
                    {
                        Vector128<short> a = Vector128.LoadUnsafe(ref aRow[x]);
                        Vector128<short> b = Vector128.LoadUnsafe(ref bRow[x]);
                        Vector128<short> d = a - b;
                        Vector128<short> absD = Ssse3.IsSupported ? Ssse3.Abs(d).AsInt16() : Vector128.Max(d, vZero - d);
                        Vector128<short> m = Vector128.Min(v64, v38 + ((absD + vMaskRnd) >> maskSh));
                        Vector128<short> s = WeightedPairBlend8Vector128(a, b, m, v64 - m, vRnd, sh);
                        Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));

                        // Pairwise sum of 8 non-negative shorts -> 4 shorts (zero SSSE3 phaddw / zero ShuffleNative).
                        Vector128<int> pair = m.AsInt32();
                        Vector128<int> sum4I = (pair & vLow16) + Vector128.ShiftRightLogical(pair, 16);
                        Vector128<short> sum4 = Sse2.IsSupported
                            ? Sse2.PackSignedSaturate(sum4I, sum4I)
                            : Vector128.Narrow(sum4I, sum4I);
                        byte* mDst = mOut + (x >> 1);
                        if (verAccum)
                        {
                            Vector128<short> prev = LoadU8x4ToI16Vec128(mDst);
                            Vector128<short> res = (sum4 + prev + vBiasV) >> 2;
                            Unsafe.WriteUnaligned(mDst, (uint)PackBytes8Vector128(res));
                        }
                        else if (ssVer != 0)
                        {
                            Unsafe.WriteUnaligned(mDst, (uint)PackBytes8Vector128(sum4));
                        }
                        else
                        {
                            Vector128<short> res = (sum4 + vBiasH) >> 1;
                            Unsafe.WriteUnaligned(mDst, (uint)PackBytes8Vector128(res));
                        }
                    }
                    for (; x < w; x += 2)
                    {
                        int m = Math.Min(38 + ((Math.Abs(aRow[x] - bRow[x]) + maskRnd) >> maskSh), 64);
                        int n = Math.Min(38 + ((Math.Abs(aRow[x + 1] - bRow[x + 1]) + maskRnd) >> maskSh), 64);
                        dRow[x] = (byte)Math.Clamp(((aRow[x] * m) + (bRow[x] * (64 - m)) + rnd) >> sh, 0, 255);
                        dRow[x + 1] = (byte)Math.Clamp(((aRow[x + 1] * n) + (bRow[x + 1] * (64 - n)) + rnd) >> sh, 0, 255);
                        int mx = x >> 1;
                        if (verAccum) mOut[mx] = (byte)((m + n + mOut[mx] + 2 - sign) >> 2);
                        else if (ssVer != 0) mOut[mx] = (byte)(m + n);
                        else mOut[mx] = (byte)((m + n + 1 - sign) >> 1);
                    }
                }
                if (ssVer == 0 || (hRem & 1) != 0)
                    mRowOff += mw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void InterIntraBlendByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        byte[] intraTmp, int tStride, int w, int h, ReadOnlySpan<byte> mask)
    {
        fixed (byte* pDst = dstArr, pTmp = intraTmp, pMask = mask)
        {
            Vector128<short> v64 = Vector128.Create((short)64);
            Vector128<short> v32 = Vector128.Create((short)32);
            for (int y = 0; y < h; y++)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                byte* tRow = pTmp + ((long)y * tStride);
                byte* mRow = pMask + ((long)y * w);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> a = LoadU8ToI16Vec128(dRow + x);
                    Vector128<short> b = LoadU8ToI16Vec128(tRow + x);
                    Vector128<short> m = LoadU8ToI16Vec128(mRow + x);
                    Vector128<short> s = ((a * (v64 - m)) + (b * m) + v32) >> 6;
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < w; x++)
                {
                    int m = mRow[x];
                    dRow[x] = (byte)(((dRow[x] * (64 - m)) + (tRow[x] * m) + 32) >> 6);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ObmcBlendHByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        byte[] lap, int lStride, int w, int h, int blendH)
    {
        ReadOnlySpan<byte> obmc = Av1Tables.ObmcMasks;
        fixed (byte* pDst = dstArr, pLap = lap)
        {
            Vector128<short> v32 = Vector128.Create((short)32);
            for (int y = 0; y < blendH; y++)
            {
                int m = obmc[h + y];
                Vector128<short> vM = Vector128.Create((short)m);
                Vector128<short> vInv = Vector128.Create((short)(64 - m));
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                byte* lRow = pLap + ((long)y * lStride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> a = LoadU8ToI16Vec128(dRow + x);
                    Vector128<short> b = LoadU8ToI16Vec128(lRow + x);
                    Vector128<short> s = ((a * vInv) + (b * vM) + v32) >> 6;
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < w; x++)
                    dRow[x] = (byte)(((dRow[x] * (64 - m)) + (lRow[x] * m) + 32) >> 6);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ObmcBlendVByteVector128(
        byte[] dstArr, int origin, int stride, int dstX, int dstY,
        byte[] lap, int lStride, int w, int h, int blendW)
    {
        ReadOnlySpan<byte> obmc = Av1Tables.ObmcMasks;
        fixed (byte* pDst = dstArr, pLap = lap, pObmc = obmc)
        {
            Vector128<short> v64 = Vector128.Create((short)64);
            Vector128<short> v32 = Vector128.Create((short)32);
            for (int y = 0; y < h; y++)
            {
                byte* dRow = pDst + origin + ((long)(dstY + y) * stride) + dstX;
                byte* lRow = pLap + ((long)y * lStride);
                int x = 0;
                for (; x + 8 <= blendW; x += 8)
                {
                    Vector128<short> a = LoadU8ToI16Vec128(dRow + x);
                    Vector128<short> b = LoadU8ToI16Vec128(lRow + x);
                    Vector128<short> m = LoadU8ToI16Vec128(pObmc + w + x);
                    Vector128<short> s = ((a * (v64 - m)) + (b * m) + v32) >> 6;
                    Unsafe.WriteUnaligned(dRow + x, PackBytes8Vector128(s));
                }
                for (; x < blendW; x++)
                {
                    int m = pObmc[w + x];
                    dRow[x] = (byte)(((dRow[x] * (64 - m)) + (lRow[x] * m) + 32) >> 6);
                }
            }
        }
    }
}
