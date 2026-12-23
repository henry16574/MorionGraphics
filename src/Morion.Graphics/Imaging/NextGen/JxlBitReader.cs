namespace Morion.Graphics.Imaging.NextGen;

/// <summary>ISO/IEC 18181-1 §B LSB-first JPEG XL 位元讀取器（支援 <c>U32</c> 變長整數）。</summary>
internal ref struct JxlBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bitPos;

    public JxlBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bitPos = 0;
    }

    public readonly int BitsRemaining => (_data.Length * 8) - _bitPos;

    public int ReadBit()
    {
        int byteIdx = _bitPos >> 3;
        if (byteIdx >= _data.Length) { _bitPos++; return 0; }
        int b = (_data[byteIdx] >> (_bitPos & 7)) & 1;
        _bitPos++;
        return b;
    }

    public uint ReadBits(int count)
    {
        uint v = 0;
        for (int i = 0; i < count; i++) v |= (uint)ReadBit() << i;
        return v;
    }

    public uint ReadU32(uint c0, int b0, uint c1, int b1, uint c2, int b2, uint c3, int b3) => ReadBits(2) switch
    {
        0 => c0 + ReadBits(b0),
        1 => c1 + ReadBits(b1),
        2 => c2 + ReadBits(b2),
        _ => c3 + ReadBits(b3)
    };

    public readonly int Peek12Lsb()
    {
        int byteIdx = _bitPos >> 3;
        int bitOff = _bitPos & 7;
        uint w = 0;
        if (byteIdx < _data.Length) w |= _data[byteIdx];
        if (byteIdx + 1 < _data.Length) w |= (uint)_data[byteIdx + 1] << 8;
        if (byteIdx + 2 < _data.Length) w |= (uint)_data[byteIdx + 2] << 16;
        return (int)((w >> bitOff) & 0xFFFu);
    }

    public void SkipBits(int count) => _bitPos += count;

    public void JumpToByteBoundary()
    {
        int rem = _bitPos & 7;
        if (rem != 0) _bitPos += 8 - rem;
    }
}
