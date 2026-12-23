using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

public static partial class JpegDecoder
{
    private static readonly float[] Idct2x2Basis = BuildScaledIdctBasis(2);
    private static readonly float[] Idct4x4Basis = BuildScaledIdctBasis(4);

    private static float[] BuildScaledIdctBasis(int n)
    {
        // Standard ITU-T T.81 IDCT basis restricted to top-left n x n frequencies, scaled by n/8
        float[] table = new float[n * n];
        float normScale = (float)n / 8f;
        for (int u = 0; u < n; u++)
        {
            float cu = u == 0 ? MathF.Sqrt(1f / n) : MathF.Sqrt(2f / n);
            for (int x = 0; x < n; x++)
            {
                table[(u * n) + x] = cu * MathF.Cos(((2 * x + 1) * u * MathF.PI) / (2f * n)) * MathF.Sqrt(normScale);
            }
        }
        return table;
    }

    /// <summary>計算原生 DCT 縮放後之輸出尺寸（<paramref name="scaleNumerator"/> ∈ {1, 2, 4, 8}）。</summary>
    public static PointI GetScaledDimensions(int width, int height, int scaleNumerator)
    {
        int n = NormalizeScaleNumerator(scaleNumerator);
        return new PointI(
            Math.Max(1, ((width * n) + 7) / 8),
            Math.Max(1, ((height * n) + 7) / 8));
    }

    public static int NormalizeScaleNumerator(int scaleNumerator) => scaleNumerator switch
    {
        <= 1 => 1,
        <= 2 => 2,
        <= 4 => 4,
        _ => 8
    };

    /// <summary>
    /// 選擇滿足目標尺寸的最小原生 DCT 縮放分子（1/8、1/4、1/2 或 1/1）。
    /// </summary>
    public static int SelectScaleNumerator(int srcW, int srcH, int targetW, int targetH)
    {
        if (targetW <= 0 || targetH <= 0) return 8;
        int[] candidates = [1, 2, 4, 8];
        foreach (int n in candidates)
        {
            PointI sz = GetScaledDimensions(srcW, srcH, n);
            if (sz.X >= targetW && sz.Y >= targetH)
                return n;
        }
        return 8;
    }

    /// <summary>
    /// 原生 DCT 縮放解碼（支援 1/8、1/4、1/2、1/1；涵蓋 Baseline SOF0/SOF1 與 Progressive SOF2，1/3/4 通道）。
    /// </summary>
    public static bool TryDecodeScaled(
        ReadOnlySpan<byte> jpegBytes,
        int scaleNumerator,
        bool applyExifOrientation,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        int n = NormalizeScaleNumerator(scaleNumerator);
        if (n == 8) return TryDecode(jpegBytes, applyExifOrientation, out image, out error);

        image = null;
        if (!TryParseHeaders(jpegBytes, out JpegHeaderState hdr, out int sosOffset, out ReadOnlySpan<byte> firstSos, out error))
            return false;

        try
        {
            if (!hdr.IsProgressive)
            {
                if (!DecodeBaselineScaledIntoPlanes(jpegBytes, sosOffset, firstSos, hdr, n,
                        firstMcuY: 0, lastMcuY: hdr.McuRows - 1, firstMcuX: 0, lastMcuX: hdr.McuCols - 1, out error))
                    return false;
            }
            else
            {
                AllocateProgressiveCoeffs(hdr.Width, hdr.Height, hdr.MaxH, hdr.MaxV, hdr.Components);
                if (!DecodeAllProgressiveScans(jpegBytes, hdr, out error))
                    return false;
                FinalizeProgressiveScaledPlanes(hdr, n);
            }

            PointI scaled = GetScaledDimensions(hdr.Width, hdr.Height, n);
            byte[] rgba = ConvertPlanesToRgba(scaled.X, scaled.Y, hdr.MaxH, hdr.MaxV, hdr.Components, hdr.AdobeTransform);
            var rawImg = new RgbaImage(scaled.X, scaled.Y, rgba, hasNonOpaqueAlpha: false);
            image = applyExifOrientation ? ExifOrientationHelper.ApplyOrigin(rawImg, hdr.Orientation) : rawImg;
            error = null;
            return true;
        }
        finally
        {
            ReturnComponentPlanes(hdr.Components);
        }
    }

