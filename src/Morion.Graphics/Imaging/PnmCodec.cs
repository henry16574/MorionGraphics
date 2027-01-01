using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>純託管 PNM / PAM（P1–P7）零依賴影像編解碼器，支援 1/8/16-bit 灰階、RGB 與 RGBA。</summary>
public static class PnmCodec
{
    internal readonly record struct PnmHeader(
        byte MagicDigit, int Width, int Height, int MaxVal, int Depth, int DataOffset,
        PixelFormat RecommendedFormat, AlphaType AlphaType);

    public static bool IsPnm(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == (byte)'P' && data[1] is >= (byte)'1' and <= (byte)'7' && IsWs(data[2]);

    public static bool TryReadHeaderInfo(
        ReadOnlySpan<byte> data, out int width, out int height, out int maxVal, out int depth,
        out PixelFormat recommendedFormat, out AlphaType alphaType)
    {
        if (!TryParseHeader(data, out PnmHeader h, out _))
        {
            width = height = maxVal = depth = 0;
            recommendedFormat = PixelFormat.Rgba8888;
            alphaType = AlphaType.Opaque;
            return false;
        }
        (width, height, maxVal, depth, recommendedFormat, alphaType) = (h.Width, h.Height, h.MaxVal, h.Depth, h.RecommendedFormat, h.AlphaType);
        return true;
    }

    internal static bool TryParseHeader(ReadOnlySpan<byte> data, out PnmHeader header, [NotNullWhen(false)] out string? error)
    {
        header = default;
        if (!IsPnm(data)) return Fail("PNM_DECODE_FAILED: Invalid PNM/PAM magic signature.", out error);

        byte magic = data[1];
        if (magic == (byte)'7') return TryParsePamHeader(data, out header, out error);

        int pos = 2;
        if (!TryReadAsciiInt(data, ref pos, out int w) || !TryReadAsciiInt(data, ref pos, out int h))
            return Fail("PNM_DECODE_FAILED: Invalid or truncated PNM dimensions.", out error);
        if (w <= 0 || h <= 0 || (long)w * h > RgbaImage.MaxPixelCount)
            return Fail($"PNM_DECODE_FAILED: Invalid PNM dimensions {w}x{h}.", out error);

        int maxVal = 1;
        if (magic is (byte)'2' or (byte)'3' or (byte)'5' or (byte)'6')
        {
            if (!TryReadAsciiInt(data, ref pos, out maxVal) || maxVal is < 1 or > 65535)
                return Fail($"PNM_DECODE_FAILED: Invalid PNM MAXVAL {maxVal}.", out error);
        }

        if (magic is (byte)'4' or (byte)'5' or (byte)'6')
        {
            if (pos >= data.Length || !IsWs(data[pos]))
                return Fail("PNM_DECODE_FAILED: Missing whitespace separator before binary pixel payload.", out error);
            pos += (data[pos] == (byte)'\r' && pos + 1 < data.Length && data[pos + 1] == (byte)'\n') ? 2 : 1;
        }

        int depth = magic is (byte)'3' or (byte)'6' ? 3 : 1;
        bool is16 = maxVal > 255;
        PixelFormat recFmt = depth == 3
            ? (is16 ? PixelFormat.Rgb161616 : PixelFormat.Rgb888)
            : (is16 ? PixelFormat.Gray16 : PixelFormat.Gray8);
        header = new PnmHeader(magic, w, h, maxVal, depth, pos, recFmt, AlphaType.Opaque);
        error = null;
        return true;
    }

    private static bool TryParsePamHeader(ReadOnlySpan<byte> data, out PnmHeader header, [NotNullWhen(false)] out string? error)
    {
        header = default;
        int pos = 2, w = 0, h = 0, depth = 0, maxVal = 0;
        bool endHdr = false;

        while (pos < data.Length)
        {
            int nl = data[pos..].IndexOf((byte)'\n');
            if (nl < 0) break;
            ReadOnlySpan<byte> line = data.Slice(pos, nl).TrimEnd((byte)'\r').Trim(" \t"u8);
            pos += nl + 1;

            if (line.IsEmpty || line[0] == (byte)'#') continue;
            if (line.SequenceEqual("ENDHDR"u8)) { endHdr = true; break; }

            int sp = line.IndexOfAny((byte)' ', (byte)'\t');
            if (sp <= 0) return Fail("PNM_DECODE_FAILED: Malformed PAM header directive.", out error);

            ReadOnlySpan<byte> key = line[..sp], val = line[(sp + 1)..].Trim(" \t"u8);
            if (key.SequenceEqual("WIDTH"u8) && TryParsePosInt(val, out int pw)) w = pw;
            else if (key.SequenceEqual("HEIGHT"u8) && TryParsePosInt(val, out int ph)) h = ph;
            else if (key.SequenceEqual("DEPTH"u8) && TryParsePosInt(val, out int pd)) depth = pd;
            else if (key.SequenceEqual("MAXVAL"u8) && TryParsePosInt(val, out int pm)) maxVal = pm;
            else if (!key.SequenceEqual("TUPLTYPE"u8)) return Fail("PNM_DECODE_FAILED: Unknown or invalid PAM header field.", out error);
        }

        if (!endHdr || w <= 0 || h <= 0 || depth is < 1 or > 4 || maxVal is < 1 or > 65535 || (long)w * h > RgbaImage.MaxPixelCount)
            return Fail("PNM_DECODE_FAILED: Invalid or incomplete PAM header.", out error);

        bool is16 = maxVal > 255;
        PixelFormat recFmt = depth switch
        {
            1 => is16 ? PixelFormat.Gray16 : PixelFormat.Gray8,
            3 => is16 ? PixelFormat.Rgb161616 : PixelFormat.Rgb888,
            _ => is16 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888
        };
        header = new PnmHeader((byte)'7', w, h, maxVal, depth, pos, recFmt, depth is 2 or 4 ? AlphaType.Unpremultiplied : AlphaType.Opaque);
        error = null;
        return true;
    }

    public static bool TryDecode(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        if (!TryParseHeader(encodedBytes, out PnmHeader h, out error)) return false;
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(h.Width * h.Height * 4));
        if (!TryDecodePixmapInto(encodedBytes, rgba, out _, out error, PixelFormat.Rgba8888, h.Width * 4)) return false;
        bool hasAlpha = h.AlphaType != AlphaType.Opaque && RgbaImage.HasAnyNonOpaqueAlpha(rgba, h.Width, h.Height);
        image = new RgbaImage(h.Width, h.Height, rgba, hasAlpha);
        return true;
    }

