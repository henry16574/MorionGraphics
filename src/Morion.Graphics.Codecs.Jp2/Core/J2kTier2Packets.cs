using System.Buffers.Binary;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>ISO/IEC 15444-1 Tier-2 標記段讀寫、封包位元流與 B.10.2 Tag-Tree 工具集合。</summary>
internal static class J2kTier2Packets
{
    internal readonly record struct CodeBlockPacketEntry(bool Included, int ZeroBitPlanes, int NumPasses, byte[] Data);

    public static bool ParseSiz(ReadOnlySpan<byte> seg, out int w, out int h, out int nc, out int bpc, out string? error)
    {
        w = h = nc = 0;
        bpc = 8;
        if (seg.Length < 36)
        {
            error = "J2K_INVALID_SIZ: Segment too short.";
            return false;
        }
        uint xsiz = BinaryPrimitives.ReadUInt32BigEndian(seg.Slice(2, 4));
        uint ysiz = BinaryPrimitives.ReadUInt32BigEndian(seg.Slice(6, 4));
        uint xosiz = BinaryPrimitives.ReadUInt32BigEndian(seg.Slice(10, 4));
        uint yosiz = BinaryPrimitives.ReadUInt32BigEndian(seg.Slice(14, 4));
        ushort csiz = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(34, 2));
        if (xsiz <= xosiz || ysiz <= yosiz || csiz == 0 || seg.Length < 36 + (csiz * 3))
        {
            error = "J2K_INVALID_SIZ: Invalid dimensions or component count.";
            return false;
        }
        ulong lw = xsiz - xosiz;
        ulong lh = ysiz - yosiz;
        if (lw == 0 || lh == 0 || lw > int.MaxValue || lh > int.MaxValue || lw * lh > Jp2SoftwareImageCodec.MaxPixelCount || csiz > 4)
        {
            error = "J2K_UNSUPPORTED_IMAGE: Dimensions exceed limits or unsupported component count.";
            return false;
        }
        w = (int)lw;
        h = (int)lh;
        nc = csiz;
        bpc = (seg[36] & 0x7F) + 1;
        if (bpc is < 1 or > 16)
        {
            error = $"J2K_UNSUPPORTED_BITDEPTH: Bit depth {bpc} is outside supported range [1..16].";
            return false;
        }
        error = null;
        return true;
    }

    public static bool ParseCod(ReadOnlySpan<byte> seg, out int mct, out int numLevels, out int cbW, out int cbH, out bool lossless, out string? error)
    {
        mct = numLevels = 0;
        cbW = cbH = 64;
        lossless = true;
        if (seg.Length < 10)
        {
            error = "J2K_INVALID_COD: Segment too short.";
            return false;
        }
        mct = seg[4];
        numLevels = seg[5];
        cbW = 1 << ((seg[6] & 0x0F) + 2);
        cbH = 1 << ((seg[7] & 0x0F) + 2);
        lossless = seg[9] == 1;
        if (numLevels > 16 || cbW > 1024 || cbH > 1024)
        {
            error = "J2K_INVALID_COD: Unsupported decomposition levels or codeblock dimensions.";
            return false;
        }
        error = null;
        return true;
    }

    public static bool ParseQcd(ReadOnlySpan<byte> seg, out int style, out int guardBits, out int[] eps, out int[] mu, out string? error)
    {
        style = 0;
        guardBits = 2;
        eps = [];
        mu = [];
        if (seg.Length < 2)
        {
            error = "J2K_INVALID_QCD: Segment too short.";
            return false;
        }
        byte sqcd = seg[0];
        style = sqcd & 0x1F;
        guardBits = (sqcd >> 5) & 0x07;
        ReadOnlySpan<byte> body = seg[1..];

        if (style == 0)
        {
            eps = new int[body.Length];
            mu = new int[body.Length];
            for (int i = 0; i < body.Length; i++)
                eps[i] = (body[i] >> 3) & 0x1F;
        }
        else if (style is 1 or 2)
        {
            int cnt = body.Length / 2;
            if (cnt == 0)
            {
                error = "J2K_INVALID_QCD: Missing expounded quantization entries.";
                return false;
            }
            eps = new int[cnt];
            mu = new int[cnt];
            for (int i = 0; i < cnt; i++)
            {
                ushort v = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(i * 2, 2));
                eps[i] = (v >> 11) & 0x1F;
                mu[i] = v & 0x7FF;
            }
        }
        else
        {
            error = $"J2K_UNSUPPORTED_QCD: Unsupported quantization style {style}.";
            return false;
        }
        error = null;
        return true;
    }

    public static void WriteMarker(List<byte> dst, ushort marker)
    {
        dst.Add((byte)(marker >> 8));
        dst.Add((byte)marker);
    }

    public static void WriteU16(List<byte> dst, ushort v)
    {
        dst.Add((byte)(v >> 8));
        dst.Add((byte)v);
    }

    public static void WriteU32(List<byte> dst, uint v)
    {
        dst.Add((byte)(v >> 24));
        dst.Add((byte)(v >> 16));
        dst.Add((byte)(v >> 8));
        dst.Add((byte)v);
    }

    public static void WriteSiz(List<byte> dst, int w, int h, int nc, int bpc)
    {
        WriteMarker(dst, 0xFF51);
        WriteU16(dst, (ushort)(38 + (nc * 3)));
        WriteU16(dst, 0);
        WriteU32(dst, (uint)w);
        WriteU32(dst, (uint)h);
        WriteU32(dst, 0);
        WriteU32(dst, 0);
        WriteU32(dst, (uint)w);
        WriteU32(dst, (uint)h);
        WriteU32(dst, 0);
        WriteU32(dst, 0);
        WriteU16(dst, (ushort)nc);
        for (int c = 0; c < nc; c++)
        {
            dst.Add((byte)(bpc - 1));
            dst.Add(1);
            dst.Add(1);
        }
    }

    public static void WriteCod(List<byte> dst, bool useMct, int numLevels, int cbW, int cbH, bool lossless)
    {
        WriteMarker(dst, 0xFF52);
        WriteU16(dst, 12);
        dst.Add(0);
        dst.Add(0);
        WriteU16(dst, 1);
        dst.Add(useMct ? (byte)1 : (byte)0);
        dst.Add((byte)numLevels);
        dst.Add((byte)(int.Log2(cbW) - 2));
        dst.Add((byte)(int.Log2(cbH) - 2));
        dst.Add(0);
        dst.Add(lossless ? (byte)1 : (byte)0);
    }

    public static void WriteQcd(List<byte> dst, int[] eps, int[] mu, bool lossless)
    {
        WriteMarker(dst, 0xFF5C);
        int payload = lossless ? 1 + eps.Length : 1 + (eps.Length * 2);
        WriteU16(dst, (ushort)(2 + payload));
        dst.Add((byte)((J2kTier2Codestream.DefaultGuardBits << 5) | (lossless ? 0 : 2)));
        for (int i = 0; i < eps.Length; i++)
        {
            if (lossless) dst.Add((byte)(eps[i] << 3));
            else WriteU16(dst, (ushort)((eps[i] << 11) | mu[i]));
        }
    }

    public static void WriteQcc(List<byte> dst, int compIdx, int numComp, int[] eps, int[] mu, bool lossless)
    {
        WriteMarker(dst, 0xFF5D);
        int cField = numComp >= 257 ? 2 : 1;
        int payload = cField + 1 + (lossless ? eps.Length : eps.Length * 2);
        WriteU16(dst, (ushort)(2 + payload));
        if (cField == 2) WriteU16(dst, (ushort)compIdx);
        else dst.Add((byte)compIdx);
        dst.Add((byte)((J2kTier2Codestream.DefaultGuardBits << 5) | (lossless ? 0 : 2)));
        for (int i = 0; i < eps.Length; i++)
        {
            if (lossless) dst.Add((byte)(eps[i] << 3));
            else WriteU16(dst, (ushort)((eps[i] << 11) | mu[i]));
        }
    }

    public static void WriteSot(List<byte> dst, uint psot)
    {
        WriteMarker(dst, 0xFF90);
        WriteU16(dst, 10);
        WriteU16(dst, 0);
        WriteU32(dst, psot);
        dst.Add(0);
        dst.Add(1);
    }

    public static void WriteNumPasses(ref PacketBitWriter w, int passes)
    {
        if (passes == 1) w.WriteBit(0);
        else if (passes == 2) { w.WriteBit(1); w.WriteBit(0); }
        else if (passes <= 5) { w.WriteBits(0b11, 2); w.WriteBits((uint)(passes - 3), 2); }
        else if (passes <= 36) { w.WriteBits(0b1111, 4); w.WriteBits((uint)(passes - 6), 5); }
        else { w.WriteBits(0b111111111, 9); w.WriteBits((uint)(passes - 37), 7); }
    }

    public static bool TryReadNumPasses(ref PacketBitReader r, out int passes)
    {
        passes = 0;
        if (!r.TryReadBit(out int b)) return false;
        if (b == 0) { passes = 1; return true; }
        if (!r.TryReadBit(out b)) return false;
        if (b == 0) { passes = 2; return true; }
        if (!r.TryReadBits(2, out uint v)) return false;
        if (v < 3) { passes = (int)(3 + v); return true; }
        if (!r.TryReadBits(5, out v)) return false;
        if (v < 31) { passes = (int)(6 + v); return true; }
        if (!r.TryReadBits(7, out v)) return false;
        passes = (int)(37 + v);
        return true;
    }

    public static void WriteDataLength(ref PacketBitWriter w, int length, int passes)
    {
        int extra = int.Log2(Math.Max(1, passes));
        int lblock = 3;
        while ((1L << (lblock + extra)) <= length)
        {
            w.WriteBit(1);
            lblock++;
        }
        w.WriteBit(0);
        w.WriteBits((uint)length, lblock + extra);
    }

    public static bool TryReadDataLength(ref PacketBitReader r, int passes, out int length)
    {
        length = -1;
        int lblock = 3;
        while (true)
        {
            if (!r.TryReadBit(out int b)) return false;
            if (b == 0) break;
            lblock++;
            if (lblock > 30) return false;
        }
        int bits = lblock + int.Log2(Math.Max(1, passes));
        if (bits > 30 || !r.TryReadBits(bits, out uint raw)) return false;
        length = (int)raw;
        return true;
    }

    internal struct PacketBitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _curByte;
        private int _bitsLeft = 8;

        public PacketBitWriter() { }

        public void WriteBit(int bit)
        {
            _curByte = (_curByte << 1) | (bit & 1);
            if (--_bitsLeft == 0)
            {
                _bytes.Add((byte)_curByte);
                _bitsLeft = _curByte == 0xFF ? 7 : 8;
                _curByte = 0;
            }
        }

        public void WriteBits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                WriteBit((int)((value >> i) & 1));
        }

        public void FlushTo(List<byte> target)
        {
            if (_bitsLeft < 8)
            {
                _bytes.Add((byte)(_curByte << _bitsLeft));
                _curByte = 0;
                _bitsLeft = 8;
            }
            target.AddRange(_bytes);
        }
    }

    internal ref struct PacketBitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;
        private int _curByte;
        private int _bitsLeft;
        private bool _stuffedNext;

        public PacketBitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _pos = 0;
            _curByte = 0;
            _bitsLeft = 0;
            _stuffedNext = false;
        }

        public bool TryReadBit(out int bit)
        {
            if (_bitsLeft == 0)
            {
                if (_pos >= _data.Length)
                {
                    bit = 0;
                    return false;
                }
                _curByte = _data[_pos++];
                _bitsLeft = _stuffedNext ? 7 : 8;
                _stuffedNext = _curByte == 0xFF;
            }
            _bitsLeft--;
            bit = (_curByte >> _bitsLeft) & 1;
            return true;
        }

        public bool TryReadBits(int count, out uint value)
        {
            value = 0;
            for (int i = 0; i < count; i++)
            {
                if (!TryReadBit(out int bit)) return false;
                value = (value << 1) | (uint)bit;
            }
            return true;
        }

        public void AlignToByte()
        {
            if (_stuffedNext && _bitsLeft == 0)
            {
                if (_pos < _data.Length) _pos++;
                _stuffedNext = false;
            }
            _bitsLeft = 0;
            _stuffedNext = false;
        }

        public bool TryReadBytes(int count, out ReadOnlySpan<byte> slice)
        {
            if (count < 0 || count > _data.Length - _pos)
            {
                slice = default;
                return false;
            }
            slice = _data.Slice(_pos, count);
            _pos += count;
            return true;
        }
    }

    /// <summary>ISO/IEC 15444-1 B.10.2 Tag-Tree 編解碼結構。</summary>
    internal sealed class J2kTagTree
    {
        private sealed class Node
        {
            public Node? Parent;
            public int Value = int.MaxValue;
            public int Low;
            public bool Known;
        }

        private readonly Node[][] _levels;
        private readonly int _width;

        public J2kTagTree(int width, int height)
        {
            _width = width;
            var levels = new List<Node[]>();
            int w = width, h = height;
            while (true)
            {
                var cur = new Node[w * h];
                for (int i = 0; i < cur.Length; i++) cur[i] = new Node();
                levels.Add(cur);
                if (w == 1 && h == 1) break;
                w = (w + 1) >> 1;
                h = (h + 1) >> 1;
            }

            _levels = [.. levels];
            int lw = width, lh = height;
            for (int l = 0; l < _levels.Length - 1; l++)
            {
                int pw = (lw + 1) >> 1;
                Node[] curLvl = _levels[l];
                Node[] parLvl = _levels[l + 1];
                for (int y = 0; y < lh; y++)
                {
                    for (int x = 0; x < lw; x++)
                        curLvl[(y * lw) + x].Parent = parLvl[((y >> 1) * pw) + (x >> 1)];
                }
                lw = pw;
                lh = (lh + 1) >> 1;
            }
        }

        public void SetValue(int x, int y, int value)
        {
            Node? n = _levels[0][(y * _width) + x];
            while (n is not null && n.Value > value)
            {
                n.Value = value;
                n = n.Parent;
            }
        }

        public void Encode(int x, int y, int threshold, ref PacketBitWriter w)
        {
            Node[] path = new Node[_levels.Length];
            int depth = 0;
            for (Node? n = _levels[0][(y * _width) + x]; n is not null; n = n.Parent)
                path[depth++] = n;

            int low = 0;
            for (int i = depth - 1; i >= 0; i--)
            {
                Node n = path[i];
                if (low > n.Low) n.Low = low;
                while (n.Low < threshold)
                {
                    if (n.Low >= n.Value)
                    {
                        if (!n.Known)
                        {
                            w.WriteBit(1);
                            n.Known = true;
                        }
                        break;
                    }
                    w.WriteBit(0);
                    n.Low++;
                }
                low = n.Low;
            }
        }

        public bool TryDecode(int x, int y, int threshold, ref PacketBitReader r, out bool included)
        {
            included = false;
            Node[] path = new Node[_levels.Length];
            int depth = 0;
            for (Node? n = _levels[0][(y * _width) + x]; n is not null; n = n.Parent)
                path[depth++] = n;

            int low = 0;
            for (int i = depth - 1; i >= 0; i--)
            {
                Node n = path[i];
                if (low > n.Low) n.Low = low;
                while (n.Low < threshold && !n.Known)
                {
                    if (!r.TryReadBit(out int bit)) return false;
                    if (bit != 0) n.Known = true;
                    else n.Low++;
                }
                low = n.Low;
            }
            included = path[0].Known && path[0].Low < threshold;
            return true;
        }

        public bool TryDecodeValue(int x, int y, ref PacketBitReader r, out int value, int maxValue = 64)
        {
            value = 0;
            Node[] path = new Node[_levels.Length];
            int depth = 0;
            for (Node? n = _levels[0][(y * _width) + x]; n is not null; n = n.Parent)
                path[depth++] = n;

            int low = 0;
            for (int i = depth - 1; i >= 0; i--)
            {
                Node n = path[i];
                if (low > n.Low) n.Low = low;
                while (!n.Known)
                {
                    if (n.Low > maxValue || !r.TryReadBit(out int bit)) return false;
                    if (bit != 0) n.Known = true;
                    else n.Low++;
                }
                low = n.Low;
            }
            value = path[0].Low;
            return value <= maxValue;
        }
    }
}
