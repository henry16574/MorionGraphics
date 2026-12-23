using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Dng.Core;

/// <summary>
/// 高速純託管 ITU-T T.81 Lossless JPEG (SOF3) 解碼器：
/// 採 10-bit Fast Huffman 查表、64-bit MSB 位元緩衝（含 SWAR <c>0xFF</c> 批次檢測）、
/// 池化 1D 列緩衝交換與直寫目標 <c>Span&lt;float&gt;</c>（零 <c>Dictionary</c> 與 2D 陣列配置）。
/// </summary>
internal static class DngLosslessJpegDecoder
{
    private const int FastBits = 10;
    private const int FastSize = 1 << FastBits;
    private const int FastMask = FastSize - 1;

    private sealed class FastHuffTable
    {
        public readonly ushort[] FastLut = new ushort[FastSize]; // (len << 8) | sym; 0 = slow path
        public readonly int[] MaxCode = new int[17];
        public readonly int[] ValOffset = new int[17];
        public readonly byte[] Syms;
        public readonly bool IsValid;

        public FastHuffTable(ReadOnlySpan<int> bits, byte[] syms)
        {
            Syms = syms;
            bool valid = true;
            int code = 0, idx = 0;
            for (int len = 1; len <= 16; len++)
            {
                if (bits[len] == 0)
                {
                    MaxCode[len] = -1;
                }
                else
                {
                    ValOffset[len] = idx - code;
                    for (int i = 0; i < bits[len] && idx < syms.Length; i++)
                    {
                        if (code >= (1 << len))
                        {
                            valid = false;
                            break;
                        }
                        byte sym = syms[idx++];
                        if (len <= FastBits)
                        {
                            int fill = 1 << (FastBits - len);
                            int baseIdx = code << (FastBits - len);
                            if (baseIdx + fill > FastSize)
                            {
                                valid = false;
                                break;
                            }
                            ushort entry = (ushort)((len << 8) | sym);
                            for (int f = 0; f < fill; f++)
                                FastLut[baseIdx + f] = entry;
                        }
                        code++;
                    }
                    if (!valid) break;
                    MaxCode[len] = code - 1;
                }
                code <<= 1;
            }
            IsValid = valid;
        }
    }

    public static bool TryDecodeInto(
        ReadOnlySpan<byte> jpeg, int expectedW, int expectedH, int expectedSpp, Span<float> dstSamples)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return false;

        int pos = 2, precision = 0, height = 0, width = 0, numComps = 0, predictor = 1, ptTransform = 0, restartInterval = 0;
        Span<int> compId = stackalloc int[4];
        Span<int> huffSel = stackalloc int[4];
        FastHuffTable?[] tables = new FastHuffTable?[16];
        ReadOnlySpan<byte> ecs = ReadOnlySpan<byte>.Empty;
        Span<int> huffBits = stackalloc int[17];

        while (pos + 2 <= jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) { pos++; continue; }
            while (pos < jpeg.Length && jpeg[pos] == 0xFF) pos++;
            if (pos >= jpeg.Length) break;
            byte marker = jpeg[pos++];
            if (marker is 0xD8 or 0xD9 or 0x00) { if (marker == 0xD9) break; continue; }
            if (pos + 2 > jpeg.Length) break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(jpeg.Slice(pos, 2)) - 2;
            pos += 2;
            if (segLen < 0 || pos + segLen > jpeg.Length) break;
            ReadOnlySpan<byte> seg = jpeg.Slice(pos, segLen);