    public static bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destinationRgba, out int width, out int height,
        out bool hasNonOpaqueAlpha, [NotNullWhen(false)] out string? error)
    {
        width = height = 0;
        hasNonOpaqueAlpha = false;
        if (!TryDecodePixmapInto(encodedBytes, destinationRgba, out PixmapInfo info, out error, PixelFormat.Rgba8888, 0))
            return false;
        width = info.Width;
        height = info.Height;
        hasNonOpaqueAlpha = info.AlphaType != AlphaType.Opaque && RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba, width, height);
        return true;
    }

    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out Pixmap? pixmap, out string? error, PixelFormat? targetFormat = null)
    {
        pixmap = null;
        if (!TryParseHeader(encodedBytes, out PnmHeader h, out error)) return false;
        PixelFormat outFmt = targetFormat ?? h.RecommendedFormat;
        var outInfo = new PixmapInfo(h.Width, h.Height, outFmt, h.AlphaType, ColorSpace.Srgb);
        byte[] buf = GC.AllocateUninitializedArray<byte>(checked(h.Height * outInfo.MinimumRowBytes));
        if (!TryDecodePixmapInto(encodedBytes, buf, out PixmapInfo decodedInfo, out error, outFmt, outInfo.MinimumRowBytes))
            return false;
        pixmap = new Pixmap(decodedInfo, buf, outInfo.MinimumRowBytes);
        return true;
    }

    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, out PixmapInfo info,
        [NotNullWhen(false)] out string? error, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        info = default;
        if (!TryParseHeader(encodedBytes, out PnmHeader h, out error)) return false;
        PixelFormat outFmt = targetFormat ?? h.RecommendedFormat;
        info = new PixmapInfo(h.Width, h.Height, outFmt, h.AlphaType, ColorSpace.Srgb);
        if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, isDecode: true, out int dStride, out error))
            return false;

        ReadOnlySpan<byte> payload = encodedBytes[h.DataOffset..];
        int bpp = info.BytesPerPixel;
        return h.MagicDigit switch
        {
            (byte)'1' => DecodeP1Ascii(payload, h.Width, h.Height, destination, dStride, outFmt, bpp, out error),
            (byte)'2' => DecodeAsciiSamples(payload, h.Width, h.Height, 1, h.MaxVal, destination, dStride, outFmt, bpp, out error),
            (byte)'3' => DecodeAsciiSamples(payload, h.Width, h.Height, 3, h.MaxVal, destination, dStride, outFmt, bpp, out error),
            (byte)'4' => DecodeP4Binary(payload, h.Width, h.Height, destination, dStride, outFmt, bpp, out error),
            (byte)'5' => DecodeBinarySamples(payload, h.Width, h.Height, 1, h.MaxVal, destination, dStride, outFmt, bpp, out error),
            (byte)'6' => DecodeBinarySamples(payload, h.Width, h.Height, 3, h.MaxVal, destination, dStride, outFmt, bpp, out error),
            (byte)'7' => DecodeBinarySamples(payload, h.Width, h.Height, h.Depth, h.MaxVal, destination, dStride, outFmt, bpp, out error),
            _ => Fail("PNM_DECODE_FAILED: Unsupported PNM subtype.", out error)
        };
    }

    public static byte[] Encode(RgbaImage image, bool usePamForAlpha = true)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        return Encode(image.Pixels, in info, image.Width * 4, usePamForAlpha);
    }

    public static byte[] Encode(Pixmap pixmap, bool usePamForAlpha = true)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return Encode(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, usePamForAlpha);
    }

    public static byte[] Encode(ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes = 0, bool usePamForAlpha = true)
    {
        int sampleBytes = sourceInfo.Format is PixelFormat.Gray8 or PixelFormat.Rgb888 or PixelFormat.Bgr888 or
            PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgb565 or PixelFormat.Alpha8 ? 1 : 2;
        int maxBytes = (int)Math.Min(checked(((long)sourceInfo.Width * sourceInfo.Height * (usePamForAlpha ? 4 : 3) * sampleBytes) + 128L), Array.MaxLength);
        byte[] buf = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            if (!TryEncodePixmapInto(sourcePixels, in sourceInfo, buf, out int written, out string? error, sourceRowBytes, usePamForAlpha))
                throw new InvalidOperationException(error);
            return buf.AsSpan(0, written).ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, Span<byte> destination, out int bytesWritten,
        [NotNullWhen(false)] out string? error, int sourceRowBytes = 0, bool usePamForAlpha = true)
    {
        bytesWritten = 0;
        if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, isDecode: false, out int sStride, out error))
            return false;
        if ((long)sourceInfo.Width * sourceInfo.Height > RgbaImage.MaxPixelCount)
            return Fail("PNM_ENCODE_FAILED: Image exceeds maximum pixel count.", out error);

        int w = sourceInfo.Width, h = sourceInfo.Height;
        bool is16 = sourceInfo.Format is PixelFormat.Gray16 or PixelFormat.Rgb161616 or PixelFormat.Bgr161616 or
            PixelFormat.Rgba16161616 or PixelFormat.Rgba1010102 or PixelFormat.RgbaF16 or PixelFormat.RgbaF32 or
            PixelFormat.GrayF32 or PixelFormat.RgbF32;
        bool isGray = sourceInfo.Format is PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.GrayF32;
        bool hasAlpha = usePamForAlpha && sourceInfo.AlphaType != AlphaType.Opaque &&
            sourceInfo.Format is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Alpha8 or
            PixelFormat.Rgba16161616 or PixelFormat.Rgba1010102 or PixelFormat.RgbaF16 or PixelFormat.RgbaF32;

        int depth = hasAlpha ? 4 : (isGray ? 1 : 3);
        int maxVal = is16 ? 65535 : 255;
        if (!TryWriteHeader(destination, w, h, depth, maxVal, out bytesWritten))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for PNM header.", out error);

        long payloadBytes = (long)w * h * depth * (is16 ? 2 : 1);
        if (payloadBytes > destination.Length - bytesWritten)
        {
            int hdrLen = bytesWritten;
            bytesWritten = 0;
            return Fail($"ENCODE_BUFFER_TOO_SMALL: Required {hdrLen + payloadBytes} bytes, got {destination.Length}.", out error);
        }

        WriteEncodedSamples(sourcePixels, sourceInfo.Format, w, h, sStride, sourceInfo.BytesPerPixel, depth, is16, destination.Slice(bytesWritten, (int)payloadBytes));
        bytesWritten += (int)payloadBytes;
        error = null;
        return true;
    }

    private static void WriteEncodedSamples(
        ReadOnlySpan<byte> src, PixelFormat fmt, int w, int h, int sStride, int srcBpp, int depth, bool is16, Span<byte> dst)
    {
        int dPos = 0;
        for (int y = 0; y < h; y++)
        {
            int rowOff = y * sStride;
            if (!is16 && depth == 1 && fmt == PixelFormat.Gray8) { src.Slice(rowOff, w).CopyTo(dst.Slice(dPos, w)); dPos += w; continue; }
            if (!is16 && depth == 3 && fmt == PixelFormat.Rgb888) { int rl = w * 3; src.Slice(rowOff, rl).CopyTo(dst.Slice(dPos, rl)); dPos += rl; continue; }
            if (!is16 && depth == 4 && fmt == PixelFormat.Rgba8888) { int rl = w * 4; src.Slice(rowOff, rl).CopyTo(dst.Slice(dPos, rl)); dPos += rl; continue; }
            if (!is16 && depth == 3 && fmt == PixelFormat.Bgr888)
            {
                int rl = w * 3;
                PixelConverter.SwapRgb24RbPixels(ref MemoryMarshal.GetReference(src.Slice(rowOff, rl)), ref MemoryMarshal.GetReference(dst.Slice(dPos, rl)), w);
                dPos += rl;
                continue;
            }
            if (is16 && depth == 1 && fmt == PixelFormat.Gray16)
            {
                for (int x = 0; x < w; x++) { int si = rowOff + (x * 2); dst[dPos++] = src[si + 1]; dst[dPos++] = src[si]; }
                continue;
            }
            if (is16 && depth == 3 && fmt == PixelFormat.Rgb161616)
            {
                for (int x = 0; x < w; x++)
                {
                    int si = rowOff + (x * 6);
                    dst[dPos++] = src[si + 1]; dst[dPos++] = src[si];
                    dst[dPos++] = src[si + 3]; dst[dPos++] = src[si + 2];
                    dst[dPos++] = src[si + 5]; dst[dPos++] = src[si + 4];
                }
                continue;
            }

            for (int x = 0; x < w; x++)
            {
                ColorF c = PixelConverter.ReadPixel(src[(rowOff + (x * srcBpp))..], fmt);
                if (is16)
                {
                    if (depth == 1) { BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(dPos, 2), ToU16((0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B))); dPos += 2; }
                    else
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(dPos, 2), ToU16(c.R));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(dPos + 2, 2), ToU16(c.G));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(dPos + 4, 2), ToU16(c.B));
                        dPos += 6;
                        if (depth == 4) { BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(dPos, 2), ToU16(c.A)); dPos += 2; }
                    }
                }
                else if (depth == 1) dst[dPos++] = ToU8((0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B));
                else
                {
                    dst[dPos++] = ToU8(c.R); dst[dPos++] = ToU8(c.G); dst[dPos++] = ToU8(c.B);
                    if (depth == 4) dst[dPos++] = ToU8(c.A);
                }
            }
        }
    }

    private static bool DecodeP1Ascii(
        ReadOnlySpan<byte> payload, int w, int h, Span<byte> dst, int dStride, PixelFormat fmt, int bpp,
        [NotNullWhen(false)] out string? error)
    {
        int pos = 0;
        for (int y = 0; y < h; y++)
        {
            int dRow = y * dStride;
            for (int x = 0; x < w; x++)
            {
                SkipWsAndComments(payload, ref pos);
                if (pos >= payload.Length) return Fail("PNM_DECODE_FAILED: Truncated P1 ASCII bitmap data.", out error);
                byte ch = payload[pos++];
                if (ch is not ((byte)'0' or (byte)'1')) return Fail("PNM_DECODE_FAILED: Invalid character in P1 ASCII bitmap.", out error);
                WriteGray8(dst.Slice(dRow + (x * bpp), bpp), fmt, ch == (byte)'0' ? (byte)255 : (byte)0);
            }
        }
        error = null;
        return true;
    }

    private static bool DecodeP4Binary(
        ReadOnlySpan<byte> payload, int w, int h, Span<byte> dst, int dStride, PixelFormat fmt, int bpp,
        [NotNullWhen(false)] out string? error)
    {
        int rowBytes = (w + 7) >> 3;
        if (payload.Length < (long)rowBytes * h) return Fail("PNM_DECODE_FAILED: Truncated P4 binary bitmap payload.", out error);
        for (int y = 0; y < h; y++)
        {
            int sRow = y * rowBytes, dRow = y * dStride;
            for (int x = 0; x < w; x++)
                WriteGray8(dst.Slice(dRow + (x * bpp), bpp), fmt, ((payload[sRow + (x >> 3)] >> (7 - (x & 7))) & 1) == 0 ? (byte)255 : (byte)0);
        }
        error = null;
        return true;
    }

    private static bool DecodeAsciiSamples(
        ReadOnlySpan<byte> payload, int w, int h, int depth, int maxVal, Span<byte> dst, int dStride, PixelFormat fmt, int bpp,
        [NotNullWhen(false)] out string? error)
    {
        int pos = 0;
        float invMax = 1f / maxVal;
        for (int y = 0; y < h; y++)
        {
            int dRow = y * dStride;
            for (int x = 0; x < w; x++)
            {
                if (!TryReadAsciiInt(payload, ref pos, out int s0) || (uint)s0 > (uint)maxVal)
                    return Fail("PNM_DECODE_FAILED: Invalid or truncated ASCII PNM sample.", out error);
                if (depth == 1)
                    WriteDecodedColor(dst.Slice(dRow + (x * bpp), bpp), fmt, s0 * invMax, s0 * invMax, s0 * invMax, 1f, s0, s0, s0, maxVal, maxVal);
                else
                {
                    if (!TryReadAsciiInt(payload, ref pos, out int s1) || (uint)s1 > (uint)maxVal ||
                        !TryReadAsciiInt(payload, ref pos, out int s2) || (uint)s2 > (uint)maxVal)
                        return Fail("PNM_DECODE_FAILED: Invalid or truncated ASCII PPM sample.", out error);
                    WriteDecodedColor(dst.Slice(dRow + (x * bpp), bpp), fmt, s0 * invMax, s1 * invMax, s2 * invMax, 1f, s0, s1, s2, maxVal, maxVal);
                }
            }
        }
        error = null;
        return true;
    }

    private static bool DecodeBinarySamples(
        ReadOnlySpan<byte> payload, int w, int h, int depth, int maxVal, Span<byte> dst, int dStride, PixelFormat fmt, int bpp,
        [NotNullWhen(false)] out string? error)
    {
        bool is16 = maxVal > 255;
        int srcRowBytes = checked(w * depth * (is16 ? 2 : 1));
        long need = (long)srcRowBytes * h;
        if (payload.Length < need) return Fail($"PNM_DECODE_FAILED: Truncated binary payload (need {need}, got {payload.Length}).", out error);

        if (!is16 && maxVal == 255)
        {
            if ((depth == 1 && fmt == PixelFormat.Gray8) || (depth == 3 && fmt == PixelFormat.Rgb888) || (depth == 4 && fmt == PixelFormat.Rgba8888))
            {
                CopyRows(payload, srcRowBytes, dst, dStride, srcRowBytes, h);
                error = null;
                return true;
            }
            if (depth == 3 && fmt == PixelFormat.Bgr888)
            {
                for (int y = 0; y < h; y++)
                    PixelConverter.SwapRgb24RbPixels(ref MemoryMarshal.GetReference(payload.Slice(y * srcRowBytes, srcRowBytes)), ref MemoryMarshal.GetReference(dst.Slice(y * dStride, srcRowBytes)), w);
                error = null;
                return true;
            }
        }

        float invMax = 1f / maxVal;
        int sPos = 0;
        for (int y = 0; y < h; y++)
        {
            int dRow = y * dStride;
            for (int x = 0; x < w; x++)
            {
                int s0, s1, s2, s3 = maxVal;
                if (is16)
                {
                    s0 = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sPos, 2)); sPos += 2;
                    if (depth == 1) { s1 = s2 = s0; }
                    else if (depth == 2) { s1 = s2 = s0; s3 = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sPos, 2)); sPos += 2; }
                    else { s1 = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sPos, 2)); sPos += 2; s2 = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sPos, 2)); sPos += 2; if (depth == 4) { s3 = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sPos, 2)); sPos += 2; } }
                }
                else
                {
                    s0 = payload[sPos++];
                    if (depth == 1) { s1 = s2 = s0; }
                    else if (depth == 2) { s1 = s2 = s0; s3 = payload[sPos++]; }
                    else { s1 = payload[sPos++]; s2 = payload[sPos++]; if (depth == 4) s3 = payload[sPos++]; }
                }
                WriteDecodedColor(dst.Slice(dRow + (x * bpp), bpp), fmt, s0 * invMax, s1 * invMax, s2 * invMax, s3 * invMax, s0, s1, s2, s3, maxVal);
            }
        }
        error = null;
        return true;
    }

    private static void CopyRows(ReadOnlySpan<byte> src, int sStride, Span<byte> dst, int dStride, int rowBytes, int h)
    {
        if (sStride == rowBytes && dStride == rowBytes) { src[..(rowBytes * h)].CopyTo(dst); return; }
        for (int y = 0; y < h; y++) src.Slice(y * sStride, rowBytes).CopyTo(dst.Slice(y * dStride, rowBytes));
    }

    private static void WriteGray8(Span<byte> px, PixelFormat fmt, byte v)
    {
        switch (fmt)
        {
            case PixelFormat.Gray8: px[0] = v; break;
            case PixelFormat.Rgb888:
            case PixelFormat.Bgr888: px[0] = px[1] = px[2] = v; break;
            case PixelFormat.Rgba8888:
            case PixelFormat.Bgra8888:
            case PixelFormat.Rgb888x: px[0] = px[1] = px[2] = v; px[3] = 255; break;
            default: float f = v / 255f; PixelConverter.WritePixel(px, fmt, new ColorF(f, f, f, 1f)); break;
        }
    }

    private static void WriteDecodedColor(
        Span<byte> px, PixelFormat fmt, float r, float g, float b, float a, int s0, int s1, int s2, int s3, int maxVal)
    {
        if (maxVal == 255)
        {
            switch (fmt)
            {
                case PixelFormat.Gray8: px[0] = (byte)(((13933 * s0) + (46871 * s1) + (4732 * s2) + 32768) >> 16); return;
                case PixelFormat.Rgb888: px[0] = (byte)s0; px[1] = (byte)s1; px[2] = (byte)s2; return;
                case PixelFormat.Bgr888: px[0] = (byte)s2; px[1] = (byte)s1; px[2] = (byte)s0; return;
                case PixelFormat.Rgba8888: px[0] = (byte)s0; px[1] = (byte)s1; px[2] = (byte)s2; px[3] = (byte)s3; return;
                case PixelFormat.Bgra8888: px[0] = (byte)s2; px[1] = (byte)s1; px[2] = (byte)s0; px[3] = (byte)s3; return;
                case PixelFormat.Rgb888x: px[0] = (byte)s0; px[1] = (byte)s1; px[2] = (byte)s2; px[3] = 255; return;
            }
        }
        else if (maxVal == 65535)
        {
            switch (fmt)
            {
                case PixelFormat.Gray16: BinaryPrimitives.WriteUInt16LittleEndian(px, (ushort)s0); return;
                case PixelFormat.Rgb161616:
                    BinaryPrimitives.WriteUInt16LittleEndian(px, (ushort)s0); BinaryPrimitives.WriteUInt16LittleEndian(px[2..], (ushort)s1); BinaryPrimitives.WriteUInt16LittleEndian(px[4..], (ushort)s2); return;
                case PixelFormat.Bgr161616:
                    BinaryPrimitives.WriteUInt16LittleEndian(px, (ushort)s2); BinaryPrimitives.WriteUInt16LittleEndian(px[2..], (ushort)s1); BinaryPrimitives.WriteUInt16LittleEndian(px[4..], (ushort)s0); return;
                case PixelFormat.Rgba16161616:
                    BinaryPrimitives.WriteUInt16LittleEndian(px, (ushort)s0); BinaryPrimitives.WriteUInt16LittleEndian(px[2..], (ushort)s1); BinaryPrimitives.WriteUInt16LittleEndian(px[4..], (ushort)s2); BinaryPrimitives.WriteUInt16LittleEndian(px[6..], (ushort)s3); return;
            }
        }
        PixelConverter.WritePixel(px, fmt, new ColorF(r, g, b, a));
    }

    private static void SkipWsAndComments(ReadOnlySpan<byte> data, ref int pos)
    {
        while (pos < data.Length)
        {
            if (IsWs(data[pos])) { pos++; continue; }
            if (data[pos] == (byte)'#') { pos++; while (pos < data.Length && data[pos] is not ((byte)'\n' or (byte)'\r')) pos++; continue; }
            break;
        }
    }

    private static bool TryReadAsciiInt(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        SkipWsAndComments(data, ref pos);
        value = 0;
        int start = pos;
        long acc = 0;
        while (pos < data.Length && data[pos] is >= (byte)'0' and <= (byte)'9')
        {
            acc = (acc * 10) + (data[pos++] - '0');
            if (acc > int.MaxValue) return false;
        }
        if (pos == start) return false;
        value = (int)acc;
        return true;
    }

    private static bool TryParsePosInt(ReadOnlySpan<byte> span, out int value)
    {
        value = 0;
        if (span.IsEmpty) return false;
        long acc = 0;
        foreach (byte b in span)
        {
            if (b is < (byte)'0' or > (byte)'9') return false;
            acc = (acc * 10) + (b - '0');
            if (acc > int.MaxValue) return false;
        }
        if (acc <= 0) return false;
        value = (int)acc;
        return true;
    }

    private static bool TryWriteHeader(Span<byte> dst, int w, int h, int depth, int maxVal, out int written)
    {
        written = 0;
        if (depth is 1 or 3)
        {
            ReadOnlySpan<byte> magic = depth == 1 ? "P5\n"u8 : "P6\n"u8;
            if (!TryAppend(dst, ref written, magic) ||
                !TryAppendInt(dst, ref written, w) || !TryAppendByte(dst, ref written, (byte)' ') ||
                !TryAppendInt(dst, ref written, h) || !TryAppendByte(dst, ref written, (byte)'\n') ||
                !TryAppendInt(dst, ref written, maxVal) || !TryAppendByte(dst, ref written, (byte)'\n'))
            { written = 0; return false; }
            return true;
        }
        if (!TryAppend(dst, ref written, "P7\nWIDTH "u8) || !TryAppendInt(dst, ref written, w) ||
            !TryAppend(dst, ref written, "\nHEIGHT "u8) || !TryAppendInt(dst, ref written, h) ||
            !TryAppend(dst, ref written, "\nDEPTH 4\nMAXVAL "u8) || !TryAppendInt(dst, ref written, maxVal) ||
            !TryAppend(dst, ref written, "\nTUPLTYPE RGB_ALPHA\nENDHDR\n"u8))
        { written = 0; return false; }
        return true;
    }

    private static bool TryAppend(Span<byte> dst, ref int pos, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > dst.Length - pos) return false;
        bytes.CopyTo(dst[pos..]);
        pos += bytes.Length;
        return true;
    }

    private static bool TryAppendByte(Span<byte> dst, ref int pos, byte b)
    {
        if (pos >= dst.Length) return false;
        dst[pos++] = b;
        return true;
    }

    private static bool TryAppendInt(Span<byte> dst, ref int pos, int value)
    {
        if (!Utf8Formatter.TryFormat(value, dst[pos..], out int n)) return false;
        pos += n;
        return true;
    }

    private static bool IsWs(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0x0B or 0x0C;
    private static byte ToU8(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
    private static ushort ToU16(float v) => (ushort)Math.Clamp(MathF.Round(v * 65535f), 0f, 65535f);
    private static bool Fail(string message, [NotNullWhen(false)] out string? error) { error = message; return false; }
}
