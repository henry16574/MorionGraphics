using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>純託管 Radiance HDR（<c>.hdr</c> / RGBE）零依賴編解碼器，支援未壓縮與新版自適應 RLE 掃描線，保留完整線性浮點動態範圍。</summary>
public static class RadianceHdrCodec
{
    private static ReadOnlySpan<byte> RadianceMagic => "#?RADIANCE"u8;
    private static ReadOnlySpan<byte> RgbeMagic => "#?RGBE"u8;

    internal readonly record struct HdrHeader(int Width, int Height, int PixelOffset, bool YMajor, bool FlipY, bool FlipX);

    public static bool IsHdr(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(RadianceMagic)) return data.Length == RadianceMagic.Length || IsSep(data[RadianceMagic.Length]);
        if (data.StartsWith(RgbeMagic)) return data.Length == RgbeMagic.Length || IsSep(data[RgbeMagic.Length]);
        return false;
    }

    public static bool TryReadHeaderInfo(ReadOnlySpan<byte> data, out int width, out int height)
    {
        if (!TryParseHeader(data, out HdrHeader h, out _)) { width = height = 0; return false; }
        width = h.Width;
        height = h.Height;
        return true;
    }

    internal static bool TryParseHeader(ReadOnlySpan<byte> data, out HdrHeader header, [NotNullWhen(false)] out string? error)
    {
        header = default;
        if (!IsHdr(data)) return Fail("HDR_DECODE_FAILED: Invalid Radiance HDR signature.", out error);

        int pos = data.StartsWith(RadianceMagic) ? RadianceMagic.Length : RgbeMagic.Length;
        int firstNl = data[pos..].IndexOf((byte)'\n');
        if (firstNl < 0) return Fail("HDR_DECODE_FAILED: Truncated HDR magic line.", out error);
        pos += firstNl + 1;

        bool seenBlank = false;
        while (pos < data.Length)
        {
            int nl = data[pos..].IndexOf((byte)'\n');
            if (nl < 0) break;
            ReadOnlySpan<byte> line = data.Slice(pos, nl).TrimEnd((byte)'\r');
            pos += nl + 1;
            if (line.IsEmpty) { seenBlank = true; break; }
            if (line.StartsWith("FORMAT="u8) && !line[7..].Trim(" \t"u8).SequenceEqual("32-bit_rle_rgbe"u8))
                return Fail("HDR_DECODE_FAILED: Unsupported Radiance HDR format (only 32-bit_rle_rgbe is supported).", out error);
        }
        if (!seenBlank || pos >= data.Length) return Fail("HDR_DECODE_FAILED: Missing blank line separating HDR header and resolution.", out error);

        int resNl = data[pos..].IndexOf((byte)'\n');
        if (resNl < 0) return Fail("HDR_DECODE_FAILED: Truncated HDR resolution line.", out error);
        ReadOnlySpan<byte> resLine = data.Slice(pos, resNl).TrimEnd((byte)'\r').Trim(" \t"u8);
        pos += resNl + 1;

        if (!TryParseResolutionLine(resLine, out int w, out int h, out bool yMajor, out bool flipY, out bool flipX))
            return Fail("HDR_DECODE_FAILED: Invalid Radiance HDR resolution line.", out error);
        if (w <= 0 || h <= 0 || (long)w * h > RgbaImage.MaxPixelCount)
            return Fail($"HDR_DECODE_FAILED: Invalid HDR dimensions {w}x{h}.", out error);

        header = new HdrHeader(w, h, pos, yMajor, flipY, flipX);
        error = null;
        return true;
    }

    public static bool TryDecode(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        if (!TryParseHeader(encodedBytes, out HdrHeader h, out error)) return false;
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(h.Width * h.Height * 4));
        if (!TryDecodePixmapInto(encodedBytes, rgba, out _, out error, PixelFormat.Rgba8888, h.Width * 4)) return false;
        image = new RgbaImage(h.Width, h.Height, rgba, hasNonOpaqueAlpha: false);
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
        return true;
    }

    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out Pixmap? pixmap, out string? error, PixelFormat? targetFormat = null)
    {
        pixmap = null;
        if (!TryParseHeader(encodedBytes, out HdrHeader h, out error)) return false;
        PixelFormat outFmt = targetFormat ?? PixelFormat.RgbF32;
        ColorSpace cs = IsLinearFloat(outFmt) ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
        var outInfo = new PixmapInfo(h.Width, h.Height, outFmt, AlphaType.Opaque, cs);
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
        if (!TryParseHeader(encodedBytes, out HdrHeader h, out error)) return false;

        PixelFormat outFmt = targetFormat ?? PixelFormat.RgbF32;
        bool preserveHdr = IsLinearFloat(outFmt);
        info = new PixmapInfo(h.Width, h.Height, outFmt, AlphaType.Opaque, preserveHdr ? ColorSpace.LinearSrgb : ColorSpace.Srgb);
        if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, isDecode: true, out int dStride, out error))
            return false;

        int outerCount = h.YMajor ? h.Height : h.Width;
        int innerCount = h.YMajor ? h.Width : h.Height;
        int scanBytes = checked(innerCount * 4);
        byte[] scanBuf = ArrayPool<byte>.Shared.Rent(scanBytes);
        try
        {
            int pos = h.PixelOffset, bpp = info.BytesPerPixel;
            Span<byte> row = scanBuf.AsSpan(0, scanBytes);
            for (int outer = 0; outer < outerCount; outer++)
            {
                if (!ReadScanlineRgbe(encodedBytes, ref pos, innerCount, row, out error)) return false;
                for (int inner = 0; inner < innerCount; inner++)
                {
                    int x = h.YMajor ? (h.FlipX ? h.Width - 1 - inner : inner) : (h.FlipX ? h.Width - 1 - outer : outer);
                    int y = h.YMajor ? (h.FlipY ? h.Height - 1 - outer : outer) : (h.FlipY ? h.Height - 1 - inner : inner);
                    int o = inner * 4;
                    RgbeToLinearFloat(row[o], row[o + 1], row[o + 2], row[o + 3], out float r, out float g, out float b);
                    WriteOutputPixel(destination.Slice((y * dStride) + (x * bpp), bpp), outFmt, r, g, b, preserveHdr);
                }
            }
            error = null;
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(scanBuf); }
    }

    public static byte[] Encode(RgbaImage image, bool useRle = true)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);
        return Encode(image.Pixels, in info, image.Width * 4, useRle);
    }

    public static byte[] Encode(Pixmap pixmap, bool useRle = true)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return Encode(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, useRle);
    }

    public static byte[] Encode(ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes = 0, bool useRle = true)
    {
        long maxLen = 128L + ((long)sourceInfo.Height * ((sourceInfo.Width * 4L) + (((sourceInfo.Width + 127) / 128) * 4L) + 4L));
        byte[] buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(maxLen, Array.MaxLength));
        try
        {
            if (!TryEncodePixmapInto(sourcePixels, in sourceInfo, buf, out int written, out string? error, sourceRowBytes, useRle))
                throw new InvalidOperationException(error);
            return buf.AsSpan(0, written).ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, Span<byte> destination, out int bytesWritten,
        [NotNullWhen(false)] out string? error, int sourceRowBytes = 0, bool useRle = true)
    {
        bytesWritten = 0;
        if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, isDecode: false, out int sStride, out error))
            return false;
        if ((long)sourceInfo.Width * sourceInfo.Height > RgbaImage.MaxPixelCount)
            return Fail("HDR_ENCODE_FAILED: Image exceeds maximum pixel count.", out error);

        int w = sourceInfo.Width, h = sourceInfo.Height;
        if (!TryWriteHdrHeader(destination, w, h, out int pos))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for HDR header.", out error);

        int srcBpp = sourceInfo.BytesPerPixel;
        bool isLinear = IsLinearFloat(sourceInfo.Format);
        bool rleEnabled = useRle && w >= 8 && w <= 0x7FFF;
        byte[] scanBuf = ArrayPool<byte>.Shared.Rent(checked(w * 4));
        try
        {
            Span<byte> rowRgbe = scanBuf.AsSpan(0, w * 4);
            for (int y = 0; y < h; y++)
            {
                int sRow = y * sStride;
                for (int x = 0; x < w; x++)
                {
                    ReadOnlySpan<byte> px = sourcePixels.Slice(sRow + (x * srcBpp), srcBpp);
                    float r, g, b;
                    if (sourceInfo.Format is PixelFormat.RgbF32 or PixelFormat.RgbaF32)
                    {
                        r = BinaryPrimitives.ReadSingleLittleEndian(px);
                        g = BinaryPrimitives.ReadSingleLittleEndian(px[4..]);
                        b = BinaryPrimitives.ReadSingleLittleEndian(px[8..]);
                    }
                    else
                    {
                        ColorF c = PixelConverter.ReadPixel(px, sourceInfo.Format);
                        r = isLinear ? c.R : ColorSpace.SrgbToLinear(c.R);
                        g = isLinear ? c.G : ColorSpace.SrgbToLinear(c.G);
                        b = isLinear ? c.B : ColorSpace.SrgbToLinear(c.B);
                    }
                    if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                        return Fail("HDR_ENCODE_FAILED: Non-finite float value encountered.", out error);
                    FloatToRgbe(MathF.Max(0f, r), MathF.Max(0f, g), MathF.Max(0f, b), rowRgbe.Slice(x * 4, 4));
                }

                if (rleEnabled)
                {
                    if (!WriteRleScanline(rowRgbe, w, destination, ref pos, out error)) return false;
                }
                else
                {
                    if (rowRgbe.Length > destination.Length - pos)
                        return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for HDR scanline.", out error);
                    rowRgbe.CopyTo(destination[pos..]);
                    pos += rowRgbe.Length;
                }
            }
            bytesWritten = pos;
            error = null;
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(scanBuf); }
    }

    private static bool ReadScanlineRgbe(
        ReadOnlySpan<byte> data, ref int pos, int width, Span<byte> scanline, [NotNullWhen(false)] out string? error)
    {
        if (width < 8 || width > 0x7FFF || pos + 4 > data.Length ||
            data[pos] != 2 || data[pos + 1] != 2 || (((data[pos + 2] << 8) | data[pos + 3]) != width))
        {
            int need = checked(width * 4);
            if (need > data.Length - pos) return Fail("HDR_DECODE_FAILED: Truncated uncompressed HDR scanline.", out error);
            data.Slice(pos, need).CopyTo(scanline);
            pos += need;
            error = null;
            return true;
        }

        pos += 4;
        for (int ch = 0; ch < 4; ch++)
        {
            int i = 0;
            while (i < width)
            {
                if (pos >= data.Length) return Fail("HDR_DECODE_FAILED: Truncated RLE HDR scanline.", out error);
                byte code = data[pos++];
                if (code == 0) return Fail("HDR_DECODE_FAILED: Invalid zero run count in RLE HDR scanline.", out error);
                if (code > 128)
                {
                    int runLen = code - 128;
                    if (runLen > width - i || pos >= data.Length) return Fail("HDR_DECODE_FAILED: Corrupted RLE run length in HDR scanline.", out error);
                    byte value = data[pos++];
                    for (int k = 0; k < runLen; k++) scanline[((i + k) * 4) + ch] = value;
                    i += runLen;
                }
                else
                {
                    int litLen = code;
                    if (litLen > width - i || litLen > data.Length - pos) return Fail("HDR_DECODE_FAILED: Corrupted RLE literal length in HDR scanline.", out error);
                    for (int k = 0; k < litLen; k++) scanline[((i + k) * 4) + ch] = data[pos++];
                    i += litLen;
                }
            }
        }
        error = null;
        return true;
    }

    private static bool WriteRleScanline(
        ReadOnlySpan<byte> rowRgbe, int width, Span<byte> dst, ref int pos, [NotNullWhen(false)] out string? error)
    {
        if (4 > dst.Length - pos) return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for HDR RLE header.", out error);
        dst[pos++] = 2; dst[pos++] = 2; dst[pos++] = (byte)(width >> 8); dst[pos++] = (byte)(width & 0xFF);

        for (int ch = 0; ch < 4; ch++)
        {
            int i = 0;
            while (i < width)
            {
                byte cur = rowRgbe[(i * 4) + ch];
                int runEnd = i + 1;
                while (runEnd < width && runEnd - i < 127 && rowRgbe[(runEnd * 4) + ch] == cur) runEnd++;
                int runLen = runEnd - i;
                if (runLen >= 4)
                {
                    if (2 > dst.Length - pos) return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for HDR RLE run.", out error);
                    dst[pos++] = (byte)(128 + runLen); dst[pos++] = cur;
                    i = runEnd;
                    continue;
                }
                int litStart = i;
                while (i < width && i - litStart < 128)
                {
                    byte b = rowRgbe[(i * 4) + ch];
                    int r = i + 1;
                    while (r < width && r - i < 4 && rowRgbe[(r * 4) + ch] == b) r++;
                    if (r - i >= 4 && i > litStart) break;
                    i++;
                }
                int litLen = i - litStart;
                if (litLen + 1 > dst.Length - pos) return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for HDR RLE literal.", out error);
                dst[pos++] = (byte)litLen;
                for (int k = 0; k < litLen; k++) dst[pos++] = rowRgbe[((litStart + k) * 4) + ch];
            }
        }
        error = null;
        return true;
    }

    private static void RgbeToLinearFloat(byte r, byte g, byte b, byte e, out float rf, out float gf, out float bf)
    {
        if (e == 0) { rf = gf = bf = 0f; return; }
        float f = MathF.ScaleB(1f, e - 136);
        rf = r * f; gf = g * f; bf = b * f;
    }

    private static void FloatToRgbe(float r, float g, float b, Span<byte> rgbe)
    {
        float v = MathF.Max(r, MathF.Max(g, b));
        if (v < 1e-32f) { rgbe[0] = rgbe[1] = rgbe[2] = rgbe[3] = 0; return; }
        int exp = MathF.ILogB(v) + 1, biased = exp + 128;
        if (biased <= 0) { rgbe[0] = rgbe[1] = rgbe[2] = rgbe[3] = 0; return; }
        if (biased > 255)
        {
            float maxUnit = MathF.ScaleB(1f, 255 - 136);
            rgbe[0] = (byte)Math.Clamp(r / maxUnit, 0f, 255f);
            rgbe[1] = (byte)Math.Clamp(g / maxUnit, 0f, 255f);
            rgbe[2] = (byte)Math.Clamp(b / maxUnit, 0f, 255f);
            rgbe[3] = 255;
            return;
        }
        float scale = (MathF.ScaleB(v, -exp) * 256f) / v;
        rgbe[0] = (byte)Math.Clamp(MathF.Floor((r * scale) + 0.5f), 0f, 255f);
        rgbe[1] = (byte)Math.Clamp(MathF.Floor((g * scale) + 0.5f), 0f, 255f);
        rgbe[2] = (byte)Math.Clamp(MathF.Floor((b * scale) + 0.5f), 0f, 255f);
        rgbe[3] = (byte)biased;
    }

    private static void WriteOutputPixel(Span<byte> px, PixelFormat fmt, float r, float g, float b, bool preserveHdr)
    {
        if (fmt == PixelFormat.RgbF32)
        {
            BinaryPrimitives.WriteSingleLittleEndian(px, r);
            BinaryPrimitives.WriteSingleLittleEndian(px[4..], g);
            BinaryPrimitives.WriteSingleLittleEndian(px[8..], b);
            return;
        }
        if (fmt == PixelFormat.RgbaF32)
        {
            BinaryPrimitives.WriteSingleLittleEndian(px, r);
            BinaryPrimitives.WriteSingleLittleEndian(px[4..], g);
            BinaryPrimitives.WriteSingleLittleEndian(px[8..], b);
            BinaryPrimitives.WriteSingleLittleEndian(px[12..], 1f);
            return;
        }
        if (preserveHdr) { PixelConverter.WritePixel(px, fmt, new ColorF(r, g, b, 1f)); return; }
        PixelConverter.WritePixel(px, fmt, new ColorF(
            ColorSpace.LinearToSrgb(ToneMapReinhard(r)),
            ColorSpace.LinearToSrgb(ToneMapReinhard(g)),
            ColorSpace.LinearToSrgb(ToneMapReinhard(b)), 1f));
    }

    private static bool TryParseResolutionLine(
        ReadOnlySpan<byte> line, out int w, out int h, out bool yMajor, out bool flipY, out bool flipX)
    {
        w = h = 0; yMajor = true; flipY = flipX = false;
        int pos = 0;
        if (!TryNextToken(line, ref pos, out var a0) || !TryNextToken(line, ref pos, out var v0) ||
            !TryNextToken(line, ref pos, out var a1) || !TryNextToken(line, ref pos, out var v1) ||
            !TryParsePosInt(v0, out int n0) || !TryParsePosInt(v1, out int n1) ||
            a0.Length != 2 || a1.Length != 2 ||
            a0[0] is not ((byte)'-' or (byte)'+') || a1[0] is not ((byte)'-' or (byte)'+'))
            return false;

        if (a0[1] == (byte)'Y' && a1[1] == (byte)'X') { yMajor = true; flipY = a0[0] == (byte)'+'; flipX = a1[0] == (byte)'-'; h = n0; w = n1; return true; }
        if (a0[1] == (byte)'X' && a1[1] == (byte)'Y') { yMajor = false; flipX = a0[0] == (byte)'-'; flipY = a1[0] == (byte)'+'; w = n0; h = n1; return true; }
        return false;
    }

    private static bool TryNextToken(ReadOnlySpan<byte> line, ref int pos, out ReadOnlySpan<byte> token)
    {
        while (pos < line.Length && line[pos] is (byte)' ' or (byte)'\t') pos++;
        int start = pos;
        while (pos < line.Length && line[pos] is not ((byte)' ' or (byte)'\t')) pos++;
        token = line[start..pos];
        return !token.IsEmpty;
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

    private static bool TryWriteHdrHeader(Span<byte> dst, int w, int h, out int pos)
    {
        pos = 0;
        ReadOnlySpan<byte> pfx = "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y "u8;
        ReadOnlySpan<byte> mid = " +X "u8;
        if (pfx.Length > dst.Length - pos) return false;
        pfx.CopyTo(dst[pos..]); pos += pfx.Length;
        if (!Utf8Formatter.TryFormat(h, dst[pos..], out int nh)) return false;
        pos += nh;
        if (mid.Length > dst.Length - pos) return false;
        mid.CopyTo(dst[pos..]); pos += mid.Length;
        if (!Utf8Formatter.TryFormat(w, dst[pos..], out int nw)) return false;
        pos += nw;
        if (pos >= dst.Length) return false;
        dst[pos++] = (byte)'\n';
        return true;
    }

    private static bool IsLinearFloat(PixelFormat fmt) => fmt is PixelFormat.RgbF32 or PixelFormat.RgbaF32 or PixelFormat.RgbaF16 or PixelFormat.GrayF32;
    private static float ToneMapReinhard(float v) => !float.IsFinite(v) ? (v > 0f ? 1f : 0f) : (v <= 0f ? 0f : v / (1f + v));
    private static bool IsSep(byte b) => b is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t';
    private static bool Fail(string message, [NotNullWhen(false)] out string? error) { error = message; return false; }
}
