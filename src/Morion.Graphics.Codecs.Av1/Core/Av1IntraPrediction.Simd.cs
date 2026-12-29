// Ported from dav1d 1.4.1 src/ipred_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1IntraPrediction
{
    private static bool TryPredictPaethByteSimd(byte* dst, int stride, ReadOnlySpan<int> e, int tlIdx, int w, int h)
    {
        if (!Avx2.IsSupported)
            return BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && TryPredictPaethByteVector128(dst, stride, e, tlIdx, w, h);
        if (w < 8) return false;
        int tl = e[tlIdx];
        Vector256<int> vTl = Vector256.Create(tl);
        fixed (int* pEdge = e)
        {
            int* topPtr = pEdge + tlIdx + 1;
            for (int y = 0; y < h; y++)
            {
                int left = e[tlIdx - 1 - y];
                Vector256<int> vLeft = Vector256.Create(left);
                Vector256<int> vLeftMinusTl = Avx2.Subtract(vLeft, vTl);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector256<int> top = Avx.LoadVector256(topPtr + x);
                    Vector256<int> baseP = Avx2.Add(vLeftMinusTl, top);
                    Vector256<int> dl = Avx2.Abs(Avx2.Subtract(vLeft, baseP)).AsInt32();
                    Vector256<int> dt = Avx2.Abs(Avx2.Subtract(top, baseP)).AsInt32();
                    Vector256<int> dtl = Avx2.Abs(Avx2.Subtract(vTl, baseP)).AsInt32();

                    // dl <= dt && dl <= dtl ? left : (dt <= dtl ? top : tl)
                    Vector256<int> pickTop = Avx2.CompareEqual(Avx2.Min(dt, dtl), dt);
                    Vector256<int> res = Avx2.BlendVariable(vTl, top, pickTop);
                    Vector256<int> pickLeft = Avx2.And(
                        Avx2.CompareEqual(Avx2.Min(dl, dt), dl),
                        Avx2.CompareEqual(Avx2.Min(dl, dtl), dl));
                    res = Avx2.BlendVariable(res, vLeft, pickLeft);

                    Vector128<short> p16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                    Vector128<byte> p8 = Sse2.PackUnsignedSaturate(p16, p16);
                    Unsafe.WriteUnaligned(row + x, p8.AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                {
                    int top = topPtr[x];
                    int baseP = left + top - tl;
                    int dl = Math.Abs(left - baseP), dt = Math.Abs(top - baseP), dtl = Math.Abs(tl - baseP);
                    row[x] = (byte)(dl <= dt && dl <= dtl ? left : (dt <= dtl ? top : tl));
                }
            }
        }
        return true;
    }

    private static bool TryPredictSmoothByteSimd(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (!Avx2.IsSupported)
            return BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && TryPredictSmoothByteVector128(dst, stride, e, tl, w, h);
        if (w < 8) return false;
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int right = e[tl + w], bottom = e[tl - h];
        Vector256<int> v256 = Vector256.Create(256);
        Vector256<int> vRight = Vector256.Create(right);

        fixed (int* pEdge = e)
        fixed (byte* pWh = wH)
        {
            int* topPtr = pEdge + tl + 1;
            for (int y = 0; y < h; y++)
            {
                int wv = wV[y], iwV = 256 - wv, left = e[tl - 1 - y];
                Vector256<int> vWv = Vector256.Create(wv);
                Vector256<int> vBotTerm = Vector256.Create((iwV * bottom) + 256);
                Vector256<int> vLeft = Vector256.Create(left);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector256<int> top = Avx.LoadVector256(topPtr + x);
                    Vector256<int> wh = Avx2.ConvertToVector256Int32(Vector128.Create(Unsafe.ReadUnaligned<ulong>(pWh + x), 0UL).AsByte());
                    Vector256<int> iwh = Avx2.Subtract(v256, wh);
                    Vector256<int> pred = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(vWv, top), vBotTerm),
                        Avx2.Add(Avx2.MultiplyLow(wh, vLeft), Avx2.MultiplyLow(iwh, vRight)));
                    Vector256<int> res = Avx2.ShiftRightArithmetic(pred, 9);
                    Vector128<short> p16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                    Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                {
                    int wh = pWh[x];
                    row[x] = (byte)(((wv * topPtr[x]) + (iwV * bottom) + (wh * left) + ((256 - wh) * right) + 256) >> 9);
                }
            }
        }
        return true;
    }

    private static bool TryPredictSmoothVByteSimd(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (!Avx2.IsSupported)
            return BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && TryPredictSmoothVByteVector128(dst, stride, e, tl, w, h);
        if (w < 8) return false;
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int bottom = e[tl - h];
        fixed (int* pEdge = e)
        {
            int* topPtr = pEdge + tl + 1;
            for (int y = 0; y < h; y++)
            {
                int wv = wV[y], iwV = 256 - wv;
                Vector256<int> vWv = Vector256.Create(wv);
                Vector256<int> vBias = Vector256.Create((iwV * bottom) + 128);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector256<int> pred = Avx2.Add(Avx2.MultiplyLow(vWv, Avx.LoadVector256(topPtr + x)), vBias);
                    Vector256<int> res = Avx2.ShiftRightArithmetic(pred, 8);
                    Vector128<short> p16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                    Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                    row[x] = (byte)(((wv * topPtr[x]) + (iwV * bottom) + 128) >> 8);
            }
        }
        return true;
    }

    private static bool TryPredictSmoothHByteSimd(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (!Avx2.IsSupported)
            return BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && TryPredictSmoothHByteVector128(dst, stride, e, tl, w, h);
        if (w < 8) return false;
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        int right = e[tl + w];
        Vector256<int> v256 = Vector256.Create(256);
        Vector256<int> vRight = Vector256.Create(right);
        Vector256<int> v128 = Vector256.Create(128);

        fixed (byte* pWh = wH)
        {
            for (int y = 0; y < h; y++)
            {
                int left = e[tl - 1 - y];
                Vector256<int> vLeft = Vector256.Create(left);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector256<int> wh = Avx2.ConvertToVector256Int32(Vector128.Create(Unsafe.ReadUnaligned<ulong>(pWh + x), 0UL).AsByte());
                    Vector256<int> iwh = Avx2.Subtract(v256, wh);
                    Vector256<int> pred = Avx2.Add(Avx2.Add(Avx2.MultiplyLow(wh, vLeft), Avx2.MultiplyLow(iwh, vRight)), v128);
                    Vector256<int> res = Avx2.ShiftRightArithmetic(pred, 8);
                    Vector128<short> p16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                    Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                {
                    int wh = pWh[x];
                    row[x] = (byte)(((wh * left) + ((256 - wh) * right) + 128) >> 8);
                }
            }
        }
        return true;
    }

    private static void PredictCflByteSimd(byte* dst, int stride, ReadOnlySpan<short> ac, int dc, int w, int h, int alpha)
    {
        if (Avx2.IsSupported && w >= 8)
        {
            Vector256<int> vAlpha = Vector256.Create(alpha);
            Vector256<int> vDc = Vector256.Create(dc);
            Vector256<int> v32 = Vector256.Create(32);
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> v255 = Vector256.Create(255);
            fixed (short* pAc = ac)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = dst + (y * stride);
                    short* aRow = pAc + (y * w);
                    int x = 0;
                    for (; x + 8 <= w; x += 8)
                    {
                        Vector256<int> a = Avx2.ConvertToVector256Int32(Sse2.LoadVector128(aRow + x));
                        Vector256<int> diff = Avx2.MultiplyLow(vAlpha, a);
                        Vector256<int> mag = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Abs(diff).AsInt32(), v32), 6);
                        Vector256<int> negMask = Avx2.CompareGreaterThan(vZero, diff);
                        Vector256<int> signedMag = Avx2.BlendVariable(mag, Avx2.Subtract(vZero, mag), negMask);
                        Vector256<int> v = Avx2.Min(v255, Avx2.Max(vZero, Avx2.Add(vDc, signedMag)));
                        Vector128<short> p16 = Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper());
                        Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar());
                    }
                    for (; x < w; x++)
                    {
                        int diff = alpha * aRow[x];
                        int mag = (Math.Abs(diff) + 32) >> 6;
                        row[x] = (byte)Math.Clamp(diff < 0 ? dc - mag : dc + mag, 0, 255);
                    }
                }
            }
            return;
        }

        if (BitConverter.IsLittleEndian && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && w >= 4)
        {
            PredictCflByteVector128(dst, stride, ac, dc, w, h, alpha);
            return;
        }

        for (int y = 0; y < h; y++)
        {
            byte* row = dst + (y * stride);
            int ao = y * w;
            for (int x = 0; x < w; x++)
            {
                int diff = alpha * ac[ao + x];
                int mag = (Math.Abs(diff) + 32) >> 6;
                row[x] = (byte)Math.Clamp(diff < 0 ? dc - mag : dc + mag, 0, 255);
            }
        }
    }

    private static void PrepareEdgesByteFast(
        byte* pDst, int stride, int* pEdge, int tlIdx,
        int bx, bool haveLeft, int by, bool haveTop, int bw4, int bh4,
        bool hasTopRight, bool hasBottomLeft, int tw4, int th4,
        int implMode, byte needs, bool filterEdge, int halfMax)
    {
        if ((needs & NeedLeft) != 0)
        {
            int sz = th4 << 2;
            int leftStart = tlIdx - sz;
            if (haveLeft)
            {
                int pxHave = Math.Min(sz, (bh4 - by) << 2);
                byte* lp = pDst - 1;
                for (int i = 0; i < pxHave; i++, lp += stride)
                    pEdge[tlIdx - 1 - i] = *lp;
                if (pxHave < sz)
                {
                    int fill = pEdge[tlIdx - pxHave];
                    for (int i = leftStart; i < tlIdx - pxHave; i++) pEdge[i] = fill;
                }
            }
            else
            {
                int fill = haveTop ? pDst[-stride] : halfMax + 1;
                for (int i = leftStart; i < tlIdx; i++) pEdge[i] = fill;
            }

            if ((needs & NeedBottomLeft) != 0)
            {
                bool useBl = haveLeft && (by + th4 < bh4) && hasBottomLeft;
                if (useBl)
                {
                    int pxHave = Math.Min(sz, (bh4 - by - th4) << 2);
                    byte* lp = pDst + (sz * stride) - 1;
                    for (int i = 0; i < pxHave; i++, lp += stride)
                        pEdge[leftStart - 1 - i] = *lp;
                    if (pxHave < sz)
                    {
                        int fill = pEdge[leftStart - pxHave];
                        for (int i = leftStart - sz; i < leftStart - pxHave; i++) pEdge[i] = fill;
                    }
                }
                else
                {
                    int fill = pEdge[leftStart];
                    for (int i = leftStart - sz; i < leftStart; i++) pEdge[i] = fill;
                }
            }
        }

        if ((needs & NeedTop) != 0)
        {
            int sz = tw4 << 2;
            int topStart = tlIdx + 1;
            byte* tp = pDst - stride;
            if (haveTop)
            {
                int pxHave = Math.Min(sz, (bw4 - bx) << 2);
                for (int i = 0; i < pxHave; i++)
                    pEdge[topStart + i] = tp[i];
                if (pxHave < sz)
                {
                    int fill = pEdge[topStart + pxHave - 1];
                    for (int i = topStart + pxHave; i < topStart + sz; i++) pEdge[i] = fill;
                }
            }
            else
            {
                int fill = haveLeft ? pDst[-1] : halfMax - 1;
                for (int i = topStart; i < topStart + sz; i++) pEdge[i] = fill;
            }

            if ((needs & NeedTopRight) != 0)
            {
                bool useTr = haveTop && (bx + tw4 < bw4) && hasTopRight;
                if (useTr)
                {
                    int pxHave = Math.Min(sz, (bw4 - bx - tw4) << 2);
                    byte* trp = tp + sz;
                    for (int i = 0; i < pxHave; i++)
                        pEdge[topStart + sz + i] = trp[i];
                    if (pxHave < sz)
                    {
                        int fill = pEdge[topStart + sz + pxHave - 1];
                        for (int i = topStart + sz + pxHave; i < topStart + (sz * 2); i++) pEdge[i] = fill;
                    }
                }
                else
                {
                    int fill = pEdge[topStart + sz - 1];
                    for (int i = topStart + sz; i < topStart + (sz * 2); i++) pEdge[i] = fill;
                }
            }
        }

        if ((needs & NeedTopLeft) != 0)
        {
            int tl;
            if (haveLeft) tl = haveTop ? pDst[-stride - 1] : pDst[-1];
            else tl = haveTop ? pDst[-stride] : halfMax;
            if (implMode == ModeZ2 && tw4 + th4 >= 6 && filterEdge)
                tl = (((pEdge[tlIdx - 1] + pEdge[tlIdx + 1]) * 5) + (tl * 6) + 8) >> 4;
            pEdge[tlIdx] = tl;
        }
    }

    private static void BuildCflAcByteFast(
        short* pAc, byte* pY, int yStride,
        int wPad, int hPad, int cw, int ch, int ssX, int ssY)
    {
        int validW = cw - (4 * wPad);
        int validH = ch - (4 * hPad);
        int shift = 1 + (ssY == 0 ? 1 : 0) + (ssX == 0 ? 1 : 0);

        if (ssX == 1 && ssY == 1)
        {
            for (int y = 0; y < validH; y++)
            {
                byte* r0 = pY + ((y << 1) * yStride);
                byte* r1 = r0 + yStride;
                short* aRow = pAc + (y * cw);
                for (int x = 0; x < validW; x++)
                {
                    int xs = x << 1;
                    aRow[x] = (short)((r0[xs] + r0[xs + 1] + r1[xs] + r1[xs + 1]) << 1);
                }
                short edge = aRow[validW - 1];
                for (int x = validW; x < cw; x++) aRow[x] = edge;
            }
        }
        else
        {
            for (int y = 0; y < validH; y++)
            {
                byte* r0 = pY + ((y << ssY) * yStride);
                short* aRow = pAc + (y * cw);
                for (int x = 0; x < validW; x++)
                {
                    int xs = x << ssX;
                    int sum = r0[xs];
                    if (ssX != 0) sum += r0[xs + 1];
                    if (ssY != 0)
                    {
                        sum += r0[yStride + xs];
                        if (ssX != 0) sum += r0[yStride + xs + 1];
                    }
                    aRow[x] = (short)(sum << shift);
                }
                short edge = aRow[validW - 1];
                for (int x = validW; x < cw; x++) aRow[x] = edge;
            }
        }

        int copyBytes = cw * sizeof(short);
        short* srcRow = pAc + ((validH - 1) * cw);
        for (int y = validH; y < ch; y++)
            Buffer.MemoryCopy(srcRow, pAc + (y * cw), copyBytes, copyBytes);

        int count = cw * ch;
        int log2sz = Av1Constants.FloorLog2(cw) + Av1Constants.FloorLog2(ch);
        int total = (1 << log2sz) >> 1;
        int i = 0;
        if (Avx2.IsSupported && count >= 16)
        {
            Vector256<int> acc = Vector256<int>.Zero;
            for (; i + 16 <= count; i += 16)
            {
                Vector256<short> v = Avx.LoadVector256(pAc + i);
                acc = Avx2.Add(acc, Avx2.ConvertToVector256Int32(v.GetLower()));
                acc = Avx2.Add(acc, Avx2.ConvertToVector256Int32(v.GetUpper()));
            }
            Vector128<int> s4 = Sse2.Add(acc.GetLower(), acc.GetUpper());
            Vector128<int> s2 = Sse2.Add(s4, Sse2.Shuffle(s4, 0x4E));
            total += Sse2.Add(s2, Sse2.Shuffle(s2, 0xB1)).ToScalar();
        }
        else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && count >= 8)
        {
            Vector128<int> acc = Vector128<int>.Zero;
            if (Sse2.IsSupported)
            {
                Vector128<short> vOnes = Vector128.Create((short)1);
                for (; i + 8 <= count; i += 8)
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Vector128.Load(pAc + i), vOnes));
                Vector128<int> s2 = Sse2.Add(acc, Sse2.Shuffle(acc, 0x4E));
                total += Sse2.Add(s2, Sse2.Shuffle(s2, 0xB1)).ToScalar();
            }
            else
            {
                for (; i + 8 <= count; i += 8)
                {
                    (Vector128<int> lo, Vector128<int> hi) = Vector128.Widen(Vector128.Load(pAc + i));
                    acc += lo + hi;
                }
                total += Vector128.Sum(acc);
            }
        }
        for (; i < count; i++) total += pAc[i];

        int avg = total >> log2sz;
        i = 0;
        if (Avx2.IsSupported && count >= 16)
        {
            Vector256<short> vAvg = Vector256.Create((short)avg);
            for (; i + 16 <= count; i += 16)
                Avx.Store(pAc + i, Avx2.Subtract(Avx.LoadVector256(pAc + i), vAvg));
        }
        else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && count >= 8)
        {
            Vector128<short> vAvg = Vector128.Create((short)avg);
            for (; i + 8 <= count; i += 8)
                (Vector128.Load(pAc + i) - vAvg).Store(pAc + i);
        }
        for (; i < count; i++) pAc[i] = (short)(pAc[i] - avg);
    }
}
