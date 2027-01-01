using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>PNG 編碼色彩與位元深度模式。</summary>
public enum PngColorMode : byte
{
    Auto = 0,
    Rgba8 = 1,
    Rgb8 = 2,
    Gray8 = 3,
    GrayAlpha8 = 4,
    Indexed8 = 5,
    Rgba16 = 6,
    Rgb16 = 7,
    Gray16 = 8,
    GrayAlpha16 = 9
}

/// <summary>擴充 PNG 編碼選項。</summary>
public readonly record struct PngEncodeOptions(
    PngColorMode ColorMode = PngColorMode.Auto,
    CompressionLevel CompressionLevel = CompressionLevel.Optimal,
    bool AdaptiveFilter = true,
    ColorSpace? ColorSpace = null,
    int MaxPaletteColors = 256,
    int MaxDegreeOfParallelism = 1)
{
    public static PngEncodeOptions Default => new(PngColorMode.Auto);
}

public static partial class PngCodec
{
    /// <summary>以指定選項將高位深或標準 <see cref="Pixmap"/> 編碼為 PNG 位元組。</summary>
    public static byte[] Encode(Pixmap pixmap, in PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        using var writer = new PooledBufferWriter((pixmap.Width * pixmap.Height * 2) + 256);
        Encode(pixmap, writer, in options);
        return writer.ToArray();
    }

    /// <summary>以指定選項將 <see cref="Pixmap"/> 編碼為 PNG 並寫入 <see cref="Stream"/>。</summary>
    public static void Encode(Pixmap pixmap, Stream destination, in PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = Encode(pixmap, in options);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>以指定選項將 8-bit RGBA 影像編碼為 PNG 位元組。</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, in PngEncodeOptions options)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = checked(width * height * 4);
        if (rgba.Length < need) throw new ArgumentException("RGBA buffer is too small.", nameof(rgba));
        using var fastWriter = new PooledBufferWriter((width * height) + 256);
        if (TryEncodeRgba8Fast(rgba, width, height, knownOpaque: false, fastWriter, in options))
            return fastWriter.ToArray();

