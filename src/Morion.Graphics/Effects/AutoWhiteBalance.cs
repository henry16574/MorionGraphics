namespace Morion.Graphics.Effects;

/// <summary>自動白平衡演算法模式。</summary>
public enum AutoWhiteBalanceMode : byte
{
    /// <summary>逐通道百分位裁剪拉伸（Simplest Color Balance）。</summary>
    Simple = 0,
    /// <summary>灰世界假設（Gray-World，排除過飽和像素後縮放至共同灰階基準）。</summary>
    GrayWorld = 1
}

/// <summary>
/// 純託管、零配置自動白平衡處理器（Simplest Color Balance 與 Gray-World），
/// 支援 1/3/4 通道（4 通道保留 Alpha 不變，RGB 與 BGR 順序對稱等價）。
/// </summary>
public static class AutoWhiteBalance
{
    /// <summary>逐通道百分位裁剪拉伸白平衡（嚴格 0 B 配置，支援原地操作）。</summary>
    public static void SimpleInto(
        ReadOnlySpan<byte> src, int width, int height, int channels, int srcRowBytes,
        Span<byte> dst, int dstRowBytes,
        float clipPercent = 1f)
    {
        ValidateBuffers(src, width, height, channels, srcRowBytes, dst, dstRowBytes, allowGray: true, out int sStride, out int dStride);
        if (!(clipPercent >= 0f && clipPercent < 50f && float.IsFinite(clipPercent)))
            throw new ArgumentOutOfRangeException(nameof(clipPercent), clipPercent, "clipPercent must be finite in [0, 50).");

        int colorCh = channels == 4 ? 3 : channels;
        long totalPixels = (long)width * height;
        long clipCount = (long)Math.Floor(totalPixels * (clipPercent * 0.01));

        Span<int> hists = stackalloc int[colorCh * 256];
        hists.Clear();
        AccumulateHistograms(src, width, height, channels, sStride, hists);

        Span<byte> luts = stackalloc byte[colorCh * 256];
        for (int c = 0; c < colorCh; c++)
        {
            ReadOnlySpan<int> hist = hists.Slice(c * 256, 256);
            Span<byte> lut = luts.Slice(c * 256, 256);
            int lowVal = 0, highVal = 255;
            long acc = 0;
            for (int i = 0; i < 256; i++)
            {
                acc += hist[i];
                if (acc > clipCount) { lowVal = i; break; }
            }
            acc = 0;
            for (int i = 255; i >= 0; i--)
            {
                acc += hist[i];
                if (acc > clipCount) { highVal = i; break; }
            }
            if (highVal <= lowVal)
            {
                for (int i = 0; i < 256; i++) lut[i] = (byte)i;
            }
            else
            {
                double scale = 255.0 / (highVal - lowVal);
                for (int i = 0; i < 256; i++)
                    lut[i] = (byte)Math.Clamp((int)Math.Round((i - lowVal) * scale), 0, 255);
            }
        }

        ApplyLut(src, sStride, dst, dStride, width, height, channels, colorCh, luts);
    }

