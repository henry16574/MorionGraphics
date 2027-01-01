using System.Runtime.CompilerServices;

namespace Morion.Graphics.Imaging;

/// <summary>標準 2×2 Bayer 濾色片陣列（CFA）排列（依左上角起算 <c>[p00, p01; p10, p11]</c>）。</summary>
public enum BayerCfaPattern : byte
{
    /// <summary><c>[B, G; G, R]</c>（對應 OpenCV <c>COLOR_BayerRG2*</c>）。</summary>
    Bggr = 0,
    /// <summary><c>[G, B; R, G]</c>（對應 OpenCV <c>COLOR_BayerGR2*</c>）。</summary>
    Gbrg = 1,
    /// <summary><c>[R, G; G, B]</c>（對應 OpenCV <c>COLOR_BayerBG2*</c>）。</summary>
    Rggb = 2,
    /// <summary><c>[G, R; B, G]</c>（對應 OpenCV <c>COLOR_BayerGB2*</c>）。</summary>
    Grbg = 3
}

/// <summary>Bayer 去馬賽克演算法。</summary>
public enum BayerDemosaicAlgorithm : byte
{
    /// <summary>3×3 雙線性內插去馬賽克（快速）。</summary>
    Bilinear = 0,
    /// <summary>5×5 Malvar-He-Cutler 邊緣感知梯度修正去馬賽克（高畫質，抑制偽色）。</summary>
    MalvarHeCutler5x5 = 1
}

/// <summary>
/// 公開純安全、零配置且支援跨 ISA SIMD 的 Bayer CFA 去馬賽克轉換器
/// （供 <c>Morion.Graphics.Codecs.Dng</c> 與 <c>Morion.Graphics.CV</c> 共用）。
/// </summary>
public static partial class BayerDemosaic
{
    /// <summary>將單通道 8-bit Bayer CFA 影像去馬賽克並零配置寫入 3 通道 RGB888 或 BGR888 緩衝區。</summary>
    public static void DemosaicInto(
        ReadOnlySpan<byte> srcCfa, int width, int height, int srcRowBytes,
        Span<byte> dstPixels, in PixmapInfo dstInfo,
        BayerCfaPattern pattern,
        BayerDemosaicAlgorithm algorithm = BayerDemosaicAlgorithm.MalvarHeCutler5x5,
        int dstRowBytes = 0)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Dimensions must be positive.");
        if (dstInfo.Width != width || dstInfo.Height != height)
            throw new ArgumentException("Destination dimensions must match source.", nameof(dstInfo));
        if (dstInfo.Format is not (PixelFormat.Rgb888 or PixelFormat.Bgr888))
            throw new NotSupportedException($"Unsupported destination format {dstInfo.Format}; expected Rgb888 or Bgr888.");
        int sStride = srcRowBytes <= 0 ? width : srcRowBytes;
        if (sStride < width || srcCfa.Length < ((long)(height - 1) * sStride) + width)
            throw new ArgumentException("Source CFA buffer is too small.", nameof(srcCfa));
        int dStride = dstRowBytes <= 0 ? dstInfo.MinimumRowBytes : dstRowBytes;
        if (dStride < dstInfo.MinimumRowBytes || dstPixels.Length < ((long)(height - 1) * dStride) + dstInfo.MinimumRowBytes)
            throw new ArgumentException("Destination buffer is too small.", nameof(dstPixels));
        if (srcCfa.Overlaps(dstPixels))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");

        (int redRow, int redCol) = GetRedParity(pattern);
        bool isBgr = dstInfo.Format == PixelFormat.Bgr888;
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;

