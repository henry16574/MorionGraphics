using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static readonly int[] Adam7StartX = [0, 4, 0, 2, 0, 1, 0];
    private static readonly int[] Adam7StartY = [0, 0, 4, 0, 2, 0, 1];
    private static readonly int[] Adam7StepX = [8, 8, 4, 4, 2, 2, 1];
    private static readonly int[] Adam7StepY = [8, 8, 8, 4, 4, 2, 2];

    public static bool TryDecodeAnimated(ReadOnlySpan<byte> pngBytes, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
    {
        animated = null;
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(Signature))
        {
            error = "PNG_DECODE_FAILED: Invalid PNG file signature.";
            return false;
        }

        int pos = 8, width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null, transparency = null;
        ColorSpace detectedCs = ColorSpace.Srgb;
        bool isApng = false;
        int loopCount = 0;

        using var defaultIdat = new MemoryStream();
        var frames = new List<(int W, int H, int X, int Y, int DelayMs, byte DisposeOp, byte BlendOp, MemoryStream Stream)>();
        MemoryStream? curFrameStream = null;
        (int W, int H, int X, int Y, int DelayMs, byte DisposeOp, byte BlendOp) curFctl = default;
        bool hasPendingFctl = false;

        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if ((ulong)len > (ulong)(pngBytes.Length - dataStart) || (ulong)(pngBytes.Length - dataStart) - len < 4UL) break;

            ReadOnlySpan<byte> chunk = pngBytes.Slice(dataStart, (int)len);
            if (type.SequenceEqual("IHDR"u8) && chunk.Length >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8];
                colorType = chunk[9];
                interlace = chunk[12];
            }
            else if (type.SequenceEqual("PLTE"u8)) palette = chunk.ToArray();
            else if (type.SequenceEqual("tRNS"u8)) transparency = chunk.ToArray();
            else if (type.SequenceEqual("sRGB"u8)) detectedCs = ColorSpace.Srgb;
            else if (type.SequenceEqual("iCCP"u8))
            {
                if (TryExtractIccpProfile(chunk, out byte[]? icc) && ColorSpace.TryFromIccProfile(icc, out ColorSpace? parsedCs) && parsedCs is not null)
                    detectedCs = parsedCs;
            }
            else if (type.SequenceEqual("acTL"u8) && chunk.Length >= 8)
            {
                isApng = true;
                loopCount = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
            }
            else if (type.SequenceEqual("fcTL"u8) && chunk.Length >= 26)
            {
                if (hasPendingFctl && curFrameStream is not null && curFrameStream.Length > 0)
                {
                    frames.Add((curFctl.W, curFctl.H, curFctl.X, curFctl.Y, curFctl.DelayMs, curFctl.DisposeOp, curFctl.BlendOp, curFrameStream));
                    curFrameStream = null;
                }
                int fw = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                int fh = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(8, 4));
                int fx = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(12, 4));
                int fy = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(16, 4));
                ushort delayNum = BinaryPrimitives.ReadUInt16BigEndian(chunk.Slice(20, 2));
                ushort delayDen = BinaryPrimitives.ReadUInt16BigEndian(chunk.Slice(22, 2));
                int delayMs = (delayNum * 1000) / (delayDen == 0 ? 100 : delayDen);
                curFctl = (fw, fh, fx, fy, delayMs, chunk[24], chunk[25]);
                curFrameStream = new MemoryStream();
                hasPendingFctl = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (hasPendingFctl && curFrameStream is not null) curFrameStream.Write(chunk);
                defaultIdat.Write(chunk);
            }
            else if (type.SequenceEqual("fdAT"u8) && chunk.Length > 4)
            {
                curFrameStream?.Write(chunk[4..]);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }

            pos = dataStart + (int)len + 4;
        }

        if (hasPendingFctl && curFrameStream is not null && curFrameStream.Length > 0)
        {
            frames.Add((curFctl.W, curFctl.H, curFctl.X, curFctl.Y, curFctl.DelayMs, curFctl.DisposeOp, curFctl.BlendOp, curFrameStream));
        }

        if (!isApng || frames.Count == 0)
        {
            if (!TryDecode(pngBytes, out RgbaImage? single, out error)) return false;
            animated = new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)], EncodedOrigin.TopLeft, detectedCs);
            return true;
        }

        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount || (interlace is not (0 or 1)))
        {
            foreach (var ff in frames) ff.Stream.Dispose();
            error = "PNG_DECODE_FAILED: Invalid APNG dimensions.";
            return false;
        }
        byte[] canvas = new byte[checked(width * height * 4)];
        byte[] prevSnapshot = new byte[canvas.Length];
        var outFrames = new List<ImageFrame>(frames.Count);

        try
        {
        foreach (var f in frames)
        {
            if (f.W <= 0 || f.H <= 0 || (long)f.W * f.H > RgbaImage.MaxPixelCount)
            {
                error = "PNG_DECODE_FAILED: Invalid APNG frame dimensions.";
                return false;
            }
            f.Stream.Position = 0;
            if (!TryDecodeZlibImage(f.Stream, f.W, f.H, bitDepth, colorType, interlace, palette, transparency, out byte[]? frameRgba, out error))
            {
                return false;
            }

            if (f.DisposeOp == 2) Array.Copy(canvas, prevSnapshot, canvas.Length);

            for (int y = 0; y < f.H; y++)
            {
                int dy = f.Y + y;
                if ((uint)dy >= (uint)height) continue;
                for (int x = 0; x < f.W; x++)
                {
                    int dx = f.X + x;
                    if ((uint)dx >= (uint)width) continue;
                    int si = ((y * f.W) + x) * 4;
                    int di = ((dy * width) + dx) * 4;
                    if (f.BlendOp == 0)
                    {
                        canvas[di] = frameRgba[si]; canvas[di + 1] = frameRgba[si + 1];
                        canvas[di + 2] = frameRgba[si + 2]; canvas[di + 3] = frameRgba[si + 3];
                    }
                    else
                    {
                        Surface.SoftwareGraphicsRasterizer.BlendPixel(canvas, di, new Color(frameRgba[si], frameRgba[si + 1], frameRgba[si + 2], frameRgba[si + 3]));
                    }
                }
            }

            var disp = f.DisposeOp switch
            {
                1 => FrameDisposalMethod.RestoreBackground,
                2 => FrameDisposalMethod.RestorePrevious,
                _ => FrameDisposalMethod.DoNotDispose
            };
            outFrames.Add(new ImageFrame(new RgbaImage(width, height, (byte[])canvas.Clone(), RgbaImage.HasAnyNonOpaqueAlpha(canvas, width, height)), f.DelayMs, disp));

            if (f.DisposeOp == 1)
            {
                for (int y = Math.Max(0, f.Y); y < Math.Min(height, f.Y + f.H); y++)
                {
                    int x0 = Math.Max(0, f.X), x1 = Math.Min(width, f.X + f.W);
                    if (x1 > x0) Array.Clear(canvas, ((y * width) + x0) * 4, (x1 - x0) * 4);
                }
            }
            else if (f.DisposeOp == 2)
            {
                Array.Copy(prevSnapshot, canvas, canvas.Length);
            }
            f.Stream.Dispose();
        }
        }
        finally
        {
            foreach (var ff in frames) ff.Stream.Dispose();
        }

        animated = new AnimatedImage(width, height, loopCount, outFrames, EncodedOrigin.TopLeft, detectedCs);
        error = null;
        return true;
    }

    public static byte[] EncodeAdaptive(ReadOnlySpan<byte> rgba, int width, int height, ColorSpace? colorSpace = null)
    {
        var writer = new ArrayBufferWriter<byte>((width * height * 2) + 256);
        EncodeAdaptive(rgba, width, height, writer, colorSpace);
        return writer.WrittenSpan.ToArray();
    }

    public static void EncodeAdaptive(ReadOnlySpan<byte> rgba, int width, int height, IBufferWriter<byte> writer, ColorSpace? colorSpace = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int expectedLen = width * height * 4;
        if (rgba.Length < expectedLen) throw new ArgumentException("RGBA buffer too small.", nameof(rgba));

        var opts = new PngEncodeOptions(
            PngColorMode.Rgba8,
            CompressionLevel.Optimal,
            AdaptiveFilter: true,
            ColorSpace: colorSpace);
        TryEncodeRgba8Fast(rgba, width, height, knownOpaque: false, writer, in opts);
    }

    private static bool TryDecodeAdvanced(ReadOnlySpan<byte> pngBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        int pos = 8, width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null, transparency = null;
        using var idat = new MemoryStream();

        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if ((ulong)len > (ulong)(pngBytes.Length - dataStart) || (ulong)(pngBytes.Length - dataStart) - len < 4UL) { error = "PNG_DECODE_FAILED: Truncated chunk."; return false; }
            ReadOnlySpan<byte> chunk = pngBytes.Slice(dataStart, (int)len);
            if (type.SequenceEqual("IHDR"u8) && chunk.Length >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8]; colorType = chunk[9]; interlace = chunk[12];
            }
            else if (type.SequenceEqual("PLTE"u8)) palette = chunk.ToArray();
            else if (type.SequenceEqual("tRNS"u8)) transparency = chunk.ToArray();
            else if (type.SequenceEqual("IDAT"u8)) idat.Write(chunk);
            else if (type.SequenceEqual("IEND"u8)) break;
            pos = dataStart + (int)len + 4;
        }

        idat.Position = 0;
        if (!TryDecodeZlibImage(idat, width, height, bitDepth, colorType, interlace, palette, transparency, out byte[]? rgba, out error))
        {
            return false;
        }

        image = new RgbaImage(width, height, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
        return true;
    }

    private static bool TryDecodeZlibImage(
        Stream zlibStream, int width, int height, byte bitDepth, byte colorType, byte interlace,
        byte[]? palette, byte[]? transparency, [NotNullWhen(true)] out byte[]? rgba, out string? error)
    {
        rgba = null;
        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount)
        {
            error = "PNG_DECODE_FAILED: Invalid PNG dimensions.";
            return false;
        }
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0) { error = "PNG_DECODE_FAILED: Unsupported color type."; return false; }
        if (!IsValidColorTypeAndBitDepth(colorType, bitDepth)) { error = "PNG_DECODE_FAILED: Invalid color type and bit depth combination."; return false; }

        long maxRaw = ((long)width * channels * bitDepth + 7) / 8 + 1L;
        maxRaw = maxRaw * height * 2L + 4096L;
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
                        error = "PNG_DECODE_FAILED: Decompressed scanline data exceeds expected bound.";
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

        rgba = new byte[checked(width * height * 4)];
        int rawPos = 0;
        int passCount = interlace == 1 ? 7 : 1;

        for (int pass = 0; pass < passCount; pass++)
        {
            int pw = interlace == 1 ? ((width - Adam7StartX[pass] + Adam7StepX[pass] - 1) / Adam7StepX[pass]) : width;
            int ph = interlace == 1 ? ((height - Adam7StartY[pass] + Adam7StepY[pass] - 1) / Adam7StepY[pass]) : height;
            if (pw <= 0 || ph <= 0) continue;

            int bitsPerPixel = channels * bitDepth;
            int bppFilter = Math.Max(1, (bitsPerPixel + 7) / 8);
            int stride = ((pw * bitsPerPixel) + 7) / 8;
            if ((long)rawPos + ((long)ph * (stride + 1L)) > raw.Length)
            {
                error = "PNG_DECODE_FAILED: Truncated scanlines.";
                return false;
            }

            byte[] prevRow = new byte[stride];
            byte[] curRow = new byte[stride];

            for (int py = 0; py < ph; py++)
            {
                byte filter = raw[rawPos++];
                for (int i = 0; i < stride; i++)
                {
                    byte x = raw[rawPos++];
                    byte a = i >= bppFilter ? curRow[i - bppFilter] : (byte)0;
                    byte b = prevRow[i];
                    byte c = i >= bppFilter ? prevRow[i - bppFilter] : (byte)0;
                    curRow[i] = filter switch
                    {
                        1 => unchecked((byte)(x + a)),
                        2 => unchecked((byte)(x + b)),
                        3 => unchecked((byte)(x + ((a + b) >> 1))),
                        4 => unchecked((byte)(x + PaethPredictor(a, b, c))),
                        _ => x
                    };
                }

                int dstY = interlace == 1 ? Adam7StartY[pass] + (py * Adam7StepY[pass]) : py;
                int startX = interlace == 1 ? Adam7StartX[pass] : 0;
                int stepX = interlace == 1 ? Adam7StepX[pass] : 1;
                ExpandGeneralRowToRgba(curRow, rgba, dstY, startX, stepX, width, pw, bitDepth, colorType, palette, transparency);
                Array.Copy(curRow, prevRow, stride);
            }
        }

        error = null;
        return true;
    }

    private static void ExpandGeneralRowToRgba(
        byte[] row, byte[] rgba, int dstY, int startX, int stepX, int imgW, int passW,
        byte bitDepth, byte colorType, byte[]? palette, byte[]? transparency)
    {
        bool hasGrayTrns = colorType == 0 && transparency is { Length: >= 2 };
        ushort grayTrnsKey = hasGrayTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency!) : (ushort)0;
        bool hasRgbTrns = colorType == 2 && transparency is { Length: >= 6 };
        ushort rTrnsKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(0, 2)) : (ushort)0;
        ushort gTrnsKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2, 2)) : (ushort)0;
        ushort bTrnsKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4, 2)) : (ushort)0;

        for (int px = 0; px < passW; px++)
        {
            int dstX = startX + (px * stepX);
            if ((uint)dstX >= (uint)imgW) continue;
            int d = ((dstY * imgW) + dstX) * 4;

            if (bitDepth == 16)
            {
                int ch = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 1 };
                int s = px * ch * 2;
                switch (colorType)
                {
                    case 0:
                    {
                        ushort g16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s, 2));
                        byte g = row[s];
                        byte a = (hasGrayTrns && g16 == grayTrnsKey) ? (byte)0 : (byte)255;
                        RgbaImage.SetRgba(rgba, d, g, g, g, a);
                        break;
                    }
                    case 2:
                    {
                        ushort r16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s, 2));
                        ushort g16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s + 2, 2));
                        ushort b16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s + 4, 2));
                        byte a = (hasRgbTrns && r16 == rTrnsKey && g16 == gTrnsKey && b16 == bTrnsKey) ? (byte)0 : (byte)255;
                        RgbaImage.SetRgba(rgba, d, row[s], row[s + 2], row[s + 4], a);
                        break;
                    }
                    case 4: { byte g = row[s]; RgbaImage.SetRgba(rgba, d, g, g, g, row[s + 2]); break; }
                    case 6: RgbaImage.SetRgba(rgba, d, row[s], row[s + 2], row[s + 4], row[s + 6]); break;
                }
            }
            else if (bitDepth < 8)
            {
                int samplesPerByte = 8 / bitDepth;
                int byteIdx = px / samplesPerByte;
                int shift = (samplesPerByte - 1 - (px % samplesPerByte)) * bitDepth;
                int mask = (1 << bitDepth) - 1;
                int val = (row[byteIdx] >> shift) & mask;

                if (colorType == 3)
                {
                    int p = val * 3;
                    if (palette is not null && p + 2 < palette.Length)
                    {
                        rgba[d] = palette[p]; rgba[d + 1] = palette[p + 1]; rgba[d + 2] = palette[p + 2];
                    }
                    rgba[d + 3] = transparency is not null && val < transparency.Length ? transparency[val] : (byte)255;
                }
                else
                {
                    byte g = (byte)((val * 255) / mask);
                    byte a = (hasGrayTrns && val == grayTrnsKey) ? (byte)0 : (byte)255;
                    RgbaImage.SetRgba(rgba, d, g, g, g, a);
                }
            }
            else
            {
                switch (colorType)
                {
                    case 6: { int s = px * 4; RgbaImage.SetRgba(rgba, d, row[s], row[s + 1], row[s + 2], row[s + 3]); break; }
                    case 2:
                    {
                        int s = px * 3;
                        byte r = row[s], g = row[s + 1], b = row[s + 2];
                        byte a = (hasRgbTrns && r == rTrnsKey && g == gTrnsKey && b == bTrnsKey) ? (byte)0 : (byte)255;
                        RgbaImage.SetRgba(rgba, d, r, g, b, a);
                        break;
                    }
                    case 0:
                    {
                        byte g = row[px];
                        byte a = (hasGrayTrns && g == grayTrnsKey) ? (byte)0 : (byte)255;
                        RgbaImage.SetRgba(rgba, d, g, g, g, a);
                        break;
                    }
                    case 4: { int s = px * 2; RgbaImage.SetRgba(rgba, d, row[s], row[s], row[s], row[s + 1]); break; }
                    case 3:
                        int idx = row[px], p = idx * 3;
                        if (palette is not null && p + 2 < palette.Length)
                        {
                            rgba[d] = palette[p]; rgba[d + 1] = palette[p + 1]; rgba[d + 2] = palette[p + 2];
                        }
                        rgba[d + 3] = transparency is not null && idx < transparency.Length ? transparency[idx] : (byte)255;
                        break;
                }
            }
        }
    }

    private static bool TryExtractIccpProfile(ReadOnlySpan<byte> iccpChunk, [NotNullWhen(true)] out byte[]? profile)
    {
        profile = null;
        int nul = iccpChunk.IndexOf((byte)0);
        if (nul < 0 || nul + 2 >= iccpChunk.Length || iccpChunk[nul + 1] != 0) return false;
        const int MaxIccBytes = 4 * 1024 * 1024;
        try
        {
            using var ms = new MemoryStream(iccpChunk[(nul + 2)..].ToArray());
            using var z = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (outMs.Length + n > MaxIccBytes) return false;
                outMs.Write(buf, 0, n);
            }
            profile = outMs.ToArray();
            return profile.Length >= 132;
        }
        catch
        {
            return false;
        }
    }
}
