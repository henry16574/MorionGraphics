using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private readonly record struct ConvolveTap(int RowOffset, int ColOffset, short Weight);

    [InlineArray(9)]
    private struct ConvolveTapBuffer9
    {
        private ConvolveTap _element0;
    }

    internal static bool TryProcessSimd3x3Convolution(
        RgbaImage src,
        int kw,
        int kh,
        float[] kernel,
        float gain,
        float bias,
        PointI offset,
        TileMode tile,
        bool convolveAlpha,
        out RgbaImage result)
    {
        byte[] dst = GC.AllocateUninitializedArray<byte>(src.Width * src.Height * 4);
        if (!TryProcessSimd3x3ConvolutionInto(src, dst, kw, kh, kernel, gain, bias, offset, tile, convolveAlpha, out bool hasAlpha))
        {
            result = null!;
            return false;
        }
        result = new RgbaImage(src.Width, src.Height, dst, hasAlpha);
        return true;
    }

    /// <summary>零 LOH、零暫存配置 AVX-512BW / AVX2 3×3 整數卷積路徑；對稱 5-tap 十字核（如 Sharpen/Laplacian）採用合併乘法特化展開。</summary>
    internal static bool TryProcessSimd3x3ConvolutionInto(
        RgbaImage src,
        byte[] dst,
        int kw,
        int kh,
        float[] kernel,
        float gain,
        float bias,
        PointI offset,
        TileMode tile,
        bool convolveAlpha,
        out bool hasNonOpaqueAlpha)
    {
        hasNonOpaqueAlpha = src.HasNonOpaqueAlpha;
        int w = src.Width, h = src.Height;
        if (kw != 3 || kh != 3 || (long)w * h < 4096 || w < 16 || h < 4 || MathF.Abs(bias) > 1e-4f || dst.Length < w * h * 4)
            return false;

        int absSum = 0;
        ConvolveTapBuffer9 tapBuf = default;
        int tapCount = 0;
        for (int ky = 0; ky < 3; ky++)
        {
            for (int kx = 0; kx < 3; kx++)
            {
                float eff = kernel[(ky * 3) + kx] * gain;
                float rounded = MathF.Round(eff);
                if (MathF.Abs(eff - rounded) > 1e-4f) return false;
                int iw = (int)rounded;
                if (iw == 0) continue;
                absSum += Math.Abs(iw);
                if (absSum > 120) return false;
                tapBuf[tapCount++] = new ConvolveTap(ky - offset.Y, kx - offset.X, (short)iw);
            }
        }

        if (tapCount == 0) return false;

        bool isCross5 = false;
        short centerW = 0, neighborW = 0;
        if (tapCount == 5 && offset.X == 1 && offset.Y == 1)
        {
            ReadOnlySpan<ConvolveTap> ts = MemoryMarshal.CreateReadOnlySpan(ref tapBuf[0], 5);
            if (ts[0].RowOffset == -1 && ts[0].ColOffset == 0 &&
                ts[1].RowOffset == 0 && ts[1].ColOffset == -1 &&
                ts[2].RowOffset == 0 && ts[2].ColOffset == 0 &&
                ts[3].RowOffset == 0 && ts[3].ColOffset == 1 &&
                ts[4].RowOffset == 1 && ts[4].ColOffset == 0 &&
                ts[0].Weight == ts[1].Weight &&
                ts[0].Weight == ts[3].Weight &&
                ts[0].Weight == ts[4].Weight)
            {
                isCross5 = true;
                centerW = ts[2].Weight;
                neighborW = ts[0].Weight;
            }
        }

        byte[] s = src.RgbaPixels;
        int anyAlpha = convolveAlpha ? 0 : (src.HasNonOpaqueAlpha ? 1 : 0);
        long totalPixels = (long)w * h;

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && totalPixels > 65_536 && Environment.ProcessorCount > 1)
        {
            anyAlpha = ProcessSimd3x3Parallel(s, dst, w, h, totalPixels, isCross5, kernel, gain, offset, tile, convolveAlpha, centerW, neighborW, in tapBuf, tapCount, anyAlpha);
            hasNonOpaqueAlpha = anyAlpha != 0;
            return true;
        }

        bool singleAlpha = isCross5
            ? ProcessSimd3x3Cross5Band(s, dst, w, h, 0, h, kernel, gain, offset, tile, convolveAlpha, centerW, neighborW)
            : ProcessSimd3x3Band(s, dst, w, h, 0, h, kernel, gain, offset, tile, convolveAlpha, in tapBuf, tapCount);
        hasNonOpaqueAlpha = (anyAlpha != 0) || (convolveAlpha && singleAlpha);
        return true;
    }

    private static int ProcessSimd3x3Parallel(
        byte[] s, byte[] dst, int w, int h, long totalPixels, bool isCross5,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha,
        short centerW, short neighborW, in ConvolveTapBuffer9 tapBuf, int tapCount, int anyAlpha)
    {
        ConvolveTapBuffer9 localTap = tapBuf;
        int bands = totalPixels <= 300_000
            ? Math.Min(4, Math.Max(1, h / 64))
            : Math.Min(Environment.ProcessorCount, Math.Max(4, h / 64));
        int bandRows = (h + bands - 1) / bands;
        int actualBands = (h + bandRows - 1) / bandRows;
        Parallel.For(0, actualBands, band =>
        {
            int y0 = band * bandRows;
            int y1 = Math.Min(h, y0 + bandRows);
            bool bandAlpha = isCross5
                ? ProcessSimd3x3Cross5Band(s, dst, w, h, y0, y1, kernel, gain, offset, tile, convolveAlpha, centerW, neighborW)
                : ProcessSimd3x3Band(s, dst, w, h, y0, y1, kernel, gain, offset, tile, convolveAlpha, in localTap, tapCount);
            if (convolveAlpha && bandAlpha) Interlocked.Exchange(ref anyAlpha, 1);
        });
        return anyAlpha;
    }

    private static bool ProcessSimd3x3Band(
        byte[] s, byte[] dst, int w, int h, int y0, int y1,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, in ConvolveTapBuffer9 tapBuf, int tapCount)
    {
        bool bandAlpha = false;
        for (int y = y0; y < y1; y++)
        {
            if (ProcessSimd3x3Row(s, dst, w, h, y, kernel, gain, offset, tile, convolveAlpha, in tapBuf, tapCount))
                bandAlpha = true;
        }
        return bandAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ProcessSimd3x3Cross5Band(
        byte[] s, byte[] dst, int w, int h, int y0, int y1,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, short centerW, short neighborW)
    {
        bool hasAlpha = false;
        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int rowStride = w << 2;
        bool negOneNeighbor = neighborW == -1;

        bool useAvx512 = Avx512BW.IsSupported && w - 2 >= 16;
        Vector512<uint> vRgbMask = Vector512.Create(0x00FFFFFFu);
        Vector512<uint> vAlphaMask = Vector512.Create(0xFF000000u);
        Vector512<byte> vZero = Vector512<byte>.Zero;
        Vector512<short> vWc = Vector512.Create(centerW);
        Vector512<short> vWn = Vector512.Create(neighborW);

        for (int y = y0; y < y1; y++)
        {
            if (!useAvx512 || y == 0 || y + 1 >= h)
            {
                if (ProcessSimd3x3Cross5Row(s, dst, w, h, y, kernel, gain, offset, tile, convolveAlpha, centerW, neighborW))
                    hasAlpha = true;
                continue;
            }

            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, 0, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            int rowBase = y * rowStride;
            if (convolveAlpha && Unsafe.Add(ref dRef, rowBase + 3) < 255) hasAlpha = true;

            int xIntEnd = w - 1;
            int px = 1;
            int lim32 = xIntEnd - 31;
            int lim16 = xIntEnd - 15;
            Vector512<uint> vAndAlpha = vAlphaMask;

            for (; px < lim32; px += 32)
            {
                int dstOff0 = rowBase + (px << 2);
                int dstOff1 = dstOff0 + 64;
                ConvolveCross5Vec16(ref sRef, ref dRef, dstOff0, rowStride, vZero, vWc, vWn, negOneNeighbor, convolveAlpha, vRgbMask, vAlphaMask, ref vAndAlpha);
                ConvolveCross5Vec16(ref sRef, ref dRef, dstOff1, rowStride, vZero, vWc, vWn, negOneNeighbor, convolveAlpha, vRgbMask, vAlphaMask, ref vAndAlpha);
            }
            for (; px < lim16; px += 16)
            {
                ConvolveCross5Vec16(ref sRef, ref dRef, rowBase + (px << 2), rowStride, vZero, vWc, vWn, negOneNeighbor, convolveAlpha, vRgbMask, vAlphaMask, ref vAndAlpha);
            }
            if (convolveAlpha && !Vector512.EqualsAll(vAndAlpha, vAlphaMask))
                hasAlpha = true;

            for (; px < xIntEnd; px++)
            {
                int o = rowBase + (px << 2);
                int ot = o - rowStride, ob = o + rowStride, ol = o - 4, or = o + 4;
                int sr = (Unsafe.Add(ref sRef, o) * centerW) + ((Unsafe.Add(ref sRef, ot) + Unsafe.Add(ref sRef, ob) + Unsafe.Add(ref sRef, ol) + Unsafe.Add(ref sRef, or)) * neighborW);
                int sg = (Unsafe.Add(ref sRef, o + 1) * centerW) + ((Unsafe.Add(ref sRef, ot + 1) + Unsafe.Add(ref sRef, ob + 1) + Unsafe.Add(ref sRef, ol + 1) + Unsafe.Add(ref sRef, or + 1)) * neighborW);
                int sb = (Unsafe.Add(ref sRef, o + 2) * centerW) + ((Unsafe.Add(ref sRef, ot + 2) + Unsafe.Add(ref sRef, ob + 2) + Unsafe.Add(ref sRef, ol + 2) + Unsafe.Add(ref sRef, or + 2)) * neighborW);
                Unsafe.Add(ref dRef, o) = (byte)(sr < 0 ? 0 : (sr > 255 ? 255 : sr));
                Unsafe.Add(ref dRef, o + 1) = (byte)(sg < 0 ? 0 : (sg > 255 ? 255 : sg));
                Unsafe.Add(ref dRef, o + 2) = (byte)(sb < 0 ? 0 : (sb > 255 ? 255 : sb));
                if (convolveAlpha)
                {
                    int sa = (Unsafe.Add(ref sRef, o + 3) * centerW) + ((Unsafe.Add(ref sRef, ot + 3) + Unsafe.Add(ref sRef, ob + 3) + Unsafe.Add(ref sRef, ol + 3) + Unsafe.Add(ref sRef, or + 3)) * neighborW);
                    byte ba = (byte)(sa < 0 ? 0 : (sa > 255 ? 255 : sa));
                    Unsafe.Add(ref dRef, o + 3) = ba;
                    if (ba < 255) hasAlpha = true;
                }
                else
                {
                    Unsafe.Add(ref dRef, o + 3) = Unsafe.Add(ref sRef, o + 3);
                }
            }

            if (w > 1)
            {
                MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, w - 1, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
                if (convolveAlpha && Unsafe.Add(ref dRef, rowBase + ((w - 1) << 2) + 3) < 255) hasAlpha = true;
            }
        }
        return hasAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConvolveCross5Vec16(
        ref byte sRef, ref byte dRef, int dstOff, int rowStride,
        Vector512<byte> vZero, Vector512<short> vWc, Vector512<short> vWn,
        bool negOneNeighbor, bool convolveAlpha,
        Vector512<uint> vRgbMask, Vector512<uint> vAlphaMask, ref Vector512<uint> vAndAlpha)
    {
        Vector512<byte> vC = Vector512.LoadUnsafe(ref sRef, (nuint)dstOff);
        Vector512<byte> vT = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff - rowStride));
        Vector512<byte> vB = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff + rowStride));
        Vector512<byte> vL = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff - 4));
        Vector512<byte> vR = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff + 4));

        Vector512<short> nLo = Avx512BW.Add(
            Avx512BW.Add(Avx512BW.UnpackLow(vT, vZero).AsInt16(), Avx512BW.UnpackLow(vB, vZero).AsInt16()),
            Avx512BW.Add(Avx512BW.UnpackLow(vL, vZero).AsInt16(), Avx512BW.UnpackLow(vR, vZero).AsInt16()));
        Vector512<short> nHi = Avx512BW.Add(
            Avx512BW.Add(Avx512BW.UnpackHigh(vT, vZero).AsInt16(), Avx512BW.UnpackHigh(vB, vZero).AsInt16()),
            Avx512BW.Add(Avx512BW.UnpackHigh(vL, vZero).AsInt16(), Avx512BW.UnpackHigh(vR, vZero).AsInt16()));

        Vector512<short> cLo = Avx512BW.MultiplyLow(Avx512BW.UnpackLow(vC, vZero).AsInt16(), vWc);
        Vector512<short> cHi = Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(vC, vZero).AsInt16(), vWc);

        Vector512<short> accLo = negOneNeighbor
            ? Avx512BW.Subtract(cLo, nLo)
            : Avx512BW.Add(cLo, Avx512BW.MultiplyLow(nLo, vWn));
        Vector512<short> accHi = negOneNeighbor
            ? Avx512BW.Subtract(cHi, nHi)
            : Avx512BW.Add(cHi, Avx512BW.MultiplyLow(nHi, vWn));

        Vector512<byte> res = Avx512BW.PackUnsignedSaturate(accLo, accHi);
        if (!convolveAlpha)
            res = Avx512F.Or(Avx512F.And(res.AsUInt32(), vRgbMask), Avx512F.And(vC.AsUInt32(), vAlphaMask)).AsByte();
        else
            vAndAlpha = Avx512F.And(vAndAlpha, res.AsUInt32());
        res.StoreUnsafe(ref dRef, (nuint)dstOff);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ProcessSimd3x3Cross5Row(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, short centerW, short neighborW)
    {
        bool interiorY = y >= 1 && y + 1 < h;
        int xIntStart = 1;
        int xIntEnd = interiorY ? Math.Max(1, w - 1) : 1;

        bool hasAlpha = false;
        if (xIntStart > 0)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, 0, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(y * w * 4) + 3] < 255) hasAlpha = true;
        }

        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int rowStride = w << 2;
        int rowBase = y * rowStride;
        int px = xIntStart;
        bool negOneNeighbor = neighborW == -1;

        if (Avx512BW.IsSupported && xIntEnd - px >= 16)
        {
            Vector512<uint> vRgbMask = Vector512.Create(0x00FFFFFFu);
            Vector512<uint> vAlphaMask = Vector512.Create(0xFF000000u);
            Vector512<uint> vAndAlpha = vAlphaMask;
            Vector512<byte> vZero = Vector512<byte>.Zero;
            Vector512<short> vWc = Vector512.Create(centerW);
            Vector512<short> vWn = Vector512.Create(neighborW);

            int lim16 = xIntEnd - 15;
            for (; px < lim16; px += 16)
            {
                int dstOff = rowBase + (px << 2);
                Vector512<byte> vC = Vector512.LoadUnsafe(ref sRef, (nuint)dstOff);
                Vector512<byte> vT = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff - rowStride));
                Vector512<byte> vB = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff + rowStride));
                Vector512<byte> vL = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff - 4));
                Vector512<byte> vR = Vector512.LoadUnsafe(ref sRef, (nuint)(dstOff + 4));

                Vector512<short> nLo = Avx512BW.Add(
                    Avx512BW.Add(Avx512BW.UnpackLow(vT, vZero).AsInt16(), Avx512BW.UnpackLow(vB, vZero).AsInt16()),
                    Avx512BW.Add(Avx512BW.UnpackLow(vL, vZero).AsInt16(), Avx512BW.UnpackLow(vR, vZero).AsInt16()));
                Vector512<short> nHi = Avx512BW.Add(
                    Avx512BW.Add(Avx512BW.UnpackHigh(vT, vZero).AsInt16(), Avx512BW.UnpackHigh(vB, vZero).AsInt16()),
                    Avx512BW.Add(Avx512BW.UnpackHigh(vL, vZero).AsInt16(), Avx512BW.UnpackHigh(vR, vZero).AsInt16()));

                Vector512<short> cLo = Avx512BW.MultiplyLow(Avx512BW.UnpackLow(vC, vZero).AsInt16(), vWc);
                Vector512<short> cHi = Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(vC, vZero).AsInt16(), vWc);

                Vector512<short> accLo = negOneNeighbor
                    ? Avx512BW.Subtract(cLo, nLo)
                    : Avx512BW.Add(cLo, Avx512BW.MultiplyLow(nLo, vWn));
                Vector512<short> accHi = negOneNeighbor
                    ? Avx512BW.Subtract(cHi, nHi)
                    : Avx512BW.Add(cHi, Avx512BW.MultiplyLow(nHi, vWn));

                Vector512<byte> res = Avx512BW.PackUnsignedSaturate(accLo, accHi);
                if (!convolveAlpha)
                    res = Avx512F.Or(Avx512F.And(res.AsUInt32(), vRgbMask), Avx512F.And(vC.AsUInt32(), vAlphaMask)).AsByte();
                else
                    vAndAlpha = Avx512F.And(vAndAlpha, res.AsUInt32());
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
            if (convolveAlpha && !Vector512.EqualsAll(vAndAlpha, vAlphaMask))
                hasAlpha = true;
        }
        else if (Avx2.IsSupported && xIntEnd - px >= 8)
        {
            Vector256<uint> vRgbMask = Vector256.Create(0x00FFFFFFu);
            Vector256<uint> vAlphaMask = Vector256.Create(0xFF000000u);
            Vector256<uint> vAndAlpha = vAlphaMask;
            Vector256<byte> vZero = Vector256<byte>.Zero;
            Vector256<short> vWc = Vector256.Create(centerW);
            Vector256<short> vWn = Vector256.Create(neighborW);

            int lim8 = xIntEnd - 7;
            for (; px < lim8; px += 8)
            {
                int dstOff = rowBase + (px << 2);
                Vector256<byte> vC = Vector256.LoadUnsafe(ref sRef, (nuint)dstOff);
                Vector256<byte> vT = Vector256.LoadUnsafe(ref sRef, (nuint)(dstOff - rowStride));
                Vector256<byte> vB = Vector256.LoadUnsafe(ref sRef, (nuint)(dstOff + rowStride));
                Vector256<byte> vL = Vector256.LoadUnsafe(ref sRef, (nuint)(dstOff - 4));
                Vector256<byte> vR = Vector256.LoadUnsafe(ref sRef, (nuint)(dstOff + 4));

                Vector256<short> nLo = Avx2.Add(
                    Avx2.Add(Avx2.UnpackLow(vT, vZero).AsInt16(), Avx2.UnpackLow(vB, vZero).AsInt16()),
                    Avx2.Add(Avx2.UnpackLow(vL, vZero).AsInt16(), Avx2.UnpackLow(vR, vZero).AsInt16()));
                Vector256<short> nHi = Avx2.Add(
                    Avx2.Add(Avx2.UnpackHigh(vT, vZero).AsInt16(), Avx2.UnpackHigh(vB, vZero).AsInt16()),
                    Avx2.Add(Avx2.UnpackHigh(vL, vZero).AsInt16(), Avx2.UnpackHigh(vR, vZero).AsInt16()));

                Vector256<short> cLo = Avx2.MultiplyLow(Avx2.UnpackLow(vC, vZero).AsInt16(), vWc);
                Vector256<short> cHi = Avx2.MultiplyLow(Avx2.UnpackHigh(vC, vZero).AsInt16(), vWc);

                Vector256<short> accLo = negOneNeighbor
                    ? Avx2.Subtract(cLo, nLo)
                    : Avx2.Add(cLo, Avx2.MultiplyLow(nLo, vWn));
                Vector256<short> accHi = negOneNeighbor
                    ? Avx2.Subtract(cHi, nHi)
                    : Avx2.Add(cHi, Avx2.MultiplyLow(nHi, vWn));

                Vector256<byte> res = Avx2.PackUnsignedSaturate(accLo, accHi);
                if (!convolveAlpha)
                    res = Avx2.Or(Avx2.And(res.AsUInt32(), vRgbMask), Avx2.And(vC.AsUInt32(), vAlphaMask)).AsByte();
                else
                    vAndAlpha = Avx2.And(vAndAlpha, res.AsUInt32());
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
            if (convolveAlpha && Avx2.MoveMask(Avx2.CompareEqual(vAndAlpha, vAlphaMask).AsByte()) != -1)
                hasAlpha = true;
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && xIntEnd - px >= 4)
        {
            px = ConvolveCross5Vector128Core(ref sRef, ref dRef, rowBase, rowStride, px, xIntEnd, centerW, neighborW, negOneNeighbor, convolveAlpha, ref hasAlpha);
        }

        for (; px < xIntEnd; px++)
        {
            int o = rowBase + (px << 2);
            int ot = o - rowStride, ob = o + rowStride, ol = o - 4, or = o + 4;
            int sr = (Unsafe.Add(ref sRef, o) * centerW) + ((Unsafe.Add(ref sRef, ot) + Unsafe.Add(ref sRef, ob) + Unsafe.Add(ref sRef, ol) + Unsafe.Add(ref sRef, or)) * neighborW);
            int sg = (Unsafe.Add(ref sRef, o + 1) * centerW) + ((Unsafe.Add(ref sRef, ot + 1) + Unsafe.Add(ref sRef, ob + 1) + Unsafe.Add(ref sRef, ol + 1) + Unsafe.Add(ref sRef, or + 1)) * neighborW);
            int sb = (Unsafe.Add(ref sRef, o + 2) * centerW) + ((Unsafe.Add(ref sRef, ot + 2) + Unsafe.Add(ref sRef, ob + 2) + Unsafe.Add(ref sRef, ol + 2) + Unsafe.Add(ref sRef, or + 2)) * neighborW);
            Unsafe.Add(ref dRef, o) = (byte)(sr < 0 ? 0 : (sr > 255 ? 255 : sr));
            Unsafe.Add(ref dRef, o + 1) = (byte)(sg < 0 ? 0 : (sg > 255 ? 255 : sg));
            Unsafe.Add(ref dRef, o + 2) = (byte)(sb < 0 ? 0 : (sb > 255 ? 255 : sb));
            if (convolveAlpha)
            {
                int sa = (Unsafe.Add(ref sRef, o + 3) * centerW) + ((Unsafe.Add(ref sRef, ot + 3) + Unsafe.Add(ref sRef, ob + 3) + Unsafe.Add(ref sRef, ol + 3) + Unsafe.Add(ref sRef, or + 3)) * neighborW);
                byte outA = (byte)(sa < 0 ? 0 : (sa > 255 ? 255 : sa));
                Unsafe.Add(ref dRef, o + 3) = outA;
                if (outA < 255) hasAlpha = true;
            }
            else
            {
                Unsafe.Add(ref dRef, o + 3) = Unsafe.Add(ref sRef, o + 3);
            }
        }

        for (int x = xIntEnd; x < w; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }

        return hasAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ProcessSimd3x3Row(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, in ConvolveTapBuffer9 taps, int tapCount)
    {
        bool interiorY = y >= offset.Y && y + (2 - offset.Y) < h;
        int xIntStart = Math.Clamp(offset.X, 0, w);
        int xIntEnd = interiorY ? Math.Max(xIntStart, w - Math.Max(0, 2 - offset.X)) : xIntStart;

        bool hasAlpha = false;
        for (int x = 0; x < xIntStart; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }

        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int rowBase = y * w * 4;
        int px = xIntStart;

        if (Avx512BW.IsSupported && xIntEnd - px >= 16)
        {
            Vector512<uint> vRgbMask = Vector512.Create(0x00FFFFFFu);
            Vector512<uint> vAlphaMask = Vector512.Create(0xFF000000u);
            Vector512<uint> vAndAlpha = vAlphaMask;
            Vector512<byte> vZero = Vector512<byte>.Zero;

            int lim16 = xIntEnd - 15;
            for (; px < lim16; px += 16)
            {
                int dstOff = rowBase + (px << 2);
                Vector512<short> accLo = Vector512<short>.Zero;
                Vector512<short> accHi = Vector512<short>.Zero;

                for (int t = 0; t < tapCount; t++)
                {
                    ConvolveTap tap = taps[t];
                    int tapOff = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                    Vector512<byte> vSrc = Vector512.LoadUnsafe(ref sRef, (nuint)tapOff);
                    Vector512<short> vW = Vector512.Create(tap.Weight);
                    accLo = Avx512BW.Add(accLo, Avx512BW.MultiplyLow(Avx512BW.UnpackLow(vSrc, vZero).AsInt16(), vW));
                    accHi = Avx512BW.Add(accHi, Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(vSrc, vZero).AsInt16(), vW));
                }

                Vector512<byte> res = Avx512BW.PackUnsignedSaturate(accLo, accHi);
                if (!convolveAlpha)
                {
                    Vector512<uint> orig = Vector512.LoadUnsafe(ref sRef, (nuint)dstOff).AsUInt32();
                    res = Avx512F.Or(Avx512F.And(res.AsUInt32(), vRgbMask), Avx512F.And(orig, vAlphaMask)).AsByte();
                }
                else
                {
                    vAndAlpha = Avx512F.And(vAndAlpha, res.AsUInt32());
                }
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
            if (convolveAlpha && !Vector512.EqualsAll(vAndAlpha, vAlphaMask))
                hasAlpha = true;
        }
        else if (Avx2.IsSupported && xIntEnd - px >= 8)
        {
            Vector256<uint> vRgbMask = Vector256.Create(0x00FFFFFFu);
            Vector256<uint> vAlphaMask = Vector256.Create(0xFF000000u);
            Vector256<uint> vAndAlpha = vAlphaMask;
            Vector256<byte> vZero = Vector256<byte>.Zero;

            int lim8 = xIntEnd - 7;
            for (; px < lim8; px += 8)
            {
                int dstOff = rowBase + (px << 2);
                Vector256<short> accLo = Vector256<short>.Zero;
                Vector256<short> accHi = Vector256<short>.Zero;

                for (int t = 0; t < tapCount; t++)
                {
                    ConvolveTap tap = taps[t];
                    int tapOff = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                    Vector256<byte> vSrc = Vector256.LoadUnsafe(ref sRef, (nuint)tapOff);
                    Vector256<short> vW = Vector256.Create(tap.Weight);
                    accLo = Avx2.Add(accLo, Avx2.MultiplyLow(Avx2.UnpackLow(vSrc, vZero).AsInt16(), vW));
                    accHi = Avx2.Add(accHi, Avx2.MultiplyLow(Avx2.UnpackHigh(vSrc, vZero).AsInt16(), vW));
                }

                Vector256<byte> res = Avx2.PackUnsignedSaturate(accLo, accHi);
                if (!convolveAlpha)
                {
                    Vector256<uint> orig = Vector256.LoadUnsafe(ref sRef, (nuint)dstOff).AsUInt32();
                    res = Avx2.Or(Avx2.And(res.AsUInt32(), vRgbMask), Avx2.And(orig, vAlphaMask)).AsByte();
                }
                else
                {
                    vAndAlpha = Avx2.And(vAndAlpha, res.AsUInt32());
                }
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
            if (convolveAlpha && Avx2.MoveMask(Avx2.CompareEqual(vAndAlpha, vAlphaMask).AsByte()) != -1)
                hasAlpha = true;
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && xIntEnd - px >= 4)
        {
            px = ConvolveGeneral3x3Vector128Core(ref sRef, ref dRef, rowBase, w, px, xIntEnd, in taps, tapCount, convolveAlpha, ref hasAlpha);
        }

        for (; px < xIntEnd; px++)
        {
            int sr = 0, sg = 0, sb = 0, sa = 0;
            int dstOff = rowBase + (px << 2);
            for (int t = 0; t < tapCount; t++)
            {
                ConvolveTap tap = taps[t];
                int si = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                short wgt = tap.Weight;
                sr += Unsafe.Add(ref sRef, si) * wgt;
                sg += Unsafe.Add(ref sRef, si + 1) * wgt;
                sb += Unsafe.Add(ref sRef, si + 2) * wgt;
                if (convolveAlpha) sa += Unsafe.Add(ref sRef, si + 3) * wgt;
            }
            Unsafe.Add(ref dRef, dstOff) = (byte)(sr < 0 ? 0 : (sr > 255 ? 255 : sr));
            Unsafe.Add(ref dRef, dstOff + 1) = (byte)(sg < 0 ? 0 : (sg > 255 ? 255 : sg));
            Unsafe.Add(ref dRef, dstOff + 2) = (byte)(sb < 0 ? 0 : (sb > 255 ? 255 : sb));
            byte outA = convolveAlpha
                ? (byte)(sa < 0 ? 0 : (sa > 255 ? 255 : sa))
                : Unsafe.Add(ref sRef, dstOff + 3);
            Unsafe.Add(ref dRef, dstOff + 3) = outA;
            if (convolveAlpha && outA < 255) hasAlpha = true;
        }

        for (int x = xIntEnd; x < w; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }

        return hasAlpha;
    }

    internal static bool ProcessSimd3x3Cross5RowForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, short centerW, short neighborW) =>
        ProcessSimd3x3Cross5Row(s, dst, w, h, y, kernel, gain, offset, tile, convolveAlpha, centerW, neighborW);

    internal static bool ProcessSimd3x3Cross5RowVector128ForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha, short centerW, short neighborW)
    {
        if (w <= 0 || h <= 0 || (uint)y >= (uint)h || (long)w * h * 4 > s.Length || (long)w * h * 4 > dst.Length)
            throw new ArgumentOutOfRangeException(nameof(y), "Invalid convolution buffer bounds.");

        bool interiorY = y >= 1 && y + 1 < h;
        int xIntStart = 1;
        int xIntEnd = interiorY ? Math.Max(1, w - 1) : 1;
        bool hasAlpha = false;
        MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, 0, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
        if (convolveAlpha && dst[(y * w * 4) + 3] < 255) hasAlpha = true;

        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int rowStride = w << 2;
        int rowBase = y * rowStride;
        int px = xIntStart;
        bool negOneNeighbor = neighborW == -1;

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && xIntEnd - px >= 4)
            px = ConvolveCross5Vector128Core(ref sRef, ref dRef, rowBase, rowStride, px, xIntEnd, centerW, neighborW, negOneNeighbor, convolveAlpha, ref hasAlpha);

        for (; px < xIntEnd; px++)
        {
            int o = rowBase + (px << 2);
            int ot = o - rowStride, ob = o + rowStride, ol = o - 4, or = o + 4;
            int sr = (Unsafe.Add(ref sRef, o) * centerW) + ((Unsafe.Add(ref sRef, ot) + Unsafe.Add(ref sRef, ob) + Unsafe.Add(ref sRef, ol) + Unsafe.Add(ref sRef, or)) * neighborW);
            int sg = (Unsafe.Add(ref sRef, o + 1) * centerW) + ((Unsafe.Add(ref sRef, ot + 1) + Unsafe.Add(ref sRef, ob + 1) + Unsafe.Add(ref sRef, ol + 1) + Unsafe.Add(ref sRef, or + 1)) * neighborW);
            int sb = (Unsafe.Add(ref sRef, o + 2) * centerW) + ((Unsafe.Add(ref sRef, ot + 2) + Unsafe.Add(ref sRef, ob + 2) + Unsafe.Add(ref sRef, ol + 2) + Unsafe.Add(ref sRef, or + 2)) * neighborW);
            Unsafe.Add(ref dRef, o) = (byte)(sr < 0 ? 0 : (sr > 255 ? 255 : sr));
            Unsafe.Add(ref dRef, o + 1) = (byte)(sg < 0 ? 0 : (sg > 255 ? 255 : sg));
            Unsafe.Add(ref dRef, o + 2) = (byte)(sb < 0 ? 0 : (sb > 255 ? 255 : sb));
            if (convolveAlpha)
            {
                int sa = (Unsafe.Add(ref sRef, o + 3) * centerW) + ((Unsafe.Add(ref sRef, ot + 3) + Unsafe.Add(ref sRef, ob + 3) + Unsafe.Add(ref sRef, ol + 3) + Unsafe.Add(ref sRef, or + 3)) * neighborW);
                byte outA = (byte)(sa < 0 ? 0 : (sa > 255 ? 255 : sa));
                Unsafe.Add(ref dRef, o + 3) = outA;
                if (outA < 255) hasAlpha = true;
            }
            else
            {
                Unsafe.Add(ref dRef, o + 3) = Unsafe.Add(ref sRef, o + 3);
            }
        }

        for (int x = xIntEnd; x < w; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }
        return hasAlpha;
    }

    internal static bool ProcessSimd3x3GeneralRowForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha)
    {
        if (!TryBuildConvolveTaps(kernel, gain, offset, out ConvolveTapBuffer9 taps, out int tapCount))
            throw new ArgumentException("Kernel is not compatible with integer 3x3 SIMD path.");
        return ProcessSimd3x3Row(s, dst, w, h, y, kernel, gain, offset, tile, convolveAlpha, in taps, tapCount);
    }

    internal static bool ProcessSimd3x3GeneralRowVector128ForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha)
    {
        if (w <= 0 || h <= 0 || (uint)y >= (uint)h || (long)w * h * 4 > s.Length || (long)w * h * 4 > dst.Length)
            throw new ArgumentOutOfRangeException(nameof(y), "Invalid convolution buffer bounds.");
        if (!TryBuildConvolveTaps(kernel, gain, offset, out ConvolveTapBuffer9 taps, out int tapCount))
            throw new ArgumentException("Kernel is not compatible with integer 3x3 SIMD path.");

        bool interiorY = y >= offset.Y && y + (2 - offset.Y) < h;
        int xIntStart = Math.Clamp(offset.X, 0, w);
        int xIntEnd = interiorY ? Math.Max(xIntStart, w - Math.Max(0, 2 - offset.X)) : xIntStart;
        bool hasAlpha = false;
        for (int x = 0; x < xIntStart; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }

        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int rowBase = y * w * 4;
        int px = xIntStart;

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && xIntEnd - px >= 4)
            px = ConvolveGeneral3x3Vector128Core(ref sRef, ref dRef, rowBase, w, px, xIntEnd, in taps, tapCount, convolveAlpha, ref hasAlpha);

        for (; px < xIntEnd; px++)
        {
            int sr = 0, sg = 0, sb = 0, sa = 0;
            int dstOff = rowBase + (px << 2);
            for (int t = 0; t < tapCount; t++)
            {
                ConvolveTap tap = taps[t];
                int si = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                short wgt = tap.Weight;
                sr += Unsafe.Add(ref sRef, si) * wgt;
                sg += Unsafe.Add(ref sRef, si + 1) * wgt;
                sb += Unsafe.Add(ref sRef, si + 2) * wgt;
                if (convolveAlpha) sa += Unsafe.Add(ref sRef, si + 3) * wgt;
            }
            Unsafe.Add(ref dRef, dstOff) = (byte)(sr < 0 ? 0 : (sr > 255 ? 255 : sr));
            Unsafe.Add(ref dRef, dstOff + 1) = (byte)(sg < 0 ? 0 : (sg > 255 ? 255 : sg));
            Unsafe.Add(ref dRef, dstOff + 2) = (byte)(sb < 0 ? 0 : (sb > 255 ? 255 : sb));
            byte outA = convolveAlpha
                ? (byte)(sa < 0 ? 0 : (sa > 255 ? 255 : sa))
                : Unsafe.Add(ref sRef, dstOff + 3);
            Unsafe.Add(ref dRef, dstOff + 3) = outA;
            if (convolveAlpha && outA < 255) hasAlpha = true;
        }

        for (int x = xIntEnd; x < w; x++)
        {
            MatrixConvolutionImageFilter.ConvolveBoundaryPixel(s, dst, w, h, x, y, 3, 3, kernel, gain, 0f, offset, tile, convolveAlpha);
            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255) hasAlpha = true;
        }
        return hasAlpha;
    }

    private static bool TryBuildConvolveTaps(float[] kernel, float gain, PointI offset, out ConvolveTapBuffer9 tapBuf, out int tapCount)
    {
        tapBuf = default;
        tapCount = 0;
        if (kernel.Length < 9 || !float.IsFinite(gain))
            return false;

        int absSum = 0;
        for (int ky = 0; ky < 3; ky++)
        {
            for (int kx = 0; kx < 3; kx++)
            {
                float eff = kernel[(ky * 3) + kx] * gain;
                float rounded = MathF.Round(eff);
                if (!float.IsFinite(eff) || MathF.Abs(eff - rounded) > 1e-4f)
                    return false;
                int iw = (int)rounded;
                if (iw == 0) continue;
                absSum += Math.Abs(iw);
                if (absSum > 120) return false;
                tapBuf[tapCount++] = new ConvolveTap(ky - offset.Y, kx - offset.X, (short)iw);
            }
        }
        return tapCount > 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ConvolveCross5Vector128Core(
        ref byte sRef, ref byte dRef, int rowBase, int rowStride, int px, int xIntEnd,
        short centerW, short neighborW, bool negOneNeighbor, bool convolveAlpha, ref bool hasAlpha)
    {
        Vector128<uint> vRgbMask = Vector128.Create(0x00FFFFFFu);
        Vector128<uint> vAlphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> vAndAlpha = vAlphaMask;
        Vector128<byte> vZero = Vector128<byte>.Zero;
        Vector128<short> vWc = Vector128.Create(centerW);
        Vector128<short> vWn = Vector128.Create(neighborW);
        int lim4 = xIntEnd - 3;

        for (; px < lim4; px += 4)
        {
            int dstOff = rowBase + (px << 2);
            Vector128<byte> vC = Vector128.LoadUnsafe(ref sRef, (nuint)dstOff);
            Vector128<byte> vT = Vector128.LoadUnsafe(ref sRef, (nuint)(dstOff - rowStride));
            Vector128<byte> vB = Vector128.LoadUnsafe(ref sRef, (nuint)(dstOff + rowStride));
            Vector128<byte> vL = Vector128.LoadUnsafe(ref sRef, (nuint)(dstOff - 4));
            Vector128<byte> vR = Vector128.LoadUnsafe(ref sRef, (nuint)(dstOff + 4));

            Vector128<byte> res;
            if (Sse2.IsSupported)
            {
                Vector128<short> nLo = Sse2.Add(
                    Sse2.Add(Sse2.UnpackLow(vT, vZero).AsInt16(), Sse2.UnpackLow(vB, vZero).AsInt16()),
                    Sse2.Add(Sse2.UnpackLow(vL, vZero).AsInt16(), Sse2.UnpackLow(vR, vZero).AsInt16()));
                Vector128<short> nHi = Sse2.Add(
                    Sse2.Add(Sse2.UnpackHigh(vT, vZero).AsInt16(), Sse2.UnpackHigh(vB, vZero).AsInt16()),
                    Sse2.Add(Sse2.UnpackHigh(vL, vZero).AsInt16(), Sse2.UnpackHigh(vR, vZero).AsInt16()));
                Vector128<short> cLo = Sse2.MultiplyLow(Sse2.UnpackLow(vC, vZero).AsInt16(), vWc);
                Vector128<short> cHi = Sse2.MultiplyLow(Sse2.UnpackHigh(vC, vZero).AsInt16(), vWc);
                Vector128<short> accLo = negOneNeighbor ? Sse2.Subtract(cLo, nLo) : Sse2.Add(cLo, Sse2.MultiplyLow(nLo, vWn));
                Vector128<short> accHi = negOneNeighbor ? Sse2.Subtract(cHi, nHi) : Sse2.Add(cHi, Sse2.MultiplyLow(nHi, vWn));
                res = Sse2.PackUnsignedSaturate(accLo, accHi);
            }
            else
            {
                Vector128<short> nLo = (Vector128.WidenLower(vT).AsInt16() + Vector128.WidenLower(vB).AsInt16()) +
                                       (Vector128.WidenLower(vL).AsInt16() + Vector128.WidenLower(vR).AsInt16());
                Vector128<short> nHi = (Vector128.WidenUpper(vT).AsInt16() + Vector128.WidenUpper(vB).AsInt16()) +
                                       (Vector128.WidenUpper(vL).AsInt16() + Vector128.WidenUpper(vR).AsInt16());
                Vector128<short> cLo = Vector128.WidenLower(vC).AsInt16() * vWc;
                Vector128<short> cHi = Vector128.WidenUpper(vC).AsInt16() * vWc;
                Vector128<short> accLo = negOneNeighbor ? (cLo - nLo) : (cLo + (nLo * vWn));
                Vector128<short> accHi = negOneNeighbor ? (cHi - nHi) : (cHi + (nHi * vWn));
                res = Vector128.NarrowWithSaturation(
                    Vector128.Max(accLo, Vector128<short>.Zero).AsUInt16(),
                    Vector128.Max(accHi, Vector128<short>.Zero).AsUInt16());
            }

            if (!convolveAlpha)
                res = ((res.AsUInt32() & vRgbMask) | (vC.AsUInt32() & vAlphaMask)).AsByte();
            else
                vAndAlpha &= res.AsUInt32();
            res.StoreUnsafe(ref dRef, (nuint)dstOff);
        }

        if (convolveAlpha && !Vector128.EqualsAll(vAndAlpha, vAlphaMask))
            hasAlpha = true;

        return px;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ConvolveGeneral3x3Vector128Core(
        ref byte sRef, ref byte dRef, int rowBase, int w, int px, int xIntEnd,
        in ConvolveTapBuffer9 taps, int tapCount, bool convolveAlpha, ref bool hasAlpha)
    {
        Vector128<uint> vRgbMask = Vector128.Create(0x00FFFFFFu);
        Vector128<uint> vAlphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> vAndAlpha = vAlphaMask;
        Vector128<byte> vZero = Vector128<byte>.Zero;
        int lim4 = xIntEnd - 3;

        for (; px < lim4; px += 4)
        {
            int dstOff = rowBase + (px << 2);
            Vector128<short> accLo = Vector128<short>.Zero;
            Vector128<short> accHi = Vector128<short>.Zero;

            if (Sse2.IsSupported)
            {
                for (int t = 0; t < tapCount; t++)
                {
                    ConvolveTap tap = taps[t];
                    int tapOff = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                    Vector128<byte> vSrc = Vector128.LoadUnsafe(ref sRef, (nuint)tapOff);
                    Vector128<short> vW = Vector128.Create(tap.Weight);
                    accLo = Sse2.Add(accLo, Sse2.MultiplyLow(Sse2.UnpackLow(vSrc, vZero).AsInt16(), vW));
                    accHi = Sse2.Add(accHi, Sse2.MultiplyLow(Sse2.UnpackHigh(vSrc, vZero).AsInt16(), vW));
                }

                Vector128<byte> res = Sse2.PackUnsignedSaturate(accLo, accHi);
                if (!convolveAlpha)
                {
                    Vector128<uint> orig = Vector128.LoadUnsafe(ref sRef, (nuint)dstOff).AsUInt32();
                    res = ((res.AsUInt32() & vRgbMask) | (orig & vAlphaMask)).AsByte();
                }
                else
                {
                    vAndAlpha &= res.AsUInt32();
                }
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
            else
            {
                for (int t = 0; t < tapCount; t++)
                {
                    ConvolveTap tap = taps[t];
                    int tapOff = dstOff + (((tap.RowOffset * w) + tap.ColOffset) << 2);
                    Vector128<byte> vSrc = Vector128.LoadUnsafe(ref sRef, (nuint)tapOff);
                    Vector128<short> vW = Vector128.Create(tap.Weight);
                    accLo += Vector128.WidenLower(vSrc).AsInt16() * vW;
                    accHi += Vector128.WidenUpper(vSrc).AsInt16() * vW;
                }

                Vector128<byte> res = Vector128.NarrowWithSaturation(
                    Vector128.Max(accLo, Vector128<short>.Zero).AsUInt16(),
                    Vector128.Max(accHi, Vector128<short>.Zero).AsUInt16());
                if (!convolveAlpha)
                {
                    Vector128<uint> orig = Vector128.LoadUnsafe(ref sRef, (nuint)dstOff).AsUInt32();
                    res = ((res.AsUInt32() & vRgbMask) | (orig & vAlphaMask)).AsByte();
                }
                else
                {
                    vAndAlpha &= res.AsUInt32();
                }
                res.StoreUnsafe(ref dRef, (nuint)dstOff);
            }
        }

        if (convolveAlpha && !Vector128.EqualsAll(vAndAlpha, vAlphaMask))
            hasAlpha = true;

        return px;
    }
}