    /// <summary>
    /// 真・局部區域（Subset）解碼：Baseline JPEG 僅分配目標 MCU 列之平面、僅對目標區塊做 IDCT，並於離開目標列後提前終止熵解碼。
    /// </summary>
    public static bool TryDecodeSubset(
        ReadOnlySpan<byte> jpegBytes,
        RectI subset,
        int scaleNumerator,
        bool applyExifOrientation,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        int n = NormalizeScaleNumerator(scaleNumerator);
        if (!TryParseHeaders(jpegBytes, out JpegHeaderState hdr, out int sosOffset, out ReadOnlySpan<byte> firstSos, out error))
            return false;

        if (hdr.IsProgressive || (applyExifOrientation && hdr.Orientation != EncodedOrigin.TopLeft))
        {
            // Progressive 或需旋轉之 EXIF 改走原生 DCT 縮放後裁切
            if (!TryDecodeScaled(jpegBytes, n, applyExifOrientation, out RgbaImage? full, out error) || full is null)
                return false;
            image = CropRgba(full, subset);
            return image is not null;
        }

        PointI scaled = GetScaledDimensions(hdr.Width, hdr.Height, n);
        RectI clamped = subset.Intersect(new RectI(0, 0, scaled.X, scaled.Y));
        if (clamped.IsEmpty)
        {
            error = "JPEG_SUBSET_EMPTY: Subset does not intersect decoded image bounds.";
            return false;
        }

        int mcuW = hdr.MaxH * n;
        int mcuH = hdr.MaxV * n;
        int firstMcuX = Math.Clamp(clamped.Left / mcuW, 0, hdr.McuCols - 1);
        int lastMcuX = Math.Clamp((clamped.Right - 1) / mcuW, firstMcuX, hdr.McuCols - 1);
        int firstMcuY = Math.Clamp(clamped.Top / mcuH, 0, hdr.McuRows - 1);
        int lastMcuY = Math.Clamp((clamped.Bottom - 1) / mcuH, firstMcuY, hdr.McuRows - 1);

        try
        {
            if (!DecodeBaselineScaledIntoPlanes(jpegBytes, sosOffset, firstSos, hdr, n,
                    firstMcuY, lastMcuY, firstMcuX, lastMcuX, out error))
                return false;

            int stripRowCount = (lastMcuY - firstMcuY + 1) * mcuH;
            byte[] stripRgba = ConvertSubsetStripToRgba(
                scaled.X, clamped.Left, clamped.Top - (firstMcuY * mcuH), clamped.Width, clamped.Height,
                stripRowCount, hdr.MaxH, hdr.MaxV, hdr.Components, hdr.AdobeTransform, n);
            image = new RgbaImage(clamped.Width, clamped.Height, stripRgba, hasNonOpaqueAlpha: false);
            error = null;
            return true;
        }
        finally
        {
            ReturnComponentPlanes(hdr.Components);
        }
    }

    private sealed class JpegHeaderState
    {
        public int[][] QTables = new int[4][];
        public HuffmanTable?[] DcTables = new HuffmanTable?[4];
        public HuffmanTable?[] AcTables = new HuffmanTable?[4];
        public ComponentInfo[] Components = [];
        public int Width;
        public int Height;
        public int MaxH = 1;
        public int MaxV = 1;
        public int McuCols;
        public int McuRows;
        public int RestartInterval;
        public bool IsProgressive;
        public byte AdobeTransform = 255;
        public EncodedOrigin Orientation = EncodedOrigin.TopLeft;
    }

