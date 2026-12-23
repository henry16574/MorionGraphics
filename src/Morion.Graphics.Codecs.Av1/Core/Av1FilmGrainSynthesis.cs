// Ported from dav1d 1.4.1 src/filmgrain_tmpl.c & src/fg_apply_tmpl.c (BSD-2-Clause, Niklas Haas & VideoLAN).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 Film Grain 合成器（對標 <c>dav1d/src/filmgrain_tmpl.c</c> 與 <c>fg_apply_tmpl.c</c>）。
/// <b>非破壞性保證</b>：永遠建立 <see cref="Av1FrameBuffer{TPixel}.Clone"/> 輸出複本並在其上合成雜訊，
/// 絕不覆寫參考影格緩衝區。
/// </summary>
internal static class Av1FilmGrainSynthesis
{
    private const int GrainWidth = 82;
    private const int GrainHeight = 73;
    private const int SubGrainWidth = 44;
    private const int SubGrainHeight = 38;
    private const int FgBlockSize = 32;

    /// <summary>在 <paramref name="recon"/> 的獨立複本上合成 Film Grain，回傳供顯示的新緩衝區。</summary>
    public static Av1FrameBuffer<TPixel> SynthesizeOnCopy<TPixel>(
        Av1FrameBuffer<TPixel> recon,
        Av1FilmGrainParams fg,
        bool isIdentityRgb)
        where TPixel : unmanaged
    {
        Av1FrameBuffer<TPixel> dst = recon.Clone();
        int bitDepth = recon.BitDepth;
        int bdm8 = bitDepth - 8;
        int grainCtr = 128 << bdm8;
        int grainMin = -grainCtr, grainMax = grainCtr - 1;
        int scaleShift = 4 - bdm8 + fg.GrainScaleShift;

        short[] lutY = new short[GrainHeight * GrainWidth];
        short[] lutU = new short[GrainHeight * GrainWidth];
        short[] lutV = new short[GrainHeight * GrainWidth];
        GenerateGrainY(lutY, fg, scaleShift, grainMin, grainMax);

        int ssX = recon.SubX, ssY = recon.SubY;
        if (!recon.IsMono)
        {
            if (fg.NumCbPoints > 0 || fg.ChromaScalingFromLuma)
                GenerateGrainUv(lutU, lutY, fg, 0, ssX, ssY, scaleShift, grainMin, grainMax);
            if (fg.NumCrPoints > 0 || fg.ChromaScalingFromLuma)
                GenerateGrainUv(lutV, lutY, fg, 1, ssX, ssY, scaleShift, grainMin, grainMax);
        }

        int scalingLen = 1 << bitDepth;
        byte[] scaleY = new byte[scalingLen];
        byte[] scaleU = new byte[scalingLen];
        byte[] scaleV = new byte[scalingLen];
        if (fg.NumYPoints > 0 || fg.ChromaScalingFromLuma)
            GenerateScaling(bitDepth, fg.YPointsX, fg.YPointsY, fg.NumYPoints, scaleY);
        if (fg.NumCbPoints > 0)
            GenerateScaling(bitDepth, fg.CbPointsX, fg.CbPointsY, fg.NumCbPoints, scaleU);
        if (fg.NumCrPoints > 0)
            GenerateScaling(bitDepth, fg.CrPointsX, fg.CrPointsY, fg.NumCrPoints, scaleV);

        int w = dst.UpscaledWidth, h = dst.Height;
        int yMin = fg.ClipToRestrictedRange ? (16 << bdm8) : 0;
        int yMax = fg.ClipToRestrictedRange ? (235 << bdm8) : recon.MaxSample;
        int uvMin = fg.ClipToRestrictedRange ? (16 << bdm8) : 0;
        int uvMax = fg.ClipToRestrictedRange ? ((isIdentityRgb ? 235 : 240) << bdm8) : recon.MaxSample;

        if (fg.NumYPoints > 0)
        {
            for (int y = 0, rowNum = 0; y < h; y += FgBlockSize, rowNum++)
            {
                int bh = Math.Min(FgBlockSize, h - y);
                ApplyYRow(dst.PlaneY.Span, recon.PlaneY.Span, dst.PlaneY.OriginOffset + (y * dst.PlaneY.Stride),
                    dst.PlaneY.Stride, fg, w, scaleY, lutY, bh, rowNum, grainMin, grainMax, yMin, yMax);
            }
        }

        if (!recon.IsMono && dst.PlaneU is not null && dst.PlaneV is not null && recon.PlaneU is not null && recon.PlaneV is not null)
        {
            int cw = (w + ssX) >> ssX;
            int ch = (h + ssY) >> ssY;
            int uvBlkH = FgBlockSize >> ssY;
            for (int pl = 0; pl < 2; pl++)
            {
                int numPts = pl == 0 ? fg.NumCbPoints : fg.NumCrPoints;
                if (numPts == 0 && !fg.ChromaScalingFromLuma) continue;
                byte[] sc = fg.ChromaScalingFromLuma ? scaleY : (pl == 0 ? scaleU : scaleV);
                short[] lut = pl == 0 ? lutU : lutV;
                Span<TPixel> dBuf = pl == 0 ? dst.PlaneU.Span : dst.PlaneV.Span;
                ReadOnlySpan<TPixel> sBuf = pl == 0 ? recon.PlaneU.Span : recon.PlaneV.Span;
                int uvStr = dst.PlaneU.Stride, uvOrig = dst.PlaneU.OriginOffset;

                for (int y = 0, rowNum = 0; y < ch; y += uvBlkH, rowNum++)
                {
                    int bh = Math.Min(uvBlkH, ch - y);
                    int yRowOff = recon.PlaneY.OriginOffset + ((y << ssY) * recon.PlaneY.Stride);
                    ApplyUvRow(dBuf, sBuf, uvOrig + (y * uvStr), uvStr, recon.PlaneY.Span, yRowOff, recon.PlaneY.Stride, recon.UpscaledWidth,
                        fg, pl, cw, sc, lut, bh, rowNum, ssX, ssY, bdm8, grainMin, grainMax, uvMin, uvMax);
                }
            }
        }

        return dst;
    }