        switch (algorithm)
        {
            case BayerDemosaicAlgorithm.Bilinear:
                DemosaicByteBilinear(srcCfa, sStride, width, height, dstPixels, dStride, redRow, redCol, rOff, bOff);
                break;
            case BayerDemosaicAlgorithm.MalvarHeCutler5x5:
                DemosaicByteMalvar5x5(srcCfa, sStride, width, height, dstPixels, dStride, redRow, redCol, rOff, bOff);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported BayerDemosaicAlgorithm.");
        }
    }

    /// <summary>將線性浮點 Bayer CFA 陣列以 5×5 Malvar-He-Cutler SIMD 核心去馬賽克為緊密 3 通道線性 RGB 浮點陣列（供 DNG 等管線共用）。</summary>
    public static void DemosaicFloatInto(
        ReadOnlySpan<float> srcCfa, int width, int height,
        Span<float> dstRgbLinear,
        BayerCfaPattern pattern,
        bool enableParallel = true)
    {
        (byte p00, byte p01, byte p10, byte p11) = GetDngPatternBytes(pattern);
        DemosaicFloatInto(srcCfa, width, height, dstRgbLinear, p00, p01, p10, p11, enableParallel);
    }

    /// <summary>將線性浮點 Bayer CFA 陣列以指定 2×2 通道碼（0=R, 1=G, 2=B）去馬賽克為 3 通道線性 RGB 浮點陣列。</summary>
    public static void DemosaicFloatInto(
        ReadOnlySpan<float> srcCfa, int width, int height,
        Span<float> dstRgbLinear,
        byte p00, byte p01, byte p10, byte p11,
        bool enableParallel = true)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Dimensions must be positive.");
        long pxCount = (long)width * height;
        if (srcCfa.Length < pxCount)
            throw new ArgumentException("Source CFA buffer too small.", nameof(srcCfa));
        if (dstRgbLinear.Length < checked(pxCount * 3))
            throw new ArgumentException("Destination RGB buffer too small.", nameof(dstRgbLinear));
        if (srcCfa.Overlaps(dstRgbLinear))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");

        DemosaicFloatMalvar5x5Core(srcCfa, width, height, p00, p01, p10, p11, dstRgbLinear, enableParallel);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int RedRow, int RedCol) GetRedParity(BayerCfaPattern pattern) => pattern switch
    {
        BayerCfaPattern.Rggb => (0, 0),
        BayerCfaPattern.Grbg => (0, 1),
        BayerCfaPattern.Gbrg => (1, 0),
        BayerCfaPattern.Bggr => (1, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(pattern), pattern, "Unsupported BayerCfaPattern.")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte P00, byte P01, byte P10, byte P11) GetDngPatternBytes(BayerCfaPattern pattern) => pattern switch
    {
        BayerCfaPattern.Rggb => (0, 1, 1, 2),
        BayerCfaPattern.Grbg => (1, 0, 2, 1),
        BayerCfaPattern.Gbrg => (1, 2, 0, 1),
        BayerCfaPattern.Bggr => (2, 1, 1, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(pattern), pattern, "Unsupported BayerCfaPattern.")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int v) => (uint)v <= 255u ? (byte)v : (v < 0 ? (byte)0 : (byte)255);

    private static void DemosaicByteBilinear(
        ReadOnlySpan<byte> src, int sStride, int w, int h, Span<byte> dst, int dStride,
        int redRow, int redCol, int rOff, int bOff)
    {
        if (w >= 3 && h >= 3)
        {
            for (int y = 1; y < h - 1; y++)
            {
                Span<byte> dr = dst.Slice(y * dStride, w * 3);
                bool isRedRow = (y & 1) == redRow;
                ReadOnlySpan<byte> rowM1 = src.Slice((y - 1) * sStride, w);
                ReadOnlySpan<byte> row0 = src.Slice(y * sStride, w);
                ReadOnlySpan<byte> rowP1 = src.Slice((y + 1) * sStride, w);

                for (int x = 1; x < w - 1; x++)
                {
                    bool isRedCol = (x & 1) == redCol;
                    int xm1 = x - 1, xp1 = x + 1, c = row0[x];
                    int r, g, b;
                    if (isRedRow && isRedCol)
                    {
                        r = c;
                        g = (rowM1[x] + rowP1[x] + row0[xm1] + row0[xp1] + 2) >> 2;
                        b = (rowM1[xm1] + rowM1[xp1] + rowP1[xm1] + rowP1[xp1] + 2) >> 2;
                    }
                    else if (!isRedRow && !isRedCol)
                    {
                        b = c;
                        g = (rowM1[x] + rowP1[x] + row0[xm1] + row0[xp1] + 2) >> 2;
                        r = (rowM1[xm1] + rowM1[xp1] + rowP1[xm1] + rowP1[xp1] + 2) >> 2;
                    }
                    else if (isRedRow)
                    {
                        g = c;
                        r = (row0[xm1] + row0[xp1] + 1) >> 1;
                        b = (rowM1[x] + rowP1[x] + 1) >> 1;
                    }
                    else
                    {
                        g = c;
                        r = (rowM1[x] + rowP1[x] + 1) >> 1;
                        b = (row0[xm1] + row0[xp1] + 1) >> 1;
                    }
                    int di = x * 3;
                    dr[di + rOff] = (byte)r;
                    dr[di + 1] = (byte)g;
                    dr[di + bOff] = (byte)b;
                }

                dr[0] = dr[3]; dr[1] = dr[4]; dr[2] = dr[5];
                int last = (w - 1) * 3, prev = (w - 2) * 3;
                dr[last] = dr[prev]; dr[last + 1] = dr[prev + 1]; dr[last + 2] = dr[prev + 2];
            }

            int rowBytes = w * 3;
            dst.Slice(dStride, rowBytes).CopyTo(dst.Slice(0, rowBytes));
            dst.Slice((h - 2) * dStride, rowBytes).CopyTo(dst.Slice((h - 1) * dStride, rowBytes));
            return;
        }

        for (int y = 0; y < h; y++)
        {
            Span<byte> dr = dst.Slice(y * dStride, w * 3);
            bool isRedRow = (y & 1) == redRow;
            ReadOnlySpan<byte> rowM1 = src.Slice(Math.Max(0, y - 1) * sStride, w);
            ReadOnlySpan<byte> row0 = src.Slice(y * sStride, w);
            ReadOnlySpan<byte> rowP1 = src.Slice(Math.Min(h - 1, y + 1) * sStride, w);
            for (int x = 0; x < w; x++)
            {
                bool isRedCol = (x & 1) == redCol;
                int xm1 = Math.Max(0, x - 1), xp1 = Math.Min(w - 1, x + 1), c = row0[x];
                int r, g, b;
                if (isRedRow && isRedCol)
                {
                    r = c;
                    g = (rowM1[x] + rowP1[x] + row0[xm1] + row0[xp1] + 2) >> 2;
                    b = (rowM1[xm1] + rowM1[xp1] + rowP1[xm1] + rowP1[xp1] + 2) >> 2;
                }
                else if (!isRedRow && !isRedCol)
                {
                    b = c;
                    g = (rowM1[x] + rowP1[x] + row0[xm1] + row0[xp1] + 2) >> 2;
                    r = (rowM1[xm1] + rowM1[xp1] + rowP1[xm1] + rowP1[xp1] + 2) >> 2;
                }
                else if (isRedRow)
                {
                    g = c;
                    r = (row0[xm1] + row0[xp1] + 1) >> 1;
                    b = (rowM1[x] + rowP1[x] + 1) >> 1;
                }
                else
                {
                    g = c;
                    r = (rowM1[x] + rowP1[x] + 1) >> 1;
                    b = (row0[xm1] + row0[xp1] + 1) >> 1;
                }
                int di = x * 3;
                dr[di + rOff] = (byte)r;
                dr[di + 1] = (byte)g;
                dr[di + bOff] = (byte)b;
            }
        }
    }

    private static void DemosaicByteMalvar5x5(
        ReadOnlySpan<byte> src, int sStride, int w, int h, Span<byte> dst, int dStride,
        int redRow, int redCol, int rOff, int bOff)
    {
        for (int y = 0; y < h; y++)
        {
            Span<byte> dr = dst.Slice(y * dStride, w * 3);
            bool isRedRow = (y & 1) == redRow;
            int ym2 = Math.Clamp(y - 2, 0, h - 1) * sStride;
            int ym1 = Math.Clamp(y - 1, 0, h - 1) * sStride;
            int y0 = y * sStride;
            int yp1 = Math.Clamp(y + 1, 0, h - 1) * sStride;
            int yp2 = Math.Clamp(y + 2, 0, h - 1) * sStride;

            for (int x = 0; x < w; x++)
            {
                bool isRedCol = (x & 1) == redCol;
                int xm2 = Math.Clamp(x - 2, 0, w - 1);
                int xm1 = Math.Clamp(x - 1, 0, w - 1);
                int xp1 = Math.Clamp(x + 1, 0, w - 1);
                int xp2 = Math.Clamp(x + 2, 0, w - 1);

                int c = src[y0 + x];
                int n = src[ym1 + x], s = src[yp1 + x], w1 = src[y0 + xm1], e1 = src[y0 + xp1];
                int n2 = src[ym2 + x], s2 = src[yp2 + x], w2 = src[y0 + xm2], e2 = src[y0 + xp2];
                int nw = src[ym1 + xm1], ne = src[ym1 + xp1], sw = src[yp1 + xm1], se = src[yp1 + xp1];

                int r, g, b;
                if (isRedRow && isRedCol)
                {
                    r = c;
                    g = ((4 * c) + (2 * (n + s + w1 + e1)) - (n2 + s2 + w2 + e2) + 4) >> 3;
                    b = ((12 * c) + (4 * (nw + ne + sw + se)) - (3 * (n2 + s2 + w2 + e2)) + 8) >> 4;
                }
                else if (!isRedRow && !isRedCol)
                {
                    b = c;
                    g = ((4 * c) + (2 * (n + s + w1 + e1)) - (n2 + s2 + w2 + e2) + 4) >> 3;
                    r = ((12 * c) + (4 * (nw + ne + sw + se)) - (3 * (n2 + s2 + w2 + e2)) + 8) >> 4;
                }
                else if (isRedRow)
                {
                    g = c;
                    int diag = nw + ne + sw + se;
                    r = ((10 * c) + (8 * (w1 + e1)) - (2 * diag) - (2 * (w2 + e2)) + (n2 + s2) + 8) >> 4;
                    b = ((10 * c) + (8 * (n + s)) - (2 * diag) - (2 * (n2 + s2)) + (w2 + e2) + 8) >> 4;
                }
                else
                {
                    g = c;
                    int diag = nw + ne + sw + se;
                    r = ((10 * c) + (8 * (n + s)) - (2 * diag) - (2 * (n2 + s2)) + (w2 + e2) + 8) >> 4;
                    b = ((10 * c) + (8 * (w1 + e1)) - (2 * diag) - (2 * (w2 + e2)) + (n2 + s2) + 8) >> 4;
                }

                int di = x * 3;
                dr[di + rOff] = ClampByte(r);
                dr[di + 1] = ClampByte(g);
                dr[di + bOff] = ClampByte(b);
            }
        }
    }
}