    /// <summary>Gray-World 自動白平衡（嚴格 0 B 配置，支援原地操作）。</summary>
    public static void GrayWorldInto(
        ReadOnlySpan<byte> src, int width, int height, int channels, int srcRowBytes,
        Span<byte> dst, int dstRowBytes,
        float saturationThreshold = 0.9f)
    {
        ValidateBuffers(src, width, height, channels, srcRowBytes, dst, dstRowBytes, allowGray: false, out int sStride, out int dStride);
        if (!(saturationThreshold > 0f && saturationThreshold <= 1f && float.IsFinite(saturationThreshold)))
            throw new ArgumentOutOfRangeException(nameof(saturationThreshold), saturationThreshold, "saturationThreshold must be finite in (0, 1].");

        int satLimit = (int)Math.Floor(saturationThreshold * 255f);
        long sum0 = 0, sum1 = 0, sum2 = 0, all0 = 0, all1 = 0, all2 = 0;
        long validCount = 0, totalCount = (long)width * height;
        AccumulateGrayWorld(src, width, height, channels, sStride, satLimit, ref sum0, ref sum1, ref sum2, ref all0, ref all1, ref all2, ref validCount);

        double inv = validCount > 0 ? 1.0 / validCount : 1.0 / totalCount;
        double m0 = (validCount > 0 ? sum0 : all0) * inv;
        double m1 = (validCount > 0 ? sum1 : all1) * inv;
        double m2 = (validCount > 0 ? sum2 : all2) * inv;
        double avg = (m0 + m1 + m2) / 3.0;
        double g0 = m0 > 1e-6 ? avg / m0 : 1.0;
        double g1 = m1 > 1e-6 ? avg / m1 : 1.0;
        double g2 = m2 > 1e-6 ? avg / m2 : 1.0;

        Span<byte> luts = stackalloc byte[3 * 256];
        for (int i = 0; i < 256; i++)
        {
            luts[i] = (byte)Math.Clamp((int)Math.Round(i * g0), 0, 255);
            luts[256 + i] = (byte)Math.Clamp((int)Math.Round(i * g1), 0, 255);
            luts[512 + i] = (byte)Math.Clamp((int)Math.Round(i * g2), 0, 255);
        }

        ApplyLut(src, sStride, dst, dStride, width, height, channels, 3, luts);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void AccumulateGrayWorld(
        ReadOnlySpan<byte> src, int width, int height, int channels, int sStride, int satLimit,
        ref long sum0, ref long sum1, ref long sum2, ref long all0, ref long all1, ref long all2, ref long validCount)
    {
        uint uSat = (uint)satLimit;
        int rowLen = width * channels;
        if (channels == 4 && BitConverter.IsLittleEndian && width <= 16_000_000)
        {
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<uint> rowU = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(src.Slice(y * sStride, rowLen));
                int x = 0;
                if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated && rowU.Length >= 8)
                {
                    var vMask = System.Runtime.Intrinsics.Vector256.Create(0xFFu);
                    var vSat = System.Runtime.Intrinsics.Vector256.Create(uSat);
                    var vA0 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vA1 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vA2 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vS0 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vS1 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vS2 = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    var vCnt = System.Runtime.Intrinsics.Vector256<uint>.Zero;
                    ref uint rRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(rowU);
                    for (; x <= rowU.Length - 8; x += 8)
                    {
                        var px = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref rRef, (nuint)x);
                        var c0 = px & vMask;
                        var c1 = (px >> 8) & vMask;
                        var c2 = (px >> 16) & vMask;
                        var m = System.Runtime.Intrinsics.Vector256.LessThanOrEqual(System.Runtime.Intrinsics.Vector256.Max(c0, System.Runtime.Intrinsics.Vector256.Max(c1, c2)), vSat);
                        vA0 += c0; vA1 += c1; vA2 += c2;
                        vS0 += c0 & m; vS1 += c1 & m; vS2 += c2 & m;
                        vCnt -= m;
                    }
                    all0 += System.Runtime.Intrinsics.Vector256.Sum(vA0);
                    all1 += System.Runtime.Intrinsics.Vector256.Sum(vA1);
                    all2 += System.Runtime.Intrinsics.Vector256.Sum(vA2);
                    sum0 += System.Runtime.Intrinsics.Vector256.Sum(vS0);
                    sum1 += System.Runtime.Intrinsics.Vector256.Sum(vS1);
                    sum2 += System.Runtime.Intrinsics.Vector256.Sum(vS2);
                    validCount += System.Runtime.Intrinsics.Vector256.Sum(vCnt);
                }
                else if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated && rowU.Length >= 4)
                {
                    var vMask = System.Runtime.Intrinsics.Vector128.Create(0xFFu);
                    var vSat = System.Runtime.Intrinsics.Vector128.Create(uSat);
                    var vA0 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vA1 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vA2 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vS0 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vS1 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vS2 = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    var vCnt = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    ref uint rRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(rowU);
                    for (; x <= rowU.Length - 4; x += 4)
                    {
                        var px = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref rRef, (nuint)x);
                        var c0 = px & vMask;
                        var c1 = (px >> 8) & vMask;
                        var c2 = (px >> 16) & vMask;
                        var m = System.Runtime.Intrinsics.Vector128.LessThanOrEqual(System.Runtime.Intrinsics.Vector128.Max(c0, System.Runtime.Intrinsics.Vector128.Max(c1, c2)), vSat);
                        vA0 += c0; vA1 += c1; vA2 += c2;
                        vS0 += c0 & m; vS1 += c1 & m; vS2 += c2 & m;
                        vCnt -= m;
                    }
                    all0 += System.Runtime.Intrinsics.Vector128.Sum(vA0);
                    all1 += System.Runtime.Intrinsics.Vector128.Sum(vA1);
                    all2 += System.Runtime.Intrinsics.Vector128.Sum(vA2);
                    sum0 += System.Runtime.Intrinsics.Vector128.Sum(vS0);
                    sum1 += System.Runtime.Intrinsics.Vector128.Sum(vS1);
                    sum2 += System.Runtime.Intrinsics.Vector128.Sum(vS2);
                    validCount += System.Runtime.Intrinsics.Vector128.Sum(vCnt);
                }
                for (; x < rowU.Length; x++)
                {
                    uint px = rowU[x];
                    uint c0 = px & 0xFFu, c1 = (px >> 8) & 0xFFu, c2 = (px >> 16) & 0xFFu;
                    all0 += c0; all1 += c1; all2 += c2;
                    if (Math.Max(c0, Math.Max(c1, c2)) <= uSat) { sum0 += c0; sum1 += c1; sum2 += c2; validCount++; }
                }
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> sr = src.Slice(y * sStride, rowLen);
            for (int p = 0; p < rowLen; p += channels)
            {
                uint c0 = sr[p], c1 = sr[p + 1], c2 = sr[p + 2];
                all0 += c0; all1 += c1; all2 += c2;
                if (Math.Max(c0, Math.Max(c1, c2)) <= uSat) { sum0 += c0; sum1 += c1; sum2 += c2; validCount++; }
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void AccumulateHistograms(ReadOnlySpan<byte> src, int width, int height, int channels, int sStride, Span<int> hists)
    {
        if (channels == 1)
        {
            Span<int> hB = stackalloc int[256];
            hB.Clear();
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> sr = src.Slice(y * sStride, width);
                int x = 0;
                for (; x + 1 < width; x += 2) { hists[sr[x]]++; hB[sr[x + 1]]++; }
                if (x < width) hists[sr[x]]++;
            }
            for (int i = 0; i < 256; i++) hists[i] += hB[i];
            return;
        }

        Span<int> h0 = hists.Slice(0, 256), h1 = hists.Slice(256, 256), h2 = hists.Slice(512, 256);
        int rowLen = width * channels;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> sr = src.Slice(y * sStride, rowLen);
            for (int p = 0; p < rowLen; p += channels)
            {
                h0[sr[p]]++;
                h1[sr[p + 1]]++;
                h2[sr[p + 2]]++;
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void ApplyLut(
        ReadOnlySpan<byte> src, int sStride, Span<byte> dst, int dStride,
        int width, int height, int channels, int colorCh, ReadOnlySpan<byte> luts)
    {
        _ = colorCh;
        int rowLen = width * channels;
        if (channels == 1)
        {
            ReadOnlySpan<byte> l0 = luts.Slice(0, 256);
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> sr = src.Slice(y * sStride, rowLen);
                Span<byte> dr = dst.Slice(y * dStride, rowLen);
                for (int x = 0; x < rowLen; x++) dr[x] = l0[sr[x]];
            }
            return;
        }

        ReadOnlySpan<byte> lut0 = luts.Slice(0, 256), lut1 = luts.Slice(256, 256), lut2 = luts.Slice(512, 256);
        if (channels == 4)
        {
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> sr = src.Slice(y * sStride, rowLen);
                Span<byte> dr = dst.Slice(y * dStride, rowLen);
                for (int p = 0; p < rowLen; p += 4)
                {
                    byte a = sr[p + 3];
                    dr[p] = lut0[sr[p]];
                    dr[p + 1] = lut1[sr[p + 1]];
                    dr[p + 2] = lut2[sr[p + 2]];
                    dr[p + 3] = a;
                }
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> sr = src.Slice(y * sStride, rowLen);
                Span<byte> dr = dst.Slice(y * dStride, rowLen);
                for (int p = 0; p < rowLen; p += 3)
                {
                    dr[p] = lut0[sr[p]];
                    dr[p + 1] = lut1[sr[p + 1]];
                    dr[p + 2] = lut2[sr[p + 2]];
                }
            }
        }
    }

    private static void ValidateBuffers(
        ReadOnlySpan<byte> src, int w, int h, int ch, int srcRowBytes,
        Span<byte> dst, int dstRowBytes, bool allowGray, out int sStride, out int dStride)
    {
        if (w <= 0 || h <= 0) throw new ArgumentOutOfRangeException(nameof(w), "Dimensions must be positive.");
        bool validCh = allowGray ? (ch is 1 or 3 or 4) : (ch is 3 or 4);
        if (!validCh) throw new ArgumentOutOfRangeException(nameof(ch), ch, "Unsupported channel count for auto white balance.");
        int minRow = checked(w * ch);
        sStride = srcRowBytes <= 0 ? minRow : srcRowBytes;
        dStride = dstRowBytes <= 0 ? minRow : dstRowBytes;
        long reqSrc = ((long)(h - 1) * sStride) + minRow;
        long reqDst = ((long)(h - 1) * dStride) + minRow;
        if (sStride < minRow || src.Length < reqSrc)
            throw new ArgumentException("Source buffer is too small.", nameof(src));
        if (dStride < minRow || dst.Length < reqDst)
            throw new ArgumentException("Destination buffer is too small.", nameof(dst));
        if (src.Slice(0, (int)Math.Min(reqSrc, src.Length)).Overlaps(dst.Slice(0, (int)Math.Min(reqDst, dst.Length)), out int overlapOffset)
            && (overlapOffset != 0 || sStride != dStride))
        {
            throw new ArgumentException("Partially overlapping source and destination buffers are not supported.", nameof(dst));
        }
    }
}
