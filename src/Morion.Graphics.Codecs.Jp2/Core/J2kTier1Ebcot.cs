using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>ISO/IEC 15444-1 子帶種類。</summary>
internal enum J2kSubbandType : byte
{
    LL = 0,
    HL = 1,
    LH = 2,
    HH = 3
}

/// <summary>
/// ISO/IEC 15444-1 Annex D EBCOT Tier-1 位元平面編解碼器（Significance Propagation / Magnitude Refinement / Cleanup 三通編碼）。
/// </summary>
internal static class J2kTier1Ebcot
{
    private const ushort FlagSig = 1 << 0;
    private const ushort FlagVisit = 1 << 1;
    private const ushort FlagRefine = 1 << 2;
    private const ushort FlagSign = 1 << 3;

    // 預計算 Zero Coding 上下文 LUT（Table D.1）
    private static readonly byte[] ZcLutLlLh = BuildZcLutLlLh();
    private static readonly byte[] ZcLutHl = BuildZcLutHl();
    private static readonly byte[] ZcLutHh = BuildZcLutHh();

    /// <summary>計算單一 codeblock 內所有係數絕對值的最高有效位元位置（空區塊回傳 -1）。</summary>
    public static int FindMaxBitPlane(ReadOnlySpan<int> coeffs, int cbW, int cbH, int stride)
    {
        int orAll = 0;
        for (int y = 0; y < cbH; y++)
        {
            int row = y * stride;
            for (int x = 0; x < cbW; x++)
            {
                int v = coeffs[row + x];
                orAll |= v < 0 ? -v : v;
            }
        }
        return orAll == 0 ? -1 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)orAll);
    }

    /// <summary>將單一 codeblock 編碼為 MQ 位元流，並回傳編碼 pass 總數與實際使用的位元平面數。</summary>
    public static byte[] EncodeCodeBlock(
        ReadOnlySpan<int> coeffs,
        int cbW,
        int cbH,
        int stride,
        J2kSubbandType subband,
        int maxBitPlane,
        out int numPasses,
        out int usedBitPlanes)
    {
        numPasses = 0;
        usedBitPlanes = 0;
        if (cbW <= 0 || cbH <= 0 || maxBitPlane < 0)
            return [];

        int padW = cbW + 2;
        int padLen = padW * (cbH + 2);
        ushort[] state = new ushort[padLen];
        int[] mag = new int[cbW * cbH];

        for (int y = 0; y < cbH; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * cbW;
            int stRow = ((y + 1) * padW) + 1;
            for (int x = 0; x < cbW; x++)
            {
                int v = coeffs[srcRow + x];
                if (v < 0)
                {
                    mag[dstRow + x] = -v;
                    state[stRow + x] = FlagSign;
                }
                else
                {
                    mag[dstRow + x] = v;
                }
            }
        }

        byte[] zcLut = GetZcLut(subband);
        var mq = new J2kMqEncoder(Math.Max(64, cbW * cbH));
        usedBitPlanes = maxBitPlane + 1;

        for (int bp = maxBitPlane; bp >= 0; bp--)
        {
            int mask = 1 << bp;
            bool isTop = bp == maxBitPlane;

            if (!isTop)
            {
                // 1. Significance Propagation Pass (SPP)
                for (int y0 = 0; y0 < cbH; y0 += 4)
                {
                    int yEnd = Math.Min(y0 + 4, cbH);
                    for (int x = 0; x < cbW; x++)
                    {
                        for (int y = y0; y < yEnd; y++)
                        {
                            int stIdx = ((y + 1) * padW) + x + 1;
                            ushort st = state[stIdx];
                            if ((st & FlagSig) != 0)
                                continue;

                            int nMask = CollectNeighborSigMask(state, stIdx, padW);
                            if (nMask == 0)
                                continue;

                            int bit = (mag[(y * cbW) + x] & mask) != 0 ? 1 : 0;
                            mq.Encode(zcLut[nMask], bit);
                            if (bit != 0)
                            {
                                EncodeSign(mq, state, stIdx, padW, (st & FlagSign) != 0 ? 1 : 0);
                                st |= FlagSig;
                            }
                            state[stIdx] = (ushort)(st | FlagVisit);
                        }
                    }
                }
                numPasses++;

                // 2. Magnitude Refinement Pass (MRP)
                for (int y0 = 0; y0 < cbH; y0 += 4)
                {
                    int yEnd = Math.Min(y0 + 4, cbH);
                    for (int x = 0; x < cbW; x++)
                    {
                        for (int y = y0; y < yEnd; y++)
                        {
                            int stIdx = ((y + 1) * padW) + x + 1;
                            ushort st = state[stIdx];
                            if ((st & (FlagSig | FlagVisit)) != FlagSig)
                                continue;

                            int ctx = (st & FlagRefine) != 0
                                ? 16
                                : (CollectNeighborSigMask(state, stIdx, padW) != 0 ? 15 : 14);
                            int bit = (mag[(y * cbW) + x] & mask) != 0 ? 1 : 0;
                            mq.Encode(ctx, bit);
                            state[stIdx] = (ushort)(st | FlagRefine);
                        }
                    }
                }
                numPasses++;
            }

            // 3. Cleanup Pass (CUP)
            for (int y0 = 0; y0 < cbH; y0 += 4)
            {
                int yEnd = Math.Min(y0 + 4, cbH);
                bool fullStripe = (yEnd - y0) == 4;
                for (int x = 0; x < cbW; x++)
                {
                    if (fullStripe && CanUseRunLength(state, x, y0, padW))
                    {
                        int firstNz = -1;
                        for (int k = 0; k < 4; k++)
                        {
                            if ((mag[((y0 + k) * cbW) + x] & mask) != 0)
                            {
                                firstNz = k;
                                break;
                            }
                        }

                        if (firstNz < 0)
                        {
                            mq.Encode(J2kMqTables.RunLengthContext, 0);
                            continue;
                        }

                        mq.Encode(J2kMqTables.RunLengthContext, 1);
                        mq.EncodeUniform((firstNz >> 1) & 1);
                        mq.EncodeUniform(firstNz & 1);

                        int hitIdx = ((y0 + firstNz + 1) * padW) + x + 1;
                        EncodeSign(mq, state, hitIdx, padW, (state[hitIdx] & FlagSign) != 0 ? 1 : 0);
                        state[hitIdx] |= FlagSig;

                        for (int k = firstNz + 1; k < 4; k++)
                        {
                            int stIdx = ((y0 + k + 1) * padW) + x + 1;
                            ushort st = state[stIdx];
                            int nMask = CollectNeighborSigMask(state, stIdx, padW);
                            int bit = (mag[((y0 + k) * cbW) + x] & mask) != 0 ? 1 : 0;
                            mq.Encode(zcLut[nMask], bit);
                            if (bit != 0)
                            {
                                EncodeSign(mq, state, stIdx, padW, (st & FlagSign) != 0 ? 1 : 0);
                                state[stIdx] = (ushort)(st | FlagSig);
                            }
                        }
                        continue;
                    }

                    for (int y = y0; y < yEnd; y++)
                    {
                        int stIdx = ((y + 1) * padW) + x + 1;
                        ushort st = state[stIdx];
                        if ((st & (FlagSig | FlagVisit)) != 0)
                            continue;

                        int nMask = CollectNeighborSigMask(state, stIdx, padW);
                        int bit = (mag[(y * cbW) + x] & mask) != 0 ? 1 : 0;
                        mq.Encode(zcLut[nMask], bit);
                        if (bit != 0)
                        {
                            EncodeSign(mq, state, stIdx, padW, (st & FlagSign) != 0 ? 1 : 0);
                            state[stIdx] = (ushort)(st | FlagSig);
                        }
                    }
                }
            }
            numPasses++;

            // 清除 VISIT 旗標供下一個位元平面使用
            for (int y = 0; y < cbH; y++)
            {
                int stRow = ((y + 1) * padW) + 1;
                for (int x = 0; x < cbW; x++)
                    state[stRow + x] &= unchecked((ushort)~FlagVisit);
            }
        }

        return mq.Flush().ToArray();
    }

    /// <summary>將 MQ 位元流解碼回單一 codeblock 的帶符號整數係數陣列。</summary>
    public static void DecodeCodeBlock(
        ReadOnlySpan<byte> encodedData,
        Span<int> coeffs,
        int cbW,
        int cbH,
        int stride,
        J2kSubbandType subband,
        int maxBitPlane,
        int numPasses)
    {
        if (cbW <= 0 || cbH <= 0 || maxBitPlane is < 0 or > 30 || numPasses <= 0)
            return;

        int padW = cbW + 2;
        ushort[] state = new ushort[padW * (cbH + 2)];
        int[] mag = new int[cbW * cbH];
        byte[] zcLut = GetZcLut(subband);
        Span<byte> ctxState = stackalloc byte[J2kMqTables.ContextCount];
        Span<byte> ctxMps = stackalloc byte[J2kMqTables.ContextCount];
        var mq = new J2kMqDecoder(encodedData, ctxState, ctxMps);

        int passesLeft = numPasses;
        for (int bp = maxBitPlane; bp >= 0 && passesLeft > 0; bp--)
        {
            int mask = 1 << bp;
            bool isTop = bp == maxBitPlane;

            if (!isTop)
            {
                // 1. SPP
                for (int y0 = 0; y0 < cbH; y0 += 4)
                {
                    int yEnd = Math.Min(y0 + 4, cbH);
                    for (int x = 0; x < cbW; x++)
                    {
                        for (int y = y0; y < yEnd; y++)
                        {
                            int stIdx = ((y + 1) * padW) + x + 1;
                            ushort st = state[stIdx];
                            if ((st & FlagSig) != 0)
                                continue;

                            int nMask = CollectNeighborSigMask(state, stIdx, padW);
                            if (nMask == 0)
                                continue;

                            int bit = mq.Decode(zcLut[nMask]);
                            if (bit != 0)
                            {
                                int sign = DecodeSign(ref mq, state, stIdx, padW);
                                mag[(y * cbW) + x] |= mask;
                                st |= (ushort)(FlagSig | (sign != 0 ? FlagSign : 0));
                            }
                            state[stIdx] = (ushort)(st | FlagVisit);
                        }
                    }
                }
                if (--passesLeft == 0) break;

                // 2. MRP
                for (int y0 = 0; y0 < cbH; y0 += 4)
                {
                    int yEnd = Math.Min(y0 + 4, cbH);
                    for (int x = 0; x < cbW; x++)
                    {
                        for (int y = y0; y < yEnd; y++)
                        {
                            int stIdx = ((y + 1) * padW) + x + 1;
                            ushort st = state[stIdx];
                            if ((st & (FlagSig | FlagVisit)) != FlagSig)
                                continue;

                            int ctx = (st & FlagRefine) != 0
                                ? 16
                                : (CollectNeighborSigMask(state, stIdx, padW) != 0 ? 15 : 14);
                            if (mq.Decode(ctx) != 0)
                                mag[(y * cbW) + x] |= mask;
                            state[stIdx] = (ushort)(st | FlagRefine);
                        }
                    }
                }
                if (--passesLeft == 0) break;
            }

            // 3. CUP
            for (int y0 = 0; y0 < cbH; y0 += 4)
            {
                int yEnd = Math.Min(y0 + 4, cbH);
                bool fullStripe = (yEnd - y0) == 4;
                for (int x = 0; x < cbW; x++)
                {
                    if (fullStripe && CanUseRunLength(state, x, y0, padW))
                    {
                        if (mq.Decode(J2kMqTables.RunLengthContext) == 0)
                            continue;

                        int firstNz = (mq.DecodeUniform() << 1) | mq.DecodeUniform();
                        int hitIdx = ((y0 + firstNz + 1) * padW) + x + 1;
                        int hitSign = DecodeSign(ref mq, state, hitIdx, padW);
                        mag[((y0 + firstNz) * cbW) + x] |= mask;
                        state[hitIdx] |= (ushort)(FlagSig | (hitSign != 0 ? FlagSign : 0));

                        for (int k = firstNz + 1; k < 4; k++)
                        {
                            int stIdx = ((y0 + k + 1) * padW) + x + 1;
                            int nMask = CollectNeighborSigMask(state, stIdx, padW);
                            if (mq.Decode(zcLut[nMask]) != 0)
                            {
                                int sign = DecodeSign(ref mq, state, stIdx, padW);
                                mag[((y0 + k) * cbW) + x] |= mask;
                                state[stIdx] |= (ushort)(FlagSig | (sign != 0 ? FlagSign : 0));
                            }
                        }
                        continue;
                    }

                    for (int y = y0; y < yEnd; y++)
                    {
                        int stIdx = ((y + 1) * padW) + x + 1;
                        ushort st = state[stIdx];
                        if ((st & (FlagSig | FlagVisit)) != 0)
                            continue;

                        int nMask = CollectNeighborSigMask(state, stIdx, padW);
                        if (mq.Decode(zcLut[nMask]) != 0)
                        {
                            int sign = DecodeSign(ref mq, state, stIdx, padW);
                            mag[(y * cbW) + x] |= mask;
                            state[stIdx] |= (ushort)(FlagSig | (sign != 0 ? FlagSign : 0));
                        }
                    }
                }
            }
            passesLeft--;

            for (int y = 0; y < cbH; y++)
            {
                int stRow = ((y + 1) * padW) + 1;
                for (int x = 0; x < cbW; x++)
                    state[stRow + x] &= unchecked((ushort)~FlagVisit);
            }
        }

        for (int y = 0; y < cbH; y++)
        {
            int dstRow = y * stride;
            int srcRow = y * cbW;
            int stRow = ((y + 1) * padW) + 1;
            for (int x = 0; x < cbW; x++)
            {
                int m = mag[srcRow + x];
                coeffs[dstRow + x] = (state[stRow + x] & FlagSign) != 0 ? -m : m;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanUseRunLength(ushort[] state, int x, int y0, int padW)
    {
        for (int k = 0; k < 4; k++)
        {
            int stIdx = ((y0 + k + 1) * padW) + x + 1;
            if ((state[stIdx] & (FlagSig | FlagVisit)) != 0)
                return false;
            if (CollectNeighborSigMask(state, stIdx, padW) != 0)
                return false;
        }
        return true;
    }

    // bit layout: 0=W, 1=E, 2=N, 3=S, 4=NW, 5=NE, 6=SW, 7=SE
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CollectNeighborSigMask(ushort[] state, int stIdx, int padW)
    {
        int m = 0;
        if ((state[stIdx - 1] & FlagSig) != 0) m |= 1;
        if ((state[stIdx + 1] & FlagSig) != 0) m |= 2;
        if ((state[stIdx - padW] & FlagSig) != 0) m |= 4;
        if ((state[stIdx + padW] & FlagSig) != 0) m |= 8;
        if ((state[stIdx - padW - 1] & FlagSig) != 0) m |= 16;
        if ((state[stIdx - padW + 1] & FlagSig) != 0) m |= 32;
        if ((state[stIdx + padW - 1] & FlagSig) != 0) m |= 64;
        if ((state[stIdx + padW + 1] & FlagSig) != 0) m |= 128;
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EncodeSign(J2kMqEncoder mq, ushort[] state, int stIdx, int padW, int signBit)
    {
        GetSignContext(state, stIdx, padW, out int ctx, out int xorBit);
        mq.Encode(ctx, signBit ^ xorBit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeSign(ref J2kMqDecoder mq, ushort[] state, int stIdx, int padW)
    {
        GetSignContext(state, stIdx, padW, out int ctx, out int xorBit);
        return mq.Decode(ctx) ^ xorBit;
    }

    // ISO/IEC 15444-1 Table D.2 / D.3
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetSignContext(ushort[] state, int stIdx, int padW, out int ctx, out int xorBit)
    {
        int hc = SignContrib(state[stIdx - 1]) + SignContrib(state[stIdx + 1]);
        int vc = SignContrib(state[stIdx - padW]) + SignContrib(state[stIdx + padW]);
        hc = Math.Clamp(hc, -1, 1);
        vc = Math.Clamp(vc, -1, 1);

        if (hc < 0 || (hc == 0 && vc < 0))
        {
            hc = -hc;
            vc = -vc;
            xorBit = 1;
        }
        else
        {
            xorBit = 0;
        }

        ctx = hc == 1
            ? (vc == 1 ? 13 : (vc == 0 ? 12 : 11))
            : (vc == 1 ? 10 : 9);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SignContrib(ushort st)
    {
        if ((st & FlagSig) == 0) return 0;
        return (st & FlagSign) != 0 ? -1 : 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetZcLut(J2kSubbandType subband) => subband switch
    {
        J2kSubbandType.HL => ZcLutHl,
        J2kSubbandType.HH => ZcLutHh,
        _ => ZcLutLlLh
    };

    private static byte[] BuildZcLutLlLh()
    {
        byte[] lut = new byte[256];
        for (int m = 0; m < 256; m++)
        {
            int h = (m & 1) + ((m >> 1) & 1);
            int v = ((m >> 2) & 1) + ((m >> 3) & 1);
            int d = ((m >> 4) & 1) + ((m >> 5) & 1) + ((m >> 6) & 1) + ((m >> 7) & 1);
            lut[m] = (byte)(h == 2 ? 8 : h == 1 ? (v >= 1 ? 7 : d >= 1 ? 6 : 5) : v == 2 ? 4 : v == 1 ? 3 : d >= 2 ? 2 : d == 1 ? 1 : 0);
        }
        return lut;
    }

    private static byte[] BuildZcLutHl()
    {
        byte[] lut = new byte[256];
        for (int m = 0; m < 256; m++)
        {
            int h = ((m >> 2) & 1) + ((m >> 3) & 1); // N/S swapped with W/E for HL
            int v = (m & 1) + ((m >> 1) & 1);
            int d = ((m >> 4) & 1) + ((m >> 5) & 1) + ((m >> 6) & 1) + ((m >> 7) & 1);
            lut[m] = (byte)(h == 2 ? 8 : h == 1 ? (v >= 1 ? 7 : d >= 1 ? 6 : 5) : v == 2 ? 4 : v == 1 ? 3 : d >= 2 ? 2 : d == 1 ? 1 : 0);
        }
        return lut;
    }

    private static byte[] BuildZcLutHh()
    {
        byte[] lut = new byte[256];
        for (int m = 0; m < 256; m++)
        {
            int hv = (m & 1) + ((m >> 1) & 1) + ((m >> 2) & 1) + ((m >> 3) & 1);
            int d = ((m >> 4) & 1) + ((m >> 5) & 1) + ((m >> 6) & 1) + ((m >> 7) & 1);
            lut[m] = (byte)(d >= 3 ? 8 : d == 2 ? (hv >= 1 ? 7 : 6) : d == 1 ? (hv >= 2 ? 5 : hv == 1 ? 4 : 3) : hv >= 2 ? 2 : hv == 1 ? 1 : 0);
        }
        return lut;
    }
}
