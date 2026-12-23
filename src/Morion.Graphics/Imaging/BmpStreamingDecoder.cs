using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>
/// O(1) 隨機列尋址之串流式 BMP 掃描線解碼器（支援未壓縮 24/32-bit BI_RGB 與 1/4/8-bit 調色盤）。
/// </summary>
internal sealed class BmpScanlineDecoder : IDisposable
{
    private readonly Stream _stream;
    private readonly long _pixelOffset;
    private readonly int _width;
    private readonly int _height;
    private readonly ushort _bpp;
    private readonly bool _topDown;
    private readonly int _stride;
    private readonly byte[]? _palette;
    private readonly byte[] _rowBuf;
    private int _currentRow;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;

    private BmpScanlineDecoder(Stream stream, long pixelOffset, int width, int height, ushort bpp, bool topDown, int stride, byte[]? palette)
    {
        _stream = stream;
        _pixelOffset = pixelOffset;
        _width = width;
        _height = height;
        _bpp = bpp;
        _topDown = topDown;
        _stride = stride;
        _palette = palette;
        _rowBuf = new byte[stride];
    }

    public static bool TryOpen(Stream stream, long startPos, [NotNullWhen(true)] out BmpScanlineDecoder? decoder)
    {
        decoder = null;
        if (!stream.CanRead || !stream.CanSeek || stream.Length - startPos < 54) return false;

        stream.Position = startPos;
        Span<byte> hdr = stackalloc byte[54];
        if (!ReadExact(stream, hdr) || hdr[0] != (byte)'B' || hdr[1] != (byte)'M') return false;

        int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(10, 4));
        int dibSize = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(14, 4));
        if (dibSize < 40) return false;

        int width = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(18, 4));
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(22, 4));
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(28, 2));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(30, 4));
        int colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(46, 4));

        if (compression != 0 || bpp is not (1 or 4 or 8 or 24 or 32) || width <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
            return false;

        bool topDown = rawHeight < 0;
        int height = Math.Abs(rawHeight);
        if ((long)width * height > RgbaImage.MaxPixelCount) return false;
        long strideLong = ((((long)width * bpp) + 31L) >> 5) << 2;
        if (strideLong <= 0 || strideLong > int.MaxValue) return false;
        int stride = (int)strideLong;
        if (pixelOffset < 0 || startPos + pixelOffset + (strideLong * height) > stream.Length)
            return false;

        byte[]? palette = null;
        if (bpp <= 8)
        {
            int count = colorsUsed > 0 ? Math.Min(colorsUsed, 1 << bpp) : (1 << bpp);
            palette = new byte[count * 4];
            stream.Position = startPos + 14 + dibSize;
            if (!ReadExact(stream, palette)) return false;
        }

        decoder = new BmpScanlineDecoder(stream, startPos + pixelOffset, width, height, bpp, topDown, stride, palette);
        return true;
    }

    public int SkipScanlines(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int advance = Math.Clamp(count, 0, Math.Max(0, _height - _currentRow));
        _currentRow += advance;
        return advance;
    }

    public int ReadScanlinesRgba8(Span<byte> dstRgba, int count, int dstRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int rowBytes = _width * 4;
        int stride = dstRowBytes <= 0 ? rowBytes : dstRowBytes;
        int read = 0;

        while (read < count && _currentRow < _height)
        {
            int fileRow = _topDown ? _currentRow : (_height - 1 - _currentRow);
            _stream.Position = _pixelOffset + ((long)fileRow * _stride);
            if (!ReadExact(_stream, _rowBuf)) break;

            Span<byte> dst = dstRgba.Slice(read * stride, rowBytes);
            DecodeRow(dst);
            _currentRow++;
            read++;
        }
        return read;
    }

    public static bool TryDecodeSubset(
        Stream stream, long startPos, RectI subset,
        [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (!TryOpen(stream, startPos, out BmpScanlineDecoder? dec)) return false;
        using (dec)
        {
            RectI clamped = subset.Intersect(new RectI(0, 0, dec.Width, dec.Height));
            if (clamped.IsEmpty) return false;

            dec.SkipScanlines(clamped.Top);
            byte[] fullRow = new byte[checked(dec.Width * 4)];
            byte[] outBytes = new byte[checked(clamped.Width * clamped.Height * 4)];
            bool anyNonZeroAlpha = false;
            for (int y = 0; y < clamped.Height; y++)
            {
                if (dec.ReadScanlinesRgba8(fullRow, 1) != 1) return false;
                fullRow.AsSpan(clamped.Left * 4, clamped.Width * 4)
                    .CopyTo(outBytes.AsSpan(y * clamped.Width * 4, clamped.Width * 4));
            }
            if (dec._bpp == 32)
            {
                for (int i = 3; i < outBytes.Length; i += 4)
                {
                    if (outBytes[i] != 0) { anyNonZeroAlpha = true; break; }
                }
                if (!anyNonZeroAlpha)
                {
                    for (int i = 3; i < outBytes.Length; i += 4) outBytes[i] = 255;
                }
            }
            image = new RgbaImage(clamped.Width, clamped.Height, outBytes,
                dec._bpp == 32 && anyNonZeroAlpha && RgbaImage.HasAnyNonOpaqueAlpha(outBytes, clamped.Width, clamped.Height));
            return true;
        }
    }

    private void DecodeRow(Span<byte> dst)
    {
        switch (_bpp)
        {
            case 24:
                for (int x = 0; x < _width; x++)
                {
                    int si = x * 3, di = x * 4;
                    dst[di] = _rowBuf[si + 2];
                    dst[di + 1] = _rowBuf[si + 1];
                    dst[di + 2] = _rowBuf[si];
                    dst[di + 3] = 255;
                }
                break;
            case 32:
                for (int x = 0; x < _width; x++)
                {
                    int si = x * 4, di = x * 4;
                    dst[di] = _rowBuf[si + 2];
                    dst[di + 1] = _rowBuf[si + 1];
                    dst[di + 2] = _rowBuf[si];
                    dst[di + 3] = _rowBuf[si + 3];
                }
                break;
            default:
                for (int x = 0; x < _width; x++)
                {
                    int idx = _bpp switch
                    {
                        8 => _rowBuf[x],
                        4 => (x & 1) == 0 ? (_rowBuf[x >> 1] >> 4) : (_rowBuf[x >> 1] & 0x0F),
                        _ => (_rowBuf[x >> 3] >> (7 - (x & 7))) & 1
                    };
                    int pi = idx * 4, di = x * 4;
                    if (_palette is not null && pi + 2 < _palette.Length)
                    {
                        dst[di] = _palette[pi + 2];
                        dst[di + 1] = _palette[pi + 1];
                        dst[di + 2] = _palette[pi];
                    }
                    dst[di + 3] = 255;
                }
                break;
        }
    }

    private static bool ReadExact(Stream s, Span<byte> buf)
    {
        int t = 0;
        while (t < buf.Length)
        {
            int n = s.Read(buf[t..]);
            if (n <= 0) return false;
            t += n;
        }
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
