using System.Buffers;

namespace Morion.Graphics.Photo;

public static partial class PhotoFilters
{
    /// <summary>
    /// 導引濾波器（He et al., <c>O(N)</c> 可分離滑動視窗方框濾波實作）。
    /// 支援 1/3 通道導引與 1/3/4 通道來源（4 通道保留 Alpha），穩態 0 B 配置。
    /// </summary>
    public static void GuidedFilterInto(
        ReadOnlySpan<byte> guide,
        int guideChannels,
        int guideStride,
        ReadOnlySpan<byte> src,
        int srcChannels,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int radius = 4,
        double eps = 0.01)
    {
        if (guideChannels is not (1 or 3))
            throw new ArgumentOutOfRangeException(nameof(guideChannels), guideChannels, "Guide image must have 1 or 3 channels.");
        if (srcChannels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(srcChannels), srcChannels, "Source image must have 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(guide, width, height, guideChannels, guideStride, nameof(guide));
        PhotoBorder.ValidateImageBuffer(src, width, height, srcChannels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, srcChannels, dstStride, nameof(dst));
        if (src.Overlaps(dst) || guide.Overlaps(dst))
            throw new ArgumentException("Source or guide buffer must not overlap destination buffer.", nameof(dst));
        ArgumentOutOfRangeException.ThrowIfLessThan(radius, 1);
        if (!(eps > 0.0 && double.IsFinite(eps)))
            throw new ArgumentOutOfRangeException(nameof(eps), eps, "eps must be finite and strictly positive.");

        int n = checked(width * height);
        if (guideChannels == 3 && srcChannels == 1)
        {
            GuidedFilterColorGuideGraySrc(guide, guideStride, src, srcStride, dst, dstStride, width, height, n, radius, eps);
            return;
        }

        int colorCh = Math.Min(srcChannels, 3);
        double[] guideBuf = ArrayPool<double>.Shared.Rent(n);
        double[] srcBuf = ArrayPool<double>.Shared.Rent(n);
        double[] iiBuf = ArrayPool<double>.Shared.Rent(n);
        double[] ipBuf = ArrayPool<double>.Shared.Rent(n);
        double[] meanI = ArrayPool<double>.Shared.Rent(n);
        double[] meanP = ArrayPool<double>.Shared.Rent(n);
        double[] meanII = ArrayPool<double>.Shared.Rent(n);
        double[] meanIP = ArrayPool<double>.Shared.Rent(n);
        double[] aBuf = ArrayPool<double>.Shared.Rent(n);
        double[] bBuf = ArrayPool<double>.Shared.Rent(n);
        double[] meanA = ArrayPool<double>.Shared.Rent(n);
        double[] meanB = ArrayPool<double>.Shared.Rent(n);
        double[] scratchH = ArrayPool<double>.Shared.Rent(n);
        double[] scratchCol = ArrayPool<double>.Shared.Rent(width);
        double[] rowCounts = ArrayPool<double>.Shared.Rent(width);
        double[] colCounts = ArrayPool<double>.Shared.Rent(height);
        try
        {
            Span<double> sGuide = guideBuf.AsSpan(0, n);
            Span<double> sSrc = srcBuf.AsSpan(0, n);
            Span<double> sII = iiBuf.AsSpan(0, n);
            Span<double> sIP = ipBuf.AsSpan(0, n);
            Span<double> sMeanI = meanI.AsSpan(0, n);
            Span<double> sMeanP = meanP.AsSpan(0, n);
            Span<double> sMeanII = meanII.AsSpan(0, n);
            Span<double> sMeanIP = meanIP.AsSpan(0, n);
            Span<double> sA = aBuf.AsSpan(0, n);
            Span<double> sB = bBuf.AsSpan(0, n);
            Span<double> sMeanA = meanA.AsSpan(0, n);
            Span<double> sMeanB = meanB.AsSpan(0, n);
            Span<double> sH = scratchH.AsSpan(0, n);
            Span<double> sCol = scratchCol.AsSpan(0, width);
            Span<double> sRC = rowCounts.AsSpan(0, width);
            Span<double> sCC = colCounts.AsSpan(0, height);

            PrecomputeWindowCounts(width, height, radius, sRC, sCC);
            const double inv255 = 1.0 / 255.0;

            for (int c = 0; c < colorCh; c++)
            {
                int gc = guideChannels == 1 ? 0 : c;
                if (guideChannels == 3 || c == 0)
                {
                    for (int y = 0; y < height; y++)
                    {
                        int gOff = y * guideStride;
                        int off = y * width;
                        for (int x = 0; x < width; x++)
                        {
                            double gv = guide[gOff + (x * guideChannels) + gc] * inv255;
                            sGuide[off + x] = gv;
                            sII[off + x] = gv * gv;
                        }
                    }
                    BoxMeanDoubleInto(sGuide, sMeanI, width, height, radius, sH, sCol, sRC, sCC);
                    BoxMeanDoubleInto(sII, sMeanII, width, height, radius, sH, sCol, sRC, sCC);
                }

                for (int y = 0; y < height; y++)
                {
                    int sOff = y * srcStride;
                    int off = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        double pv = src[sOff + (x * srcChannels) + c] * inv255;
                        sSrc[off + x] = pv;
                        sIP[off + x] = sGuide[off + x] * pv;
                    }
                }

                BoxMeanDoubleInto(sSrc, sMeanP, width, height, radius, sH, sCol, sRC, sCC);
                BoxMeanDoubleInto(sIP, sMeanIP, width, height, radius, sH, sCol, sRC, sCC);

                for (int i = 0; i < n; i++)
                {
                    double mi = sMeanI[i];
                    double mp = sMeanP[i];
                    double varI = Math.Max(0.0, sMeanII[i] - (mi * mi));
                    double covIP = sMeanIP[i] - (mi * mp);
                    double ai = covIP / (varI + eps);
                    sA[i] = ai;
                    sB[i] = mp - (ai * mi);
                }

                BoxMeanDoubleInto(sA, sMeanA, width, height, radius, sH, sCol, sRC, sCC);
                BoxMeanDoubleInto(sB, sMeanB, width, height, radius, sH, sCol, sRC, sCC);

                for (int y = 0; y < height; y++)
                {
                    int dOff = y * dstStride;
                    int off = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        double q = (sMeanA[off + x] * sGuide[off + x]) + sMeanB[off + x];
                        dst[dOff + (x * srcChannels) + c] = (byte)Math.Clamp((int)Math.Round(q * 255.0), 0, 255);
                    }
                }
            }

            if (srcChannels == 4)
            {
                for (int y = 0; y < height; y++)
                {
                    int sOff = y * srcStride;
                    int dOff = y * dstStride;
                    for (int x = 0; x < width; x++)
                    {
                        dst[dOff + (x * 4) + 3] = src[sOff + (x * 4) + 3];
                    }
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(colCounts);
            ArrayPool<double>.Shared.Return(rowCounts);
            ArrayPool<double>.Shared.Return(scratchCol);
            ArrayPool<double>.Shared.Return(scratchH);
            ArrayPool<double>.Shared.Return(meanB);
            ArrayPool<double>.Shared.Return(meanA);
            ArrayPool<double>.Shared.Return(bBuf);
            ArrayPool<double>.Shared.Return(aBuf);
            ArrayPool<double>.Shared.Return(meanIP);
            ArrayPool<double>.Shared.Return(meanII);
            ArrayPool<double>.Shared.Return(meanP);
            ArrayPool<double>.Shared.Return(meanI);
            ArrayPool<double>.Shared.Return(ipBuf);
            ArrayPool<double>.Shared.Return(iiBuf);
            ArrayPool<double>.Shared.Return(srcBuf);
            ArrayPool<double>.Shared.Return(guideBuf);
        }
    }

    private static void GuidedFilterColorGuideGraySrc(
        ReadOnlySpan<byte> guide,
        int guideStride,
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int w,
        int h,
        int n,
        int radius,
        double eps)
    {
        double[] i0Buf = ArrayPool<double>.Shared.Rent(n);
        double[] i1Buf = ArrayPool<double>.Shared.Rent(n);
        double[] i2Buf = ArrayPool<double>.Shared.Rent(n);
        double[] pBuf = ArrayPool<double>.Shared.Rent(n);
        double[] mI0 = ArrayPool<double>.Shared.Rent(n);
        double[] mI1 = ArrayPool<double>.Shared.Rent(n);
        double[] mI2 = ArrayPool<double>.Shared.Rent(n);
        double[] mP = ArrayPool<double>.Shared.Rent(n);
        double[] m00 = ArrayPool<double>.Shared.Rent(n);
        double[] m01 = ArrayPool<double>.Shared.Rent(n);
        double[] m02 = ArrayPool<double>.Shared.Rent(n);
        double[] m11 = ArrayPool<double>.Shared.Rent(n);
        double[] m12 = ArrayPool<double>.Shared.Rent(n);
        double[] m22 = ArrayPool<double>.Shared.Rent(n);
        double[] mp0 = ArrayPool<double>.Shared.Rent(n);
        double[] mp1 = ArrayPool<double>.Shared.Rent(n);
        double[] mp2 = ArrayPool<double>.Shared.Rent(n);
        double[] a0 = ArrayPool<double>.Shared.Rent(n);
        double[] a1 = ArrayPool<double>.Shared.Rent(n);
        double[] a2 = ArrayPool<double>.Shared.Rent(n);
        double[] bBuf = ArrayPool<double>.Shared.Rent(n);
        double[] tmp = ArrayPool<double>.Shared.Rent(n);
        double[] scratchH = ArrayPool<double>.Shared.Rent(n);
        double[] scratchCol = ArrayPool<double>.Shared.Rent(w);
        double[] rowCounts = ArrayPool<double>.Shared.Rent(w);
        double[] colCounts = ArrayPool<double>.Shared.Rent(h);
        try
        {
            Span<double> sI0 = i0Buf.AsSpan(0, n);
            Span<double> sI1 = i1Buf.AsSpan(0, n);
            Span<double> sI2 = i2Buf.AsSpan(0, n);
            Span<double> sP = pBuf.AsSpan(0, n);
            Span<double> sTmp = tmp.AsSpan(0, n);
            Span<double> sH = scratchH.AsSpan(0, n);
            Span<double> sCol = scratchCol.AsSpan(0, w);
            Span<double> sRC = rowCounts.AsSpan(0, w);
            Span<double> sCC = colCounts.AsSpan(0, h);

            PrecomputeWindowCounts(w, h, radius, sRC, sCC);
            const double inv255 = 1.0 / 255.0;

            for (int y = 0; y < h; y++)
            {
                int gOff = y * guideStride;
                int sOff = y * srcStride;
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int gx = gOff + (x * 3);
                    sI0[off + x] = guide[gx] * inv255;
                    sI1[off + x] = guide[gx + 1] * inv255;
                    sI2[off + x] = guide[gx + 2] * inv255;
                    sP[off + x] = src[sOff + x] * inv255;
                }
            }

            BoxMeanDoubleInto(sI0, mI0.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sI1, mI1.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sI2, mI2.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sP, mP.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);

            BoxMeanProductInto(sI0, sI0, sTmp, m00.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI0, sI1, sTmp, m01.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI0, sI2, sTmp, m02.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI1, sI1, sTmp, m11.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI1, sI2, sTmp, m12.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI2, sI2, sTmp, m22.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI0, sP, sTmp, mp0.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI1, sP, sTmp, mp1.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanProductInto(sI2, sP, sTmp, mp2.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);

            Span<double> sA0 = a0.AsSpan(0, n);
            Span<double> sA1 = a1.AsSpan(0, n);
            Span<double> sA2 = a2.AsSpan(0, n);
            Span<double> sB = bBuf.AsSpan(0, n);

            for (int i = 0; i < n; i++)
            {
                double u0 = mI0[i], u1 = mI1[i], u2 = mI2[i], up = mP[i];
                double s00 = Math.Max(0.0, m00[i] - (u0 * u0)) + eps;
                double s01 = m01[i] - (u0 * u1);
                double s02 = m02[i] - (u0 * u2);
                double s11 = Math.Max(0.0, m11[i] - (u1 * u1)) + eps;
                double s12 = m12[i] - (u1 * u2);
                double s22 = Math.Max(0.0, m22[i] - (u2 * u2)) + eps;

                double c0 = mp0[i] - (u0 * up);
                double c1 = mp1[i] - (u1 * up);
                double c2 = mp2[i] - (u2 * up);

                double k00 = (s11 * s22) - (s12 * s12);
                double k01 = (s02 * s12) - (s01 * s22);
                double k02 = (s01 * s12) - (s02 * s11);
                double k11 = (s00 * s22) - (s02 * s02);
                double k12 = (s01 * s02) - (s00 * s12);
                double k22 = (s00 * s11) - (s01 * s01);
                double det = (s00 * k00) + (s01 * k01) + (s02 * k02);
                double invDet = det > 1e-18 ? 1.0 / det : 0.0;

                double ak0 = ((k00 * c0) + (k01 * c1) + (k02 * c2)) * invDet;
                double ak1 = ((k01 * c0) + (k11 * c1) + (k12 * c2)) * invDet;
                double ak2 = ((k02 * c0) + (k12 * c1) + (k22 * c2)) * invDet;

                sA0[i] = ak0;
                sA1[i] = ak1;
                sA2[i] = ak2;
                sB[i] = up - (ak0 * u0) - (ak1 * u1) - (ak2 * u2);
            }

            BoxMeanDoubleInto(sA0, m00.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sA1, m01.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sA2, m02.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);
            BoxMeanDoubleInto(sB, m11.AsSpan(0, n), w, h, radius, sH, sCol, sRC, sCC);

            for (int y = 0; y < h; y++)
            {
                int dOff = y * dstStride;
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    double q = (m00[idx] * sI0[idx]) + (m01[idx] * sI1[idx]) + (m02[idx] * sI2[idx]) + m11[idx];
                    dst[dOff + x] = (byte)Math.Clamp((int)Math.Round(q * 255.0), 0, 255);
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(colCounts);
            ArrayPool<double>.Shared.Return(rowCounts);
            ArrayPool<double>.Shared.Return(scratchCol);
            ArrayPool<double>.Shared.Return(scratchH);
            ArrayPool<double>.Shared.Return(tmp);
            ArrayPool<double>.Shared.Return(bBuf);
            ArrayPool<double>.Shared.Return(a2);
            ArrayPool<double>.Shared.Return(a1);
            ArrayPool<double>.Shared.Return(a0);
            ArrayPool<double>.Shared.Return(mp2);
            ArrayPool<double>.Shared.Return(mp1);
            ArrayPool<double>.Shared.Return(mp0);
            ArrayPool<double>.Shared.Return(m22);
            ArrayPool<double>.Shared.Return(m12);
            ArrayPool<double>.Shared.Return(m11);
            ArrayPool<double>.Shared.Return(m02);
            ArrayPool<double>.Shared.Return(m01);
            ArrayPool<double>.Shared.Return(m00);
            ArrayPool<double>.Shared.Return(mP);
            ArrayPool<double>.Shared.Return(mI2);
            ArrayPool<double>.Shared.Return(mI1);
            ArrayPool<double>.Shared.Return(mI0);
            ArrayPool<double>.Shared.Return(pBuf);
            ArrayPool<double>.Shared.Return(i2Buf);
            ArrayPool<double>.Shared.Return(i1Buf);
            ArrayPool<double>.Shared.Return(i0Buf);
        }
    }

    private static void BoxMeanProductInto(
        ReadOnlySpan<double> a,
        ReadOnlySpan<double> b,
        Span<double> prod,
        Span<double> dstMean,
        int w,
        int h,
        int radius,
        Span<double> scratchH,
        Span<double> scratchCol,
        ReadOnlySpan<double> rowCounts,
        ReadOnlySpan<double> colCounts)
    {
        int n = w * h;
        for (int i = 0; i < n; i++) prod[i] = a[i] * b[i];
        BoxMeanDoubleInto(prod, dstMean, w, h, radius, scratchH, scratchCol, rowCounts, colCounts);
    }

    private static void PrecomputeWindowCounts(int w, int h, int radius, Span<double> rowCounts, Span<double> colCounts)
    {
        for (int x = 0; x < w; x++)
        {
            int x0 = Math.Max(0, x - radius);
            int x1 = Math.Min(w - 1, x + radius);
            rowCounts[x] = x1 - x0 + 1;
        }
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - radius);
            int y1 = Math.Min(h - 1, y + radius);
            colCounts[y] = y1 - y0 + 1;
        }
    }

