using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 零拷貝串流式 PNG <c>IDAT</c> 區塊讀取器，供 <see cref="ZLibStream"/> 直接從來源 <see cref="Stream"/> 逐塊解壓，
/// 無需先將整張 PNG 或所有 <c>IDAT</c> 複製至連續記憶體。
/// </summary>
internal sealed class PngIdatChunkStream : Stream
{
    private readonly Stream _source;
    private readonly byte[] _hdr = new byte[8];
    private long _chunkRemaining;
    private bool _eof;

    public PngIdatChunkStream(Stream source, long firstIdatDataOffset, long firstIdatLength)
    {
        _source = source;
        _source.Position = firstIdatDataOffset;
        _chunkRemaining = firstIdatLength;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_eof || buffer.IsEmpty) return 0;
        int total = 0;

        while (total < buffer.Length && !_eof)
        {
            if (_chunkRemaining <= 0)
            {
                if (!AdvanceToNextIdat()) break;
                if (_chunkRemaining <= 0) continue; // Legal zero-length IDAT chunk; advance to next chunk.
            }
            int toRead = (int)Math.Min(buffer.Length - total, _chunkRemaining);
            int n = _source.Read(buffer.Slice(total, toRead));
            if (n <= 0) { _eof = true; break; }
            total += n;
            _chunkRemaining -= n;
        }
        return total;
    }

    private bool AdvanceToNextIdat()
    {
        // Skip trailing 4-byte CRC of previous chunk
        if (_source.CanSeek) _source.Seek(4, SeekOrigin.Current);
        else { Span<byte> crc = stackalloc byte[4]; _ = _source.Read(crc); }

        while (ReadExact(_source, _hdr))
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(_hdr.AsSpan(0, 4));
            ReadOnlySpan<byte> tag = _hdr.AsSpan(4, 4);
            if (tag.SequenceEqual("IDAT"u8))
            {
                _chunkRemaining = len;
                return true;
            }
            if (tag.SequenceEqual("IEND"u8))
            {
                _eof = true;
                return false;
            }
            long skip = (long)len + 4;
            if (_source.CanSeek) _source.Seek(skip, SeekOrigin.Current);
            else return false;
        }

        _eof = true;
        return false;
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

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// 真・串流逐掃描線 PNG 解碼器（僅維護 prevRow/curRow 雙列緩衝區）：
/// 支援 1/2/4/8/16-bit 非交錯 PNG 之 <see cref="ReadScanlinesRgba8"/>、<see cref="SkipScanlines"/> 與提前終止的局部裁切解碼。
/// </summary>
internal sealed class PngScanlineDecoder : IDisposable
{
    private readonly ZLibStream _zlib;
    private readonly PngIdatChunkStream _idatStream;
    private readonly int _width;
    private readonly int _height;
    private readonly byte _bitDepth;
    private readonly byte _colorType;
    private readonly int _bppFilter;
    private readonly int _rowStride;
    private readonly byte[]? _palette;
    private readonly byte[]? _transparency;
    private readonly byte[] _prevRow;
    private readonly byte[] _curRow;
    private readonly byte[] _rawRow;
    private int _currentRow;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public byte BitDepth => _bitDepth;
    public byte ColorType => _colorType;
    public ColorSpace ColorSpace { get; }
    public PixelFormat NativeFormat { get; }

    private PngScanlineDecoder(
        PngIdatChunkStream idatStream, int width, int height, byte bitDepth, byte colorType,
        byte[]? palette, byte[]? transparency, ColorSpace cs)
    {
        _idatStream = idatStream;
        _zlib = new ZLibStream(idatStream, CompressionMode.Decompress, leaveOpen: true);
        _width = width;
        _height = height;
        _bitDepth = bitDepth;
        _colorType = colorType;
        _palette = palette;
        _transparency = transparency;
        ColorSpace = cs;

        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 4 };
        int bitsPerPixel = channels * bitDepth;
        _bppFilter = Math.Max(1, (bitsPerPixel + 7) / 8);
        _rowStride = ((width * bitsPerPixel) + 7) / 8;
        _prevRow = new byte[_rowStride];
        _curRow = new byte[_rowStride];
        _rawRow = new byte[1 + _rowStride];

