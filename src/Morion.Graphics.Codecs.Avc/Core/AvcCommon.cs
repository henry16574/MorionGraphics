using System.Runtime.CompilerServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>H.264 4:2:0 重建影格緩衝區（含每個 4×4 區塊非零係數計數與巨集區塊運動向量資訊）。</summary>
internal sealed class AvcFrameBuffer
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int MbWidth { get; private set; }
    public int MbHeight { get; private set; }
    public int LumaStride => MbWidth * 16;
    public int ChromaStride => MbWidth * 8;
    public int CodedWidth => MbWidth * 16;
    public int CodedHeight => MbHeight * 16;

    public byte[] Y { get; private set; } = [];
    public byte[] Cb { get; private set; } = [];
    public byte[] Cr { get; private set; } = [];

    // Per-4x4 block non-zero coeff count for CAVLC nC derivation.
    public byte[] NzY { get; private set; } = [];
    public byte[] NzCb { get; private set; } = [];
    public byte[] NzCr { get; private set; } = [];

    // Per-MB metadata for MV prediction and deblocking filter.
    public int[] MvX { get; private set; } = [];
    public int[] MvY { get; private set; } = [];
    public byte[] MbIsIntra { get; private set; } = [];
    public byte[] MbQp { get; private set; } = [];
    public byte[] MbHasResidual { get; private set; } = [];

    public void EnsureSize(int codedWidth, int codedHeight)
    {
        int mbW = codedWidth >> 4;
        int mbH = codedHeight >> 4;
        if (MbWidth == mbW && MbHeight == mbH && Y.Length >= codedWidth * codedHeight)
            return;

        Width = codedWidth;
        Height = codedHeight;
        MbWidth = mbW;
        MbHeight = mbH;
        int lumaLen = codedWidth * codedHeight;
        int chromaLen = (codedWidth >> 1) * (codedHeight >> 1);
        int mbCount = mbW * mbH;
        Y = new byte[lumaLen];
        Cb = new byte[chromaLen];
        Cr = new byte[chromaLen];
        NzY = new byte[mbW * 4 * mbH * 4];
        NzCb = new byte[mbW * 2 * mbH * 2];
        NzCr = new byte[mbW * 2 * mbH * 2];
        MvX = new int[mbCount];
        MvY = new int[mbCount];
        MbIsIntra = new byte[mbCount];
        MbQp = new byte[mbCount];
        MbHasResidual = new byte[mbCount];
    }

    public void CopyPixelsFrom(AvcFrameBuffer src)
    {
        EnsureSize(src.CodedWidth, src.CodedHeight);
        src.Y.AsSpan(0, Y.Length).CopyTo(Y);
        src.Cb.AsSpan(0, Cb.Length).CopyTo(Cb);
        src.Cr.AsSpan(0, Cr.Length).CopyTo(Cr);
        src.MvX.AsSpan(0, MvX.Length).CopyTo(MvX);
        src.MvY.AsSpan(0, MvY.Length).CopyTo(MvY);
        src.MbIsIntra.AsSpan(0, MbIsIntra.Length).CopyTo(MbIsIntra);
    }

    public void ClearMetadata()
    {
        NzY.AsSpan().Clear();
        NzCb.AsSpan().Clear();
        NzCr.AsSpan().Clear();
        MvX.AsSpan().Clear();
        MvY.AsSpan().Clear();
        MbIsIntra.AsSpan().Clear();
        MbQp.AsSpan().Clear();
        MbHasResidual.AsSpan().Clear();
    }

    public int GetNcY(int blkX, int blkY)
    {
        int stride = MbWidth * 4;
        bool hasA = blkX > 0;
        bool hasB = blkY > 0;
        if (hasA && hasB) return (NzY[blkY * stride + blkX - 1] + NzY[(blkY - 1) * stride + blkX] + 1) >> 1;
        if (hasA) return NzY[blkY * stride + blkX - 1];
        if (hasB) return NzY[(blkY - 1) * stride + blkX];
        return 0;
    }

    public int GetNcChroma(byte[] nz, int blkX, int blkY)
    {
        int stride = MbWidth * 2;
        bool hasA = blkX > 0;
        bool hasB = blkY > 0;
        if (hasA && hasB) return (nz[blkY * stride + blkX - 1] + nz[(blkY - 1) * stride + blkX] + 1) >> 1;
        if (hasA) return nz[blkY * stride + blkX - 1];
        if (hasB) return nz[(blkY - 1) * stride + blkX];
        return 0;
    }

    public void SetMbNzZero(int mbX, int mbY)
    {
        int yStr = MbWidth * 4;
        int cStr = MbWidth * 2;
        for (int r = 0; r < 4; r++)
        {
            int yo = (mbY * 4 + r) * yStr + mbX * 4;
            NzY[yo] = 0;
            NzY[yo + 1] = 0;
            NzY[yo + 2] = 0;
            NzY[yo + 3] = 0;
        }
        for (int r = 0; r < 2; r++)
        {
            int co = (mbY * 2 + r) * cStr + mbX * 2;
            NzCb[co] = 0;
            NzCb[co + 1] = 0;
            NzCr[co] = 0;
            NzCr[co + 1] = 0;
        }
    }

    public void SetMbNzIpcM(int mbX, int mbY)
    {
        int yStr = MbWidth * 4;
        int cStr = MbWidth * 2;
        for (int r = 0; r < 4; r++)
        {
            int yo = (mbY * 4 + r) * yStr + mbX * 4;
            NzY[yo] = 16;
            NzY[yo + 1] = 16;
            NzY[yo + 2] = 16;
            NzY[yo + 3] = 16;
        }
        for (int r = 0; r < 2; r++)
        {
            int co = (mbY * 2 + r) * cStr + mbX * 2;
            NzCb[co] = 16;
            NzCb[co + 1] = 16;
            NzCr[co] = 16;
            NzCr[co + 1] = 16;
        }
    }
}

