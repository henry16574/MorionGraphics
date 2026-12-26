using Morion.Graphics.Imaging;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

internal static class PsdPixelAssembly
{
    public static bool TryAssembleNativeAndConvert(
        ReadOnlySpan<byte> planarData,
        int planeStrideBytes,
        int planeCount,
        int width,
        int height,
        int bitsPerChannel,
        PsdColorMode colorMode,
        ColorSpace colorSpace,
        ReadOnlySpan<byte> palette768,
        int transparencyPaletteIdx,
        bool hasAlphaChannel,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo outInfo,
        [NotNullWhen(false)] out string? error)
    {
        outInfo = default;
        PixelFormat nativeFmt = SelectNativeFormat(bitsPerChannel, colorMode, hasAlphaChannel);
        AlphaType alphaType = (hasAlphaChannel && nativeFmt is not (PixelFormat.Gray8 or PixelFormat.Gray16))
            ? AlphaType.Unpremultiplied
            : AlphaType.Opaque;
        var nativeInfo = new PixmapInfo(width, height, nativeFmt, alphaType, colorSpace);
        PixelFormat finalFmt = targetFormat ?? nativeFmt;
        var finalInfo = nativeInfo with
        {
            Format = finalFmt,
            AlphaType = finalFmt is PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.Rgb565 or PixelFormat.Rgb888 or PixelFormat.Rgb888x or PixelFormat.Rgb161616
                ? AlphaType.Opaque
                : alphaType
        };

        int minFinalRow = checked(width * finalInfo.BytesPerPixel);
        int dstStride = destinationRowBytes <= 0 ? minFinalRow : destinationRowBytes;
        if (dstStride < minFinalRow)
        {
            error = $"INVALID_ROW_STRIDE: {dstStride} < {minFinalRow}.";
            return false;
        }
        long requiredDst = ((long)(height - 1) * dstStride) + minFinalRow;
        if (destination.Length < requiredDst)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {requiredDst} bytes, got {destination.Length}.";
            return false;
        }

        if (finalFmt == nativeFmt)
        {
            if (!TryWriteNativeRows(planarData, planeStrideBytes, planeCount, width, height, bitsPerChannel, colorMode, palette768, transparencyPaletteIdx, hasAlphaChannel, nativeFmt, destination, dstStride, out error))
                return false;
            outInfo = finalInfo;
            return true;
        }

