using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純 .NET 10 零第三方相依 JPEG 解碼器。
/// 支援 Baseline (SOF0/SOF1) 與 Progressive (SOF2)、1/3/4 通道（灰階 / YCbCr / CMYK / YCCK）、DRI/RST 以及 EXIF Orientation。
/// </summary>
public static partial class JpegDecoder
{
    private static readonly int[] ZigZagToNatural =
    [
         0,  1,  8, 16,  9,  2,  3, 10,
        17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63
    ];

    internal static readonly float[] IdctBasis = BuildIdctBasis();

    private static float[] BuildIdctBasis()
    {
        var table = new float[64];
        for (int u = 0; u < 8; u++)
        {
            float cu = u == 0 ? MathF.Sqrt(1f / 8f) : MathF.Sqrt(2f / 8f);
            for (int x = 0; x < 8; x++)
            {
                table[(u * 8) + x] = cu * MathF.Cos(((2 * x + 1) * u * MathF.PI) / 16f);
            }
        }
        return table;
    }

    private sealed class HuffmanTable
    {
        public const int FastBits = 10;
        public const int FastSize = 1 << FastBits;

        public readonly int[] MinCode = new int[17];
        public readonly int[] MaxCode = new int[17];
        public readonly int[] ValPtr = new int[17];
        public readonly short[] FastLut = new short[FastSize];
        public int[] FastAcLut = [];
        public byte[] Values = []; public int ValuesCount;
    }

    private sealed class ComponentInfo
    {
        public byte Id;
        public int H;
        public int V;
        public byte QuantTableId;
        public byte DcTableId;
        public byte AcTableId;
        public int DcPred;
        public byte[] Plane = [];
        public bool PlaneRented;
        public int Stride;
        public short[] CoeffBlocks = [];
        public int BlocksW;
        public int BlocksH;
    }

    public static bool TryDecode(ReadOnlySpan<byte> jpegBytes, out RgbaImage? image, out string? error) =>
        TryDecode(jpegBytes, applyExifOrientation: true, out image, out error);

    public static bool TryDecode(ReadOnlySpan<byte> jpegBytes, bool applyExifOrientation, out RgbaImage? image, out string? error) =>
        TryDecodeCore(jpegBytes, applyExifOrientation, reusableRgba: null, out image, out _, out _, out error);

