// Ported from dav1d 1.4.1 src/ipred_prepare_tmpl.c & src/ipred_tmpl.c (BSD-2-Clause).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1IntraPrediction
{
    private static ReadOnlySpan<byte> ModeToAngle => [90, 180, 45, 135, 113, 157, 203, 67];

    // Bit flags: 1=left, 2=top, 4=topleft, 8=topright, 16=bottomleft
    private const byte NeedLeft = 1;
    private const byte NeedTop = 2;
    private const byte NeedTopLeft = 4;
    private const byte NeedTopRight = 8;
    private const byte NeedBottomLeft = 16;

    // Indexed by internal mode (0..13): DC, VERT, HOR, LEFT_DC, TOP_DC, DC_128, Z1, Z2, Z3, SMOOTH, SMOOTH_V, SMOOTH_H, PAETH, FILTER
    internal const int ModeDc = 0;
    internal const int ModeVert = 1;
    internal const int ModeHorz = 2;
    internal const int ModeLeftDc = 3;
    internal const int ModeTopDc = 4;
    internal const int ModeDc128 = 5;
    internal const int ModeZ1 = 6;
    internal const int ModeZ2 = 7;
    internal const int ModeZ3 = 8;
    internal const int ModeSmooth = 9;
    internal const int ModeSmoothV = 10;
    internal const int ModeSmoothH = 11;
    internal const int ModePaeth = 12;
    internal const int ModeFilter = 13;

    private static ReadOnlySpan<byte> EdgeNeeds =>
    [
        NeedTop | NeedLeft,                           // DC
        NeedTop,                                      // VERT
        NeedLeft,                                     // HOR
        NeedLeft,                                     // LEFT_DC
        NeedTop,                                      // TOP_DC
        0,                                            // DC_128
        NeedTop | NeedTopRight | NeedTopLeft,         // Z1
        NeedLeft | NeedTop | NeedTopLeft,             // Z2
        NeedLeft | NeedBottomLeft | NeedTopLeft,      // Z3
        NeedLeft | NeedTop,                           // SMOOTH
        NeedLeft | NeedTop,                           // SMOOTH_V
        NeedLeft | NeedTop,                           // SMOOTH_H
        NeedLeft | NeedTop | NeedTopLeft,             // PAETH
        NeedLeft | NeedTop | NeedTopLeft              // FILTER
    ];

    /// <summary>準備幀內預測邊界（置於 <paramref name="edgeBuf"/> 中央索引 <c>tlIdx = 128</c>），並回傳內部模式與角度。</summary>
    public static int PrepareEdges<TPixel>(
        int bx, bool haveLeft, int by, bool haveTop, int bw4, int bh4,
        bool hasTopRight, bool hasBottomLeft,
        ReadOnlySpan<TPixel> dst, int dstOff, int stride,
        int mode, ref int angle, int tw4, int th4, bool filterEdge,
        Span<int> edgeBuf, int tlIdx, int bitDepth)
        where TPixel : unmanaged
    {
        int implMode = mode;
        if (mode is >= (int)Av1IntraMode.Vert and <= (int)Av1IntraMode.D67)
        {
            angle = ModeToAngle[mode - (int)Av1IntraMode.Vert] + (3 * angle);
            if (angle <= 90) implMode = angle < 90 && haveTop ? ModeZ1 : ModeVert;
            else if (angle < 180) implMode = ModeZ2;
            else implMode = angle > 180 && haveLeft ? ModeZ3 : ModeHorz;
        }
        else if (mode == ModeDc)
        {
            implMode = (haveLeft, haveTop) switch
            {
                (false, false) => ModeDc128,
                (false, true) => ModeTopDc,
                (true, false) => ModeLeftDc,
                (true, true) => ModeDc
            };
        }
        else if (mode == ModePaeth)
        {
            implMode = (haveLeft, haveTop) switch
            {
                (false, false) => ModeDc128,
                (false, true) => ModeVert,
                (true, false) => ModeHorz,
                (true, true) => ModePaeth
            };
        }

        byte needs = EdgeNeeds[implMode];
        int halfMax = 1 << (bitDepth - 1);

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8)
        {
            unsafe
            {
                fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
                fixed (int* pEdge = edgeBuf)
                {
                    PrepareEdgesByteFast(
                        pDst + dstOff, stride, pEdge, tlIdx,
                        bx, haveLeft, by, haveTop, bw4, bh4,
                        hasTopRight, hasBottomLeft, tw4, th4,
                        implMode, needs, filterEdge, halfMax);
                }
            }
            return implMode;
        }

        if ((needs & NeedLeft) != 0)
        {
            int sz = th4 << 2;
            int leftStart = tlIdx - sz;
            if (haveLeft)
            {
                int pxHave = Math.Min(sz, (bh4 - by) << 2);
                for (int i = 0; i < pxHave; i++)
                    edgeBuf[tlIdx - 1 - i] = ReadPx(dst, dstOff + (i * stride) - 1);
                if (pxHave < sz)
                {
                    int fill = edgeBuf[tlIdx - pxHave];
                    edgeBuf.Slice(leftStart, sz - pxHave).Fill(fill);
                }
            }
            else
            {
                int fill = haveTop ? ReadPx(dst, dstOff - stride) : halfMax + 1;
                edgeBuf.Slice(leftStart, sz).Fill(fill);
            }

            if ((needs & NeedBottomLeft) != 0)
            {
                bool useBl = haveLeft && (by + th4 < bh4) && hasBottomLeft;
                if (useBl)
                {
                    int pxHave = Math.Min(sz, (bh4 - by - th4) << 2);
                    for (int i = 0; i < pxHave; i++)
                        edgeBuf[leftStart - 1 - i] = ReadPx(dst, dstOff + ((sz + i) * stride) - 1);
                    if (pxHave < sz)
                    {
                        int fill = edgeBuf[leftStart - pxHave];
                        edgeBuf.Slice(leftStart - sz, sz - pxHave).Fill(fill);
                    }
                }
                else
                {
                    edgeBuf.Slice(leftStart - sz, sz).Fill(edgeBuf[leftStart]);
                }
            }
        }

        if ((needs & NeedTop) != 0)
        {
            int sz = tw4 << 2;
            int topStart = tlIdx + 1;
            if (haveTop)
            {
                int pxHave = Math.Min(sz, (bw4 - bx) << 2);
                for (int i = 0; i < pxHave; i++)
                    edgeBuf[topStart + i] = ReadPx(dst, dstOff - stride + i);
                if (pxHave < sz)
                {
                    int fill = edgeBuf[topStart + pxHave - 1];
                    edgeBuf.Slice(topStart + pxHave, sz - pxHave).Fill(fill);
                }
            }
            else
            {
                int fill = haveLeft ? ReadPx(dst, dstOff - 1) : halfMax - 1;
                edgeBuf.Slice(topStart, sz).Fill(fill);
            }

            if ((needs & NeedTopRight) != 0)
            {
                bool useTr = haveTop && (bx + tw4 < bw4) && hasTopRight;
                if (useTr)
                {
                    int pxHave = Math.Min(sz, (bw4 - bx - tw4) << 2);
                    for (int i = 0; i < pxHave; i++)
                        edgeBuf[topStart + sz + i] = ReadPx(dst, dstOff - stride + sz + i);
                    if (pxHave < sz)
                    {
                        int fill = edgeBuf[topStart + sz + pxHave - 1];
                        edgeBuf.Slice(topStart + sz + pxHave, sz - pxHave).Fill(fill);
                    }
                }
                else
                {
                    edgeBuf.Slice(topStart + sz, sz).Fill(edgeBuf[topStart + sz - 1]);
                }
            }
        }

        if ((needs & NeedTopLeft) != 0)
        {
            int tl;
            if (haveLeft) tl = haveTop ? ReadPx(dst, dstOff - stride - 1) : ReadPx(dst, dstOff - 1);
            else tl = haveTop ? ReadPx(dst, dstOff - stride) : halfMax;
            if (implMode == ModeZ2 && tw4 + th4 >= 6 && filterEdge)
                tl = ((edgeBuf[tlIdx - 1] + edgeBuf[tlIdx + 1]) * 5 + (tl * 6) + 8) >> 4;
            edgeBuf[tlIdx] = tl;
        }

        return implMode;
    }

    public static void Predict<TPixel>(
        Span<TPixel> dst, int dstOff, int stride,
        ReadOnlySpan<int> edgeBuf, int tlIdx,
        int w, int h, int implMode, int angleOrFilt,
        int maxWidth, int maxHeight, int bitDepth,
        bool isSm, bool enableEdgeFilter)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        switch (implMode)
        {
            case ModeDc:
                SplatDc(dst, dstOff, stride, w, h, GenDc(edgeBuf, tlIdx, w, h, bitDepth));
                break;
            case ModeTopDc:
                SplatDc(dst, dstOff, stride, w, h, GenDcTop(edgeBuf, tlIdx, w));
                break;
            case ModeLeftDc:
                SplatDc(dst, dstOff, stride, w, h, GenDcLeft(edgeBuf, tlIdx, h));
                break;
            case ModeDc128:
                SplatDc(dst, dstOff, stride, w, h, 1 << (bitDepth - 1));
                break;
            case ModeVert:
                PredictVert(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModeHorz:
                PredictHorz(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModePaeth:
                PredictPaeth(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModeSmooth:
                PredictSmooth(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModeSmoothV:
                PredictSmoothV(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModeSmoothH:
                PredictSmoothH(dst, dstOff, stride, edgeBuf, tlIdx, w, h);
                break;
            case ModeZ1:
                PredictZ1(dst, dstOff, stride, edgeBuf, tlIdx, w, h, angleOrFilt, isSm, enableEdgeFilter, maxSample);
                break;
            case ModeZ2:
                PredictZ2(dst, dstOff, stride, edgeBuf, tlIdx, w, h, angleOrFilt, maxWidth, maxHeight, isSm, enableEdgeFilter, maxSample);
                break;
            case ModeZ3:
                PredictZ3(dst, dstOff, stride, edgeBuf, tlIdx, w, h, angleOrFilt, isSm, enableEdgeFilter, maxSample);
                break;
            case ModeFilter:
                PredictFilterIntra(dst, dstOff, stride, edgeBuf, tlIdx, w, h, angleOrFilt, maxSample);
                break;
        }
    }

    public static void PredictCfl<TPixel>(
        Span<TPixel> dst, int dstOff, int stride,
        ReadOnlySpan<int> edgeBuf, int tlIdx,
        int w, int h, int dcMode, ReadOnlySpan<short> ac, int alpha, int bitDepth)
        where TPixel : unmanaged
    {
        int dc = dcMode switch
        {
            ModeDc => GenDc(edgeBuf, tlIdx, w, h, bitDepth),
            ModeTopDc => GenDcTop(edgeBuf, tlIdx, w),
            ModeLeftDc => GenDcLeft(edgeBuf, tlIdx, h),
            _ => 1 << (bitDepth - 1)
        };
        int maxSample = (1 << bitDepth) - 1;
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8)
        {
            unsafe
            {
                fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                    PredictCflByteSimd(pDst + dstOff, stride, ac, dc, w, h, alpha);
            }
            return;
        }
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            int ao = y * w;
            for (int x = 0; x < w; x++)
            {
                int diff = alpha * ac[ao + x];
                int mag = (Math.Abs(diff) + 32) >> 6;
                int v = diff < 0 ? dc - mag : dc + mag;
                WritePx(dst, ro + x, Av1Constants.ClipBitDepth(v, maxSample));
            }
        }
    }

    public static void BuildCflAc<TPixel>(
        Span<short> ac, ReadOnlySpan<TPixel> yPlane, int yOff, int yStride,
        int wPad, int hPad, int cw, int ch, int ssX, int ssY)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            unsafe
            {
                fixed (short* pAc = ac)
                fixed (byte* pY = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(yPlane)))
                {
                    BuildCflAcByteFast(pAc, pY + yOff, yStride, wPad, hPad, cw, ch, ssX, ssY);
                }
            }
            return;
        }
        int validW = cw - (4 * wPad);
        int validH = ch - (4 * hPad);
        int shift = 1 + (ssY == 0 ? 1 : 0) + (ssX == 0 ? 1 : 0);
        for (int y = 0; y < validH; y++)
        {
            int yRow = yOff + ((y << ssY) * yStride);
            int ao = y * cw;
            for (int x = 0; x < validW; x++)
            {
                int xs = x << ssX;
                int sum = ReadPx(yPlane, yRow + xs);
                if (ssX != 0) sum += ReadPx(yPlane, yRow + xs + 1);
                if (ssY != 0)
                {
                    sum += ReadPx(yPlane, yRow + yStride + xs);
                    if (ssX != 0) sum += ReadPx(yPlane, yRow + yStride + xs + 1);
                }
                ac[ao + x] = (short)(sum << shift);
            }
            short edge = ac[ao + validW - 1];
            for (int x = validW; x < cw; x++) ac[ao + x] = edge;
        }
        for (int y = validH; y < ch; y++)
            ac.Slice((validH - 1) * cw, cw).CopyTo(ac.Slice(y * cw, cw));

        int log2sz = Av1Constants.FloorLog2(cw) + Av1Constants.FloorLog2(ch);
        int total = (1 << log2sz) >> 1;
        for (int i = 0; i < cw * ch; i++) total += ac[i];
        int avg = total >> log2sz;
        for (int i = 0; i < cw * ch; i++) ac[i] = (short)(ac[i] - avg);
    }

    public static void PredictPalette<TPixel>(
        Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<ushort> pal, ReadOnlySpan<byte> idx, int w, int h)
        where TPixel : unmanaged
    {
        int ii = 0;
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            for (int x = 0; x < w; x++)
                WritePx(dst, ro + x, pal[idx[ii++]]);
        }
    }

    public static int GenDcTop(ReadOnlySpan<int> e, int tl, int w)
    {
        int sum = w >> 1;
        for (int i = 0; i < w; i++) sum += e[tl + 1 + i];
        return sum >> Av1Constants.FloorLog2(w);
    }

    public static int GenDcLeft(ReadOnlySpan<int> e, int tl, int h)
    {
        int sum = h >> 1;
        for (int i = 0; i < h; i++) sum += e[tl - 1 - i];
        return sum >> Av1Constants.FloorLog2(h);
    }

    public static int GenDc(ReadOnlySpan<int> e, int tl, int w, int h, int bitDepth)
    {
        int sum = (w + h) >> 1;
        for (int i = 0; i < w; i++) sum += e[tl + 1 + i];
        for (int i = 0; i < h; i++) sum += e[tl - 1 - i];
        int dc = sum >> System.Numerics.BitOperations.TrailingZeroCount((uint)(w + h));
        if (w != h)
        {
            int mult = (w > h * 2 || h > w * 2)
                ? (bitDepth == 8 ? 0x3334 : 0x6667)
                : (bitDepth == 8 ? 0x5556 : 0xAAAB);
            int sh = bitDepth == 8 ? 16 : 17;
            dc = (int)(((uint)dc * (uint)mult) >> sh);
        }
        return dc;
    }

    private static unsafe void SplatDc<TPixel>(Span<TPixel> dst, int dstOff, int stride, int w, int h, int dc)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            byte v = (byte)dc;
            uint uw = (uint)w;
            fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
            {
                byte* row = pDst + dstOff;
                for (int y = 0; y < h; y++, row += stride)
                    Unsafe.InitBlockUnaligned(row, v, uw);
            }
        }
        else
        {
            Span<ushort> d = MemoryMarshal.Cast<TPixel, ushort>(dst);
            ushort v = (ushort)dc;
            for (int y = 0; y < h; y++) d.Slice(dstOff + (y * stride), w).Fill(v);
        }
    }

    private static unsafe void PredictVert<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            byte* top = stackalloc byte[w];
            for (int x = 0; x < w; x++) top[x] = (byte)e[tl + 1 + x];
            fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
            {
                byte* row = pDst + dstOff;
                for (int y = 0; y < h; y++, row += stride)
                    Buffer.MemoryCopy(top, row, w, w);
            }
            return;
        }
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            for (int x = 0; x < w; x++) WritePx(dst, ro + x, e[tl + 1 + x]);
        }
    }

    private static unsafe void PredictHorz<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            uint uw = (uint)w;
            fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
            {
                byte* row = pDst + dstOff;
                for (int y = 0; y < h; y++, row += stride)
                    Unsafe.InitBlockUnaligned(row, (byte)e[tl - 1 - y], uw);
            }
            return;
        }
        for (int y = 0; y < h; y++) SplatDc(dst, dstOff + (y * stride), stride, w, 1, e[tl - 1 - y]);
    }

    private static unsafe void PredictPaeth<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tlIdx, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
            {
                if (TryPredictPaethByteSimd(pDst + dstOff, stride, e, tlIdx, w, h))
                    return;
            }
        }
        int tl = e[tlIdx];
        for (int y = 0; y < h; y++)
        {
            int left = e[tlIdx - 1 - y];
            int ro = dstOff + (y * stride);
            for (int x = 0; x < w; x++)
            {
                int top = e[tlIdx + 1 + x];
                int baseP = left + top - tl;
                int dl = Math.Abs(left - baseP), dt = Math.Abs(top - baseP), dtl = Math.Abs(tl - baseP);
                WritePx(dst, ro + x, dl <= dt && dl <= dtl ? left : (dt <= dtl ? top : tl));
            }
        }
    }

    private static unsafe void PredictSmooth<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
            {
                if (TryPredictSmoothByteSimd(pDst + dstOff, stride, e, tl, w, h))
                    return;
            }
        }
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int right = e[tl + w], bottom = e[tl - h];
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            int wv = wV[y], iwV = 256 - wv, left = e[tl - 1 - y];
            for (int x = 0; x < w; x++)
            {
                int wh = wH[x];
                int pred = (wv * e[tl + 1 + x]) + (iwV * bottom) + (wh * left) + ((256 - wh) * right);
                WritePx(dst, ro + x, (pred + 256) >> 9);
            }
        }
    }

    private static unsafe void PredictSmoothV<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
            {
                if (TryPredictSmoothVByteSimd(pDst + dstOff, stride, e, tl, w, h))
                    return;
            }
        }
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int bottom = e[tl - h];
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            int wv = wV[y], iwV = 256 - wv;
            for (int x = 0; x < w; x++)
                WritePx(dst, ro + x, ((wv * e[tl + 1 + x]) + (iwV * bottom) + 128) >> 8);
        }
    }

    private static unsafe void PredictSmoothH<TPixel>(Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
            {
                if (TryPredictSmoothHByteSimd(pDst + dstOff, stride, e, tl, w, h))
                    return;
            }
        }
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        int right = e[tl + w];
        for (int y = 0; y < h; y++)
        {
            int ro = dstOff + (y * stride);
            int left = e[tl - 1 - y];
            for (int x = 0; x < w; x++)
            {
                int wh = wH[x];
                WritePx(dst, ro + x, ((wh * left) + ((256 - wh) * right) + 128) >> 8);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx)))
            : Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WritePx<TPixel>(Span<TPixel> buf, int idx, int value) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (byte)value;
        else
            Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (ushort)value;
    }
}