    internal static int GetRandomNumber(int bits, ref uint state)
    {
        uint r = state;
        uint bit = ((r >> 0) ^ (r >> 1) ^ (r >> 3) ^ (r >> 12)) & 1u;
        state = (r >> 1) | (bit << 15);
        return (int)((state >> (16 - bits)) & ((1u << bits) - 1u));
    }

    internal static void GenerateScaling(int bitDepth, ReadOnlySpan<byte> px, ReadOnlySpan<byte> py, int num, Span<byte> scaling)
    {
        int shiftX = bitDepth - 8;
        if (num == 0) { scaling.Clear(); return; }
        scaling.Slice(0, px[0] << shiftX).Fill(py[0]);

        for (int i = 0; i < num - 1; i++)
        {
            int bx = px[i], by = py[i], ex = px[i + 1], ey = py[i + 1];
            int dx = ex - bx, dy = ey - by;
            if (dx <= 0) continue;
            int delta = dy * ((0x10000 + (dx >> 1)) / dx);
            for (int x = 0, d = 0x8000; x < dx; x++, d += delta)
                scaling[(bx + x) << shiftX] = (byte)(by + (d >> 16));
        }

        int tail = px[num - 1] << shiftX;
        if (tail < scaling.Length) scaling.Slice(tail).Fill(py[num - 1]);

        if (shiftX > 0)
        {
            int pad = 1 << shiftX, rnd = pad >> 1;
            for (int i = 0; i < num - 1; i++)
            {
                int bx = px[i] << shiftX, ex = px[i + 1] << shiftX;
                for (int x = bx; x < ex; x += pad)
                {
                    int range = scaling[x + pad] - scaling[x];
                    for (int n = 1, r = rnd; n < pad; n++)
                    {
                        r += range;
                        scaling[x + n] = (byte)(scaling[x] + (r >> shiftX));
                    }
                }
            }
        }
    }

    private static void GenerateGrainY(Span<short> buf, Av1FilmGrainParams fg, int shift, int min, int max)
    {
        uint seed = fg.Seed;
        ReadOnlySpan<short> gauss = Av1Tables.GaussianSequence;
        for (int i = 0; i < GrainHeight * GrainWidth; i++)
            buf[i] = (short)Round2(gauss[GetRandomNumber(11, ref seed)], shift);

        int lag = fg.ArCoeffLag;
        for (int y = 3; y < GrainHeight; y++)
        {
            for (int x = 3; x < GrainWidth - 3; x++)
            {
                int sum = 0, ci = 0;
                for (int dy = -lag; dy <= 0; dy++)
                {
                    for (int dx = -lag; dx <= lag; dx++)
                    {
                        if (dx == 0 && dy == 0) break;
                        sum += fg.ArCoeffsY[ci++] * buf[((y + dy) * GrainWidth) + x + dx];
                    }
                }
                int g = buf[(y * GrainWidth) + x] + Round2(sum, fg.ArCoeffShift);
                buf[(y * GrainWidth) + x] = (short)Math.Clamp(g, min, max);
            }
        }
    }