    /// <summary>將 JPEG 直接解碼至呼叫端緩衝區 <paramref name="dstRgba"/>，在無 EXIF 旋轉時完全消除 LOH RGBA 配置。</summary>
    internal static bool TryDecodeInto(
        ReadOnlySpan<byte> jpegBytes, byte[] dstRgba, out int width, out int height, out string? error)
    {
        if (TryDecodeCore(jpegBytes, applyExifOrientation: true, dstRgba, out RgbaImage? fallbackImg, out width, out height, out error))
        {
            if (fallbackImg is not null)
            {
                int needed = fallbackImg.Width * fallbackImg.Height * 4;
                if (dstRgba.Length < needed)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {dstRgba.Length}.";
                    return false;
                }
                fallbackImg.Pixels.Slice(0, needed).CopyTo(dstRgba);
            }
            return true;
        }
        return false;
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> jpegBytes, bool applyExifOrientation, byte[]? reusableRgba,
        out RgbaImage? image, out int width, out int height, out string? error)
    {
        image = null;
        width = 0;
        height = 0;
        if (jpegBytes.Length < 4 || jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8)
        {
            error = "JPEG_DECODE_FAILED: Invalid JPEG SOI marker.";
            return false;
        }

        JpegScratch scratch = t_scratch ?? new(); t_scratch = null; scratch.Reset(); int[][] qTables = scratch.QTables;
        HuffmanTable?[] dcTables = scratch.DcTables;
        HuffmanTable?[] acTables = scratch.AcTables;
        ComponentInfo[]? components = null;
        int maxH = 1;
        int maxV = 1;
        int restartInterval = 0;
        bool isProgressive = false;
        byte adobeTransform = 255; // 255 = absent, 0 = CMYK/RGB, 1 = YCbCr, 2 = YCCK
        EncodedOrigin orientation = EncodedOrigin.TopLeft;
        int decodedBaselineMask = 0;
        int pos = 2;

        try
        {
            while (pos < jpegBytes.Length)
            {
                if (jpegBytes[pos] != 0xFF)
                {
                    pos++;
                    continue;
                }

                while (pos < jpegBytes.Length && jpegBytes[pos] == 0xFF) pos++;
                if (pos >= jpegBytes.Length) break;

                byte marker = jpegBytes[pos++];
                if (marker == 0xD9) break; // EOI
                if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0xD8) continue;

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
                    case 0xE1: // APP1 EXIF
                        if (TryParseExifOrientation(seg, out EncodedOrigin parsedOri)) orientation = parsedOri;
                        break;

                    case 0xEE: // APP14 Adobe
                        if (seg.Length >= 12 && seg[..5].SequenceEqual("Adobe"u8)) adobeTransform = seg[11];
                        break;

                    case 0xDB: // DQT
                        if (!ParseDqt(seg, qTables, out error, scratch)) return false;
                        break;

                    case 0xC4: // DHT
                        if (!ParseDht(seg, dcTables, acTables, out error, scratch)) return false;
                        break;

                    case 0xDD: // DRI
                        if (seg.Length >= 2) restartInterval = BinaryPrimitives.ReadUInt16BigEndian(seg);
                        break;

                    case 0xC0: // SOF0 Baseline
                    case 0xC1: // SOF1 Extended Sequential
                        isProgressive = false;
                        if (!ParseSof(seg, out width, out height, out maxH, out maxV, out components, out error, scratch)) return false;
                        break;

                    case 0xC2: // SOF2 Progressive
                        isProgressive = true;
                        if (!ParseSof(seg, out width, out height, out maxH, out maxV, out components, out error, scratch)) return false;
                        AllocateProgressiveCoeffs(width, height, maxH, maxV, components);
                        break;

                    case 0xDA: // SOS
                        if (components is null || width <= 0 || height <= 0)
                        {
                            error = "JPEG_DECODE_FAILED: SOS encountered before SOF.";
                            return false;
                        }

                        if (!isProgressive)
                        {
                            bool useDirectBuf = reusableRgba is not null && (!applyExifOrientation || orientation == EncodedOrigin.TopLeft);
                            int rgbaLen = checked(width * height * 4);
                            if (reusableRgba is not null && reusableRgba.Length < rgbaLen)
                            {
                                error = $"DECODE_BUFFER_TOO_SMALL: Required {rgbaLen} bytes, got {reusableRgba.Length}.";
                                return false;
                            }

                            bool isRgb3 = components.Length == 3 && (adobeTransform == 0 ||
                                (components[0].Id == 'R' && components[1].Id == 'G' && components[2].Id == 'B'));
                            int scanNs = seg.Length > 0 ? seg[0] : 0;
                            byte[]? fusedRgba = null;
                            bool canFuseColor = !isRgb3 && scanNs == 3 && components.Length == 3 &&
                                ((maxH == 1 && maxV == 1 && components[0].H == 1 && components[0].V == 1 && components[1].H == 1 && components[1].V == 1 && components[2].H == 1 && components[2].V == 1) ||
                                 (maxH == 2 && maxV == 1 && components[0].H == 2 && components[0].V == 1 && components[1].H == 1 && components[1].V == 1 && components[2].H == 1 && components[2].V == 1));
                            if (canFuseColor && (long)width * height >= 65536)
                                fusedRgba = useDirectBuf ? reusableRgba : GC.AllocateUninitializedArray<byte>(rgbaLen);

                            if (!DecodeScan(jpegBytes, ref pos, seg, width, height, maxH, maxV, restartInterval, components, qTables, dcTables, acTables, scratch, fusedRgba, ref decodedBaselineMask, out error))
                                return false;

                            int allMask = (1 << components.Length) - 1;
                            if (decodedBaselineMask == allMask)
                            {
                                byte[] rgba = fusedRgba ?? ConvertPlanesToRgba(width, height, maxH, maxV, components, adobeTransform, useDirectBuf ? reusableRgba : null);
                                if (useDirectBuf) { image = null; error = null; return true; }
                                var rawImg = new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
                                image = applyExifOrientation ? ExifOrientationHelper.ApplyOrigin(rawImg, orientation) : rawImg;
                                width = image.Width;
                                height = image.Height;
                                error = null;
                                return true;
                            }
                        }
                        else
                        {
                            if (!DecodeProgressiveScan(jpegBytes, ref pos, seg, width, height, maxH, maxV, restartInterval, components, dcTables, acTables, out error))
                            {
                                return false;
                            }
                        }
                        break;
                }
            }

            if (isProgressive && components is not null && width > 0 && height > 0)
            {
                if (!FinalizeProgressivePlanes(width, height, maxH, maxV, components, qTables, out error))
                {
                    return false;
                }
                bool useDirectBuf = reusableRgba is not null && (!applyExifOrientation || orientation == EncodedOrigin.TopLeft);
                int rgbaLen = checked(width * height * 4);
                if (reusableRgba is not null && reusableRgba.Length < rgbaLen)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {rgbaLen} bytes, got {reusableRgba.Length}.";
                    return false;
                }
                byte[] rgba = ConvertPlanesToRgba(width, height, maxH, maxV, components, adobeTransform, useDirectBuf ? reusableRgba : null);
                if (useDirectBuf)
                {
                    image = null;
                    error = null;
                    return true;
                }
                var rawImg = new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
                image = applyExifOrientation ? ExifOrientationHelper.ApplyOrigin(rawImg, orientation) : rawImg;
                width = image.Width;
                height = image.Height;
                error = null;
                return true;
            }

            error = "JPEG_DECODE_FAILED: No image scan (SOS) found.";
            return false;
        }
        finally
        {
            ReturnComponentPlanes(components); t_scratch ??= scratch;
        }
    }

    private static void ReturnComponentPlanes(ComponentInfo[]? components)
    {
        if (components is null) return;
        foreach (ComponentInfo c in components)
        {
            if (c.PlaneRented && c.Plane.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(c.Plane);
                c.Plane = [];
                c.PlaneRented = false;
            }
        }
    }

    private static bool ParseDqt(ReadOnlySpan<byte> seg, int[][] qTables, out string? error, JpegScratch? scratch = null)
    {
        int p = 0;
        while (p < seg.Length)
        {
            byte pqTq = seg[p++];
            int pq = pqTq >> 4;
            int tq = pqTq & 0x0F;
            if (tq >= 4)
            {
                error = "JPEG_DECODE_FAILED: Invalid quantization table id.";
                return false;
            }

            int byteCount = pq == 0 ? 64 : 128;
            if (p + byteCount > seg.Length)
            {
                error = "JPEG_DECODE_FAILED: Truncated quantization table.";
                return false;
            }

            int[] qt = scratch is not null ? scratch.QPool[tq] : new int[64];
            if (pq == 0)
            {
                for (int i = 0; i < 64; i++) qt[i] = seg[p++];
            }
            else
            {
                for (int i = 0; i < 64; i++)
                {
                    qt[i] = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(p, 2));
                    p += 2;
                }
            }

            qTables[tq] = qt;
        }

        error = null;
        return true;
    }

    private static bool ParseDht(ReadOnlySpan<byte> seg, HuffmanTable?[] dcTables, HuffmanTable?[] acTables, out string? error, JpegScratch? scratch = null)
    {
        int p = 0;
        while (p < seg.Length)
        {
            byte tcTh = seg[p++];
            int tc = tcTh >> 4;
            int th = tcTh & 0x0F;
            if (tc > 1 || th >= 4 || p + 16 > seg.Length)
            {
                error = "JPEG_DECODE_FAILED: Invalid Huffman table header.";
                return false;
            }

            ReadOnlySpan<byte> lengths = seg.Slice(p, 16);
            p += 16;
            int total = 0;
            for (int i = 0; i < 16; i++) total += lengths[i];
            if (p + total > seg.Length)
            {
                error = "JPEG_DECODE_FAILED: Truncated Huffman table values.";
                return false;
            }

            if (total > 256) { error = "JPEG_DHT_OVERFLOW"; return false; }
            HuffmanTable ht;
            if (scratch is not null)
            {
                ht = tc == 0 ? scratch.DcPool[th] : scratch.AcPool[th];
                seg.Slice(p, total).CopyTo(ht.Values);
                ht.ValuesCount = total;
                if (tc == 1) Array.Clear(ht.FastAcLut);
            }
            else
            {
                ht = new() { Values = seg.Slice(p, total).ToArray(), ValuesCount = total };
                if (tc == 1) ht.FastAcLut = new int[HuffmanTable.FastSize];
            }
            
            p += total;
            Array.Fill(ht.FastLut, (short)-1);

            int code = 0;
            int k = 0;
            for (int bits = 1; bits <= 16; bits++)
            {
                int count = lengths[bits - 1];
                if (count == 0)
                {
                    ht.MaxCode[bits] = -1;
                }
                else
                {
                    ht.ValPtr[bits] = k;
                    ht.MinCode[bits] = code;
                    if (bits <= HuffmanTable.FastBits)
                    {
                        int shift = HuffmanTable.FastBits - bits;
                        for (int j = 0; j < count; j++)
                        {
                            int sym = ht.Values[k + j];
                            short packed = (short)((sym << 5) | bits);
                            int prefix = (code + j) << shift;
                            int span = 1 << shift;
                            if (prefix < 0 || prefix + span > ht.FastLut.Length)
                            {
                                error = "JPEG_DECODE_FAILED: Oversubscribed Huffman table.";
                                return false;
                            }
                            ht.FastLut.AsSpan(prefix, span).Fill(packed);
                            if (tc == 1)
                            {
                                if (sym == 0)
                                {
                                    // Fast EOB marker: non-zero entry with (fa >> 8) == 0 and length in low 4 bits.
                                    ht.FastAcLut.AsSpan(prefix, span).Fill(bits);
                                }
                                else
                                {
                                    int s = sym & 0x0F;
                                    int r = sym >> 4;
                                    int totalBits = bits + s;
                                    if (s > 0 && totalBits <= HuffmanTable.FastBits)
                                    {
                                        int fillShift = HuffmanTable.FastBits - totalBits;
                                        int fillSpan = 1 << fillShift;
                                        int vCount = 1 << s;
                                        int half = 1 << (s - 1);
                                        int negOffset = (-1 << s) + 1;
                                        for (int vBits = 0; vBits < vCount; vBits++)
                                        {
                                            int val = vBits < half ? vBits + negOffset : vBits;
                                            int acPacked = (val << 8) | (r << 4) | totalBits;
                                            int acPrefix = prefix | (vBits << fillShift);
                                            ht.FastAcLut.AsSpan(acPrefix, fillSpan).Fill(acPacked);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    code += count;
                    k += count;
                    ht.MaxCode[bits] = code - 1;
                }
                code <<= 1;
            }

            if (tc == 0) dcTables[th] = ht;
            else acTables[th] = ht;
        }

        error = null;
        return true;
    }

    private static bool ParseSof(
        ReadOnlySpan<byte> seg,
        out int width,
        out int height,
        out int maxH,
        out int maxV,
        out ComponentInfo[] components, out string? error, JpegScratch? scratch = null)
    {
        width = 0;
        height = 0;
        maxH = 1;
        maxV = 1;
        components = [];
        if (seg.Length < 6 || seg[0] != 8)
        {
            error = "JPEG_DECODE_FAILED: Only 8-bit baseline JPEG precision is supported.";
            return false;
        }

        height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
        width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
        int compCount = seg[5];
        if ((compCount != 1 && compCount != 3 && compCount != 4) || seg.Length < 6 + (compCount * 3) ||
            width == 0 || height == 0 || (long)width * height > RgbaImage.MaxPixelCount)
        {
            error = "JPEG_DECODE_FAILED: Invalid SOF0 frame dimensions or component count.";
            return false;
        }

        ReturnComponentPlanes(components);
        components = scratch is not null ? scratch.CompArr[compCount] : new ComponentInfo[compCount];
        int p = 6;
        for (int i = 0; i < compCount; i++)
        {
            byte id = seg[p++];
            byte hv = seg[p++];
            byte qId = seg[p++];
            int h = hv >> 4;
            int v = hv & 0x0F;
            if (h is < 1 or > 4 || v is < 1 or > 4 || qId >= 4)
            {
                error = "JPEG_DECODE_FAILED: Invalid SOF sampling factor or quant table ID.";
                return false;
            }
            maxH = Math.Max(maxH, h);
            maxV = Math.Max(maxV, v);
            ComponentInfo ciObj = scratch is not null ? scratch.CompPool[i] : new ComponentInfo();
            ciObj.Id = id;
            ciObj.H = h;
            ciObj.V = v;
            ciObj.QuantTableId = qId;
            ciObj.DcTableId = 0;
            ciObj.AcTableId = 0;
            ciObj.DcPred = 0;
            ciObj.Plane = [];
            ciObj.PlaneRented = false;
            ciObj.CoeffBlocks = [];
            components[i] = ciObj;
        }

        error = null;
        return true;
    }

    private static bool DecodeScan(
        ReadOnlySpan<byte> jpeg,
        ref int pos,
        ReadOnlySpan<byte> sosSeg,
        int width,
        int height,
        int maxH,
        int maxV,
        int restartInterval,
        ComponentInfo[] components,
        int[][] qTables,
        HuffmanTable?[] dcTables,
        HuffmanTable?[] acTables, JpegScratch scratch, byte[]? fusedRgba,
        ref int decodedMask,
        out string? error)
    {
        int ns = sosSeg.Length > 0 ? sosSeg[0] : 0;
        if (ns < 1 || ns > components.Length || sosSeg.Length < 1 + (ns * 2))
        {
            error = "JPEG_DECODE_FAILED: Invalid SOS header.";
            return false;
        }

        ComponentInfo[] scanComps = scratch.ScanArr[ns];
        for (int i = 0; i < ns; i++)
        {
            byte cs = sosSeg[1 + (i * 2)];
            byte tdTa = sosSeg[2 + (i * 2)];
            int found = -1;
            for (int ci = 0; ci < components.Length; ci++)
            {
                if (components[ci].Id == cs)
                {
                    components[ci].DcTableId = (byte)(tdTa >> 4);
                    components[ci].AcTableId = (byte)(tdTa & 0x0F);
                    scanComps[i] = components[ci];
                    decodedMask |= 1 << ci;
                    found = ci;
                    break;
                }
            }
            if (found < 0)
            {
                error = "JPEG_DECODE_FAILED: Unknown component in SOS.";
                return false;
            }
        }

        int compCount = ns;
        bool isFullOrder = ns == components.Length;
        for (int i = 0; isFullOrder && i < ns; i++) isFullOrder = ReferenceEquals(scanComps[i], components[i]);
        int[][] compQt = scratch.QtArr[compCount];
        HuffmanTable[] compDc = scratch.DcArr[compCount];
        HuffmanTable[] compAc = scratch.AcArr[compCount];
        for (int ci = 0; ci < compCount; ci++)
        {
            ComponentInfo c = scanComps[ci];
            int[]? qt = c.QuantTableId < 4 ? qTables[c.QuantTableId] : null;
            HuffmanTable? dcHt = c.DcTableId < 4 ? dcTables[c.DcTableId] : null;
            HuffmanTable? acHt = c.AcTableId < 4 ? acTables[c.AcTableId] : null;
            if (qt is null || dcHt is null || acHt is null)
            {
                error = "JPEG_DECODE_FAILED: Missing quantization or Huffman table.";
                return false;
            }
            compQt[ci] = qt;
            compDc[ci] = dcHt;
            compAc[ci] = acHt;
        }

        int mcuW = maxH * 8;
        int mcuH = maxV * 8;
        bool singleNonInterleaved = ns == 1 && (scanComps[0].H != maxH || scanComps[0].V != maxV || components.Length > 1);
        int mcuCols = singleNonInterleaved ? (((width * scanComps[0].H) + maxH - 1) / maxH + 7) / 8 : (width + mcuW - 1) / mcuW;
        int mcuRows = singleNonInterleaved ? (((height * scanComps[0].V) + maxV - 1) / maxV + 7) / 8 : (height + mcuH - 1) / mcuH;
        bool deferIdct = isFullOrder && (long)width * height >= 65536;
        const int stripMcuRows = 16;

        foreach (ComponentInfo c in scanComps)
        {
            if (!c.PlaneRented)
            {
                int fullCols = (width + mcuW - 1) / mcuW;
                int fullRows = (height + mcuH - 1) / mcuH;
                c.Stride = fullCols * c.H * 8;
                c.Plane = ArrayPool<byte>.Shared.Rent(c.Stride * fullRows * c.V * 8);
                c.PlaneRented = true;
            }
            c.DcPred = 0;
        }

        short[][]? compCoeffs = null;
        byte[][]? compHasAc = null;
        if (deferIdct)
        {
            int stripCapRows = Math.Min(mcuRows, stripMcuRows);
            compCoeffs = new short[components.Length][];
            compHasAc = new byte[components.Length][];
            for (int ci = 0; ci < components.Length; ci++)
            {
                ComponentInfo c = components[ci];
                int blkCount = mcuCols * c.H * stripCapRows * c.V;
                compCoeffs[ci] = ArrayPool<short>.Shared.Rent(blkCount * 64);
                compHasAc[ci] = ArrayPool<byte>.Shared.Rent(blkCount);
            }
        }

        try
        {
            var br = new BitReader(jpeg, pos);
            Span<short> coeffs = stackalloc short[64];
            int mcusUntilRestart = restartInterval;
            int stripStartMcuY = 0;

            for (int mcuY = 0; mcuY < mcuRows; mcuY++)
            {
                int localMcuY = deferIdct ? mcuY - stripStartMcuY : 0;

                for (int mcuX = 0; mcuX < mcuCols; mcuX++)
                {
                    if (restartInterval > 0 && mcusUntilRestart == 0)
                    {
                        br.AlignAndConsumeRestart();
                        foreach (ComponentInfo c in components) c.DcPred = 0;
                        mcusUntilRestart = restartInterval;
                    }

                    for (int ci = 0; ci < compCount; ci++)
                    {
                        ComponentInfo c = scanComps[ci];
                        int[] qt = compQt[ci];
                        HuffmanTable dcHt = compDc[ci];
                        HuffmanTable acHt = compAc[ci];
                        int bvLim = singleNonInterleaved ? 1 : c.V;
                        int bhLim = singleNonInterleaved ? 1 : c.H;
                        int blksPerRow = singleNonInterleaved ? mcuCols : mcuCols * c.H;
                        for (int bv = 0; bv < bvLim; bv++)
                        {
                            for (int bh = 0; bh < bhLim; bh++)
                            {
                                int bx = singleNonInterleaved ? mcuX : (mcuX * c.H) + bh;
                                int byLocal = singleNonInterleaved ? mcuY : ((deferIdct ? localMcuY : mcuY) * c.V) + bv;
                                int blkIdx = (byLocal * blksPerRow) + bx;

                                Span<short> dstCoeffs = deferIdct
                                    ? compCoeffs![ci].AsSpan(blkIdx * 64, 64)
                                    : coeffs;

                                byte hasAc = br.DecodeBaselineBlock(dcHt, acHt, qt, ref c.DcPred, dstCoeffs);

                                if (deferIdct)
                                {
                                    compHasAc![ci][blkIdx] = hasAc;
                                }
                                else
                                {
                                    DecodeBlockToPlane(dstCoeffs, hasAc != 0, c.Plane!, ((byLocal * 8) * c.Stride) + (bx * 8), c.Stride);
                                }
                            }
                        }
                    }

                    if (restartInterval > 0) mcusUntilRestart--;
                }

                if (deferIdct && (localMcuY + 1 == stripMcuRows || mcuY == mcuRows - 1))
                {
                    int rowsInStrip = localMcuY + 1;
                    int baseMcuY = stripStartMcuY;
                    bool isFused444 = fusedRgba is not null && maxV == 1 && maxH == 1;
                    bool isFused422 = fusedRgba is not null && maxV == 1 && maxH == 2;
                    int localMaxV = maxV;
                    int localCompCount = compCount;
                    int localMcuCols = mcuCols;
                    int localWidth = width;
                    int localHeight = height;

                    if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && rowsInStrip > 1 && Environment.ProcessorCount > 1)
                    {
                        DecodeDeferredIdctStripParallel(
                            rowsInStrip, baseMcuY, components, compCoeffs!, compHasAc!,
                            localCompCount, localMcuCols, localMaxV, localWidth, localHeight,
                            fusedRgba, isFused444, isFused422);
                    }
                    else
                    {
                        for (int stripRow = 0; stripRow < rowsInStrip; stripRow++)
                        {
                            DecodeDeferredIdctStripRow(
                                stripRow, baseMcuY, components, compCoeffs!, compHasAc!,
                                localCompCount, localMcuCols, localMaxV, localWidth, localHeight,
                                fusedRgba, isFused444, isFused422);
                        }
                    }

                    stripStartMcuY = mcuY + 1;
                }
            }

            pos = br.ByteOffset;
            error = null;
            return true;
        }
        finally
        {
            if (compCoeffs is not null)
            {
                for (int ci = 0; ci < compCoeffs.Length; ci++)
                {
                    if (compCoeffs[ci] is not null) ArrayPool<short>.Shared.Return(compCoeffs[ci]);
                }
            }
            if (compHasAc is not null)
            {
                for (int ci = 0; ci < compHasAc.Length; ci++)
                {
                    if (compHasAc[ci] is not null) ArrayPool<byte>.Shared.Return(compHasAc[ci]);
                }
            }
        }
    }

    private static void DecodeDeferredIdctStripParallel(
        int rowsInStrip, int baseMcuY, ComponentInfo[] components, short[][] compCoeffs, byte[][] compHasAc,
        int localCompCount, int localMcuCols, int localMaxV, int localWidth, int localHeight,
        byte[]? fusedRgba, bool isFused444, bool isFused422)
    {
        Parallel.For(0, rowsInStrip, stripRow =>
            DecodeDeferredIdctStripRow(
                stripRow, baseMcuY, components, compCoeffs, compHasAc,
                localCompCount, localMcuCols, localMaxV, localWidth, localHeight,
                fusedRgba, isFused444, isFused422));
    }

    private static void DecodeDeferredIdctStripRow(
        int stripRow, int baseMcuY, ComponentInfo[] components, short[][] compCoeffs, byte[][] compHasAc,
        int localCompCount, int localMcuCols, int localMaxV, int localWidth, int localHeight,
        byte[]? fusedRgba, bool isFused444, bool isFused422)
    {
        for (int ci = 0; ci < localCompCount; ci++)
        {
            ComponentInfo c = components[ci];
            short[] blkArr = compCoeffs[ci];
            byte[] acArr = compHasAc[ci];
            byte[] plane = c.Plane!;
            int stride = c.Stride;
            int blksPerRow = localMcuCols * c.H;
            int baseBy = (baseMcuY + stripRow) * c.V;
            int localByBase = stripRow * c.V;

            for (int bv = 0; bv < c.V; bv++)
            {
                int rowOffsetBase = (baseBy + bv) * 8 * stride;
                int blkRowBase = (localByBase + bv) * blksPerRow;
                for (int bx = 0; bx < blksPerRow; bx++)
                {
                    int blkIdx = blkRowBase + bx;
                    if (Avx512F.IsSupported && bx + 1 < blksPerRow && acArr[blkIdx] != 0 && acArr[blkIdx + 1] != 0)
                    {
                        JpegFastDct.InverseDct8x8PairAvx512(
                            blkArr.AsSpan(blkIdx * 64, 128),
                            plane.AsSpan(rowOffsetBase + (bx * 8)),
                            stride);
                        bx++;
                        continue;
                    }
                    DecodeBlockToPlane(
                        blkArr.AsSpan(blkIdx * 64, 64),
                        acArr[blkIdx] != 0,
                        plane,
                        rowOffsetBase + (bx * 8),
                        stride);
                }
            }
        }

        if (fusedRgba is not null)
        {
            int yStart = (baseMcuY + stripRow) * (localMaxV * 8);
            int yEnd = Math.Min(localHeight, yStart + (localMaxV * 8));
            ComponentInfo cY = components[0];
            ComponentInfo cCb = components[1];
            ComponentInfo cCr = components[2];
            if (isFused444)
            {
                for (int y = yStart; y < yEnd; y++)
                    YCbCrColorConverter.Convert444RowToRgba(y, localWidth, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, fusedRgba);
            }
            else if (isFused422)
            {
                for (int y = yStart; y < yEnd; y++)
                    YCbCrColorConverter.Convert422RowToRgba(y, localWidth, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, fusedRgba);
            }
        }
    }

    private static void DecodeBlockToPlane(ReadOnlySpan<short> coeffs, bool hasAc, byte[] plane, int dstOffset, int stride)
    {
        if (!hasAc)
        {
            int dcVal = ((coeffs[0] + 4) >> 3) + 128;
            byte fill = (byte)(uint)(dcVal < 0 ? 0 : (dcVal > 255 ? 255 : dcVal));
            Span<byte> p = plane;
            for (int row = 0; row < 8; row++)
            {
                p.Slice(dstOffset + (row * stride), 8).Fill(fill);
            }
            return;
        }

        JpegFastDct.InverseDct8x8(coeffs, plane.AsSpan(dstOffset), stride);
    }

    private static void InverseDct8x8(ReadOnlySpan<float> coeffs, Span<byte> output) =>
        JpegFastDct.InverseDct8x8(coeffs, output);

    private static byte[] ConvertPlanesToRgba(int width, int height, int maxH, int maxV, ComponentInfo[] comps, byte adobeTransform, byte[]? reusableRgba = null)
    {
        byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(width * height * 4);
        if (comps.Length == 1)
        {
            ComponentInfo yComp = comps[0];
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * yComp.Stride;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    byte lum = yComp.Plane[srcRow + x];
                    int d = dstRow + (x * 4);
                    rgba[d] = lum;
                    rgba[d + 1] = lum;
                    rgba[d + 2] = lum;
                    rgba[d + 3] = 255;
                }
            }
            return rgba;
        }

        if (comps.Length == 4)
        {
            ComponentInfo c0 = comps[0], c1 = comps[1], c2 = comps[2], c3 = comps[3];
            for (int y = 0; y < height; y++)
            {
                int y0 = (y * c0.V) / maxV, y1 = (y * c1.V) / maxV, y2 = (y * c2.V) / maxV, y3 = (y * c3.V) / maxV;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    float p0 = c0.Plane[(y0 * c0.Stride) + ((x * c0.H) / maxH)];
                    float p1 = c1.Plane[(y1 * c1.Stride) + ((x * c1.H) / maxH)];
                    float p2 = c2.Plane[(y2 * c2.Stride) + ((x * c2.H) / maxH)];
                    float k = c3.Plane[(y3 * c3.Stride) + ((x * c3.H) / maxH)];

                    float cVal, mVal, yVal;
                    if (adobeTransform == 2)
                    {
                        // YCCK -> CMYK（Adobe inverted）
                        float cb = p1 - 128f, cr = p2 - 128f;
                        cVal = 255f - Math.Clamp(p0 + (1.402f * cr), 0f, 255f);
                        mVal = 255f - Math.Clamp(p0 - (0.344136f * cb) - (0.714136f * cr), 0f, 255f);
                        yVal = 255f - Math.Clamp(p0 + (1.772f * cb), 0f, 255f);
                        // Adobe CMYK 儲存為 255 - C/M/Y/K，直接轉 RGB
                        int d2 = dstRow + (x * 4);
                        rgba[d2] = (byte)Math.Clamp((255f - cVal) * k / 255f, 0f, 255f);
                        rgba[d2 + 1] = (byte)Math.Clamp((255f - mVal) * k / 255f, 0f, 255f);
                        rgba[d2 + 2] = (byte)Math.Clamp((255f - yVal) * k / 255f, 0f, 255f);
                        rgba[d2 + 3] = 255;
                        continue;
                    }

                    int d = dstRow + (x * 4);
                    rgba[d] = (byte)Math.Clamp((p0 * k) / 255f, 0f, 255f);
                    rgba[d + 1] = (byte)Math.Clamp((p1 * k) / 255f, 0f, 255f);
                    rgba[d + 2] = (byte)Math.Clamp((p2 * k) / 255f, 0f, 255f);
                    rgba[d + 3] = 255;
                }
            }
            return rgba;
        }

        ComponentInfo cY = comps[0];
        ComponentInfo cCb = comps[1];
        ComponentInfo cCr = comps[2];

        if (adobeTransform == 0 || (cY.Id == 'R' && cCb.Id == 'G' && cCr.Id == 'B'))
        {
            for (int y = 0; y < height; y++)
            {
                int yr = (y * cY.V) / maxV, yg = (y * cCb.V) / maxV, yb = (y * cCr.V) / maxV;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int d = dstRow + (x * 4);
                    rgba[d] = cY.Plane[(yr * cY.Stride) + ((x * cY.H) / maxH)];
                    rgba[d + 1] = cCb.Plane[(yg * cCb.Stride) + ((x * cCb.H) / maxH)];
                    rgba[d + 2] = cCr.Plane[(yb * cCr.Stride) + ((x * cCr.H) / maxH)];
                    rgba[d + 3] = 255;
                }
            }
            return rgba;
        }

        if (maxH == 1 && maxV == 1 && cY.H == 1 && cY.V == 1 && cCb.H == 1 && cCb.V == 1 && cCr.H == 1 && cCr.V == 1)
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)width * height >= 16384 && Environment.ProcessorCount > 1)
                Convert444Parallel(height, width, cY, cCb, cCr, rgba);
            else
                for (int y = 0; y < height; y++) Convert444Row(y, width, cY, cCb, cCr, rgba);
            return rgba;
        }
        if (maxH == 2 && maxV == 2 && cY.H == 2 && cY.V == 2 && cCb.H == 1 && cCb.V == 1 && cCr.H == 1 && cCr.V == 1)
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)width * height >= 16384 && Environment.ProcessorCount > 1)
                Convert420Parallel(height, width, cY, cCb, cCr, rgba);
            else
                for (int y = 0; y < height; y++) Convert420Row(y, width, height, cY, cCb, cCr, rgba);
            return rgba;
        }
        if (maxH == 2 && maxV == 1 && cY.H == 2 && cY.V == 1 && cCb.H == 1 && cCb.V == 1 && cCr.H == 1 && cCr.V == 1)
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)width * height >= 16384 && Environment.ProcessorCount > 1)
                Convert422Parallel(height, width, cY, cCb, cCr, rgba);
            else
                for (int y = 0; y < height; y++) Convert422Row(y, width, cY, cCb, cCr, rgba);
            return rgba;
        }

        for (int y = 0; y < height; y++)
        {
            int yy = (y * cY.V) / maxV;
            int cy = (y * cCb.V) / maxV;
            int ry = (y * cCr.V) / maxV;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                byte lum = cY.Plane[(yy * cY.Stride) + ((x * cY.H) / maxH)];
                byte cb = cCb.Plane[(cy * cCb.Stride) + ((x * cCb.H) / maxH)];
                byte cr = cCr.Plane[(ry * cCr.Stride) + ((x * cCr.H) / maxH)];
                YCbCrToRgbaFixed(lum, cb, cr, rgba, dstRow + (x * 4));
            }
        }

        return rgba;
    }

    private static void Convert444Parallel(int height, int width, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        Parallel.For(0, height, y => Convert444Row(y, width, cY, cCb, cCr, rgba));

    private static void Convert420Parallel(int height, int width, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        Parallel.For(0, height, y => Convert420Row(y, width, height, cY, cCb, cCr, rgba));

    private static void Convert422Parallel(int height, int width, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        Parallel.For(0, height, y => Convert422Row(y, width, cY, cCb, cCr, rgba));

    private static void Convert444Row(int y, int width, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        YCbCrColorConverter.Convert444RowToRgba(y, width, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, rgba);

    private static void Convert420Row(int y, int width, int height, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        YCbCrColorConverter.Convert420RowToRgba(y, width, height, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, rgba);

    private static void Convert422Row(int y, int width, ComponentInfo cY, ComponentInfo cCb, ComponentInfo cCr, byte[] rgba) =>
        YCbCrColorConverter.Convert422RowToRgba(y, width, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, rgba);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void YCbCrToRgbaFixed(byte yByte, byte cbByte, byte crByte, byte[] rgba, int dst)
    {
        int y = yByte;
        int cb = cbByte - 128;
        int cr = crByte - 128;
        int r = y + ((91881 * cr + 32768) >> 16);
        int g = y + ((-22554 * cb - 46802 * cr + 32768) >> 16);
        int b = y + ((116130 * cb + 32768) >> 16);
        rgba[dst] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
        rgba[dst + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
        rgba[dst + 2] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
        rgba[dst + 3] = 255;
    }

}
