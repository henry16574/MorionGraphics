using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    /// <summary>
    /// 將 PNG 位元流解碼為高位深 <see cref="Pixmap"/>（16-bit PNG 完整保留 16 位元精度至 <see cref="PixelFormat.Gray16"/> 或 <see cref="PixelFormat.Rgba16161616"/>，
    /// 並尊重 <c>iCCP</c>/<c>sRGB</c> 色彩空間與 <paramref name="targetFormat"/> 目標像素格式）。
    /// </summary>
    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> pngBytes,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error,
        PixelFormat? targetFormat = null)
    {
        pixmap = null;
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(Signature))
        {
            error = "PNG_DECODE_FAILED: Invalid PNG file signature.";
            return false;
        }

        int pos = 8, width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool seenIhdr = false;
        byte[]? transparency = null;
        ColorSpace detectedCs = ColorSpace.Srgb;
        using var idat = new MemoryStream();

        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if ((ulong)len > (ulong)(pngBytes.Length - dataStart) || (ulong)(pngBytes.Length - dataStart) - len < 4UL)
            {
                error = "PNG_DECODE_FAILED: Truncated PNG chunk.";
                return false;
            }

            ReadOnlySpan<byte> chunk = pngBytes.Slice(dataStart, (int)len);
            if (type.SequenceEqual("IHDR"u8) && chunk.Length >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8];
                colorType = chunk[9];
                interlace = chunk[12];
                seenIhdr = true;
            }
            else if (type.SequenceEqual("tRNS"u8)) transparency = chunk.ToArray();
            else if (type.SequenceEqual("sRGB"u8)) detectedCs = ColorSpace.Srgb;
            else if (type.SequenceEqual("iCCP"u8))
            {
                if (TryExtractIccpProfile(chunk, out byte[]? icc) &&
                    ColorSpace.TryFromIccProfile(icc, out ColorSpace? parsedCs) &&
                    parsedCs is not null)
                {
                    detectedCs = parsedCs;
                }
            }
            else if (type.SequenceEqual("IDAT"u8)) idat.Write(chunk);
            else if (type.SequenceEqual("IEND"u8)) break;

            pos = dataStart + (int)len + 4;
        }

        if (!seenIhdr || width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount || (interlace is not (0 or 1)))
        {
            error = "PNG_DECODE_FAILED: Unsupported PNG header.";
            return false;
        }

        if (bitDepth != 16 || colorType is not (0 or 2 or 4 or 6))
        {
            if (!TryDecode(pngBytes, out RgbaImage? img, out error))
                return false;

            Pixmap basePm = Pixmap.FromRgbaImage(img, detectedCs);
            pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
                ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
                : basePm;
            return true;
        }

        idat.Position = 0;
        if (!TryDecodeZlib16Bit(idat, width, height, colorType, interlace, transparency, detectedCs, out Pixmap? nativePm, out error))
            return false;

        pixmap = targetFormat.HasValue && targetFormat.Value != nativePm.Info.Format
            ? nativePm.ConvertTo(nativePm.Info with { Format = targetFormat.Value })
            : nativePm;
        error = null;
        return true;
    }

    private static bool TryDecodeZlib16Bit(
        Stream zlibStream,
        int width,
        int height,
        byte colorType,
        byte interlace,
        byte[]? transparency,
        ColorSpace colorSpace,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        pixmap = null;
        int channels = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0)
        {
            error = "PNG_DECODE_FAILED: Unsupported 16-bit PNG color type.";
            return false;
        }
        long maxRaw = (((long)width * channels * 2) + 1L) * height * 2L + 4096L;
        int rawCap = (int)Math.Min(maxRaw, 256L * 1024 * 1024);
        byte[] raw;
        try
        {
            using var z = new ZLibStream(zlibStream, CompressionMode.Decompress, leaveOpen: true);
            using var ms = new MemoryStream();
            byte[] buf = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                int n;
                while ((n = z.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > rawCap)
                    {
                        error = "PNG_DECODE_FAILED: Decompressed 16-bit scanline data exceeds expected bound.";
                        return false;
                    }
                    ms.Write(buf, 0, n);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
            raw = ms.ToArray();
        }
        catch (Exception ex)
        {
            error = $"PNG_DECODE_FAILED: {ex.Message}";
            return false;
        }

        bool isGrayOnly = colorType == 0 && transparency is null;
        PixelFormat nativeFmt = isGrayOnly ? PixelFormat.Gray16 : PixelFormat.Rgba16161616;
        int bpp = channels * 2;
        bool hasAlpha = colorType is 4 or 6 || transparency is not null;

        ushort trnsG = 0, trnsR = 0, trnsB = 0;
        bool hasTrnsGray = colorType == 0 && transparency is { Length: >= 2 };
        bool hasTrnsRgb = colorType == 2 && transparency is { Length: >= 6 };
        if (hasTrnsGray) trnsG = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(0, 2));
        if (hasTrnsRgb)
        {
            trnsR = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(0, 2));
            trnsG = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2, 2));
            trnsB = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4, 2));
        }

        int dstBpp = isGrayOnly ? 2 : 8;
        int dstStride = checked(width * dstBpp);
        byte[] dstBytes = new byte[checked(height * dstStride)];
        bool anyNonOpaqueAlpha = false;
        int rawPos = 0;
        int passCount = interlace == 1 ? 7 : 1;

        for (int pass = 0; pass < passCount; pass++)
        {
            int pw = interlace == 1 ? ((width - Adam7StartX[pass] + Adam7StepX[pass] - 1) / Adam7StepX[pass]) : width;
            int ph = interlace == 1 ? ((height - Adam7StartY[pass] + Adam7StepY[pass] - 1) / Adam7StepY[pass]) : height;
            if (pw <= 0 || ph <= 0) continue;

            int rowStride = pw * bpp;
            if ((long)rawPos + ((long)ph * (rowStride + 1L)) > raw.Length)
            {
                error = "PNG_DECODE_FAILED: Truncated 16-bit PNG scanlines.";
                return false;
            }

            byte[] prevRow = new byte[rowStride];
            byte[] curRow = new byte[rowStride];

            for (int py = 0; py < ph; py++)
            {
                byte filter = raw[rawPos++];
                UnfilterRowGeneral(filter, bpp, raw.AsSpan(rawPos, rowStride), curRow, prevRow, py > 0);
                rawPos += rowStride;

                int dy = interlace == 1 ? (Adam7StartY[pass] + (py * Adam7StepY[pass])) : py;
                int xStart = interlace == 1 ? Adam7StartX[pass] : 0;
                int xStep = interlace == 1 ? Adam7StepX[pass] : 1;
                int dstRowOff = dy * dstStride;

                for (int px = 0; px < pw; px++)
                {
                    int dx = xStart + (px * xStep);
                    int srcOff = px * bpp;
                    int dstOff = dstRowOff + (dx * dstBpp);

                    if (isGrayOnly)
                    {
                        ushort g = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff, 2));
                        BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(dstOff, 2), g);
                    }
                    else
                    {
                        ushort r, g, b, a = 65535;
                        switch (colorType)
                        {
                            case 0:
                                g = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff, 2));
                                r = b = g;
                                if (hasTrnsGray && g == trnsG) a = 0;
                                break;
                            case 2:
                                r = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff, 2));
                                g = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 2, 2));
                                b = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 4, 2));
                                if (hasTrnsRgb && r == trnsR && g == trnsG && b == trnsB) a = 0;
                                break;
                            case 4:
                                g = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff, 2));
                                a = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 2, 2));
                                r = b = g;
                                break;
                            default:
                                r = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff, 2));
                                g = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 2, 2));
                                b = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 4, 2));
                                a = BinaryPrimitives.ReadUInt16BigEndian(curRow.AsSpan(srcOff + 6, 2));
                                break;
                        }

                        if (a < 65535) anyNonOpaqueAlpha = true;
                        BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(dstOff, 2), r);
                        BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(dstOff + 2, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(dstOff + 4, 2), b);
                        BinaryPrimitives.WriteUInt16LittleEndian(dstBytes.AsSpan(dstOff + 6, 2), a);
                    }
                }

                (prevRow, curRow) = (curRow, prevRow);
            }
        }

        AlphaType alphaType = isGrayOnly || !(hasAlpha && anyNonOpaqueAlpha)
            ? AlphaType.Opaque
            : AlphaType.Unpremultiplied;
        pixmap = new Pixmap(new PixmapInfo(width, height, nativeFmt, alphaType, colorSpace), dstBytes, dstStride);
        error = null;
        return true;
    }
}
