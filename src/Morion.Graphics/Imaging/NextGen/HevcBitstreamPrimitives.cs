using System.Numerics;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>
/// ITU-T H.265 RBSP 防競爭位元組（Emulation Prevention Byte <c>0x03</c>）轉換原語。
/// 僅提供規格合規的位元組層轉換，不包含任何像素解碼邏輯。
/// </summary>
internal static class HevcBitstreamPrimitives
{
    /// <summary>移除 RBSP 防競爭位元組（<c>0x00 0x00 0x03</c> → <c>0x00 0x00</c>）。</summary>
    public static byte[] UnescapeRbsp(ReadOnlySpan<byte> nalPayload)
    {
        var list = new List<byte>(nalPayload.Length);
        int zeros = 0;
        for (int i = 0; i < nalPayload.Length; i++)
        {
            byte b = nalPayload[i];
            if (zeros >= 2 && b == 0x03)
            {
                zeros = 0;
                continue;
            }
            list.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. list];
    }

    /// <summary>插入 RBSP 防競爭位元組（<c>0x00 0x00 0x00..0x03</c> → <c>0x00 0x00 0x03 0x00..0x03</c>）。</summary>
    public static byte[] EscapeRbsp(ReadOnlySpan<byte> rbsp)
    {
        var list = new List<byte>(rbsp.Length + 8);
        int zeros = 0;
        for (int i = 0; i < rbsp.Length; i++)
        {
            byte b = rbsp[i];
            if (zeros >= 2 && b <= 0x03)
            {
                list.Add(0x03);
                zeros = 0;
            }
            list.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. list];
    }
}

/// <summary>ITU-T H.265 MSB-first RBSP 位元讀取器（支援無號／有號 Exp-Golomb <c>ue(v)</c> / <c>se(v)</c>）。</summary>
internal ref struct HevcBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bitPos;

    public HevcBitReader(ReadOnlySpan<byte> rbsp)
    {
        _data = rbsp;
        _bitPos = 0;
    }

    /// <summary>剩餘可讀位元數；負值代表已讀超出資料（截斷／損毀）。</summary>
    public readonly int BitsRemaining => (_data.Length * 8) - _bitPos;

    public void SkipBits(int count) => _bitPos += count;

    public uint ReadBits(int count)
    {
        uint v = 0;
        for (int i = 0; i < count; i++)
        {
            int idx = _bitPos >> 3;
            uint b = idx < _data.Length ? (uint)((_data[idx] >> (7 - (_bitPos & 7))) & 1) : 0u;
            v = (v << 1) | b;
            _bitPos++;
        }
        return v;
    }

    public int ReadUe()
    {
        int zeros = 0;
        while (ReadBits(1) == 0 && zeros < 31) zeros++;
        return ((1 << zeros) - 1) + (int)ReadBits(zeros);
    }

    public int ReadSe()
    {
        int code = ReadUe();
        int mag = (code + 1) >> 1;
        return (code & 1) != 0 ? mag : -mag;
    }

    public void ByteAlign()
    {
        int r = _bitPos & 7;
        if (r != 0) _bitPos += 8 - r;
    }
}

/// <summary>ITU-T H.265 MSB-first RBSP 位元寫入器（支援無號／有號 Exp-Golomb <c>ue(v)</c> / <c>se(v)</c> 與 <c>rbsp_trailing_bits()</c>）。</summary>
internal sealed class HevcBitWriter
{
    private readonly List<byte> _bytes = [];
    private byte _cur;
    private int _bits;

    public void WriteBits(int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            _cur = (byte)((_cur << 1) | ((value >> i) & 1));
            if (++_bits == 8) { _bytes.Add(_cur); _cur = 0; _bits = 0; }
        }
    }

    public void WriteUe(int value)
    {
        int v = value + 1;
        int len = BitOperations.Log2((uint)Math.Max(1, v));
        WriteBits(0, len);
        WriteBits(v, len + 1);
    }

    public void WriteSe(int value)
    {
        int code = value <= 0 ? (-value * 2) : ((value * 2) - 1);
        WriteUe(code);
    }

    public void WriteRbspTrailingBits()
    {
        WriteBits(1, 1);
        if (_bits > 0) { _cur <<= 8 - _bits; _bytes.Add(_cur); _cur = 0; _bits = 0; }
    }

    public byte[] ToRbspArray() => [.. _bytes];
}

/// <summary>長度前綴（ISO/IEC 14496-15）HEVC NAL 單元串流輔助。</summary>
internal static class HevcNalStream
{
    /// <summary>自 <c>hvcC</c> 取得 <c>lengthSizeMinusOne + 1</c>；無 <c>hvcC</c> 時預設 4。</summary>
    public static int ResolveLengthSize(byte[]? hvcC) =>
        hvcC is { Length: >= 22 } ? (hvcC[21] & 3) + 1 : 4;

    /// <summary>自 <c>hvcC</c> 切片取得 <c>lengthSizeMinusOne + 1</c>；無 <c>hvcC</c> 時預設 4。</summary>
    public static int ResolveLengthSize(ReadOnlySpan<byte> hvcC) =>
        hvcC.Length >= 22 ? (hvcC[21] & 3) + 1 : 4;

    /// <summary>於長度前綴 NAL 串流中尋找第一個 IRAP IDR/CRA（NAL type 19 / 20 / 21）並回傳去除 2 位元組 NAL header 後的 payload。</summary>
    public static bool TryFindIdrPayload(ReadOnlySpan<byte> stream, int lengthSize, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (lengthSize is < 1 or > 4) return false;
        int pos = 0;
        while (pos + lengthSize + 2 <= stream.Length)
        {
            uint nLenU = 0;
            for (int i = 0; i < lengthSize; i++) nLenU = (nLenU << 8) | stream[pos + i];
            pos += lengthSize;
            if (nLenU <= 2 || (ulong)pos + nLenU > (ulong)stream.Length) return false;
            int nLen = (int)nLenU;
            int nalType = (stream[pos] >> 1) & 0x3F;
            if (nalType is 19 or 20 or 21)
            {
                payload = stream.Slice(pos + 2, nLen - 2);
                return true;
            }
            pos += nLen;
        }
        return false;
    }
}
