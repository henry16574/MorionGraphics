using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 Windows ICO 編解碼器（支援 PNG-in-ICO 與 DIB/BMP+AND 遮罩解碼與多尺寸編碼）。</summary>
public static class IcoCodec
{
    public static bool IsIco(ReadOnlySpan<byte> data) =>
        data.Length >= 6 &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[0..2]) == 0 &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[2..4]) == 1 &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]) >= 1;

    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        if (!IsIco(data))
        {
            error = "ICO_DECODE_FAILED: Invalid ICO header.";
            return false;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (6 + (count * 16) > data.Length)
        {
            error = "ICO_DECODE_FAILED: Truncated ICONDIRENTRY table.";
            return false;
        }

        int bestIdx = -1, bestArea = -1;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + (i * 16);
            int w = data[e] == 0 ? 256 : data[e];
            int h = data[e + 1] == 0 ? 256 : data[e + 1];
            if (w * h > bestArea)
            {
                bestArea = w * h;
                bestIdx = i;
            }
        }

        if (bestIdx < 0) { error = "ICO_DECODE_FAILED: Empty icon directory."; return false; }

        int bestEntry = 6 + (bestIdx * 16);
        int ew = data[bestEntry] == 0 ? 256 : data[bestEntry];
        int eh = data[bestEntry + 1] == 0 ? 256 : data[bestEntry + 1];
        uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(bestEntry + 8, 4));
        uint imgOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(bestEntry + 12, 4));
        if ((long)imgOffset + bytesInRes > data.Length)
        {
            error = "ICO_DECODE_FAILED: Truncated icon image payload.";
            return false;
        }

        ReadOnlySpan<byte> payload = data.Slice((int)imgOffset, (int)bytesInRes);
        if (PngCodec.IsPng(payload))
        {
            return PngCodec.TryDecode(payload, out image, out error);
        }

        return TryDecodeDibIcon(payload, ew, eh, out image, out error);
    }

    /// <summary>將 ICO 中最大尺寸之圖示直接解碼至呼叫端 RGBA 緩衝區（PNG-in-ICO 與 DIB-in-ICO 均支援零 LOH）。</summary>
    internal static bool TryDecodeInto(
        ReadOnlySpan<byte> data,
        byte[] dstRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!TrySelectBestEntry(data, out ReadOnlySpan<byte> payload, out int ew, out int eh, out error))
            return false;

        if (PngCodec.IsPng(payload))
            return PngCodec.TryDecodeInto(payload, dstRgba, out width, out height, out hasNonOpaqueAlpha, out error);

        return TryDecodeDibIconInto(payload, ew, eh, dstRgba, out width, out height, out hasNonOpaqueAlpha, out error);
    }

    private static bool TrySelectBestEntry(
        ReadOnlySpan<byte> data, out ReadOnlySpan<byte> payload, out int ew, out int eh, out string? error)
    {
        payload = default;
        ew = 0;
        eh = 0;
        if (!IsIco(data))
        {
            error = "ICO_DECODE_FAILED: Invalid ICO header.";
            return false;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (6 + (count * 16) > data.Length)
        {
            error = "ICO_DECODE_FAILED: Truncated ICONDIRENTRY table.";
            return false;
        }

        int bestIdx = -1, bestArea = -1;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + (i * 16);
            int w = data[e] == 0 ? 256 : data[e];
            int h = data[e + 1] == 0 ? 256 : data[e + 1];
            if (w * h > bestArea)
            {
                bestArea = w * h;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
        {
            error = "ICO_DECODE_FAILED: Empty icon directory.";
            return false;
        }

        int bestEntry = 6 + (bestIdx * 16);
        ew = data[bestEntry] == 0 ? 256 : data[bestEntry];
        eh = data[bestEntry + 1] == 0 ? 256 : data[bestEntry + 1];
        uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(bestEntry + 8, 4));
        uint imgOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(bestEntry + 12, 4));
        if ((long)imgOffset + bytesInRes > data.Length)
        {
            error = "ICO_DECODE_FAILED: Truncated icon image payload.";
            return false;
        }

        payload = data.Slice((int)imgOffset, (int)bytesInRes);
        error = null;
        return true;
    }

    public static byte[] Encode(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return EncodeMultiple([image]);
    }

    public static byte[] EncodeMultiple(IReadOnlyList<RgbaImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0) throw new ArgumentException("At least one icon image is required.", nameof(images));

        var pngs = new List<byte[]>(images.Count);
        foreach (RgbaImage img in images)
        {
            pngs.Add(PngCodec.Encode(img.Pixels, img.Width, img.Height));
        }

        using var ms = new MemoryStream();
        Span<byte> hdr = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..2], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], (ushort)images.Count);
        ms.Write(hdr);

        int offset = 6 + (images.Count * 16);
        Span<byte> entry = stackalloc byte[16];
        for (int i = 0; i < images.Count; i++)
        {
            RgbaImage img = images[i];
            byte[] png = pngs[i];
            entry.Clear();
            entry[0] = img.Width >= 256 ? (byte)0 : (byte)img.Width;
            entry[1] = img.Height >= 256 ? (byte)0 : (byte)img.Height;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..6], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..8], 32);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..12], (uint)png.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..16], (uint)offset);
            ms.Write(entry);
            offset += png.Length;
        }

        foreach (byte[] png in pngs) ms.Write(png);
        return ms.ToArray();
    }

    private static bool TryDecodeDibIcon(ReadOnlySpan<byte> dib, int w, int h, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        byte[] rgba = new byte[checked(w * h * 4)];
        if (!TryDecodeDibIconInto(dib, w, h, rgba, out int outW, out int outH, out bool hasAlpha, out error))
            return false;
        image = new RgbaImage(outW, outH, rgba, hasAlpha);
        return true;
    }

    private static bool TryDecodeDibIconInto(
        ReadOnlySpan<byte> dib, int w, int h, byte[] rgba,
        out int width, out int height, out bool hasAlpha, out string? error)
    {
        width = 0;
        height = 0;
        hasAlpha = false;
        if (dib.Length < 40) { error = "ICO_DECODE_FAILED: Invalid DIB header."; return false; }
        int dibSize = BinaryPrimitives.ReadInt32LittleEndian(dib[0..4]);
        int biWidth = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(4, 4));
        int biHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(8, 4));
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(14, 2));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(16, 4));
        uint colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(32, 4));

        if (dibSize < 40 || dibSize > dib.Length || compression != 0 || bpp is not (1 or 4 or 8 or 24 or 32))
        {
            error = $"ICO_DECODE_FAILED: Unsupported DIB icon format (bpp={bpp}, compression={compression}).";
            return false;
        }

        if (biWidth > 0) w = biWidth;
        if (biHeight != 0 && biHeight != int.MinValue)
        {
            int absH = Math.Abs(biHeight);
            if (absH == h * 2 || absH >= 2) h = absH / 2 == h ? h : absH;
        }
        bool topDown = biHeight < 0;

        if (w <= 0 || h <= 0 || (long)w * h > RgbaImage.MaxPixelCount)
        {
            error = "ICO_DECODE_FAILED: Invalid DIB icon dimensions.";
            return false;
        }

        int palEntries = bpp <= 8 ? (colorsUsed > 0 ? (int)Math.Min(colorsUsed, 1u << bpp) : (1 << bpp)) : 0;
        long palStart = dibSize;
        long xorStart = palStart + ((long)palEntries * 4L);
        long xorStrideLong = ((((long)w * bpp) + 31L) / 32L) * 4L;
        long xorTotal = xorStrideLong * h;
        if (xorStart > dib.Length || xorTotal > dib.Length - xorStart)
        {
            error = "ICO_DECODE_FAILED: Truncated DIB icon pixel data.";
            return false;
        }
        int xorStride = (int)xorStrideLong;
        int needed = checked(w * h * 4);
        if (rgba.Length < needed)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {rgba.Length}.";
            return false;
        }

        long andStart = xorStart + xorTotal;
        int andStride = (int)((((long)w + 31L) / 32L) * 4L);
        bool hasAndMask = andStart <= dib.Length && (long)andStride * h <= dib.Length - andStart;

        bool anyNonZeroXorAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int srcY = topDown ? y : (h - 1 - y);
            int srcRow = (int)(xorStart + ((long)srcY * xorStride));
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int di = dstRow + (x * 4);
                byte r = 0, g = 0, b = 0, a = 255;
                switch (bpp)
                {
                    case 32:
                    {
                        int si = srcRow + (x * 4);
                        b = dib[si]; g = dib[si + 1]; r = dib[si + 2]; a = dib[si + 3];
                        if (a != 0) anyNonZeroXorAlpha = true;
                        break;
                    }
                    case 24:
                    {
                        int si = srcRow + (x * 3);
                        b = dib[si]; g = dib[si + 1]; r = dib[si + 2]; a = 255;
                        break;
                    }
                    case 8:
                    {
                        int idx = dib[srcRow + x];
                        if (idx < palEntries)
                        {
                            int pi = (int)(palStart + (idx * 4L));
                            b = dib[pi]; g = dib[pi + 1]; r = dib[pi + 2];
                        }
                        break;
                    }
                    case 4:
                    {
                        byte packed = dib[srcRow + (x >> 1)];
                        int idx = (x & 1) == 0 ? (packed >> 4) : (packed & 0x0F);
                        if (idx < palEntries)
                        {
                            int pi = (int)(palStart + (idx * 4L));
                            b = dib[pi]; g = dib[pi + 1]; r = dib[pi + 2];
                        }
                        break;
                    }
                    case 1:
                    {
                        int idx = (dib[srcRow + (x >> 3)] >> (7 - (x & 7))) & 1;
                        if (idx < palEntries)
                        {
                            int pi = (int)(palStart + (idx * 4L));
                            b = dib[pi]; g = dib[pi + 1]; r = dib[pi + 2];
                        }
                        break;
                    }
                }
                RgbaImage.SetRgba(rgba, di, r, g, b, a);
            }
        }

        if (hasAndMask && (bpp < 32 || !anyNonZeroXorAlpha))
        {
            for (int y = 0; y < h; y++)
            {
                int srcY = topDown ? y : (h - 1 - y);
                int maskRow = (int)(andStart + ((long)srcY * andStride));
                int dstRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    bool maskedTransparent = ((dib[maskRow + (x >> 3)] >> (7 - (x & 7))) & 1) != 0;
                    int di = dstRow + (x * 4);
                    rgba[di + 3] = maskedTransparent ? (byte)0 : (byte)255;
                }
            }
        }

        hasAlpha = false;
        for (int i = 3; i < needed; i += 4)
        {
            if (rgba[i] < 255) { hasAlpha = true; break; }
        }
        width = w;
        height = h;
        error = null;
        return true;
    }
}