        bool isGray = colorType == 0 && transparency is null;
        NativeFormat = bitDepth == 16
            ? (isGray ? PixelFormat.Gray16 : PixelFormat.Rgba16161616)
            : PixelFormat.Rgba8888;
    }

    public static bool TryOpen(
        Stream source,
        long startPos,
        [NotNullWhen(true)] out PngScanlineDecoder? decoder,
        out string? error)
    {
        decoder = null;
        error = null;
        if (!source.CanRead || !source.CanSeek)
        {
            error = "PNG_STREAM_UNSEEKABLE: Source stream must be seekable.";
            return false;
        }

        source.Position = startPos;
        Span<byte> sig = stackalloc byte[8];
        if (!ReadExact(source, sig) || !sig.SequenceEqual(PngCodec.Signature))
        {
            error = "PNG_DECODE_FAILED: Invalid PNG signature.";
            return false;
        }

        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool seenIhdr = false;
        byte[]? palette = null, transparency = null;
        ColorSpace cs = ColorSpace.Srgb;
        Span<byte> hdr = stackalloc byte[8];
        Span<byte> ih = stackalloc byte[13];

        while (ReadExact(source, hdr))
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            ReadOnlySpan<byte> tag = hdr.Slice(4, 4);
            long dataStart = source.Position;
            if (len > int.MaxValue || dataStart + len + 4 > source.Length) break;

            if (tag.SequenceEqual("IHDR"u8) && len >= 13)
            {
                if (!ReadExact(source, ih)) break;
                width = BinaryPrimitives.ReadInt32BigEndian(ih[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(ih.Slice(4, 4));
                bitDepth = ih[8];
                colorType = ih[9];
                interlace = ih[12];
                seenIhdr = true;
            }
            else if (tag.SequenceEqual("PLTE"u8))
            {
                palette = new byte[len];
                _ = ReadExact(source, palette);
            }
            else if (tag.SequenceEqual("tRNS"u8))
            {
                transparency = new byte[len];
                _ = ReadExact(source, transparency);
            }
            else if (tag.SequenceEqual("IDAT"u8))
            {
                if (!seenIhdr || width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount ||
                    bitDepth is not (1 or 2 or 4 or 8 or 16) || colorType is not (0 or 2 or 3 or 4 or 6) || interlace != 0)
                {
                    error = "PNG_STREAM_INTERLACED: Unsupported or interlaced PNG uses buffered decode.";
                    return false;
                }
                var idatStream = new PngIdatChunkStream(source, dataStart, len);
                decoder = new PngScanlineDecoder(idatStream, width, height, bitDepth, colorType, palette, transparency, cs);
                return true;
            }
            else if (tag.SequenceEqual("IEND"u8)) break;

            source.Position = dataStart + len + 4;
        }

        error = "PNG_DECODE_FAILED: Missing IHDR or IDAT chunk.";
        return false;
    }

    public int SkipScanlines(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int skipped = 0;
        while (skipped < count && _currentRow < _height)
        {
            if (!ReadAndUnfilterNextRow()) break;
            skipped++;
        }
        return skipped;
    }

    public int ReadScanlinesRgba8(Span<byte> dstRgba, int count, int dstRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int minRow = _width * 4;
        int stride = dstRowBytes <= 0 ? minRow : dstRowBytes;
        int read = 0;
        while (read < count && _currentRow < _height)
        {
            if (!ReadAndUnfilterNextRow()) break;
            DecodeCurrentRowToRgba8(dstRgba.Slice(read * stride, minRow));
            read++;
        }
        return read;
    }

    public static bool TryDecodeSubset(
        Stream source, long startPos, RectI subset, PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap, out string? error)
    {
        pixmap = null;
        if (!TryOpen(source, startPos, out PngScanlineDecoder? dec, out error)) return false;

        using (dec)
        {
            RectI clamped = subset.Intersect(new RectI(0, 0, dec.Width, dec.Height));
            if (clamped.IsEmpty)
            {
                error = "PNG_SUBSET_EMPTY: Subset does not intersect PNG bounds.";
                return false;
            }

            if (dec.SkipScanlines(clamped.Top) < clamped.Top)
            {
                error = "PNG_DECODE_FAILED: Unexpected EOF while skipping PNG scanlines.";
                return false;
            }

            bool keep16 = dec.BitDepth == 16 && targetFormat != PixelFormat.Rgba8888;
            PixelFormat outFmt = targetFormat ?? (keep16 ? dec.NativeFormat : PixelFormat.Rgba8888);
            var dstInfo = new PixmapInfo(clamped.Width, clamped.Height, outFmt,
                dec.ColorType is 4 or 6 || dec._transparency is not null ? AlphaType.Unpremultiplied : AlphaType.Opaque,
                dec.ColorSpace);
            int dstBpp = dstInfo.BytesPerPixel;
            byte[] dstBytes = new byte[checked(clamped.Width * clamped.Height * dstBpp)];

            if (dec.BitDepth == 16 && outFmt != PixelFormat.Rgba8888)
            {
                byte[] fullRow16 = new byte[dec._width * 8];
                if (outFmt == PixelFormat.Rgba16161616)
                {
                    for (int y = 0; y < clamped.Height; y++)
                    {
                        if (!dec.ReadAndUnfilterNextRow()) { error = "PNG_DECODE_FAILED: Truncated 16-bit scanline."; return false; }
                        dec.DecodeCurrentRow16ToRgba16(fullRow16);
                        fullRow16.AsSpan(clamped.Left * 8, clamped.Width * 8)
                            .CopyTo(dstBytes.AsSpan(y * clamped.Width * 8, clamped.Width * 8));
                    }
                }
                else if (outFmt == PixelFormat.Gray16)
                {
                    for (int y = 0; y < clamped.Height; y++)
                    {
                        if (!dec.ReadAndUnfilterNextRow()) { error = "PNG_DECODE_FAILED: Truncated 16-bit scanline."; return false; }
                        dec.DecodeCurrentRow16ToRgba16(fullRow16);
                        for (int x = 0; x < clamped.Width; x++)
                        {
                            int si = (clamped.Left + x) * 8;
                            ushort r16 = BinaryPrimitives.ReadUInt16LittleEndian(fullRow16.AsSpan(si, 2));
                            ushort g16 = BinaryPrimitives.ReadUInt16LittleEndian(fullRow16.AsSpan(si + 2, 2));
                            ushort b16 = BinaryPrimitives.ReadUInt16LittleEndian(fullRow16.AsSpan(si + 4, 2));
                            ushort luma = (dec._colorType is 0 or 4)
                                ? r16
                                : (ushort)Math.Clamp((int)MathF.Round((0.2126f * r16) + (0.7152f * g16) + (0.0722f * b16)), 0, 65535);
                            BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(((y * clamped.Width) + x) * 2, 2), luma);
                        }
                    }
                }
                else
                {
                    byte[] cropRgba16 = new byte[checked(clamped.Width * clamped.Height * 8)];
                    for (int y = 0; y < clamped.Height; y++)
                    {
                        if (!dec.ReadAndUnfilterNextRow()) { error = "PNG_DECODE_FAILED: Truncated 16-bit scanline."; return false; }
                        dec.DecodeCurrentRow16ToRgba16(fullRow16);
                        fullRow16.AsSpan(clamped.Left * 8, clamped.Width * 8)
                            .CopyTo(cropRgba16.AsSpan(y * clamped.Width * 8, clamped.Width * 8));
                    }
                    var srcPm16 = new Pixmap(dstInfo with { Format = PixelFormat.Rgba16161616 }, cropRgba16, clamped.Width * 8);
                    pixmap = srcPm16.ConvertTo(dstInfo);
                    error = null;
                    return true;
                }
            }
            else
            {
                byte[] fullRow = new byte[dec._width * 4];
                if (outFmt == PixelFormat.Rgba8888)
                {
                    for (int y = 0; y < clamped.Height; y++)
                    {
                        if (dec.ReadScanlinesRgba8(fullRow, 1) != 1) { error = "PNG_DECODE_FAILED: Truncated scanline."; return false; }
                        fullRow.AsSpan(clamped.Left * 4, clamped.Width * 4)
                            .CopyTo(dstBytes.AsSpan(y * clamped.Width * 4, clamped.Width * 4));
                    }
                }
                else
                {
                    byte[] cropRgba = new byte[checked(clamped.Width * clamped.Height * 4)];
                    for (int y = 0; y < clamped.Height; y++)
                    {
                        if (dec.ReadScanlinesRgba8(fullRow, 1) != 1) { error = "PNG_DECODE_FAILED: Truncated scanline."; return false; }
                        fullRow.AsSpan(clamped.Left * 4, clamped.Width * 4)
                            .CopyTo(cropRgba.AsSpan(y * clamped.Width * 4, clamped.Width * 4));
                    }
                    var srcPm = new Pixmap(dstInfo with { Format = PixelFormat.Rgba8888 }, cropRgba, clamped.Width * 4);
                    pixmap = srcPm.ConvertTo(dstInfo);
                    error = null;
                    return true;
                }
            }

            pixmap = new Pixmap(dstInfo, dstBytes, clamped.Width * dstBpp);
            error = null;
            return true;
        }
    }

    private bool ReadAndUnfilterNextRow()
    {
        int total = 0;
        while (total < _rawRow.Length)
        {
            int n = _zlib.Read(_rawRow, total, _rawRow.Length - total);
            if (n <= 0) return false;
            total += n;
        }

        byte filter = _rawRow[0];
        bool hasPrev = _currentRow > 0;
        ReadOnlySpan<byte> src = _rawRow.AsSpan(1, _rowStride);
        Span<byte> dst = _curRow;
        ReadOnlySpan<byte> prev = hasPrev ? _prevRow : ReadOnlySpan<byte>.Empty;

        for (int i = 0; i < _rowStride; i++)
        {
            byte a = i >= _bppFilter ? dst[i - _bppFilter] : (byte)0;
            byte b = hasPrev ? prev[i] : (byte)0;
            byte c = (hasPrev && i >= _bppFilter) ? prev[i - _bppFilter] : (byte)0;
            byte pred = filter switch
            {
                1 => a,
                2 => b,
                3 => (byte)((a + b) >> 1),
                4 => Paeth(a, b, c),
                _ => 0
            };
            dst[i] = unchecked((byte)(src[i] + pred));
        }

        Buffer.BlockCopy(_curRow, 0, _prevRow, 0, _rowStride);
        _currentRow++;
        return true;
    }

    private void DecodeCurrentRow16ToRgba16(Span<byte> dstRgba16)
    {
        int channels = _colorType switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
        int bpp = channels * 2;
        bool hasTrnsG = _colorType == 0 && _transparency is { Length: >= 2 };
        bool hasTrnsRgb = _colorType == 2 && _transparency is { Length: >= 6 };
        ushort tR = hasTrnsRgb ? BinaryPrimitives.ReadUInt16BigEndian(_transparency.AsSpan(0, 2)) : (ushort)0;
        ushort tG = hasTrnsG ? BinaryPrimitives.ReadUInt16BigEndian(_transparency.AsSpan(0, 2)) :
            (hasTrnsRgb ? BinaryPrimitives.ReadUInt16BigEndian(_transparency.AsSpan(2, 2)) : (ushort)0);
        ushort tB = hasTrnsRgb ? BinaryPrimitives.ReadUInt16BigEndian(_transparency.AsSpan(4, 2)) : (ushort)0;

        for (int x = 0; x < _width; x++)
        {
            int si = x * bpp, di = x * 8;
            ushort r, g, b, a = 65535;
            switch (_colorType)
            {
                case 0:
                    g = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si, 2)); r = b = g;
                    if (hasTrnsG && g == tG) a = 0;
                    break;
                case 2:
                    r = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si, 2));
                    g = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 2, 2));
                    b = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 4, 2));
                    if (hasTrnsRgb && r == tR && g == tG && b == tB) a = 0;
                    break;
                case 4:
                    g = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si, 2));
                    a = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 2, 2));
                    r = b = g;
                    break;
                default:
                    r = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si, 2));
                    g = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 2, 2));
                    b = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 4, 2));
                    a = BinaryPrimitives.ReadUInt16BigEndian(_prevRow.AsSpan(si + 6, 2));
                    break;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(dstRgba16.Slice(di, 2), r);
            BinaryPrimitives.WriteUInt16LittleEndian(dstRgba16.Slice(di + 2, 2), g);
            BinaryPrimitives.WriteUInt16LittleEndian(dstRgba16.Slice(di + 4, 2), b);
            BinaryPrimitives.WriteUInt16LittleEndian(dstRgba16.Slice(di + 6, 2), a);
        }
    }

    private void DecodeCurrentRowToRgba8(Span<byte> dstRgba)
    {
        int maxVal = (1 << _bitDepth) - 1;
        for (int x = 0; x < _width; x++)
        {
            int d = x * 4;
            if (_bitDepth == 16)
            {
                int ch = _colorType switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
                int si = x * ch * 2;
                byte r, g, b, a = 255;
                if (_colorType == 0)
                {
                    g = _prevRow[si]; r = b = g;
                    if (_transparency is { Length: >= 2 } && _prevRow[si] == _transparency[0] && _prevRow[si + 1] == _transparency[1]) a = 0;
                }
                else if (_colorType == 2)
                {
                    r = _prevRow[si]; g = _prevRow[si + 2]; b = _prevRow[si + 4];
                    if (_transparency is { Length: >= 6 } &&
                        _prevRow[si] == _transparency[0] && _prevRow[si + 1] == _transparency[1] &&
                        _prevRow[si + 2] == _transparency[2] && _prevRow[si + 3] == _transparency[3] &&
                        _prevRow[si + 4] == _transparency[4] && _prevRow[si + 5] == _transparency[5]) a = 0;
                }
                else if (_colorType == 4) { g = _prevRow[si]; r = b = g; a = _prevRow[si + 2]; }
                else { r = _prevRow[si]; g = _prevRow[si + 2]; b = _prevRow[si + 4]; a = _prevRow[si + 6]; }
                dstRgba[d] = r; dstRgba[d + 1] = g; dstRgba[d + 2] = b; dstRgba[d + 3] = a;
                continue;
            }

            if (_colorType == 6)
            {
                dstRgba[d] = _prevRow[x * 4];
                dstRgba[d + 1] = _prevRow[(x * 4) + 1];
                dstRgba[d + 2] = _prevRow[(x * 4) + 2];
                dstRgba[d + 3] = _prevRow[(x * 4) + 3];
            }
            else if (_colorType == 2)
            {
                int si = x * 3;
                dstRgba[d] = _prevRow[si];
                dstRgba[d + 1] = _prevRow[si + 1];
                dstRgba[d + 2] = _prevRow[si + 2];
                dstRgba[d + 3] = _transparency is { Length: >= 6 } &&
                    _prevRow[si] == _transparency[1] && _prevRow[si + 1] == _transparency[3] && _prevRow[si + 2] == _transparency[5]
                    ? (byte)0 : (byte)255;
            }
            else if (_colorType == 4)
            {
                byte g = _prevRow[x * 2];
                dstRgba[d] = g; dstRgba[d + 1] = g; dstRgba[d + 2] = g; dstRgba[d + 3] = _prevRow[(x * 2) + 1];
            }
            else
            {
                int v = ReadPacked(_prevRow, x, _bitDepth);
                if (_colorType == 3)
                {
                    int pi = v * 3;
                    if (_palette is not null && pi + 2 < _palette.Length)
                    {
                        dstRgba[d] = _palette[pi]; dstRgba[d + 1] = _palette[pi + 1]; dstRgba[d + 2] = _palette[pi + 2];
                    }
                    dstRgba[d + 3] = _transparency is not null && v < _transparency.Length ? _transparency[v] : (byte)255;
                }
                else
                {
                    byte g = (byte)((v * 255) / Math.Max(1, maxVal));
                    dstRgba[d] = g; dstRgba[d + 1] = g; dstRgba[d + 2] = g;
                    dstRgba[d + 3] = _transparency is { Length: >= 2 } && v == _transparency[1] ? (byte)0 : (byte)255;
                }
            }
        }
    }

    private static int ReadPacked(byte[] row, int x, int bitDepth)
    {
        if (bitDepth == 8) return row[x];
        int bitPos = x * bitDepth;
        int byteIdx = bitPos >> 3;
        int shift = 8 - bitDepth - (bitPos & 7);
        return (row[byteIdx] >> shift) & ((1 << bitDepth) - 1);
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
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
        if (_disposed) return;
        _disposed = true;
        _zlib.Dispose();
        _idatStream.Dispose();
    }
}