            if (marker is 0xC0 or 0xC1 or 0xC2) // Baseline / Extended / Progressive JPEG fallback
            {
                if (JpegDecoder.TryDecode(jpeg, out RgbaImage? img, out _) && img is not null)
                {
                    int outW0 = expectedW > 0 ? expectedW : img.Width;
                    int outH0 = expectedH > 0 ? expectedH : img.Height;
                    int outSpp0 = expectedSpp > 0 ? expectedSpp : 3;
                    if ((long)outW0 * outH0 * outSpp0 > dstSamples.Length) return false;
                    int copyW = Math.Min(outW0, img.Width);
                    int copyH = Math.Min(outH0, img.Height);
                    for (int y = 0; y < copyH; y++)
                    {
                        int srcRow = y * img.Width * 4;
                        int dstRow = y * outW0 * outSpp0;
                        for (int x = 0; x < copyW; x++)
                        {
                            int si = srcRow + (x * 4);
                            int di = dstRow + (x * outSpp0);
                            if (outSpp0 >= 3)
                            {
                                dstSamples[di] = img.RgbaPixels[si];
                                dstSamples[di + 1] = img.RgbaPixels[si + 1];
                                dstSamples[di + 2] = img.RgbaPixels[si + 2];
                            }
                            else
                            {
                                dstSamples[di] = img.RgbaPixels[si];
                            }
                        }
                    }
                    return true;
                }
                return false;
            }
            if (marker == 0xDD && seg.Length >= 2)
            {
                restartInterval = BinaryPrimitives.ReadUInt16BigEndian(seg[..2]);
            }
            else if (marker == 0xC3 && seg.Length >= 6)
            {
                precision = seg[0];
                height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
                numComps = Math.Min((int)seg[5], 4);
                for (int c = 0; c < numComps && 6 + (c * 3) + 2 < seg.Length; c++)
                    compId[c] = seg[6 + (c * 3)];
            }
            else if (marker == 0xC4)
            {
                int hp = 0;
                while (hp + 17 <= seg.Length)
                {
                    int tableId = seg[hp++] & 0xF;
                    int total = 0;
                    huffBits[0] = 0;
                    for (int b = 1; b <= 16; b++) { huffBits[b] = seg[hp++]; total += huffBits[b]; }
                    if (hp + total > seg.Length) break;
                    byte[] syms = seg.Slice(hp, total).ToArray();
                    hp += total;
                    var tbl = new FastHuffTable(huffBits, syms);
                    if (!tbl.IsValid) return false;
                    tables[tableId] = tbl;
                }
            }
            else if (marker == 0xDA && seg.Length >= 4)
            {
                int ns = Math.Min((int)seg[0], 4);
                for (int c = 0; c < ns && 1 + (c * 2) + 1 < seg.Length; c++)
                {
                    int id = seg[1 + (c * 2)];
                    int sel = seg[2 + (c * 2)] >> 4;
                    for (int k = 0; k < numComps; k++) if (compId[k] == id) huffSel[k] = sel & 0xF;
                }
                if (1 + (ns * 2) + 2 < seg.Length)
                {
                    predictor = seg[1 + (ns * 2)];
                    ptTransform = seg[1 + (ns * 2) + 2] & 0xF;
                }
                pos += segLen;
                ecs = jpeg[pos..];
                break;
            }
            pos += segLen;
        }

        if (width <= 0 || height <= 0 || numComps <= 0 || ecs.IsEmpty) return false;

        FastHuffTable?[] compTables = new FastHuffTable?[numComps];
        for (int c = 0; c < numComps; c++)
        {
            FastHuffTable? t = tables[huffSel[c]];
            if (t is null) return false;
            compTables[c] = t;
        }

        int outW = expectedW > 0 ? expectedW : width;
        int outH = expectedH > 0 ? expectedH : height;
        int outSpp = expectedSpp > 0 ? expectedSpp : numComps;
        if (outW <= 0 || outH <= 0 || outSpp <= 0 || (long)outW * outH * outSpp > dstSamples.Length)
            return false;

        bool cfaInterleave2 = outSpp == 1 && numComps == 2 && (width * 2) == outW;
        bool cfaInterleave4 = outSpp == 1 && numComps == 4 && (width * 2) == outW && (height * 2) == outH;

        int rowStride = width * numComps;
        int[] prevRow = ArrayPool<int>.Shared.Rent(rowStride);
        int[] curRow = ArrayPool<int>.Shared.Rent(rowStride);
        try
        {
            Array.Clear(prevRow, 0, rowStride);
            var br = new FastMsbStuffedReader(ecs);
            int defaultVal = 1 << Math.Clamp(precision - ptTransform - 1, 0, 15);
            ref float dstRef = ref MemoryMarshal.GetReference(dstSamples);
            int mcuInRestart = 0;
            bool restartRow = false;

            for (int y = 0; y < height; y++)
            {
                bool writeRow = cfaInterleave4 ? ((y * 2) + 1 < outH) : (y < outH);
                int dstRowBase = cfaInterleave4 ? (y * 2 * outW) : (y * outW * outSpp);

                if (numComps == 1)
                {
                    FastHuffTable t0 = compTables[0]!;
                    for (int x = 0; x < width; x++)
                    {
                        if (restartInterval > 0 && mcuInRestart == restartInterval)
                        {
                            br.SkipRestartMarker();
                            mcuInRestart = 0;
                            restartRow = true;
                        }
                        int ssss = br.ReadHuffSymbol(t0);
                        int diff = ssss == 0 ? 0 : ssss == 16 ? 32768 : br.ReadSignedBits(ssss);
                        int pred = mcuInRestart == 0
                            ? defaultVal
                            : (restartRow ? curRow[x - 1] : PredictSample(predictor, x, y, curRow, prevRow, 1, 0, defaultVal));
                        int unshifted = (pred + diff) & 0xFFFF;
                        curRow[x] = unshifted;
                        if (writeRow && x < outW)
                            Unsafe.Add(ref dstRef, dstRowBase + (x * outSpp)) = (unshifted << ptTransform) & 0xFFFF;
                        mcuInRestart++;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        if (restartInterval > 0 && mcuInRestart == restartInterval)
                        {
                            br.SkipRestartMarker();
                            mcuInRestart = 0;
                            restartRow = true;
                        }
                        int xOff = x * numComps;
                        bool writePx = writeRow && (cfaInterleave2 || cfaInterleave4 ? (x * 2) + 1 < outW : x < outW);
                        int dstPx = dstRowBase + (x * outSpp);
                        for (int c = 0; c < numComps; c++)
                        {
                            int ssss = br.ReadHuffSymbol(compTables[c]!);
                            int diff = ssss == 0 ? 0 : ssss == 16 ? 32768 : br.ReadSignedBits(ssss);
                            int pred = mcuInRestart == 0
                                ? defaultVal
                                : (restartRow && x > 0 ? curRow[xOff - numComps + c] : PredictSample(predictor, x, y, curRow, prevRow, numComps, c, defaultVal));
                            int unshifted = (pred + diff) & 0xFFFF;
                            curRow[xOff + c] = unshifted;
                            if (writePx)
                            {
                                int outVal = (unshifted << ptTransform) & 0xFFFF;
                                if (cfaInterleave2)
                                    Unsafe.Add(ref dstRef, dstRowBase + (x * 2) + c) = outVal;
                                else if (cfaInterleave4)
                                    Unsafe.Add(ref dstRef, dstRowBase + ((c >> 1) * outW) + (x * 2) + (c & 1)) = outVal;
                                else if (c < outSpp)
                                    Unsafe.Add(ref dstRef, dstPx + c) = outVal;
                            }
                        }
                        mcuInRestart++;
                    }
                }

                restartRow = false;
                (prevRow, curRow) = (curRow, prevRow);
            }
            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(curRow);
            ArrayPool<int>.Shared.Return(prevRow);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PredictSample(
        int predictor, int x, int y, int[] curRow, int[] prevRow, int numComps, int c, int defaultVal)
    {
        if (x == 0 && y == 0) return defaultVal;
        if (y == 0) return curRow[((x - 1) * numComps) + c];
        if (x == 0) return prevRow[c];
        int curOff = (x * numComps) + c;
        int ra = curRow[curOff - numComps];
        int rb = prevRow[curOff];
        int rc = prevRow[curOff - numComps];
        return predictor switch
        {
            0 => 0,
            1 => ra,
            2 => rb,
            3 => rc,
            4 => ra + rb - rc,
            5 => ra + ((rb - rc) >> 1),
            6 => rb + ((ra - rc) >> 1),
            _ => (ra + rb) >> 1
        };
    }

    private ref struct FastMsbStuffedReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;
        private ulong _bitBuf;
        private int _bitsLeft;
        private bool _atMarker;

        public FastMsbStuffedReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _pos = 0;
            _bitBuf = 0;
            _bitsLeft = 0;
            _atMarker = false;
            Refill();
        }

        public void SkipRestartMarker()
        {
            _bitBuf = 0;
            _bitsLeft = 0;
            _atMarker = false;
            int len = _data.Length;
            while (_pos < len && _data[_pos] != 0xFF) _pos++;
            while (_pos < len && _data[_pos] == 0xFF) _pos++;
            if (_pos < len && _data[_pos] is >= 0xD0 and <= 0xD7)
                _pos++;
            Refill();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Refill()
        {
            if (_atMarker) return;
            if (_bitsLeft <= 32 && _pos + 8 <= _data.Length)
            {
                ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), _pos));
                // SWAR check for any 0xFF byte: (~w) has a 0x00 byte where w has 0xFF.
                ulong nw = ~w;
                if (((nw - 0x0101010101010101UL) & ~nw & 0x8080808080808080UL) == 0)
                {
                    if (BitConverter.IsLittleEndian) w = BinaryPrimitives.ReverseEndianness(w);
                    int take = (64 - _bitsLeft) >> 3;
                    int drop = 8 - take;
                    _bitBuf = take == 8 ? w : ((_bitBuf << (take << 3)) | (w >> (drop << 3)));
                    _pos += take;
                    _bitsLeft += take << 3;
                    return;
                }
            }
            RefillSlow();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RefillSlow()
        {
            ref byte src = ref MemoryMarshal.GetReference(_data);
            int len = _data.Length;
            while (_bitsLeft <= 56 && _pos < len)
            {
                byte b = Unsafe.Add(ref src, _pos++);
                if (b == 0xFF)
                {
                    if (_pos < len)
                    {
                        byte next = Unsafe.Add(ref src, _pos);
                        if (next == 0x00)
                        {
                            _pos++;
                        }
                        else
                        {
                            // Stop at real marker (RST0..7, EOI, etc.) so marker bytes never enter bit buffer.
                            _pos--;
                            _atMarker = true;
                            break;
                        }
                    }
                }
                _bitBuf = (_bitBuf << 8) | b;
                _bitsLeft += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadHuffSymbol(FastHuffTable tbl)
        {
            if (_bitsLeft < 16) Refill();
            int peek = _bitsLeft >= FastBits
                ? (int)((_bitBuf >> (_bitsLeft - FastBits)) & FastMask)
                : (int)((_bitBuf << (FastBits - _bitsLeft)) & FastMask);
            ushort fast = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tbl.FastLut), peek);
            if (fast != 0)
            {
                int len = fast >> 8;
                if (len <= _bitsLeft)
                {
                    _bitsLeft -= len;
                    return fast & 0xFF;
                }
                _bitsLeft = 0;
                return 0;
            }
            return ReadHuffSymbolSlow(tbl);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ReadHuffSymbolSlow(FastHuffTable tbl)
        {
            int cur = 0;
            for (int len = 1; len <= 16; len++)
            {
                if (_bitsLeft == 0) Refill();
                int bit = _bitsLeft > 0 ? (int)((_bitBuf >> (--_bitsLeft)) & 1UL) : 0;
                cur = (cur << 1) | bit;
                int max = tbl.MaxCode[len];
                if (cur <= max)
                {
                    int idx = cur + tbl.ValOffset[len];
                    return (uint)idx < (uint)tbl.Syms.Length ? tbl.Syms[idx] : 0;
                }
            }
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadSignedBits(int ssss)
        {
            if (_bitsLeft < ssss) Refill();
            int v;
            if (_bitsLeft >= ssss)
            {
                _bitsLeft -= ssss;
                v = (int)((_bitBuf >> _bitsLeft) & ((1UL << ssss) - 1UL));
            }
            else
            {
                int avail = Math.Max(0, _bitsLeft);
                v = avail > 0 ? (int)(_bitBuf & ((1UL << avail) - 1UL)) << (ssss - avail) : 0;
                _bitsLeft = 0;
            }
            int thresh = 1 << (ssss - 1);
            return v < thresh ? v - ((1 << ssss) - 1) : v;
        }
    }
}