        byte[] copy = rgba[..need].ToArray();
        var pm = new Pixmap(
            new PixmapInfo(width, height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, options.ColorSpace ?? ColorSpace.Srgb),
            copy, width * 4);
        return Encode(pm, in options);
    }

    /// <summary>以指定選項將 8-bit RGBA 影像編碼為 PNG 並寫入 <see cref="Stream"/>。</summary>
    public static void Encode(ReadOnlySpan<byte> rgba, int width, int height, Stream destination, in PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = Encode(rgba, width, height, in options);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>以指定選項將 <see cref="Pixmap"/> 編碼為 PNG 並寫入 <see cref="IBufferWriter{Byte}"/>。</summary>
    public static void Encode(Pixmap pixmap, IBufferWriter<byte> writer, in PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ArgumentNullException.ThrowIfNull(writer);

        if (pixmap.Info.Format == PixelFormat.Rgba8888 && pixmap.RowBytes == pixmap.Width * 4 &&
            pixmap.Info.AlphaType != AlphaType.Premultiplied)
        {
            var effectiveOpts = options.ColorSpace is null
                ? options with { ColorSpace = pixmap.Info.EffectiveColorSpace }
                : options;
            ReadOnlySpan<byte> fastSrc = pixmap.ReadOnlySpan;
            byte[]? opaqueFixed = null;
            if (pixmap.Info.AlphaType == AlphaType.Opaque)
            {
                opaqueFixed = fastSrc.ToArray();
                for (int i = 3; i < opaqueFixed.Length; i += 4) opaqueFixed[i] = 255;
                fastSrc = opaqueFixed;
            }
            if (TryEncodeRgba8Fast(
                fastSrc,
                pixmap.Width,
                pixmap.Height,
                knownOpaque: pixmap.Info.AlphaType == AlphaType.Opaque,
                writer,
                in effectiveOpts))
            {
                return;
            }
        }

        int w = pixmap.Width;
        int h = pixmap.Height;
        PngColorMode mode = options.ColorMode == PngColorMode.Auto ? SelectAutoColorMode(pixmap) : options.ColorMode;

        (byte bitDepth, byte colorType, int bpp) = mode switch
        {
            PngColorMode.Rgba8 => ((byte)8, (byte)6, 4),
            PngColorMode.Rgb8 => ((byte)8, (byte)2, 3),
            PngColorMode.Gray8 => ((byte)8, (byte)0, 1),
            PngColorMode.GrayAlpha8 => ((byte)8, (byte)4, 2),
            PngColorMode.Indexed8 => ((byte)8, (byte)3, 1),
            PngColorMode.Rgba16 => ((byte)16, (byte)6, 8),
            PngColorMode.Rgb16 => ((byte)16, (byte)2, 6),
            PngColorMode.Gray16 => ((byte)16, (byte)0, 2),
            PngColorMode.GrayAlpha16 => ((byte)16, (byte)4, 4),
            _ => throw new ArgumentOutOfRangeException(nameof(options), mode, "Unsupported PngColorMode.")
        };

        writer.Write(Signature);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), h);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        WriteChunk(writer, "IHDR"u8, ihdr);

        ColorSpace cs = options.ColorSpace ?? pixmap.Info.EffectiveColorSpace;
        if (!cs.IccProfileBytes.IsEmpty)
        {
            WriteIccpChunk(writer, cs.IccProfileBytes);
        }
        else if (cs.Kind == ColorSpaceKind.Srgb)
        {
            WriteChunk(writer, "sRGB"u8, [0]);
        }

        int stride = checked(w * bpp);
        byte[]? rawScanlines;

        if (mode == PngColorMode.Indexed8)
        {
            (byte[] plte, byte[]? trns, byte[] indices) = BuildIndexedPalette(pixmap, Math.Clamp(options.MaxPaletteColors, 2, 256));
            WriteChunk(writer, "PLTE"u8, plte);
            if (trns is not null) WriteChunk(writer, "tRNS"u8, trns);
            rawScanlines = indices;
        }
        else
        {
            rawScanlines = PackPixmapScanlines(pixmap, mode, stride);
        }

        bool useAdaptive = options.AdaptiveFilter && mode != PngColorMode.Indexed8;
        byte[] idat = CompressScanlines(rawScanlines, h, stride, bpp, useAdaptive, options.CompressionLevel, options.MaxDegreeOfParallelism);
        WriteChunk(writer, "IDAT"u8, idat);
        WriteChunk(writer, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static PngColorMode SelectAutoColorMode(Pixmap pm)
    {
        bool highBit = pm.Info.Format is PixelFormat.Rgba16161616 or PixelFormat.Rgb161616 or PixelFormat.Bgr161616 or PixelFormat.Gray16
            or PixelFormat.Rgba1010102 or PixelFormat.RgbaF16 or PixelFormat.RgbaF32 or PixelFormat.GrayF32 or PixelFormat.RgbF32;

        if (pm.Info.Format == PixelFormat.Gray16) return PngColorMode.Gray16;
        if (pm.Info.Format == PixelFormat.Gray8) return PngColorMode.Gray8;

        int w = pm.Width, h = pm.Height;
        bool hasAlpha = false, allGray = true;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                ColorF c = pm.GetPixelColorF(x, y);
                if (c.A < (highBit ? 65534.5f / 65535f : 254.5f / 255f)) hasAlpha = true;
                if (allGray && (MathF.Abs(c.R - c.G) > 1e-4f || MathF.Abs(c.G - c.B) > 1e-4f))
                    allGray = false;
                if (hasAlpha && !allGray) break;
            }
            if (hasAlpha && !allGray) break;
        }

        if (highBit)
        {
            if (allGray) return hasAlpha ? PngColorMode.GrayAlpha16 : PngColorMode.Gray16;
            return hasAlpha ? PngColorMode.Rgba16 : PngColorMode.Rgb16;
        }
        if (allGray) return hasAlpha ? PngColorMode.GrayAlpha8 : PngColorMode.Gray8;
        return hasAlpha ? PngColorMode.Rgba8 : PngColorMode.Rgb8;
    }

    private static byte[] PackPixmapScanlines(Pixmap pm, PngColorMode mode, int stride)
    {
        int w = pm.Width, h = pm.Height;
        byte[] buf = new byte[checked(h * stride)];
        Span<byte> dst = buf;

        // 零損耗快路徑：Rgba16161616（非預乘／依 AlphaType 修正） / Gray16 直寫大端序
        if (pm.Info.Format == PixelFormat.Rgba16161616 && mode == PngColorMode.Rgba16 && pm.Info.AlphaType != AlphaType.Premultiplied)
        {
            ReadOnlySpan<byte> src = pm.ReadOnlySpan;
            bool forceOpaque = pm.Info.AlphaType == AlphaType.Opaque;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> sRow = src.Slice(y * pm.RowBytes, w * 8);
                Span<byte> dRow = dst.Slice(y * stride, stride);
                for (int i = 0; i < w * 4; i++)
                {
                    if (forceOpaque && (i & 3) == 3)
                    {
                        dRow[i * 2] = 0xFF;
                        dRow[(i * 2) + 1] = 0xFF;
                    }
                    else
                    {
                        dRow[i * 2] = sRow[(i * 2) + 1];
                        dRow[(i * 2) + 1] = sRow[i * 2];
                    }
                }
            }
            return buf;
        }

        if (pm.Info.Format == PixelFormat.Gray16 && mode == PngColorMode.Gray16)
        {
            ReadOnlySpan<byte> src = pm.ReadOnlySpan;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> sRow = src.Slice(y * pm.RowBytes, w * 2);
                Span<byte> dRow = dst.Slice(y * stride, stride);
                for (int x = 0; x < w; x++)
                {
                    dRow[x * 2] = sRow[(x * 2) + 1];
                    dRow[(x * 2) + 1] = sRow[x * 2];
                }
            }
            return buf;
        }

        for (int y = 0; y < h; y++)
        {
            int rowOff = y * stride;
            for (int x = 0; x < w; x++)
            {
                ColorF c = pm.GetPixelColorF(x, y);
                int o = rowOff + (mode switch
                {
                    PngColorMode.Rgba8 => x * 4,
                    PngColorMode.Rgb8 => x * 3,
                    PngColorMode.Gray8 => x,
                    PngColorMode.GrayAlpha8 => x * 2,
                    PngColorMode.Rgba16 => x * 8,
                    PngColorMode.Rgb16 => x * 6,
                    PngColorMode.Gray16 => x * 2,
                    _ => x * 4
                });

                switch (mode)
                {
                    case PngColorMode.Rgba8:
                        dst[o] = Clamp8(c.R); dst[o + 1] = Clamp8(c.G); dst[o + 2] = Clamp8(c.B); dst[o + 3] = Clamp8(c.A);
                        break;
                    case PngColorMode.Rgb8:
                        dst[o] = Clamp8(c.R); dst[o + 1] = Clamp8(c.G); dst[o + 2] = Clamp8(c.B);
                        break;
                    case PngColorMode.Gray8:
                        dst[o] = Clamp8(Luma(c));
                        break;
                    case PngColorMode.GrayAlpha8:
                        dst[o] = Clamp8(Luma(c)); dst[o + 1] = Clamp8(c.A);
                        break;
                    case PngColorMode.Rgba16:
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o, 2), Clamp16(c.R));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 2, 2), Clamp16(c.G));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 4, 2), Clamp16(c.B));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 6, 2), Clamp16(c.A));
                        break;
                    case PngColorMode.Rgb16:
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o, 2), Clamp16(c.R));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 2, 2), Clamp16(c.G));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 4, 2), Clamp16(c.B));
                        break;
                    case PngColorMode.Gray16:
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o, 2), Clamp16(Luma(c)));
                        break;
                    case PngColorMode.GrayAlpha16:
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o, 2), Clamp16(Luma(c)));
                        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(o + 2, 2), Clamp16(c.A));
                        break;
                }
            }
        }
        return buf;
    }

    internal static byte[] CompressScanlines(
        byte[] rawPixels, int height, int stride, int bpp, bool adaptiveFilter, CompressionLevel level, int maxDegreeOfParallelism = 0)
    {
        int totalScanBytes = checked(height * (1 + stride));
        if (bpp is 3 or 4 && totalScanBytes >= 131_072)
        {
            byte[] allScanlines = ArrayPool<byte>.Shared.Rent(totalScanBytes);
            using var pooledOut = new PooledWriteStream(Math.Max(128, (height * stride) / 2));
            try
            {
                if (adaptiveFilter)
                    FilterRowsAdaptive5Simd(rawPixels, stride / bpp, height, bpp, allScanlines, maxDegreeOfParallelism);
                else
                    FilterRowsNone(rawPixels.AsSpan(0, height * stride), height, stride, allScanlines);

                PngParallelDeflate.CompressZlib(allScanlines, totalScanBytes, level, pooledOut, maxDegreeOfParallelism);
                return pooledOut.WrittenSpan.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(allScanlines);
            }
        }

        using var compressed = new PooledWriteStream(Math.Max(128, (height * stride) / 2));
        using (var zlib = new ZLibStream(compressed, level, leaveOpen: true))
        {
            if (!adaptiveFilter)
            {
                byte[] line = ArrayPool<byte>.Shared.Rent(1 + stride);
                try
                {
                    line[0] = 0;
                    for (int y = 0; y < height; y++)
                    {
                        rawPixels.AsSpan(y * stride, stride).CopyTo(line.AsSpan(1));
                        zlib.Write(line, 0, 1 + stride);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(line); }
            }
            else
            {
                byte[] prev = ArrayPool<byte>.Shared.Rent(stride);
                byte[] cur = ArrayPool<byte>.Shared.Rent(stride);
                byte[] best = ArrayPool<byte>.Shared.Rent(stride);
                Array.Clear(prev, 0, stride);
                try
                {
                    for (int y = 0; y < height; y++)
                    {
                        ReadOnlySpan<byte> row = rawPixels.AsSpan(y * stride, stride);
                        byte bestType = 0;
                        long bestScore = long.MaxValue;

                        for (byte fType = 0; fType <= 4; fType++)
                        {
                            long score = 0;
                            for (int i = 0; i < stride; i++)
                            {
                                byte x = row[i];
                                byte a = i >= bpp ? row[i - bpp] : (byte)0;
                                byte b = prev[i];
                                byte c = i >= bpp ? prev[i - bpp] : (byte)0;
                                byte pred = fType switch
                                {
                                    1 => a,
                                    2 => b,
                                    3 => (byte)((a + b) >> 1),
                                    4 => PaethPredictor(a, b, c),
                                    _ => 0
                                };
                                byte diff = unchecked((byte)(x - pred));
                                cur[i] = diff;
                                score += Math.Abs((int)unchecked((sbyte)diff));
                            }
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestType = fType;
                                Buffer.BlockCopy(cur, 0, best, 0, stride);
                            }
                        }
                        zlib.WriteByte(bestType);
                        zlib.Write(best, 0, stride);
                        row.CopyTo(prev);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(prev);
                    ArrayPool<byte>.Shared.Return(cur);
                    ArrayPool<byte>.Shared.Return(best);
                }
            }
        }
        return compressed.WrittenSpan.ToArray();
    }

    private static (byte[] Plte, byte[]? Trns, byte[] Indices) BuildIndexedPalette(Pixmap pm, int maxColors)
    {
        int w = pm.Width, h = pm.Height, n = w * h;
        uint[] pixels = new uint[n];
        var unique = new Dictionary<uint, int>();
        bool exactOk = true;
        bool anyAlpha = false;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                ColorF cf = pm.GetPixelColorF(x, y);
                byte r = Clamp8(cf.R), g = Clamp8(cf.G), b = Clamp8(cf.B), a = Clamp8(cf.A);
                if (a < 255) anyAlpha = true;
                uint packed = (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
                pixels[(y * w) + x] = packed;
                if (exactOk && !unique.ContainsKey(packed))
                {
                    if (unique.Count >= maxColors) exactOk = false;
                    else unique[packed] = unique.Count;
                }
            }
        }

        List<uint> paletteList;
        byte[] indices = new byte[n];

        if (exactOk)
        {
            paletteList = new List<uint>(unique.Count);
            paletteList.AddRange(new uint[unique.Count]);
            foreach (var kv in unique) paletteList[kv.Value] = kv.Key;
            for (int i = 0; i < n; i++) indices[i] = (byte)unique[pixels[i]];
        }
        else
        {
            paletteList = MedianCutRgba(pixels, maxColors);
            for (int i = 0; i < n; i++)
            {
                uint p = pixels[i];
                int pr = (int)(p & 0xFF), pg = (int)((p >> 8) & 0xFF), pb = (int)((p >> 16) & 0xFF), pa = (int)(p >> 24);
                int bestIdx = 0, bestDist = int.MaxValue;
                for (int k = 0; k < paletteList.Count; k++)
                {
                    uint q = paletteList[k];
                    int dr = pr - (int)(q & 0xFF), dg = pg - (int)((q >> 8) & 0xFF);
                    int db = pb - (int)((q >> 16) & 0xFF), da = pa - (int)(q >> 24);
                    int d = (dr * dr) + (dg * dg) + (db * db) + (da * da);
                    if (d < bestDist) { bestDist = d; bestIdx = k; if (d == 0) break; }
                }
                indices[i] = (byte)bestIdx;
            }
        }

        byte[] plte = new byte[paletteList.Count * 3];
        byte[]? trns = anyAlpha ? new byte[paletteList.Count] : null;
        for (int i = 0; i < paletteList.Count; i++)
        {
            uint q = paletteList[i];
            plte[i * 3] = (byte)(q & 0xFF);
            plte[(i * 3) + 1] = (byte)((q >> 8) & 0xFF);
            plte[(i * 3) + 2] = (byte)((q >> 16) & 0xFF);
            if (trns is not null) trns[i] = (byte)(q >> 24);
        }
        return (plte, trns, indices);
    }

    private static List<uint> MedianCutRgba(uint[] pixels, int maxColors)
    {
        var boxes = new List<uint[]> { (uint[])pixels.Clone() };
        while (boxes.Count < maxColors)
        {
            int splitIdx = -1, bestRange = -1, bestChannel = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                uint[] box = boxes[i];
                if (box.Length <= 1) continue;
                int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0, minA = 255, maxA = 0;
                foreach (uint p in box)
                {
                    int r = (int)(p & 0xFF), g = (int)((p >> 8) & 0xFF), b = (int)((p >> 16) & 0xFF), a = (int)(p >> 24);
                    if (r < minR) minR = r; if (r > maxR) maxR = r;
                    if (g < minG) minG = g; if (g > maxG) maxG = g;
                    if (b < minB) minB = b; if (b > maxB) maxB = b;
                    if (a < minA) minA = a; if (a > maxA) maxA = a;
                }
                int rR = maxR - minR, rG = maxG - minG, rB = maxB - minB, rA = maxA - minA;
                int m = Math.Max(Math.Max(rR, rG), Math.Max(rB, rA));
                if (m > bestRange)
                {
                    bestRange = m; splitIdx = i;
                    bestChannel = m == rR ? 0 : (m == rG ? 8 : (m == rB ? 16 : 24));
                }
            }
            if (splitIdx < 0 || bestRange == 0) break;
            uint[] target = boxes[splitIdx];
            int shift = bestChannel;
            Array.Sort(target, (x, y) => ((x >> shift) & 0xFFu).CompareTo((y >> shift) & 0xFFu));
            int mid = target.Length / 2;
            boxes[splitIdx] = target[..mid];
            boxes.Add(target[mid..]);
        }

        var result = new List<uint>(boxes.Count);
        foreach (uint[] box in boxes)
        {
            long sr = 0, sg = 0, sb = 0, sa = 0;
            foreach (uint p in box)
            {
                sr += p & 0xFF; sg += (p >> 8) & 0xFF; sb += (p >> 16) & 0xFF; sa += p >> 24;
            }
            int c = box.Length;
            result.Add((uint)(sr / c) | ((uint)(sg / c) << 8) | ((uint)(sb / c) << 16) | ((uint)(sa / c) << 24));
        }
        return result;
    }

    private static void WriteIccpChunk(IBufferWriter<byte> writer, ReadOnlySpan<byte> iccBytes)
    {
        using var comp = new MemoryStream();
        using (var z = new ZLibStream(comp, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(iccBytes);
        byte[] name = "ICC Profile\0\0"u8.ToArray();
        byte[] payload = new byte[name.Length + (int)comp.Length];
        name.CopyTo(payload, 0);
        comp.TryGetBuffer(out ArraySegment<byte> seg);
        seg.AsSpan().CopyTo(payload.AsSpan(name.Length));
        WriteChunk(writer, "iCCP"u8, payload);
    }

    private static float Luma(ColorF c) => (0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B);
    private static byte Clamp8(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
    private static ushort Clamp16(float v) => (ushort)Math.Clamp((int)MathF.Round(v * 65535f), 0, 65535);
}