    private static bool TryParseHeaders(
        ReadOnlySpan<byte> jpegBytes,
        out JpegHeaderState hdr,
        out int firstSosDataPos,
        out ReadOnlySpan<byte> firstSosSeg,
        out string? error)
    {
        hdr = new JpegHeaderState();
        firstSosDataPos = 0;
        firstSosSeg = default;
        if (jpegBytes.Length < 4 || jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8)
        {
            error = "JPEG_DECODE_FAILED: Invalid JPEG SOI marker.";
            return false;
        }

        int pos = 2;
        while (pos < jpegBytes.Length)
        {
            if (jpegBytes[pos] != 0xFF) { pos++; continue; }
            while (pos < jpegBytes.Length && jpegBytes[pos] == 0xFF) pos++;
            if (pos >= jpegBytes.Length) break;

            byte marker = jpegBytes[pos++];
            if (marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) continue;
            if (pos + 2 > jpegBytes.Length)
            {
                error = "JPEG_DECODE_FAILED: Truncated marker length.";
                return false;
            }
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > jpegBytes.Length)
            {
                error = $"JPEG_DECODE_FAILED: Invalid segment length {segLen} for marker 0x{marker:X2}.";
                return false;
            }
            ReadOnlySpan<byte> seg = jpegBytes.Slice(pos + 2, segLen - 2);
            pos += segLen;

            switch (marker)
            {
                case 0xE1:
                    if (TryParseExifOrientation(seg, out EncodedOrigin ori)) hdr.Orientation = ori;
                    break;
                case 0xEE:
                    if (seg.Length >= 12 && seg[..5].SequenceEqual("Adobe"u8)) hdr.AdobeTransform = seg[11];
                    break;
                case 0xDB:
                    if (!ParseDqt(seg, hdr.QTables, out error)) return false;
                    break;
                case 0xC4:
                    if (!ParseDht(seg, hdr.DcTables, hdr.AcTables, out error)) return false;
                    break;
                case 0xDD:
                    if (seg.Length >= 2) hdr.RestartInterval = BinaryPrimitives.ReadUInt16BigEndian(seg);
                    break;
                case 0xC0:
                case 0xC1:
                    hdr.IsProgressive = false;
                    if (!ParseSof(seg, out hdr.Width, out hdr.Height, out hdr.MaxH, out hdr.MaxV, out hdr.Components, out error)) return false;
                    hdr.McuCols = (hdr.Width + (hdr.MaxH * 8) - 1) / (hdr.MaxH * 8);
                    hdr.McuRows = (hdr.Height + (hdr.MaxV * 8) - 1) / (hdr.MaxV * 8);
                    break;
                case 0xC2:
                    hdr.IsProgressive = true;
                    if (!ParseSof(seg, out hdr.Width, out hdr.Height, out hdr.MaxH, out hdr.MaxV, out hdr.Components, out error)) return false;
                    hdr.McuCols = (hdr.Width + (hdr.MaxH * 8) - 1) / (hdr.MaxH * 8);
                    hdr.McuRows = (hdr.Height + (hdr.MaxV * 8) - 1) / (hdr.MaxV * 8);
                    break;
                case 0xDA:
                    if (hdr.Components.Length == 0 || hdr.Width <= 0 || hdr.Height <= 0)
                    {
                        error = "JPEG_DECODE_FAILED: SOS encountered before SOF.";
                        return false;
                    }
                    firstSosDataPos = pos;
                    firstSosSeg = seg;
                    error = null;
                    return true;
            }
        }