        int nativeRowBytes = checked(width * nativeInfo.BytesPerPixel);
        int nativeTotal = checked(nativeRowBytes * height);
        byte[] rented = ArrayPool<byte>.Shared.Rent(nativeTotal);
        try
        {
            if (!TryWriteNativeRows(planarData, planeStrideBytes, planeCount, width, height, bitsPerChannel, colorMode, palette768, transparencyPaletteIdx, hasAlphaChannel, nativeFmt, rented.AsSpan(0, nativeTotal), nativeRowBytes, out error))
                return false;
            PixelConverter.Convert(rented.AsSpan(0, nativeTotal), in nativeInfo, destination, in finalInfo, nativeRowBytes, dstStride);
            outInfo = finalInfo;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static PixelFormat SelectNativeFormat(int depth, PsdColorMode mode, bool hasAlpha)
    {
        if (depth == 32) return PixelFormat.RgbaF32;
        if (depth == 16)
            return (mode is PsdColorMode.Grayscale or PsdColorMode.Duotone && !hasAlpha) ? PixelFormat.Gray16 : PixelFormat.Rgba16161616;
        if (mode is PsdColorMode.Grayscale or PsdColorMode.Duotone or PsdColorMode.Bitmap && !hasAlpha)
            return PixelFormat.Gray8;
        return PixelFormat.Rgba8888;
    }

    private static bool TryWriteNativeRows(
        ReadOnlySpan<byte> planar, int planeSize, int planeCount,
        int width, int height, int depth, PsdColorMode mode,
        ReadOnlySpan<byte> pal768, int transIdx, bool hasAlpha,
        PixelFormat nativeFmt, Span<byte> dst, int dstStride,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        int rowBytes = PsdChannelCompression.GetScanlineByteLength(width, depth);

        if (depth == 1)
        {
            ReadOnlySpan<byte> p0 = planar[..planeSize];
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> sRow = p0.Slice(y * rowBytes, rowBytes);
                Span<byte> dRow = dst.Slice(y * dstStride);
                for (int x = 0; x < width; x++)
                {
                    bool isBlack = ((sRow[x >> 3] >> (7 - (x & 7))) & 1) != 0;
                    byte v = isBlack ? (byte)0 : (byte)255;
                    if (nativeFmt == PixelFormat.Gray8) dRow[x] = v;
                    else { int di = x * 4; dRow[di] = v; dRow[di + 1] = v; dRow[di + 2] = v; dRow[di + 3] = 255; }
                }
            }
            return true;
        }

        if (depth == 8)
        {
            return TryWrite8BitRows(planar, planeSize, planeCount, width, height, mode, pal768, transIdx, hasAlpha, nativeFmt, dst, dstStride, out error);
        }

        if (depth == 16)
        {
            return TryWrite16BitRows(planar, planeSize, planeCount, width, height, mode, hasAlpha, nativeFmt, dst, dstStride, out error);
        }

        if (depth == 32)
        {
            return TryWrite32BitFloatRows(planar, planeSize, planeCount, width, height, mode, hasAlpha, dst, dstStride, out error);
        }

        error = $"PSD_UNSUPPORTED_DEPTH: {depth}";
        return false;
    }

    private static bool TryWrite8BitRows(
        ReadOnlySpan<byte> planar, int planeSize, int planeCount,
        int width, int height, PsdColorMode mode,
        ReadOnlySpan<byte> pal768, int transIdx, bool hasAlpha,
        PixelFormat nativeFmt, Span<byte> dst, int dstStride,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        ReadOnlySpan<byte> c0 = planar[..planeSize];
        ReadOnlySpan<byte> c1 = planeCount >= 2 ? planar.Slice(planeSize, planeSize) : [];
        ReadOnlySpan<byte> c2 = planeCount >= 3 ? planar.Slice(planeSize * 2, planeSize) : [];
        ReadOnlySpan<byte> c3 = planeCount >= 4 ? planar.Slice(planeSize * 3, planeSize) : [];
        ReadOnlySpan<byte> c4 = planeCount >= 5 ? planar.Slice(planeSize * 4, planeSize) : [];

        for (int y = 0; y < height; y++)
        {
            int ro = y * width;
            Span<byte> dRow = dst.Slice(y * dstStride);

            switch (mode)
            {
                case PsdColorMode.Grayscale:
                case PsdColorMode.Duotone:
                    if (nativeFmt == PixelFormat.Gray8)
                    {
                        c0.Slice(ro, width).CopyTo(dRow[..width]);
                    }
                    else
                    {
                        for (int x = 0; x < width; x++)
                        {
                            byte g = c0[ro + x];
                            byte a = (hasAlpha && !c1.IsEmpty) ? c1[ro + x] : (byte)255;
                            int di = x * 4;
                            dRow[di] = g; dRow[di + 1] = g; dRow[di + 2] = g; dRow[di + 3] = a;
                        }
                    }
                    break;

                case PsdColorMode.Indexed:
                    if (pal768.Length < 768) { error = "PSD_INDEXED_PALETTE_INVALID"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        int idx = c0[ro + x];
                        int di = x * 4;
                        dRow[di] = pal768[idx];
                        dRow[di + 1] = pal768[256 + idx];
                        dRow[di + 2] = pal768[512 + idx];
                        dRow[di + 3] = idx == transIdx ? (byte)0 : (byte)255;
                    }
                    break;

                case PsdColorMode.Rgb:
                    if (planeCount < 3) { error = "PSD_RGB_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        int di = x * 4;
                        dRow[di] = c0[ro + x];
                        dRow[di + 1] = c1[ro + x];
                        dRow[di + 2] = c2[ro + x];
                        dRow[di + 3] = (hasAlpha && !c3.IsEmpty) ? c3[ro + x] : (byte)255;
                    }
                    break;

                case PsdColorMode.Cmyk:
                    if (planeCount < 4) { error = "PSD_CMYK_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        // Photoshop CMYK 儲存為反相油墨值：255 = 無油墨（白），0 = 100% 滿版油墨
                        int ic = c0[ro + x], im = c1[ro + x], iy = c2[ro + x], ik = c3[ro + x];
                        int di = x * 4;
                        dRow[di] = (byte)((ic * ik + 127) / 255);
                        dRow[di + 1] = (byte)((im * ik + 127) / 255);
                        dRow[di + 2] = (byte)((iy * ik + 127) / 255);
                        dRow[di + 3] = (hasAlpha && !c4.IsEmpty) ? c4[ro + x] : (byte)255;
                    }
                    break;

                case PsdColorMode.Lab:
                    if (planeCount < 3) { error = "PSD_LAB_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        LabToSrgb(c0[ro + x] * (100f / 255f), c1[ro + x] - 128f, c2[ro + x] - 128f, out byte lr, out byte lg, out byte lb);
                        int di = x * 4;
                        dRow[di] = lr; dRow[di + 1] = lg; dRow[di + 2] = lb;
                        dRow[di + 3] = (hasAlpha && !c3.IsEmpty) ? c3[ro + x] : (byte)255;
                    }
                    break;

                default:
                    error = $"PSD_UNSUPPORTED_COLOR_MODE: {mode}";
                    return false;
            }
        }
        return true;
    }