    private static void BoxMeanDoubleInto(
        ReadOnlySpan<double> src,
        Span<double> dst,
        int w,
        int h,
        int radius,
        Span<double> scratchH,
        Span<double> scratchCol,
        ReadOnlySpan<double> rowCounts,
        ReadOnlySpan<double> colCounts)
    {
        int r = Math.Min(radius, Math.Max(w, h));
        for (int y = 0; y < h; y++)
        {
            int off = y * w;
            ReadOnlySpan<double> sRow = src.Slice(off, w);
            Span<double> hRow = scratchH.Slice(off, w);

            int initEnd = Math.Min(w - 1, r);
            double sum = 0.0;
            for (int x = 0; x <= initEnd; x++) sum += sRow[x];
            hRow[0] = sum / rowCounts[0];

            for (int x = 1; x < w; x++)
            {
                int addX = x + r;
                if (addX < w) sum += sRow[addX];
                int remX = x - r - 1;
                if (remX >= 0) sum -= sRow[remX];
                hRow[x] = sum / rowCounts[x];
            }
        }

        scratchCol.Clear();
        int initRowEnd = Math.Min(h - 1, r);
        for (int y = 0; y <= initRowEnd; y++)
        {
            ReadOnlySpan<double> hRow = scratchH.Slice(y * w, w);
            for (int x = 0; x < w; x++) scratchCol[x] += hRow[x];
        }

        double invC0 = 1.0 / colCounts[0];
        Span<double> d0 = dst.Slice(0, w);
        for (int x = 0; x < w; x++) d0[x] = scratchCol[x] * invC0;

        for (int y = 1; y < h; y++)
        {
            int addY = y + r;
            if (addY < h)
            {
                ReadOnlySpan<double> addRow = scratchH.Slice(addY * w, w);
                for (int x = 0; x < w; x++) scratchCol[x] += addRow[x];
            }
            int remY = y - r - 1;
            if (remY >= 0)
            {
                ReadOnlySpan<double> remRow = scratchH.Slice(remY * w, w);
                for (int x = 0; x < w; x++) scratchCol[x] -= remRow[x];
            }

            double invCy = 1.0 / colCounts[y];
            Span<double> dRow = dst.Slice(y * w, w);
            for (int x = 0; x < w; x++) dRow[x] = scratchCol[x] * invCy;
        }
    }
}