    private static void GenerateGrainUv(Span<short> buf, ReadOnlySpan<short> bufY, Av1FilmGrainParams fg, int uv, int ssX, int ssY, int shift, int min, int max)
    {
        uint seed = fg.Seed ^ (uv != 0 ? 0x49d8u : 0xb524u);
        int cw = ssX != 0 ? SubGrainWidth : GrainWidth;
        int ch = ssY != 0 ? SubGrainHeight : GrainHeight;
        ReadOnlySpan<short> gauss = Av1Tables.GaussianSequence;
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
                buf[(y * GrainWidth) + x] = (short)Round2(gauss[GetRandomNumber(11, ref seed)], shift);

        int lag = fg.ArCoeffLag;
        sbyte[] coeffs = uv == 0 ? fg.ArCoeffsCb : fg.ArCoeffsCr;
        for (int y = 3; y < ch; y++)
        {
            for (int x = 3; x < cw - 3; x++)
            {
                int sum = 0, ci = 0;
                for (int dy = -lag; dy <= 0; dy++)
                {
                    for (int dx = -lag; dx <= lag; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            if (fg.NumYPoints > 0)
                            {
                                int luma = 0;
                                int lx = ((x - 3) << ssX) + 3;
                                int ly = ((y - 3) << ssY) + 3;
                                for (int i = 0; i <= ssY; i++)
                                    for (int j = 0; j <= ssX; j++)
                                        luma += bufY[((ly + i) * GrainWidth) + lx + j];
                                sum += Round2(luma, ssX + ssY) * coeffs[ci];
                            }
                            break;
                        }
                        sum += coeffs[ci++] * buf[((y + dy) * GrainWidth) + x + dx];
                    }
                }
                int g = buf[(y * GrainWidth) + x] + Round2(sum, fg.ArCoeffShift);
                buf[(y * GrainWidth) + x] = (short)Math.Clamp(g, min, max);
            }
        }
    }

    private static void ApplyYRow<TPixel>(
        Span<TPixel> dst, ReadOnlySpan<TPixel> src, int rowOff, int stride, Av1FilmGrainParams fg,
        int pw, ReadOnlySpan<byte> scaling, ReadOnlySpan<short> lut, int bh, int rowNum,
        int gMin, int gMax, int pMin, int pMax)
        where TPixel : unmanaged
    {
        int rows = fg.OverlapFlag && rowNum > 0 ? 2 : 1;
        Span<uint> seed = stackalloc uint[2];
        for (int i = 0; i < rows; i++)
            seed[i] = fg.Seed ^ (uint)((((rowNum - i) * 37 + 178) & 0xFF) << 8) ^ (uint)(((rowNum - i) * 173 + 105) & 0xFF);

        Span<int> off = stackalloc int[4]; // [bx*2 + by]
        for (int bx = 0; bx < pw; bx += FgBlockSize)
        {
            int bw = Math.Min(FgBlockSize, pw - bx);
            if (fg.OverlapFlag && bx > 0) for (int i = 0; i < rows; i++) off[2 + i] = off[i];
            for (int i = 0; i < rows; i++) off[i] = GetRandomNumber(8, ref seed[i]);
            int ys = fg.OverlapFlag && rowNum > 0 ? Math.Min(2, bh) : 0;
            int xs = fg.OverlapFlag && bx > 0 ? Math.Min(2, bw) : 0;

            for (int y = 0; y < bh; y++)
            {
                int ro = rowOff + (y * stride) + bx;
                for (int x = 0; x < bw; x++)
                {
                    int g = SampleBlended(lut, off, 0, 0, x, y, xs, ys, gMin, gMax);
                    int s = ReadPx(src, ro + x);
                    WritePx(dst, ro + x, Math.Clamp(s + Round2(scaling[s] * g, fg.ScalingShift), pMin, pMax));
                }
            }
        }
    }

    private static void ApplyUvRow<TPixel>(
        Span<TPixel> dst, ReadOnlySpan<TPixel> src, int rowOff, int stride,
        ReadOnlySpan<TPixel> luma, int lumaRowOff, int lumaStride, int lumaWidth,
        Av1FilmGrainParams fg, int uv, int pw, ReadOnlySpan<byte> scaling, ReadOnlySpan<short> lut,
        int bh, int rowNum, int ssX, int ssY, int bdm8, int gMin, int gMax, int pMin, int pMax)
        where TPixel : unmanaged
    {
        int rows = fg.OverlapFlag && rowNum > 0 ? 2 : 1;
        Span<uint> seed = stackalloc uint[2];
        for (int i = 0; i < rows; i++)
            seed[i] = fg.Seed ^ (uint)((((rowNum - i) * 37 + 178) & 0xFF) << 8) ^ (uint)(((rowNum - i) * 173 + 105) & 0xFF);

        int blkW = FgBlockSize >> ssX;
        int uvMult = uv == 0 ? fg.CbMult : fg.CrMult;
        int uvLumaMult = uv == 0 ? fg.CbLumaMult : fg.CrLumaMult;
        int uvOffset = uv == 0 ? fg.CbOffset : fg.CrOffset;
        int maxVal = (1 << (bdm8 + 8)) - 1;
        Span<int> off = stackalloc int[4];

        for (int bx = 0; bx < pw; bx += blkW)
        {
            int bw = Math.Min(blkW, pw - bx);
            if (fg.OverlapFlag && bx > 0) for (int i = 0; i < rows; i++) off[2 + i] = off[i];
            for (int i = 0; i < rows; i++) off[i] = GetRandomNumber(8, ref seed[i]);
            int ys = fg.OverlapFlag && rowNum > 0 ? Math.Min(2 >> ssY, bh) : 0;
            int xs = fg.OverlapFlag && bx > 0 ? Math.Min(2 >> ssX, bw) : 0;

            for (int y = 0; y < bh; y++)
            {
                int ro = rowOff + (y * stride) + bx;
                int lo = lumaRowOff + ((y << ssY) * lumaStride);
                for (int x = 0; x < bw; x++)
                {
                    int g = SampleBlended(lut, off, ssX, ssY, x, y, xs, ys, gMin, gMax);
                    int lx = (bx + x) << ssX;
                    int avg = ReadPx(luma, lo + lx);
                    if (ssX != 0) avg = (avg + ReadPx(luma, lo + Math.Min(lx + 1, lumaWidth - 1)) + 1) >> 1;
                    int s = ReadPx(src, ro + x);
                    int val = fg.ChromaScalingFromLuma
                        ? avg
                        : Math.Clamp((((avg * uvLumaMult) + (s * uvMult)) >> 6) + (uvOffset << bdm8), 0, maxVal);
                    WritePx(dst, ro + x, Math.Clamp(s + Round2(scaling[val] * g, fg.ScalingShift), pMin, pMax));
                }
            }
        }
    }

    private static int SampleLut(ReadOnlySpan<short> lut, ReadOnlySpan<int> off, int sx, int sy, int bx, int by, int x, int y)
    {
        int rv = off[(bx * 2) + by];
        int ox = 3 + ((2 >> sx) * (3 + (rv >> 4)));
        int oy = 3 + ((2 >> sy) * (3 + (rv & 0xF)));
        return lut[((oy + y + ((FgBlockSize >> sy) * by)) * GrainWidth) + ox + x + ((FgBlockSize >> sx) * bx)];
    }

    private static int SampleBlended(ReadOnlySpan<short> lut, ReadOnlySpan<int> off, int sx, int sy, int x, int y, int xs, int ys, int gMin, int gMax)
    {
        int g = SampleLut(lut, off, sx, sy, 0, 0, x, y);
        if (x < xs)
        {
            int w0 = sx != 0 ? 23 : (x == 0 ? 27 : 17);
            int w1 = sx != 0 ? 22 : (x == 0 ? 17 : 27);
            g = Math.Clamp(Round2((SampleLut(lut, off, sx, sy, 1, 0, x, y) * w0) + (g * w1), 5), gMin, gMax);
        }
        if (y < ys)
        {
            int top = SampleLut(lut, off, sx, sy, 0, 1, x, y);
            if (x < xs)
            {
                int wx0 = sx != 0 ? 23 : (x == 0 ? 27 : 17);
                int wx1 = sx != 0 ? 22 : (x == 0 ? 17 : 27);
                top = Math.Clamp(Round2((SampleLut(lut, off, sx, sy, 1, 1, x, y) * wx0) + (top * wx1), 5), gMin, gMax);
            }
            int wy0 = sy != 0 ? 23 : (y == 0 ? 27 : 17);
            int wy1 = sy != 0 ? 22 : (y == 0 ? 17 : 27);
            g = Math.Clamp(Round2((top * wy0) + (g * wy1), 5), gMin, gMax);
        }
        return g;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round2(int x, int shift) => shift <= 0 ? x : (x + (1 << (shift - 1))) >> shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx)))
            : Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePx<TPixel>(Span<TPixel> buf, int idx, int value) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (byte)value;
        else
            Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (ushort)value;
    }
}