    private static bool TryWrite16BitRows(
        ReadOnlySpan<byte> planar, int planeSize, int planeCount,
        int width, int height, PsdColorMode mode, bool hasAlpha,
        PixelFormat nativeFmt, Span<byte> dst, int dstStride,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        int srcRowBytes = width * 2;
        ReadOnlySpan<byte> c0 = planar[..planeSize];
        ReadOnlySpan<byte> c1 = planeCount >= 2 ? planar.Slice(planeSize, planeSize) : [];
        ReadOnlySpan<byte> c2 = planeCount >= 3 ? planar.Slice(planeSize * 2, planeSize) : [];
        ReadOnlySpan<byte> c3 = planeCount >= 4 ? planar.Slice(planeSize * 3, planeSize) : [];
        ReadOnlySpan<byte> c4 = planeCount >= 5 ? planar.Slice(planeSize * 4, planeSize) : [];

        for (int y = 0; y < height; y++)
        {
            int ro = y * srcRowBytes;
            Span<byte> dRow = dst.Slice(y * dstStride);

            switch (mode)
            {
                case PsdColorMode.Grayscale:
                case PsdColorMode.Duotone:
                    if (nativeFmt == PixelFormat.Gray16)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            ushort g = BinaryPrimitives.ReadUInt16BigEndian(c0.Slice(ro + (x * 2), 2));
                            BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(x * 2, 2), g);
                        }
                    }
                    else
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int sx = ro + (x * 2), di = x * 8;
                            ushort g = BinaryPrimitives.ReadUInt16BigEndian(c0.Slice(sx, 2));
                            ushort a = (hasAlpha && !c1.IsEmpty) ? BinaryPrimitives.ReadUInt16BigEndian(c1.Slice(sx, 2)) : ushort.MaxValue;
                            BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di, 2), g);
                            BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 2, 2), g);
                            BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 4, 2), g);
                            BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 6, 2), a);
                        }
                    }
                    break;

                case PsdColorMode.Rgb:
                    if (planeCount < 3) { error = "PSD_RGB16_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        int sx = ro + (x * 2), di = x * 8;
                        ushort r = BinaryPrimitives.ReadUInt16BigEndian(c0.Slice(sx, 2));
                        ushort g = BinaryPrimitives.ReadUInt16BigEndian(c1.Slice(sx, 2));
                        ushort b = BinaryPrimitives.ReadUInt16BigEndian(c2.Slice(sx, 2));
                        ushort a = (hasAlpha && !c3.IsEmpty) ? BinaryPrimitives.ReadUInt16BigEndian(c3.Slice(sx, 2)) : ushort.MaxValue;
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di, 2), r);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 2, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 4, 2), b);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 6, 2), a);
                    }
                    break;

                case PsdColorMode.Cmyk:
                    if (planeCount < 4) { error = "PSD_CMYK16_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        int sx = ro + (x * 2), di = x * 8;
                        ulong ic = BinaryPrimitives.ReadUInt16BigEndian(c0.Slice(sx, 2));
                        ulong im = BinaryPrimitives.ReadUInt16BigEndian(c1.Slice(sx, 2));
                        ulong iy = BinaryPrimitives.ReadUInt16BigEndian(c2.Slice(sx, 2));
                        ulong ik = BinaryPrimitives.ReadUInt16BigEndian(c3.Slice(sx, 2));
                        ushort a = (hasAlpha && !c4.IsEmpty) ? BinaryPrimitives.ReadUInt16BigEndian(c4.Slice(sx, 2)) : ushort.MaxValue;
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di, 2), (ushort)((ic * ik + 32767UL) / 65535UL));
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 2, 2), (ushort)((im * ik + 32767UL) / 65535UL));
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 4, 2), (ushort)((iy * ik + 32767UL) / 65535UL));
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 6, 2), a);
                    }
                    break;

                case PsdColorMode.Lab:
                    if (planeCount < 3) { error = "PSD_LAB16_CHANNELS_MISSING"; return false; }
                    for (int x = 0; x < width; x++)
                    {
                        int sx = ro + (x * 2), di = x * 8;
                        float l = BinaryPrimitives.ReadUInt16BigEndian(c0.Slice(sx, 2)) * (100f / 65280f);
                        float la = (BinaryPrimitives.ReadUInt16BigEndian(c1.Slice(sx, 2)) / 256f) - 128f;
                        float lb = (BinaryPrimitives.ReadUInt16BigEndian(c2.Slice(sx, 2)) / 256f) - 128f;
                        LabToSrgb16(l, la, lb, out ushort r16, out ushort g16, out ushort b16);
                        ushort a = (hasAlpha && !c3.IsEmpty) ? BinaryPrimitives.ReadUInt16BigEndian(c3.Slice(sx, 2)) : ushort.MaxValue;
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di, 2), r16);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 2, 2), g16);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 4, 2), b16);
                        BinaryPrimitives.WriteUInt16LittleEndian(dRow.Slice(di + 6, 2), a);
                    }
                    break;

                default:
                    error = $"PSD_UNSUPPORTED_COLOR_MODE_16: {mode}";
                    return false;
            }
        }
        return true;
    }

    private static bool TryWrite32BitFloatRows(
        ReadOnlySpan<byte> planar, int planeSize, int planeCount,
        int width, int height, PsdColorMode mode, bool hasAlpha,
        Span<byte> dst, int dstStride, [NotNullWhen(false)] out string? error)
    {
        error = null;
        int srcRowBytes = width * 4;
        ReadOnlySpan<byte> c0 = planar[..planeSize];
        ReadOnlySpan<byte> c1 = planeCount >= 2 ? planar.Slice(planeSize, planeSize) : [];
        ReadOnlySpan<byte> c2 = planeCount >= 3 ? planar.Slice(planeSize * 2, planeSize) : [];
        ReadOnlySpan<byte> c3 = planeCount >= 4 ? planar.Slice(planeSize * 3, planeSize) : [];

        for (int y = 0; y < height; y++)
        {
            int ro = y * srcRowBytes;
            Span<byte> dRow = dst.Slice(y * dstStride);

            if (mode is PsdColorMode.Grayscale or PsdColorMode.Duotone)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = ro + (x * 4), di = x * 16;
                    float g = BinaryPrimitives.ReadSingleBigEndian(c0.Slice(sx, 4));
                    float a = (hasAlpha && !c1.IsEmpty) ? BinaryPrimitives.ReadSingleBigEndian(c1.Slice(sx, 4)) : 1f;
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 8, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 12, 4), a);
                }
            }
            else if (mode == PsdColorMode.Rgb && planeCount >= 3)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = ro + (x * 4), di = x * 16;
                    float r = BinaryPrimitives.ReadSingleBigEndian(c0.Slice(sx, 4));
                    float g = BinaryPrimitives.ReadSingleBigEndian(c1.Slice(sx, 4));
                    float b = BinaryPrimitives.ReadSingleBigEndian(c2.Slice(sx, 4));
                    float a = (hasAlpha && !c3.IsEmpty) ? BinaryPrimitives.ReadSingleBigEndian(c3.Slice(sx, 4)) : 1f;
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di, 4), r);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 8, 4), b);
                    BinaryPrimitives.WriteSingleLittleEndian(dRow.Slice(di + 12, 4), a);
                }
            }
            else
            {
                error = $"PSD_UNSUPPORTED_COLOR_MODE_32: {mode}";
                return false;
            }
        }
        return true;
    }

    private static void LabToSrgb(float l, float a, float b, out byte r8, out byte g8, out byte b8)
    {
        float fy = (l + 16f) / 116f;
        float fx = (a / 500f) + fy;
        float fz = fy - (b / 200f);

        float x = 0.96422f * LabInvF(fx);
        float y = 1.00000f * LabInvF(fy);
        float z = 0.82521f * LabInvF(fz);

        // D50 XYZ -> Linear sRGB (Bradford adapted matrix)
        float lr = (3.1338561f * x) - (1.6168667f * y) - (0.4906146f * z);
        float lg = (-0.9787684f * x) + (1.9161415f * y) + (0.0334540f * z);
        float lb = (0.0719453f * x) - (0.2289914f * y) + (1.4052427f * z);

        r8 = LinearToSrgbByte(lr);
        g8 = LinearToSrgbByte(lg);
        b8 = LinearToSrgbByte(lb);
    }

    private static float LabInvF(float t) =>
        t > (6f / 29f) ? t * t * t : 3f * (6f / 29f) * (6f / 29f) * (t - (4f / 29f));

    private static void LabToSrgb16(float l, float a, float b, out ushort r16, out ushort g16, out ushort b16)
    {
        float fy = (l + 16f) / 116f;
        float fx = (a / 500f) + fy;
        float fz = fy - (b / 200f);

        float x = 0.96422f * LabInvF(fx);
        float y = 1.00000f * LabInvF(fy);
        float z = 0.82521f * LabInvF(fz);

        float lr = (3.1338561f * x) - (1.6168667f * y) - (0.4906146f * z);
        float lg = (-0.9787684f * x) + (1.9161415f * y) + (0.0334540f * z);
        float lb = (0.0719453f * x) - (0.2289914f * y) + (1.4052427f * z);

        r16 = LinearToSrgbU16(lr);
        g16 = LinearToSrgbU16(lg);
        b16 = LinearToSrgbU16(lb);
    }

    private static ushort LinearToSrgbU16(float v)
    {
        v = Math.Clamp(v, 0f, 1f);
        float s = v <= 0.0031308f ? 12.92f * v : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
        return (ushort)Math.Clamp((int)MathF.Round(s * 65535f), 0, 65535);
    }

    private static byte LinearToSrgbByte(float v)
    {
        v = Math.Clamp(v, 0f, 1f);
        float s = v <= 0.0031308f ? 12.92f * v : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }
}
