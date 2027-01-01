using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Photo;

public static partial class PhotoEditing
{
    /// <summary>
    /// 泊松影像無縫融合（支援標準融合、混合梯度與單色紋理轉移，支援 3 / 4 通道與 <paramref name="isBgr"/>，穩態 0 B 配置）。
    /// </summary>
    public static void SeamlessCloneInto(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int srcStride,
        ReadOnlySpan<byte> dst,
        int dstWidth,
        int dstHeight,
        int dstStride,
        ReadOnlySpan<byte> mask,
        int maskStride,
        int centerX,
        int centerY,
        Span<byte> blendDst,
        int blendStride,
        int channels = 4,
        PhotoSeamlessCloneMode mode = PhotoSeamlessCloneMode.NormalClone,
        bool isBgr = false)
    {
        if (channels is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "SeamlessClone requires 3 or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, srcWidth, srcHeight, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, dstWidth, dstHeight, channels, dstStride, nameof(dst));
        PhotoBorder.ValidateImageBuffer(blendDst, dstWidth, dstHeight, channels, blendStride, nameof(blendDst));
        if (!mask.IsEmpty)
            PhotoBorder.ValidateImageBuffer(mask, srcWidth, srcHeight, 1, maskStride, nameof(mask));
        if (dst.Overlaps(blendDst) || src.Overlaps(blendDst))
            throw new InvalidOperationException("Source/background and destination buffers must not overlap.");
        if (mode is not (PhotoSeamlessCloneMode.NormalClone or PhotoSeamlessCloneMode.MixedClone or PhotoSeamlessCloneMode.MonochromeTransfer))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported seamless clone mode.");

        PhotoBorder.CopyImage(dst, dstStride, blendDst, blendStride, dstWidth, dstHeight, channels);
        if (dstWidth < 3 || dstHeight < 3) return;

        int mMinX = srcWidth, mMinY = srcHeight, mMaxX = -1, mMaxY = -1;
        if (mask.IsEmpty)
        {
            mMinX = 0; mMinY = 0; mMaxX = srcWidth - 1; mMaxY = srcHeight - 1;
        }
        else
        {
            for (int y = 0; y < srcHeight; y++)
            {
                int mOff = y * maskStride;
                for (int x = 0; x < srcWidth; x++)
                {
                    if (mask[mOff + x] != 0)
                    {
                        if (x < mMinX) mMinX = x;
                        if (x > mMaxX) mMaxX = x;
                        if (y < mMinY) mMinY = y;
                        if (y > mMaxY) mMaxY = y;
                    }
                }
            }
        }
        if (mMaxX < mMinX || mMaxY < mMinY) return;

        int maskW = mMaxX - mMinX + 1;
        int maskH = mMaxY - mMinY + 1;
        long offXL = (long)centerX - (mMinX + (maskW >> 1));
        long offYL = (long)centerY - (mMinY + (maskH >> 1));
        long dstX0L = Math.Max(1L, mMinX + offXL);
        long dstY0L = Math.Max(1L, mMinY + offYL);
        long dstX1L = Math.Min((long)dstWidth - 2L, mMaxX + offXL);
        long dstY1L = Math.Min((long)dstHeight - 2L, mMaxY + offYL);
        if (dstX0L > dstX1L || dstY0L > dstY1L) return;

        int offX = (int)offXL, offY = (int)offYL;
        int dstX0 = (int)dstX0L, dstY0 = (int)dstY0L, dstX1 = (int)dstX1L, dstY1 = (int)dstY1L;
        int roiW = dstX1 - dstX0 + 1, roiH = dstY1 - dstY0 + 1;
        int gw = roiW + 2, gh = roiH + 2;
        int gridLen = checked(gw * gh);

        bool useCoarseInit = roiW >= 16 && roiH >= 16;
        int cw = (roiW + 1) >> 1, ch = (roiH + 1) >> 1;
        int cgw = cw + 2, cgh = ch + 2;
        int cLen = useCoarseInit ? checked(cgw * cgh) : 0;

        byte[] maskGridArr = ArrayPool<byte>.Shared.Rent(gridLen);
        float[] uArr = ArrayPool<float>.Shared.Rent(gridLen);
        float[] divArr = ArrayPool<float>.Shared.Rent(gridLen);
        float[] srcPatchArr = ArrayPool<float>.Shared.Rent(gridLen);
        float[] dstPatchArr = ArrayPool<float>.Shared.Rent(gridLen);
        byte[]? cMaskArr = useCoarseInit ? ArrayPool<byte>.Shared.Rent(cLen) : null;
        float[]? cUArr = useCoarseInit ? ArrayPool<float>.Shared.Rent(cLen) : null;
        float[]? cDivArr = useCoarseInit ? ArrayPool<float>.Shared.Rent(cLen) : null;
        try
        {
            Span<byte> inMask = maskGridArr.AsSpan(0, gridLen);
            Span<float> u = uArr.AsSpan(0, gridLen);
            Span<float> div = divArr.AsSpan(0, gridLen);
            Span<float> srcPatch = srcPatchArr.AsSpan(0, gridLen);
            Span<float> dstPatch = dstPatchArr.AsSpan(0, gridLen);
            inMask.Clear();

            int maskedPixelCount = 0;
            for (int ry = 0; ry < roiH; ry++)
            {
                int sy = (dstY0 + ry) - offY;
                if ((uint)sy >= (uint)srcHeight) continue;
                int mOff = sy * maskStride;
                int gRow = (ry + 1) * gw;
                for (int rx = 0; rx < roiW; rx++)
                {
                    int sx = (dstX0 + rx) - offX;
                    if ((uint)sx >= (uint)srcWidth) continue;
                    if (mask.IsEmpty || mask[mOff + sx] != 0)
                    {
                        inMask[gRow + rx + 1] = 1;
                        maskedPixelCount++;
                    }
                }
            }
            if (maskedPixelCount == 0) return;

            int maxDim = Math.Max(roiW, roiH);
            float omega = Math.Clamp(2f / (1f + MathF.Sin(MathF.PI / (maxDim + 2f))), 1.0f, 1.95f);

            Span<byte> cMask = useCoarseInit ? cMaskArr!.AsSpan(0, cLen) : default;
            Span<float> cU = useCoarseInit ? cUArr!.AsSpan(0, cLen) : default;
            Span<float> cDiv = useCoarseInit ? cDivArr!.AsSpan(0, cLen) : default;
            if (useCoarseInit)
            {
                cMask.Clear();
                for (int cy = 1; cy <= ch; cy++)
                {
                    int fy0 = Math.Min(roiH, (2 * cy) - 1);
                    int fy1 = Math.Min(roiH, 2 * cy);
                    for (int cx = 1; cx <= cw; cx++)
                    {
                        int fx0 = Math.Min(roiW, (2 * cx) - 1);
                        int fx1 = Math.Min(roiW, 2 * cx);
                        if (inMask[(fy0 * gw) + fx0] != 0 && inMask[(fy0 * gw) + fx1] != 0 &&
                            inMask[(fy1 * gw) + fx0] != 0 && inMask[(fy1 * gw) + fx1] != 0)
                        {
                            cMask[(cy * cgw) + cx] = 1;
                        }
                    }
                }
            }

            bool isMonochrome = mode == PhotoSeamlessCloneMode.MonochromeTransfer;
            bool isMixed = mode == PhotoSeamlessCloneMode.MixedClone;
            if (isMonochrome)
            {
                LoadSourceMonochromePatch(src, srcWidth, srcHeight, srcStride, channels, isBgr, srcPatch, dstX0, dstY0, offX, offY, gw, gh);
            }

            for (int c = 0; c < 3; c++)
            {
                if (!isMonochrome)
                    LoadSourceChannelPatch(src, srcWidth, srcHeight, srcStride, channels, srcPatch, c, dstX0, dstY0, offX, offY, gw, gh);
                LoadDestinationChannelPatch(dst, dstStride, channels, dstPatch, c, dstX0, dstY0, gw, gh);

                dstPatch.CopyTo(u);
                div.Clear();
                for (int gy = 1; gy <= roiH; gy++)
                {
                    int row = gy * gw;
                    for (int gx = 1; gx <= roiW; gx++)
                    {
                        int idx = row + gx;
                        if (inMask[idx] == 0) continue;
                        float sp = srcPatch[idx], dp = dstPatch[idx];
                        div[idx] = SelectGuidance(sp - srcPatch[idx - 1], dp - dstPatch[idx - 1], isMixed)
                                 + SelectGuidance(sp - srcPatch[idx + 1], dp - dstPatch[idx + 1], isMixed)
                                 + SelectGuidance(sp - srcPatch[idx - gw], dp - dstPatch[idx - gw], isMixed)
                                 + SelectGuidance(sp - srcPatch[idx + gw], dp - dstPatch[idx + gw], isMixed);
                    }
                }

                if (useCoarseInit)
                    InitializeFromCoarseGrid(u, div, inMask, gw, roiW, roiH, cU, cDiv, cMask, cgw, cw, ch);

                SolvePoissonRedBlackSor(u, div, inMask, gw, roiW, roiH, omega, maxIterations: 600, tolerance: 1e-3f);

                for (int ry = 0; ry < roiH; ry++)
                {
                    int outOff = (dstY0 + ry) * blendStride;
                    int gRow = (ry + 1) * gw;
                    for (int rx = 0; rx < roiW; rx++)
                    {
                        int idx = gRow + rx + 1;
                        if (inMask[idx] == 0) continue;
                        blendDst[outOff + ((dstX0 + rx) * channels) + c] = (byte)Math.Clamp((int)MathF.Round(u[idx]), 0, 255);
                    }
                }
            }
        }
        finally
        {
            if (cDivArr is not null) ArrayPool<float>.Shared.Return(cDivArr);
            if (cUArr is not null) ArrayPool<float>.Shared.Return(cUArr);
            if (cMaskArr is not null) ArrayPool<byte>.Shared.Return(cMaskArr);
            ArrayPool<float>.Shared.Return(dstPatchArr);
            ArrayPool<float>.Shared.Return(srcPatchArr);
            ArrayPool<float>.Shared.Return(divArr);
            ArrayPool<float>.Shared.Return(uArr);
            ArrayPool<byte>.Shared.Return(maskGridArr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SelectGuidance(float srcDiff, float dstDiff, bool isMixed) =>
        isMixed && MathF.Abs(dstDiff) > MathF.Abs(srcDiff) ? dstDiff : srcDiff;

    private static void LoadSourceChannelPatch(
        ReadOnlySpan<byte> src, int srcW, int srcH, int srcStride, int channels,
        Span<float> patch, int channel, int dstX0, int dstY0, int offX, int offY, int gw, int gh)
    {
        for (int gy = 0; gy < gh; gy++)
        {
            int sy = Math.Clamp((dstY0 + gy - 1) - offY, 0, srcH - 1);
            int sOff = sy * srcStride;
            int row = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int sx = Math.Clamp((dstX0 + gx - 1) - offX, 0, srcW - 1);
                patch[row + gx] = src[sOff + (sx * channels) + channel];
            }
        }
    }

    private static void LoadSourceMonochromePatch(
        ReadOnlySpan<byte> src, int srcW, int srcH, int srcStride, int channels, bool isBgr,
        Span<float> patch, int dstX0, int dstY0, int offX, int offY, int gw, int gh)
    {
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;
        for (int gy = 0; gy < gh; gy++)
        {
            int sy = Math.Clamp((dstY0 + gy - 1) - offY, 0, srcH - 1);
            int sOff = sy * srcStride;
            int row = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int sx = Math.Clamp((dstX0 + gx - 1) - offX, 0, srcW - 1);
                int si = sOff + (sx * channels);
                patch[row + gx] = (0.299f * src[si + rOff]) + (0.587f * src[si + 1]) + (0.114f * src[si + bOff]);
            }
        }
    }

    private static void LoadDestinationChannelPatch(
        ReadOnlySpan<byte> dst, int dstStride, int channels,
        Span<float> patch, int channel, int dstX0, int dstY0, int gw, int gh)
    {
        for (int gy = 0; gy < gh; gy++)
        {
            int dOff = (dstY0 + gy - 1) * dstStride;
            int row = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                patch[row + gx] = dst[dOff + ((dstX0 + gx - 1) * channels) + channel];
            }
        }
    }

    private static void InitializeFromCoarseGrid(
        Span<float> fineU, ReadOnlySpan<float> fineDiv, ReadOnlySpan<byte> fineMask, int gw, int roiW, int roiH,
        Span<float> coarseU, Span<float> coarseDiv, ReadOnlySpan<byte> coarseMask, int cgw, int cw, int ch)
    {
        for (int cy = 0; cy <= ch + 1; cy++)
        {
            int fy = Math.Clamp(cy == 0 ? 0 : (cy > ch ? roiH + 1 : (2 * cy) - 1), 0, roiH + 1);
            int cRow = cy * cgw;
            for (int cx = 0; cx <= cw + 1; cx++)
            {
                int fx = Math.Clamp(cx == 0 ? 0 : (cx > cw ? roiW + 1 : (2 * cx) - 1), 0, roiW + 1);
                coarseU[cRow + cx] = fineU[(fy * gw) + fx];
                coarseDiv[cRow + cx] = 0f;
            }
        }

        for (int cy = 1; cy <= ch; cy++)
        {
            int fy0 = Math.Min(roiH, (2 * cy) - 1), fy1 = Math.Min(roiH, 2 * cy);
            int cRow = cy * cgw;
            for (int cx = 1; cx <= cw; cx++)
            {
                int cIdx = cRow + cx;
                if (coarseMask[cIdx] == 0) continue;
                int fx0 = Math.Min(roiW, (2 * cx) - 1), fx1 = Math.Min(roiW, 2 * cx);
                coarseDiv[cIdx] = fineDiv[(fy0 * gw) + fx0] + fineDiv[(fy0 * gw) + fx1]
                                + fineDiv[(fy1 * gw) + fx0] + fineDiv[(fy1 * gw) + fx1];
            }
        }

        float coarseOmega = Math.Clamp(2f / (1f + MathF.Sin(MathF.PI / (Math.Max(cw, ch) + 2f))), 1.0f, 1.92f);
        SolvePoissonRedBlackSor(coarseU, coarseDiv, coarseMask, cgw, cw, ch, coarseOmega, maxIterations: 300, tolerance: 5e-3f);

        for (int gy = 1; gy <= roiH; gy++)
        {
            float cyF = (gy + 1) * 0.5f;
            int cy0 = Math.Clamp((int)cyF, 0, ch), cy1 = Math.Min(ch + 1, cy0 + 1);
            float ty = cyF - cy0;
            int gRow = gy * gw;
            for (int gx = 1; gx <= roiW; gx++)
            {
                int fIdx = gRow + gx;
                if (fineMask[fIdx] == 0) continue;
                float cxF = (gx + 1) * 0.5f;
                int cx0 = Math.Clamp((int)cxF, 0, cw), cx1 = Math.Min(cw + 1, cx0 + 1);
                float tx = cxF - cx0;
                float top = coarseU[(cy0 * cgw) + cx0] + ((coarseU[(cy0 * cgw) + cx1] - coarseU[(cy0 * cgw) + cx0]) * tx);
                float bot = coarseU[(cy1 * cgw) + cx0] + ((coarseU[(cy1 * cgw) + cx1] - coarseU[(cy1 * cgw) + cx0]) * tx);
                fineU[fIdx] = top + ((bot - top) * ty);
            }
        }
    }

    private static void SolvePoissonRedBlackSor(
        Span<float> u, ReadOnlySpan<float> div, ReadOnlySpan<byte> inMask,
        int gw, int roiW, int roiH, float omega, int maxIterations, float tolerance)
    {
        for (int iter = 0; iter < maxIterations; iter++)
        {
            float maxDelta = 0f;
            for (int parity = 0; parity < 2; parity++)
            {
                for (int gy = 1; gy <= roiH; gy++)
                {
                    int row = gy * gw;
                    int startX = 1 + ((gy + parity) & 1);
                    for (int gx = startX; gx <= roiW; gx += 2)
                    {
                        int idx = row + gx;
                        if (inMask[idx] == 0) continue;
                        float gs = 0.25f * (u[idx - 1] + u[idx + 1] + u[idx - gw] + u[idx + gw] + div[idx]);
                        float delta = omega * (gs - u[idx]);
                        u[idx] += delta;
                        float absD = MathF.Abs(delta);
                        if (absD > maxDelta) maxDelta = absD;
                    }
                }
            }
            if (maxDelta < tolerance) break;
        }
    }
}