/// <summary>BT.601 全域／有限範圍色彩轉換、Intra 預測、MV 中值預測與 H.264 標準去區塊濾波。</summary>
internal static class AvcCommon
{
    /// <summary>將 4×4 區塊線性索引對應至 16×16 巨集區塊內之區塊座標 (bx, by)（ITU-T H.264 8×8 區塊掃描順序）。</summary>
    public static ReadOnlySpan<byte> Block4x4X => [0, 1, 0, 1, 2, 3, 2, 3, 0, 1, 0, 1, 2, 3, 2, 3];
    public static ReadOnlySpan<byte> Block4x4Y => [0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 3, 3, 2, 2, 3, 3];

    /// <summary>RGB/RGBA/BGRA/BGR/Gray 轉 BT.601 YCbCr 4:2:0（邊界重複填補至 16 的倍數）。</summary>
    public static bool ConvertToYuv420(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        int width,
        int height,
        bool fullRange,
        AvcFrameBuffer dst)
    {
        if (width <= 0 || height <= 0 || rowBytes < 0)
            return false;

        int bpp = format switch
        {
            PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x => 4,
            PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
            PixelFormat.Gray8 => 1,
            _ => 0
        };
        if (bpp == 0)
            return false;
        long minRowLong = (long)width * bpp;
        if (minRowLong > int.MaxValue)
            return false;
        int minRow = (int)minRowLong;
        int stride = rowBytes == 0 ? minRow : rowBytes;
        if (stride < minRow || pixels.Length < (long)(height - 1) * stride + minRow)
            return false;

        int cw = dst.CodedWidth;
        int ch = dst.CodedHeight;
        int lumaStr = dst.LumaStride;
        int chromaStr = dst.ChromaStride;
        bool isPacked4 = bpp == 4;
        bool swapRb = format == PixelFormat.Bgra8888;

        for (int y = 0; y < ch; y++)
        {
            int sy = Math.Min(y, height - 1);
            int rowOff = sy * stride;
            int yOff = y * lumaStr;
            int xStart = 0;
            if (isPacked4)
            {
                xStart = AvcSimdKernels.ConvertPacked4ToLumaRow(
                    pixels.Slice(rowOff, minRow),
                    dst.Y.AsSpan(yOff, cw),
                    width,
                    swapRb,
                    fullRange);
            }
            for (int x = xStart; x < cw; x++)
            {
                int sx = Math.Min(x, width - 1);
                ReadRgb(pixels, rowOff + sx * bpp, format, out int r, out int g, out int b);
                dst.Y[yOff + x] = fullRange
                    ? ClampByte((77 * r + 150 * g + 29 * b + 128) >> 8)
                    : ClampByte(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
            }
        }

        int halfW = cw >> 1;
        int halfH = ch >> 1;
        int srcHalfW = width >> 1;
        for (int cy = 0; cy < halfH; cy++)
        {
            int sy0 = Math.Min(cy * 2, height - 1);
            int sy1 = Math.Min(cy * 2 + 1, height - 1);
            int cOff = cy * chromaStr;
            int cxStart = 0;
            if (isPacked4 && srcHalfW >= 4)
            {
                cxStart = AvcSimdKernels.ConvertPacked4ToChromaRow(
                    pixels.Slice(sy0 * stride, minRow),
                    pixels.Slice(sy1 * stride, minRow),
                    dst.Cb.AsSpan(cOff, halfW),
                    dst.Cr.AsSpan(cOff, halfW),
                    srcHalfW,
                    swapRb,
                    fullRange);
            }
            for (int cx = cxStart; cx < halfW; cx++)
            {
                int sx0 = Math.Min(cx * 2, width - 1);
                int sx1 = Math.Min(cx * 2 + 1, width - 1);
                ReadRgb(pixels, sy0 * stride + sx0 * bpp, format, out int r0, out int g0, out int b0);
                ReadRgb(pixels, sy0 * stride + sx1 * bpp, format, out int r1, out int g1, out int b1);
                ReadRgb(pixels, sy1 * stride + sx0 * bpp, format, out int r2, out int g2, out int b2);
                ReadRgb(pixels, sy1 * stride + sx1 * bpp, format, out int r3, out int g3, out int b3);
                int r = (r0 + r1 + r2 + r3 + 2) >> 2;
                int g = (g0 + g1 + g2 + g3 + 2) >> 2;
                int b = (b0 + b1 + b2 + b3 + 2) >> 2;
                if (fullRange)
                {
                    dst.Cb[cOff + cx] = ClampByte(((-43 * r - 85 * g + 128 * b + 128) >> 8) + 128);
                    dst.Cr[cOff + cx] = ClampByte(((128 * r - 107 * g - 21 * b + 128) >> 8) + 128);
                }
                else
                {
                    dst.Cb[cOff + cx] = ClampByte(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    dst.Cr[cOff + cx] = ClampByte(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        }
        return true;
    }

    /// <summary>BT.601 YCbCr 4:2:0 寫出至目標像素緩衝（支援 RGBA8888 / BGRA8888 / BGR888 / RGB888 / Gray8）。</summary>
    public static bool ConvertYuv420ToPixels(
        AvcFrameBuffer src,
        int cropLeft,
        int cropTop,
        int outWidth,
        int outHeight,
        bool fullRange,
        Span<byte> dst,
        PixelFormat format,
        int rowBytes)
    {
        if (outWidth <= 0 || outHeight <= 0 || rowBytes < 0 || cropLeft < 0 || cropTop < 0)
            return false;
        if (outWidth > src.CodedWidth - cropLeft || outHeight > src.CodedHeight - cropTop)
            return false;

        int bpp = format switch
        {
            PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x => 4,
            PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
            PixelFormat.Gray8 => 1,
            _ => 0
        };
        if (bpp == 0)
            return false;
        long minRowLong = (long)outWidth * bpp;
        if (minRowLong > int.MaxValue)
            return false;
        int minRow = (int)minRowLong;
        int stride = rowBytes == 0 ? minRow : rowBytes;
        if (stride < minRow || dst.Length < (long)(outHeight - 1) * stride + minRow)
            return false;

        int lumaStr = src.LumaStride;
        int chromaStr = src.ChromaStride;
        bool isPacked4 = bpp == 4 && (cropLeft & 1) == 0;
        bool swapRb = format == PixelFormat.Bgra8888;
        int cropChromaLeft = cropLeft >> 1;

        for (int y = 0; y < outHeight; y++)
        {
            int sy = cropTop + y;
            int yRow = sy * lumaStr;
            int cRow = (sy >> 1) * chromaStr;
            int dstOff = y * stride;
            int xStart = 0;
            if (isPacked4)
            {
                xStart = AvcSimdKernels.ConvertYuvRowToPacked4(
                    src.Y.AsSpan(yRow + cropLeft, outWidth),
                    src.Cb.AsSpan(cRow + cropChromaLeft, (outWidth + 1) >> 1),
                    src.Cr.AsSpan(cRow + cropChromaLeft, (outWidth + 1) >> 1),
                    dst.Slice(dstOff, minRow),
                    outWidth,
                    swapRb,
                    fullRange);
            }
            for (int x = xStart; x < outWidth; x++)
            {
                int sx = cropLeft + x;
                int yv = src.Y[yRow + sx];
                int cb = src.Cb[cRow + (sx >> 1)] - 128;
                int cr = src.Cr[cRow + (sx >> 1)] - 128;

                int r, g, b;
                if (fullRange)
                {
                    r = yv + ((359 * cr + 128) >> 8);
                    g = yv - ((88 * cb + 183 * cr + 128) >> 8);
                    b = yv + ((454 * cb + 128) >> 8);
                }
                else
                {
                    int yc = Math.Max(0, yv - 16) * 298;
                    r = (yc + 409 * cr + 128) >> 8;
                    g = (yc - 100 * cb - 208 * cr + 128) >> 8;
                    b = (yc + 516 * cb + 128) >> 8;
                }

                byte rb = ClampByte(r);
                byte gb = ClampByte(g);
                byte bb = ClampByte(b);
                int o = dstOff + x * bpp;
                switch (format)
                {
                    case PixelFormat.Rgba8888:
                    case PixelFormat.Rgb888x:
                        dst[o] = rb; dst[o + 1] = gb; dst[o + 2] = bb; dst[o + 3] = 255;
                        break;
                    case PixelFormat.Bgra8888:
                        dst[o] = bb; dst[o + 1] = gb; dst[o + 2] = rb; dst[o + 3] = 255;
                        break;
                    case PixelFormat.Rgb888:
                        dst[o] = rb; dst[o + 1] = gb; dst[o + 2] = bb;
                        break;
                    case PixelFormat.Bgr888:
                        dst[o] = bb; dst[o + 1] = gb; dst[o + 2] = rb;
                        break;
                    case PixelFormat.Gray8:
                        dst[o] = ClampByte(yv);
                        break;
                }
            }
        }
        return true;
    }

    /// <summary>ITU-T H.264 §8.3.3 Intra_16x16 預測（mode: 0=V, 1=H, 2=DC, 3=Plane）。</summary>
    public static void PredictIntra16x16(byte[] plane, int stride, int px, int py, int mode, Span<byte> pred)
    {
        bool hasTop = py > 0;
        bool hasLeft = px > 0;

        if (mode == 0 && hasTop) // Vertical
        {
            int topOff = (py - 1) * stride + px;
            for (int y = 0; y < 16; y++)
                plane.AsSpan(topOff, 16).CopyTo(pred.Slice(y * 16, 16));
            return;
        }
        if (mode == 1 && hasLeft) // Horizontal
        {
            for (int y = 0; y < 16; y++)
            {
                byte v = plane[(py + y) * stride + px - 1];
                pred.Slice(y * 16, 16).Fill(v);
            }
            return;
        }
        if (mode == 3 && hasTop && hasLeft) // Plane
        {
            int topOff = (py - 1) * stride + px;
            int h = 0, v = 0;
            for (int i = 0; i < 8; i++)
            {
                int k = i + 1;
                h += k * (plane[topOff + 8 + i] - plane[topOff + 6 - i]);
                v += k * (plane[(py + 8 + i) * stride + px - 1] - plane[(py + 6 - i) * stride + px - 1]);
            }
            int a = 16 * (plane[(py + 15) * stride + px - 1] + plane[topOff + 15]);
            int b = (5 * h + 32) >> 6;
            int c = (5 * v + 32) >> 6;
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    pred[y * 16 + x] = ClampByte((a + b * (x - 7) + c * (y - 7) + 16) >> 5);
            return;
        }

        // DC (mode 2 or fallback)
        int sum = 0;
        byte dc;
        if (hasTop && hasLeft)
        {
            int topOff = (py - 1) * stride + px;
            for (int i = 0; i < 16; i++)
                sum += plane[topOff + i] + plane[(py + i) * stride + px - 1];
            dc = (byte)((sum + 16) >> 5);
        }
        else if (hasTop)
        {
            int topOff = (py - 1) * stride + px;
            for (int i = 0; i < 16; i++) sum += plane[topOff + i];
            dc = (byte)((sum + 8) >> 4);
        }
        else if (hasLeft)
        {
            for (int i = 0; i < 16; i++) sum += plane[(py + i) * stride + px - 1];
            dc = (byte)((sum + 8) >> 4);
        }
        else
        {
            dc = 128;
        }
        pred.Slice(0, 256).Fill(dc);
    }

    /// <summary>ITU-T H.264 §8.3.4 Intra Chroma 8×8 預測（mode: 0=DC, 1=H, 2=V, 3=Plane）。</summary>
    public static void PredictIntraChroma8x8(byte[] plane, int stride, int px, int py, int mode, Span<byte> pred)
    {
        bool hasTop = py > 0;
        bool hasLeft = px > 0;

        if (mode == 2 && hasTop) // Vertical
        {
            int topOff = (py - 1) * stride + px;
            for (int y = 0; y < 8; y++)
                plane.AsSpan(topOff, 8).CopyTo(pred.Slice(y * 8, 8));
            return;
        }
        if (mode == 1 && hasLeft) // Horizontal
        {
            for (int y = 0; y < 8; y++)
                pred.Slice(y * 8, 8).Fill(plane[(py + y) * stride + px - 1]);
            return;
        }
        if (mode == 3 && hasTop && hasLeft) // Plane
        {
            int topOff = (py - 1) * stride + px;
            int h = 0, v = 0;
            for (int i = 0; i < 4; i++)
            {
                int k = i + 1;
                h += k * (plane[topOff + 4 + i] - plane[topOff + 2 - i]);
                v += k * (plane[(py + 4 + i) * stride + px - 1] - plane[(py + 2 - i) * stride + px - 1]);
            }
            int a = 16 * (plane[(py + 7) * stride + px - 1] + plane[topOff + 7]);
            int b = (17 * h + 16) >> 5;
            int c = (17 * v + 16) >> 5;
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                    pred[y * 8 + x] = ClampByte((a + b * (x - 3) + c * (y - 3) + 16) >> 5);
            return;
        }

        // DC (mode 0) per 4x4 sub-block per §8.3.4.1
        int sT0 = 0, sT1 = 0, sL0 = 0, sL1 = 0;
        if (hasTop)
        {
            int topOff = (py - 1) * stride + px;
            for (int i = 0; i < 4; i++) { sT0 += plane[topOff + i]; sT1 += plane[topOff + 4 + i]; }
        }
        if (hasLeft)
        {
            for (int i = 0; i < 4; i++) { sL0 += plane[(py + i) * stride + px - 1]; sL1 += plane[(py + 4 + i) * stride + px - 1]; }
        }
        byte dc00 = hasTop && hasLeft ? (byte)((sT0 + sL0 + 4) >> 3) : hasTop ? (byte)((sT0 + 2) >> 2) : hasLeft ? (byte)((sL0 + 2) >> 2) : (byte)128;
        byte dc10 = hasTop ? (byte)((sT1 + 2) >> 2) : hasLeft ? (byte)((sL0 + 2) >> 2) : (byte)128;
        byte dc01 = hasLeft ? (byte)((sL1 + 2) >> 2) : hasTop ? (byte)((sT0 + 2) >> 2) : (byte)128;
        byte dc11 = hasTop && hasLeft ? (byte)((sT1 + sL1 + 4) >> 3) : hasTop ? (byte)((sT1 + 2) >> 2) : hasLeft ? (byte)((sL1 + 2) >> 2) : (byte)128;
        for (int y = 0; y < 4; y++)
        {
            pred.Slice(y * 8, 4).Fill(dc00);
            pred.Slice(y * 8 + 4, 4).Fill(dc10);
            pred.Slice((y + 4) * 8, 4).Fill(dc01);
            pred.Slice((y + 4) * 8 + 4, 4).Fill(dc11);
        }
    }

    /// <summary>ITU-T H.264 §8.4.1.1 16×16 運動向量中值預測（回傳單位為 qpel；<paramref name="forPSkip"/> 套用零值規則）。</summary>
    public static void PredictMv16x16(
        AvcFrameBuffer fb,
        int mbX,
        int mbY,
        bool forPSkip,
        out int mvpX,
        out int mvpY)
    {
        int mbW = fb.MbWidth;
        bool hasA = mbX > 0;
        bool hasB = mbY > 0;
        bool hasC = mbY > 0 && mbX + 1 < mbW;
        bool hasD = mbY > 0 && mbX > 0;

        if (forPSkip && (!hasA || !hasB))
        {
            mvpX = 0;
            mvpY = 0;
            return;
        }

        int idxA = hasA ? mbY * mbW + (mbX - 1) : -1;
        int idxB = hasB ? (mbY - 1) * mbW + mbX : -1;
        int idxC = hasC ? (mbY - 1) * mbW + (mbX + 1) : (hasD ? (mbY - 1) * mbW + (mbX - 1) : -1);

        if (forPSkip)
        {
            bool zeroA = fb.MbIsIntra[idxA] == 0 && fb.MvX[idxA] == 0 && fb.MvY[idxA] == 0;
            bool zeroB = fb.MbIsIntra[idxB] == 0 && fb.MvX[idxB] == 0 && fb.MvY[idxB] == 0;
            if (zeroA || zeroB)
            {
                mvpX = 0;
                mvpY = 0;
                return;
            }
        }

        int ax = hasA ? fb.MvX[idxA] : 0;
        int ay = hasA ? fb.MvY[idxA] : 0;
        int bx = hasB ? fb.MvX[idxB] : 0;
        int by = hasB ? fb.MvY[idxB] : 0;
        int cx = idxC >= 0 ? fb.MvX[idxC] : 0;
        int cy = idxC >= 0 ? fb.MvY[idxC] : 0;

        if (hasA && !hasB && idxC < 0)
        {
            mvpX = ax;
            mvpY = ay;
        }
        else if (!hasA && hasB && idxC < 0)
        {
            mvpX = bx;
            mvpY = by;
        }
        else
        {
            mvpX = Median(ax, bx, cx);
            mvpY = Median(ay, by, cy);
        }
    }

    /// <summary>從參考影格執行整數／四分之一像素雙線性邊界鉗位運動補償。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void MotionCompensatePlane(
        byte[] refPlane,
        int stride,
        int width,
        int height,
        int dstX,
        int dstY,
        int size,
        int mvX,
        int mvY,
        Span<byte> pred,
        int qpelShift)
    {
        if (width <= 0 || height <= 0 || size <= 0)
            return;

        int fracMask = (1 << qpelShift) - 1;
        int intDx = mvX >> qpelShift;
        int intDy = mvY >> qpelShift;
        int fracX = mvX & fracMask;
        int fracY = mvY & fracMask;
        int denom = 1 << qpelShift;
        long baseX = (long)dstX + intDx;
        long baseY = (long)dstY + intDy;

        if (fracX == 0 && fracY == 0)
        {
            if (baseX >= 0 && baseY >= 0 && baseX + size <= width && baseY + size <= height)
            {
                int rowOff = (int)baseY * stride + (int)baseX;
                int pOff = 0;
                for (int y = 0; y < size; y++)
                {
                    refPlane.AsSpan(rowOff, size).CopyTo(pred.Slice(pOff, size));
                    rowOff += stride;
                    pOff += size;
                }
                return;
            }

            for (int y = 0; y < size; y++)
            {
                int sy = (int)Math.Clamp(baseY + y, 0L, height - 1L);
                int rowOff = sy * stride;
                int pOff = y * size;
                for (int x = 0; x < size; x++)
                {
                    int sx = (int)Math.Clamp(baseX + x, 0L, width - 1L);
                    pred[pOff + x] = refPlane[rowOff + sx];
                }
            }
            return;
        }

        int round = (denom * denom) >> 1;
        int shift = qpelShift * 2;
        for (int y = 0; y < size; y++)
        {
            int sy0 = (int)Math.Clamp(baseY + y, 0L, height - 1L);
            int sy1 = Math.Clamp(sy0 + 1, 0, height - 1);
            int r0 = sy0 * stride;
            int r1 = sy1 * stride;
            int pOff = y * size;
            for (int x = 0; x < size; x++)
            {
                int sx0 = (int)Math.Clamp(baseX + x, 0L, width - 1L);
                int sx1 = Math.Clamp(sx0 + 1, 0, width - 1);
                int a = refPlane[r0 + sx0];
                int b = refPlane[r0 + sx1];
                int c = refPlane[r1 + sx0];
                int d = refPlane[r1 + sx1];
                int v = (a * (denom - fracX) * (denom - fracY)
                       + b * fracX * (denom - fracY)
                       + c * (denom - fracX) * fracY
                       + d * fracX * fracY + round) >> shift;
                pred[pOff + x] = ClampByte(v);
            }
        }
    }

    // ITU-T H.264 §8.7.2.2 Tables 8-16 & 8-17
    private static readonly byte[] AlphaTable =
    [
        0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
        4,4,5,6,7,8,9,10,12,13,15,17,20,22,25,28,
        32,36,40,45,50,56,63,71,80,90,101,113,127,144,162,182,
        203,226,255,255
    ];

    private static readonly byte[] BetaTable =
    [
        0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
        2,2,2,3,3,3,3,4,4,4,6,6,7,7,8,8,
        9,9,10,10,11,11,12,12,13,13,14,14,15,15,16,16,
        17,17,18,18
    ];

    private static readonly byte[,] Tc0Table =
    {
        {0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},
        {0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},{0,0,0},
        {0,0,0},{0,0,1},{0,0,1},{0,0,1},{0,0,1},{0,1,1},{0,1,1},{1,1,1},
        {1,1,1},{1,1,1},{1,1,1},{1,1,2},{1,1,2},{1,1,2},{1,1,2},{1,2,3},
        {1,2,3},{2,2,3},{2,2,4},{2,3,4},{2,3,4},{3,3,5},{3,4,6},{3,4,6},
        {4,5,7},{4,5,8},{4,6,9},{5,7,10},{6,8,11},{6,8,13},{7,10,14},{8,11,16},
        {9,12,18},{10,13,20},{11,15,23},{13,17,25}
    };

    /// <summary>簡化但符合規範門檻之 H.264 巨集區塊邊界去區塊濾波器（編解碼器共用以防止 P-frame 漂移）。</summary>
    public static void ApplyDeblockingFilter(AvcFrameBuffer fb)
    {
        int mbW = fb.MbWidth;
        int mbH = fb.MbHeight;
        int yStr = fb.LumaStride;
        int cStr = fb.ChromaStride;

        for (int mbY = 0; mbY < mbH; mbY++)
        {
            for (int mbX = 0; mbX < mbW; mbX++)
            {
                int idx = mbY * mbW + mbX;
                if (mbX > 0)
                {
                    int left = idx - 1;
                    int bs = ComputeBoundaryStrength(fb, idx, left);
                    if (bs > 0)
                    {
                        int qp = (fb.MbQp[idx] + fb.MbQp[left] + 1) >> 1;
                        FilterVerticalEdge(fb.Y, yStr, mbX * 16, mbY * 16, 16, qp, bs, isLuma: true);
                        int qpc = AvcCavlc.ChromaQpTable[qp];
                        FilterVerticalEdge(fb.Cb, cStr, mbX * 8, mbY * 8, 8, qpc, bs, isLuma: false);
                        FilterVerticalEdge(fb.Cr, cStr, mbX * 8, mbY * 8, 8, qpc, bs, isLuma: false);
                    }
                }
                if (mbY > 0)
                {
                    int top = idx - mbW;
                    int bs = ComputeBoundaryStrength(fb, idx, top);
                    if (bs > 0)
                    {
                        int qp = (fb.MbQp[idx] + fb.MbQp[top] + 1) >> 1;
                        FilterHorizontalEdge(fb.Y, yStr, mbX * 16, mbY * 16, 16, qp, bs, isLuma: true);
                        int qpc = AvcCavlc.ChromaQpTable[qp];
                        FilterHorizontalEdge(fb.Cb, cStr, mbX * 8, mbY * 8, 8, qpc, bs, isLuma: false);
                        FilterHorizontalEdge(fb.Cr, cStr, mbX * 8, mbY * 8, 8, qpc, bs, isLuma: false);
                    }
                }
            }
        }
    }

    private static int ComputeBoundaryStrength(AvcFrameBuffer fb, int cur, int nbr)
    {
        if (fb.MbIsIntra[cur] != 0 || fb.MbIsIntra[nbr] != 0)
            return 4;
        if (fb.MbHasResidual[cur] != 0 || fb.MbHasResidual[nbr] != 0)
            return 2;
        if (Math.Abs(fb.MvX[cur] - fb.MvX[nbr]) >= 4 || Math.Abs(fb.MvY[cur] - fb.MvY[nbr]) >= 4)
            return 1;
        return 0;
    }

    private static void FilterVerticalEdge(byte[] plane, int stride, int x, int y, int len, int qp, int bs, bool isLuma)
    {
        int alpha = AlphaTable[qp];
        int beta = BetaTable[qp];
        if (alpha == 0 && beta == 0) return;
        int tc0 = bs < 4 ? Tc0Table[qp, bs - 1] : 0;

        for (int i = 0; i < len; i++)
        {
            int o = (y + i) * stride + x;
            FilterSamplePair(plane, o - 1, -1, o, 1, alpha, beta, bs, tc0, isLuma);
        }
    }

    private static void FilterHorizontalEdge(byte[] plane, int stride, int x, int y, int len, int qp, int bs, bool isLuma)
    {
        int alpha = AlphaTable[qp];
        int beta = BetaTable[qp];
        if (alpha == 0 && beta == 0) return;
        int tc0 = bs < 4 ? Tc0Table[qp, bs - 1] : 0;

        for (int i = 0; i < len; i++)
        {
            int o = y * stride + x + i;
            FilterSamplePair(plane, o - stride, -stride, o, stride, alpha, beta, bs, tc0, isLuma);
        }
    }

    private static void FilterSamplePair(
        byte[] plane, int p0Idx, int pStep, int q0Idx, int qStep,
        int alpha, int beta, int bs, int tc0, bool isLuma)
    {
        int p0 = plane[p0Idx];
        int p1 = plane[p0Idx + pStep];
        int q0 = plane[q0Idx];
        int q1 = plane[q0Idx + qStep];

        if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta)
            return;

        if (bs == 4)
        {
            if (isLuma && Math.Abs(p0 - q0) < ((alpha >> 2) + 2))
            {
                int p2 = plane[p0Idx + pStep * 2];
                int q2 = plane[q0Idx + qStep * 2];
                if (Math.Abs(p2 - p0) < beta)
                {
                    plane[p0Idx] = (byte)((p2 + 2 * p1 + 2 * p0 + 2 * q0 + q1 + 4) >> 3);
                    plane[p0Idx + pStep] = (byte)((p2 + p1 + p0 + q0 + 2) >> 2);
                }
                else
                {
                    plane[p0Idx] = (byte)((2 * p1 + p0 + q1 + 2) >> 2);
                }
                if (Math.Abs(q2 - q0) < beta)
                {
                    plane[q0Idx] = (byte)((p1 + 2 * p0 + 2 * q0 + 2 * q1 + q2 + 4) >> 3);
                    plane[q0Idx + qStep] = (byte)((p0 + q0 + q1 + q2 + 2) >> 2);
                }
                else
                {
                    plane[q0Idx] = (byte)((2 * q1 + q0 + p1 + 2) >> 2);
                }
            }
            else
            {
                plane[p0Idx] = (byte)((2 * p1 + p0 + q1 + 2) >> 2);
                plane[q0Idx] = (byte)((2 * q1 + q0 + p1 + 2) >> 2);
            }
        }
        else
        {
            int tc = isLuma ? tc0 : tc0 + 1;
            int delta = Math.Clamp((((q0 - p0) << 2) + (p1 - q1) + 4) >> 3, -tc, tc);
            plane[p0Idx] = ClampByte(p0 + delta);
            plane[q0Idx] = ClampByte(q0 - delta);
        }
    }

    private static void ReadRgb(ReadOnlySpan<byte> pixels, int offset, PixelFormat format, out int r, out int g, out int b)
    {
        switch (format)
        {
            case PixelFormat.Rgba8888:
            case PixelFormat.Rgb888x:
            case PixelFormat.Rgb888:
                r = pixels[offset]; g = pixels[offset + 1]; b = pixels[offset + 2];
                break;
            case PixelFormat.Bgra8888:
            case PixelFormat.Bgr888:
                b = pixels[offset]; g = pixels[offset + 1]; r = pixels[offset + 2];
                break;
            default:
                r = g = b = pixels[offset];
                break;
        }
    }

    public static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
}