        error = "JPEG_DECODE_FAILED: No image scan (SOS) found.";
        return false;
    }

    private static bool DecodeBaselineScaledIntoPlanes(
        ReadOnlySpan<byte> jpeg, int sosDataPos, ReadOnlySpan<byte> sosSeg, JpegHeaderState hdr, int scaleNum,
        int firstMcuY, int lastMcuY, int firstMcuX, int lastMcuX, out string? error)
    {
        int ns = sosSeg.Length > 0 ? sosSeg[0] : 0;
        if (ns < 1 || sosSeg.Length < 1 + (ns * 2))
        {
            error = "JPEG_DECODE_FAILED: Invalid SOS header.";
            return false;
        }
        for (int i = 0; i < ns; i++)
        {
            byte cs = sosSeg[1 + (i * 2)];
            byte tdTa = sosSeg[2 + (i * 2)];
            foreach (ComponentInfo c in hdr.Components)
            {
                if (c.Id == cs) { c.DcTableId = (byte)(tdTa >> 4); c.AcTableId = (byte)(tdTa & 0x0F); break; }
            }
        }

        int allocMcuRows = lastMcuY - firstMcuY + 1;
        foreach (ComponentInfo c in hdr.Components)
        {
            c.Stride = hdr.McuCols * c.H * scaleNum;
            c.Plane = ArrayPool<byte>.Shared.Rent(c.Stride * allocMcuRows * c.V * scaleNum);
            c.PlaneRented = true;
            c.DcPred = 0;
        }

        var br = new BitReader(jpeg, sosDataPos);
        Span<short> coeffs = stackalloc short[64];
        int mcusUntilRestart = hdr.RestartInterval;

        for (int mcuY = 0; mcuY <= lastMcuY; mcuY++)
        {
            bool rowActive = mcuY >= firstMcuY;
            int localMcuY = mcuY - firstMcuY;

            for (int mcuX = 0; mcuX < hdr.McuCols; mcuX++)
            {
                if (hdr.RestartInterval > 0 && mcusUntilRestart == 0)
                {
                    br.AlignAndConsumeRestart();
                    foreach (ComponentInfo c in hdr.Components) c.DcPred = 0;
                    mcusUntilRestart = hdr.RestartInterval;
                }

                bool blockActive = rowActive && mcuX >= firstMcuX && mcuX <= lastMcuX;
                foreach (ComponentInfo c in hdr.Components)
                {
                    int[]? qt = c.QuantTableId < 4 ? hdr.QTables[c.QuantTableId] : null;
                    HuffmanTable? dcHt = c.DcTableId < 4 ? hdr.DcTables[c.DcTableId] : null;
                    HuffmanTable? acHt = c.AcTableId < 4 ? hdr.AcTables[c.AcTableId] : null;
                    if (qt is null || dcHt is null || acHt is null)
                    {
                        error = "JPEG_DECODE_FAILED: Missing quantization or Huffman table.";
                        return false;
                    }

                    for (int bv = 0; bv < c.V; bv++)
                    {
                        for (int bh = 0; bh < c.H; bh++)
                        {
                            if (blockActive) coeffs.Clear();
                            int dcCat = br.DecodeHuffman(dcHt);
                            int diff = br.ReceiveExtend(dcCat);
                            c.DcPred += diff;
                            if (blockActive)
                                coeffs[0] = (short)Math.Clamp(c.DcPred * qt[0], short.MinValue, short.MaxValue);

                            bool hasAc = false;
                            for (int k = 1; k < 64; k++)
                            {
                                int rs = br.DecodeHuffman(acHt);
                                if (rs == 0) break;
                                int r = rs >> 4, s = rs & 0x0F;
                                if (s == 0) { if (r == 15) k += 15; else break; }
                                else
                                {
                                    k += r;
                                    if (k < 64)
                                    {
                                        int v = br.ReceiveExtend(s);
                                        if (blockActive && v != 0)
                                        {
                                            int nat = ZigZagToNatural[k];
                                            if ((nat >> 3) < scaleNum && (nat & 7) < scaleNum)
                                            {
                                                coeffs[nat] = (short)Math.Clamp(v * qt[k], short.MinValue, short.MaxValue);
                                                hasAc = true;
                                            }
                                        }
                                    }
                                }
                            }

                            if (blockActive)
                            {
                                int bx = (mcuX * c.H) + bh;
                                int by = (localMcuY * c.V) + bv;
                                DecodeScaledBlock(coeffs, hasAc, scaleNum, c.Plane, (by * scaleNum * c.Stride) + (bx * scaleNum), c.Stride);
                            }
                        }
                    }
                }
                if (hdr.RestartInterval > 0) mcusUntilRestart--;
            }
        }

        error = null;
        return true;
    }

    private static bool DecodeAllProgressiveScans(ReadOnlySpan<byte> jpegBytes, JpegHeaderState hdr, out string? error)
    {
        int pos = 2;
        while (pos < jpegBytes.Length)
        {
            if (jpegBytes[pos] != 0xFF) { pos++; continue; }
            while (pos < jpegBytes.Length && jpegBytes[pos] == 0xFF) pos++;
            if (pos >= jpegBytes.Length) break;

            byte marker = jpegBytes[pos++];
            if (marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) continue;
            if (pos + 2 > jpegBytes.Length) break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > jpegBytes.Length) break;
            ReadOnlySpan<byte> seg = jpegBytes.Slice(pos + 2, segLen - 2);
            pos += segLen;

            if (marker == 0xC4 && !ParseDht(seg, hdr.DcTables, hdr.AcTables, out error)) return false;
            else if (marker == 0xDD && seg.Length >= 2) hdr.RestartInterval = BinaryPrimitives.ReadUInt16BigEndian(seg);
            else if (marker == 0xDA)
            {
                if (!DecodeProgressiveScan(jpegBytes, ref pos, seg, hdr.Width, hdr.Height, hdr.MaxH, hdr.MaxV,
                        hdr.RestartInterval, hdr.Components, hdr.DcTables, hdr.AcTables, out error))
                    return false;
            }
        }
        error = null;
        return true;
    }

    private static void FinalizeProgressiveScaledPlanes(JpegHeaderState hdr, int scaleNum)
    {
        Span<short> coeffs = stackalloc short[64];
        foreach (ComponentInfo c in hdr.Components)
        {
            if (c.QuantTableId >= hdr.QTables.Length || hdr.QTables[c.QuantTableId] is null) continue;
            int[] qt = hdr.QTables[c.QuantTableId]!;
            int newStride = c.BlocksW * scaleNum;
            if (c.PlaneRented && c.Plane.Length > 0) ArrayPool<byte>.Shared.Return(c.Plane);
            c.Stride = newStride;
            c.Plane = ArrayPool<byte>.Shared.Rent(newStride * c.BlocksH * scaleNum);
            c.PlaneRented = true;

            for (int by = 0; by < c.BlocksH; by++)
            {
                for (int bx = 0; bx < c.BlocksW; bx++)
                {
                    int blockOff = ((by * c.BlocksW) + bx) * 64;
                    coeffs.Clear();
                    bool hasAc = false;
                    for (int k = 0; k < 64; k++)
                    {
                        int nat = ZigZagToNatural[k];
                        if ((nat >> 3) < scaleNum && (nat & 7) < scaleNum)
                        {
                            short v = (short)Math.Clamp(c.CoeffBlocks[blockOff + k] * qt[k], short.MinValue, short.MaxValue);
                            coeffs[nat] = v;
                            if (k > 0 && v != 0) hasAc = true;
                        }
                    }
                    DecodeScaledBlock(coeffs, hasAc, scaleNum, c.Plane, (by * scaleNum * c.Stride) + (bx * scaleNum), c.Stride);
                }
            }
        }
    }

    private static void DecodeScaledBlock(ReadOnlySpan<short> coeffs, bool hasAc, int n, byte[] plane, int dstOff, int stride)
    {
        if (n == 1 || !hasAc)
        {
            int dcVal = ((coeffs[0] + 4) >> 3) + 128;
            byte fill = (byte)Math.Clamp(dcVal, 0, 255);
            for (int y = 0; y < n; y++)
                plane.AsSpan(dstOff + (y * stride), n).Fill(fill);
            return;
        }

        if (n == 8)
        {
            JpegFastDct.InverseDct8x8(coeffs, plane.AsSpan(dstOff), stride);
            return;
        }

        float[] basis = n == 2 ? Idct2x2Basis : Idct4x4Basis;
        Span<float> tmp = stackalloc float[n * n];
        for (int u = 0; u < n; u++)
        {
            for (int x = 0; x < n; x++)
            {
                float sum = 0f;
                for (int v = 0; v < n; v++)
                    sum += coeffs[(u * 8) + v] * basis[(v * n) + x];
                tmp[(u * n) + x] = sum;
            }
        }
        for (int y = 0; y < n; y++)
        {
            int rowOff = dstOff + (y * stride);
            for (int x = 0; x < n; x++)
            {
                float sum = 0f;
                for (int u = 0; u < n; u++)
                    sum += tmp[(u * n) + x] * basis[(u * n) + y];
                plane[rowOff + x] = (byte)Math.Clamp((int)MathF.Round(sum + 128f), 0, 255);
            }
        }
    }

    private static byte[] ConvertSubsetStripToRgba(
        int fullScaledW, int srcX0, int srcY0, int outW, int outH, int stripH,
        int maxH, int maxV, ComponentInfo[] comps, byte adobeTransform, int scaleNum)
    {
        _ = fullScaledW; _ = scaleNum;
        byte[] rgba = new byte[checked(outW * outH * 4)];
        for (int y = 0; y < outH; y++)
        {
            int sy = Math.Clamp(srcY0 + y, 0, stripH - 1);
            int dstRow = y * outW * 4;
            for (int x = 0; x < outW; x++)
            {
                int sx = srcX0 + x;
                int d = dstRow + (x * 4);
                if (comps.Length == 1)
                {
                    byte lum = comps[0].Plane[(sy * comps[0].Stride) + sx];
                    rgba[d] = lum; rgba[d + 1] = lum; rgba[d + 2] = lum; rgba[d + 3] = 255;
                }
                else if (comps.Length == 4)
                {
                    float p0 = comps[0].Plane[(((sy * comps[0].V) / maxV) * comps[0].Stride) + ((sx * comps[0].H) / maxH)];
                    float p1 = comps[1].Plane[(((sy * comps[1].V) / maxV) * comps[1].Stride) + ((sx * comps[1].H) / maxH)];
                    float p2 = comps[2].Plane[(((sy * comps[2].V) / maxV) * comps[2].Stride) + ((sx * comps[2].H) / maxH)];
                    float k = comps[3].Plane[(((sy * comps[3].V) / maxV) * comps[3].Stride) + ((sx * comps[3].H) / maxH)];
                    if (adobeTransform == 2)
                    {
                        float cb = p1 - 128f, cr = p2 - 128f;
                        float r0 = Math.Clamp(p0 + (1.402f * cr), 0f, 255f);
                        float g0 = Math.Clamp(p0 - (0.344136f * cb) - (0.714136f * cr), 0f, 255f);
                        float b0 = Math.Clamp(p0 + (1.772f * cb), 0f, 255f);
                        rgba[d] = (byte)Math.Clamp(r0 * k / 255f, 0f, 255f);
                        rgba[d + 1] = (byte)Math.Clamp(g0 * k / 255f, 0f, 255f);
                        rgba[d + 2] = (byte)Math.Clamp(b0 * k / 255f, 0f, 255f);
                    }
                    else
                    {
                        rgba[d] = (byte)Math.Clamp(p0 * k / 255f, 0f, 255f);
                        rgba[d + 1] = (byte)Math.Clamp(p1 * k / 255f, 0f, 255f);
                        rgba[d + 2] = (byte)Math.Clamp(p2 * k / 255f, 0f, 255f);
                    }
                    rgba[d + 3] = 255;
                }
                else
                {
                    bool isRgb = adobeTransform == 0 ||
                        (comps[0].Id == 'R' && comps[1].Id == 'G' && comps[2].Id == 'B');
                    byte c0 = comps[0].Plane[(((sy * comps[0].V) / maxV) * comps[0].Stride) + ((sx * comps[0].H) / maxH)];
                    byte c1 = comps[1].Plane[(((sy * comps[1].V) / maxV) * comps[1].Stride) + ((sx * comps[1].H) / maxH)];
                    byte c2 = comps[2].Plane[(((sy * comps[2].V) / maxV) * comps[2].Stride) + ((sx * comps[2].H) / maxH)];
                    if (isRgb)
                    {
                        rgba[d] = c0;
                        rgba[d + 1] = c1;
                        rgba[d + 2] = c2;
                        rgba[d + 3] = 255;
                    }
                    else
                    {
                        YCbCrToRgbaFixed(c0, c1, c2, rgba, d);
                    }
                }
            }
        }
        return rgba;
    }

    private static RgbaImage? CropRgba(RgbaImage src, RectI subset)
    {
        RectI clamped = subset.Intersect(new RectI(0, 0, src.Width, src.Height));
        if (clamped.IsEmpty) return null;
        byte[] sub = new byte[checked(clamped.Width * clamped.Height * 4)];
        for (int y = 0; y < clamped.Height; y++)
            src.RgbaPixels.AsSpan((((clamped.Top + y) * src.Width) + clamped.Left) * 4, clamped.Width * 4)
                .CopyTo(sub.AsSpan(y * clamped.Width * 4, clamped.Width * 4));
        return new RgbaImage(clamped.Width, clamped.Height, sub, src.HasNonOpaqueAlpha);
    }

    /// <summary>真・串流逐掃描線 Baseline JPEG 解碼器（一次僅保留一個 MCU 條帶，不配置全圖 RGBA）。</summary>
    internal sealed class JpegScanlineDecoder : IDisposable
    {
        private readonly byte[] _jpeg;
        private readonly JpegHeaderState _hdr;
        private readonly int _scaleNum;
        private readonly int _scaledW;
        private readonly int _scaledH;
        private readonly int _stripRows;
        private int _bitBytePos;
        private ulong _bitBuf;
        private int _bitCount;
        private int _mcusUntilRestart;
        private int _nextMcuRow;
        private int _currentRow;
        private int _stripStartRow = -1;
        private byte[] _stripRgba = [];
        private bool _disposed;

        private JpegScanlineDecoder(byte[] jpeg, JpegHeaderState hdr, int sosPos, ReadOnlySpan<byte> sosSeg, int scaleNum)
        {
            _jpeg = jpeg;
            _hdr = hdr;
            _scaleNum = scaleNum;
            PointI sz = GetScaledDimensions(hdr.Width, hdr.Height, scaleNum);
            _scaledW = sz.X;
            _scaledH = sz.Y;
            _stripRows = hdr.MaxV * scaleNum;
            _bitBytePos = sosPos;
            _mcusUntilRestart = hdr.RestartInterval;

            int ns = sosSeg.Length > 0 ? sosSeg[0] : 0;
            int maxNs = Math.Min(ns, (sosSeg.Length - 1) / 2);
            for (int i = 0; i < maxNs; i++)
            {
                byte cs = sosSeg[1 + (i * 2)];
                byte tdTa = sosSeg[2 + (i * 2)];
                foreach (ComponentInfo c in hdr.Components)
                {
                    if (c.Id == cs) { c.DcTableId = (byte)(tdTa >> 4); c.AcTableId = (byte)(tdTa & 0x0F); break; }
                }
            }

            foreach (ComponentInfo c in hdr.Components)
            {
                c.Stride = hdr.McuCols * c.H * scaleNum;
                c.Plane = ArrayPool<byte>.Shared.Rent(c.Stride * c.V * scaleNum);
                c.PlaneRented = true;
                c.DcPred = 0;
            }
            _stripRgba = new byte[_scaledW * _stripRows * 4];
        }

        public int Width => _scaledW;
        public int Height => _scaledH;

        public static bool TryOpen(byte[] jpeg, int scaleNumerator, out JpegScanlineDecoder? decoder, out string? error)
        {
            decoder = null;
            int n = NormalizeScaleNumerator(scaleNumerator);
            if (!TryParseHeaders(jpeg, out JpegHeaderState hdr, out int sosPos, out ReadOnlySpan<byte> sosSeg, out error))
                return false;
            if (hdr.IsProgressive || hdr.Orientation != EncodedOrigin.TopLeft)
            {
                error = "JPEG_SCANLINE_UNSUPPORTED: Progressive or rotated JPEG uses buffered decode.";
                return false;
            }
            decoder = new JpegScanlineDecoder(jpeg, hdr, sosPos, sosSeg, n);
            return true;
        }

        public int ReadScanlines(Span<byte> dstRgba, int count, int dstRowBytes = 0)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count <= 0) return 0;
            int rowBytes = _scaledW * 4;
            int stride = dstRowBytes <= 0 ? rowBytes : dstRowBytes;
            int read = 0;

            while (read < count && _currentRow < _scaledH)
            {
                int dstOff = read * stride;
                if (dstOff < 0 || dstOff + rowBytes > dstRgba.Length) break;
                if (_stripStartRow < 0 || _currentRow >= _stripStartRow + _stripRows)
                {
                    if (!DecodeNextMcuStrip()) break;
                }
                int localY = _currentRow - _stripStartRow;
                _stripRgba.AsSpan(localY * rowBytes, rowBytes).CopyTo(dstRgba.Slice(dstOff, rowBytes));
                _currentRow++;
                read++;
            }
            return read;
        }

        public int SkipScanlines(int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int skipped = 0;
            while (skipped < count && _currentRow < _scaledH)
            {
                if (_stripStartRow < 0 || _currentRow >= _stripStartRow + _stripRows)
                {
                    if (!DecodeNextMcuStrip()) break;
                }
                _currentRow++;
                skipped++;
            }
            return skipped;
        }

        private bool DecodeNextMcuStrip()
        {
            if (_nextMcuRow >= _hdr.McuRows) return false;
            var br = new BitReader(_jpeg, _bitBytePos);
            br.RestoreState(_bitBuf, _bitCount);
            Span<short> coeffs = stackalloc short[64];

            for (int mcuX = 0; mcuX < _hdr.McuCols; mcuX++)
            {
                if (_hdr.RestartInterval > 0 && _mcusUntilRestart == 0)
                {
                    br.AlignAndConsumeRestart();
                    foreach (ComponentInfo c in _hdr.Components) c.DcPred = 0;
                    _mcusUntilRestart = _hdr.RestartInterval;
                }

                foreach (ComponentInfo c in _hdr.Components)
                {
                    int[]? qt = c.QuantTableId < 4 ? _hdr.QTables[c.QuantTableId] : null;
                    HuffmanTable? dcHt = c.DcTableId < 4 ? _hdr.DcTables[c.DcTableId] : null;
                    HuffmanTable? acHt = c.AcTableId < 4 ? _hdr.AcTables[c.AcTableId] : null;
                    if (qt is null || dcHt is null || acHt is null) return false;

                    for (int bv = 0; bv < c.V; bv++)
                    {
                        for (int bh = 0; bh < c.H; bh++)
                        {
                            coeffs.Clear();
                            int dcCat = br.DecodeHuffman(dcHt);
                            c.DcPred += br.ReceiveExtend(dcCat);
                            coeffs[0] = (short)Math.Clamp(c.DcPred * qt[0], short.MinValue, short.MaxValue);
                            bool hasAc = false;
                            for (int k = 1; k < 64; k++)
                            {
                                int rs = br.DecodeHuffman(acHt);
                                if (rs == 0) break;
                                int r = rs >> 4, s = rs & 0x0F;
                                if (s == 0) { if (r == 15) k += 15; else break; }
                                else
                                {
                                    k += r;
                                    if (k < 64)
                                    {
                                        int v = br.ReceiveExtend(s);
                                        if (v != 0)
                                        {
                                            int nat = ZigZagToNatural[k];
                                            if ((nat >> 3) < _scaleNum && (nat & 7) < _scaleNum)
                                            {
                                                coeffs[nat] = (short)Math.Clamp(v * qt[k], short.MinValue, short.MaxValue);
                                                hasAc = true;
                                            }
                                        }
                                    }
                                }
                            }
                            int bx = (mcuX * c.H) + bh;
                            DecodeScaledBlock(coeffs, hasAc, _scaleNum, c.Plane, (bv * _scaleNum * c.Stride) + (bx * _scaleNum), c.Stride);
                        }
                    }
                }
                if (_hdr.RestartInterval > 0) _mcusUntilRestart--;
            }

            _bitBytePos = br.ByteOffset;
            (_bitBuf, _bitCount) = br.SaveState();
            _stripStartRow = _nextMcuRow * _stripRows;
            _nextMcuRow++;

            int validRows = Math.Min(_stripRows, _scaledH - _stripStartRow);
            byte[] strip = ConvertSubsetStripToRgba(
                _scaledW, 0, 0, _scaledW, validRows, _stripRows,
                _hdr.MaxH, _hdr.MaxV, _hdr.Components, _hdr.AdobeTransform, _scaleNum);
            strip.CopyTo(_stripRgba, 0);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReturnComponentPlanes(_hdr.Components);
        }
    }

    /// <summary>真・逐掃描（Scan-by-Scan）漸進式 JPEG（SOF2）解碼器，每次 <see cref="TryDecodeNextScan"/> 產出目前累積清晰度影像。</summary>
    public sealed class JpegProgressiveDecoder : IDisposable
    {
        private readonly byte[] _jpeg;
        private readonly JpegHeaderState _hdr;
        private int _pos = 2;
        private int _scanCount;
        private bool _finished;
        private bool _disposed;

        private JpegProgressiveDecoder(byte[] jpeg, JpegHeaderState hdr)
        {
            _jpeg = jpeg;
            _hdr = hdr;
            AllocateProgressiveCoeffs(hdr.Width, hdr.Height, hdr.MaxH, hdr.MaxV, hdr.Components);
        }

        public int Width => _hdr.Width;
        public int Height => _hdr.Height;
        public int DecodedScanCount => _scanCount;

        public static bool TryOpen(
            ReadOnlySpan<byte> jpegBytes,
            [NotNullWhen(true)] out JpegProgressiveDecoder? decoder,
            out string? error)
        {
            decoder = null;
            byte[] copy = jpegBytes.ToArray();
            if (!TryParseHeaders(copy, out JpegHeaderState hdr, out _, out _, out error))
                return false;
            if (!hdr.IsProgressive)
            {
                error = "JPEG_NOT_PROGRESSIVE: Stream is not a progressive (SOF2) JPEG.";
                return false;
            }
            decoder = new JpegProgressiveDecoder(copy, hdr);
            return true;
        }

        public bool TryDecodeNextScan([NotNullWhen(true)] out RgbaImage? preview, out bool isFinal)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            preview = null;
            isFinal = _finished;
            if (_finished) return false;

            while (_pos < _jpeg.Length)
            {
                if (_jpeg[_pos] != 0xFF) { _pos++; continue; }
                while (_pos < _jpeg.Length && _jpeg[_pos] == 0xFF) _pos++;
                if (_pos >= _jpeg.Length) break;

                byte marker = _jpeg[_pos++];
                if (marker == 0xD9) { _finished = true; isFinal = true; return false; }
                if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) continue;
                if (_pos + 2 > _jpeg.Length) break;
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(_jpeg.AsSpan(_pos, 2));
                if (segLen < 2 || _pos + segLen > _jpeg.Length) break;
                ReadOnlySpan<byte> seg = _jpeg.AsSpan(_pos + 2, segLen - 2);
                _pos += segLen;

                if (marker == 0xC4 && !ParseDht(seg, _hdr.DcTables, _hdr.AcTables, out _))
                    return false;
                if (marker == 0xDD && seg.Length >= 2)
                    _hdr.RestartInterval = BinaryPrimitives.ReadUInt16BigEndian(seg);
                if (marker == 0xDA)
                {
                    if (!DecodeProgressiveScan(_jpeg, ref _pos, seg, _hdr.Width, _hdr.Height, _hdr.MaxH, _hdr.MaxV,
                            _hdr.RestartInterval, _hdr.Components, _hdr.DcTables, _hdr.AcTables, out _))
                        return false;
                    _scanCount++;
                    if (!FinalizeProgressivePlanes(_hdr.Width, _hdr.Height, _hdr.MaxH, _hdr.MaxV, _hdr.Components, _hdr.QTables, out _))
                        return false;

                    byte[] rgba = ConvertPlanesToRgba(_hdr.Width, _hdr.Height, _hdr.MaxH, _hdr.MaxV, _hdr.Components, _hdr.AdobeTransform);
                    var raw = new RgbaImage(_hdr.Width, _hdr.Height, rgba, hasNonOpaqueAlpha: false);
                    preview = ExifOrientationHelper.ApplyOrigin(raw, _hdr.Orientation);
                    isFinal = !HasAnotherSos(_jpeg, _pos);
                    if (isFinal) _finished = true;
                    return true;
                }
            }

            _finished = true;
            isFinal = true;
            return false;
        }

        private static bool HasAnotherSos(byte[] data, int pos)
        {
            while (pos + 1 < data.Length)
            {
                if (data[pos] != 0xFF) { pos++; continue; }
                while (pos < data.Length && data[pos] == 0xFF) pos++;
                if (pos >= data.Length) return false;
                byte m = data[pos++];
                if (m == 0xD9) return false;
                if (m == 0xDA) return true;
                if (m == 0x00 || (m >= 0xD0 && m <= 0xD8)) continue;
                if (pos + 2 > data.Length) return false;
                int len = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                if (len < 2 || pos + len > data.Length) return false;
                pos += len;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReturnComponentPlanes(_hdr.Components);
        }
    }
}
