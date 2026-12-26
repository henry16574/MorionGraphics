using Morion.Graphics.Imaging;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

/// <summary>
/// 純託管、零外部依賴且相容 NativeAOT 之 Adobe Photoshop (PSD v1 / PSB v2) 編解碼器：
/// 支援 1/8/16/32-bit 色深、Bitmap / Grayscale / Indexed / RGB / CMYK / Lab 色彩模式、
/// Raw / PackBits RLE / ZIP / ZIP 水平預測四種壓縮、多圖層檢視與單獨抽離解碼，以及無損單圖／多圖層編碼。
/// </summary>
public static class PsdCodec
{
    public static bool IsPsd(ReadOnlySpan<byte> data) => PsdParser.IsPsd(data);

    /// <summary>零像素解碼讀取 PSD / PSB 文件畫布屬性、ICC 色彩空間、DPI 與完整圖層清單。</summary>
    public static bool TryReadDocumentInfo(
        ReadOnlySpan<byte> psdBytes,
        [NotNullWhen(true)] out PsdDocumentInfo? documentInfo,
        [NotNullWhen(false)] out string? error)
    {
        documentInfo = null;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: true, out PsdParsedContainer? c, out error))
            return false;

        var layerInfos = new PsdLayerInfo[c.Layers.Length];
        for (int i = 0; i < c.Layers.Length; i++)
            layerInfos[i] = c.Layers[i].Info;

        documentInfo = new PsdDocumentInfo(
            c.IsPsb, c.Width, c.Height, c.Channels, c.BitsPerChannel,
            c.ColorMode, c.ColorSpace, c.HorizontalDpi, c.VerticalDpi,
            c.HasEffectiveAlpha, layerInfos);
        return true;
    }

    /// <summary>零輸出陣列配置：將 PSD / PSB 直接解碼至呼叫端任意 <see cref="PixelFormat"/> 與自訂列跨距之 <paramref name="destination"/>（保留 16-bit / 32-bit Float 原生精度）。</summary>
    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> psdBytes,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0,
        bool preferLayerComposite = false)
    {
        info = default;
        bool needLayers = preferLayerComposite;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: needLayers, out PsdParsedContainer? c, out error))
            return false;

        if ((long)c.Width * c.Height > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {c.Width}x{c.Height} exceeds MaxPixelCount ({RgbaImage.MaxPixelCount}).";
            return false;
        }

        if (preferLayerComposite)
        {
            if (c.Layers.Length > 0)
                return PsdLayerCompositor.TryCompositeLayersInto(psdBytes, c, destination, targetFormat, destinationRowBytes, out info, out error);
        }

        return TryDecodePixmapIntoCore(psdBytes, c, needLayers, destination, targetFormat, destinationRowBytes, preferLayerComposite, out info, out error);
    }

    private static bool TryDecodePixmapIntoCore(
        ReadOnlySpan<byte> psdBytes,
        PsdParsedContainer c,
        bool hasParsedLayers,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        bool preferLayerComposite,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error)
    {
        info = default;
        if ((long)c.Width * c.Height > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {c.Width}x{c.Height} exceeds MaxPixelCount ({RgbaImage.MaxPixelCount}).";
            return false;
        }

        PixelFormat preFmt = targetFormat ?? c.RecommendedFormat;
        var preInfo = new PixmapInfo(c.Width, c.Height, preFmt, c.HasEffectiveAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, c.ColorSpace);
        if (!PixelConverter.TryValidateSpan(in preInfo, destinationRowBytes, destination.Length, isDecode: true, out _, out error))
            return false;

        if (preferLayerComposite && c.Layers.Length > 0)
            return PsdLayerCompositor.TryCompositeLayersInto(psdBytes, c, destination, targetFormat, destinationRowBytes, out info, out error);

        if (c.MergedImageLength >= 2)
        {
            if (TryDecodeMergedSectionInto(psdBytes, c, destination, targetFormat, destinationRowBytes, out info, out string? mergedErr))
                return true;

            if (mergedErr.StartsWith("DECODE_BUFFER_TOO_SMALL:", StringComparison.Ordinal) ||
                mergedErr.StartsWith("INVALID_ROW_STRIDE:", StringComparison.Ordinal))
            {
                error = mergedErr;
                return false;
            }

            // 若合併預覽區省略或為空且檔案內含圖層，自動退回即時合成可見圖層
            if (!hasParsedLayers && PsdParser.TryParseContainer(psdBytes, parseLayers: true, out PsdParsedContainer? withLayers, out _) && withLayers.Layers.Length > 0)
            {
                if (PsdLayerCompositor.TryCompositeLayersInto(psdBytes, withLayers, destination, targetFormat, destinationRowBytes, out info, out error))
                    return true;
            }

            error = mergedErr;
            return false;
        }

        if (!hasParsedLayers && PsdParser.TryParseContainer(psdBytes, parseLayers: true, out PsdParsedContainer? fallbackContainer, out error) && fallbackContainer.Layers.Length > 0)
            return PsdLayerCompositor.TryCompositeLayersInto(psdBytes, fallbackContainer, destination, targetFormat, destinationRowBytes, out info, out error);

        error = "PSD_NO_IMAGE_DATA: Neither merged image section nor decodable layers exist.";
        return false;
    }

    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> psdBytes,
        [NotNullWhen(true)] out Pixmap? pixmap,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        bool preferLayerComposite = false)
    {
        pixmap = null;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: preferLayerComposite, out PsdParsedContainer? c, out error))
            return false;
        if ((long)c.Width * c.Height > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {c.Width}x{c.Height} exceeds MaxPixelCount.";
            return false;
        }

        PixelFormat fmt = targetFormat ?? c.RecommendedFormat;
        AlphaType alpha = c.HasEffectiveAlpha && fmt is not (PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.Rgb565 or PixelFormat.Rgb888 or PixelFormat.Rgb888x or PixelFormat.Rgb161616)
            ? AlphaType.Unpremultiplied
            : AlphaType.Opaque;
        var allocInfo = new PixmapInfo(c.Width, c.Height, fmt, alpha, c.ColorSpace);
        var allocated = Pixmap.Allocate(allocInfo);
        if (!TryDecodePixmapIntoCore(psdBytes, c, preferLayerComposite, allocated.Span, fmt, allocated.RowBytes, preferLayerComposite, out PixmapInfo actualInfo, out error))
            return false;

        pixmap = actualInfo == allocated.Info ? allocated : new Pixmap(actualInfo, allocated.PixelMemory, allocated.RowBytes);
        return true;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> psdBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        [NotNullWhen(false)] out string? error,
        bool preferLayerComposite = false)
    {
        image = null;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: preferLayerComposite, out PsdParsedContainer? c, out error))
            return false;
        if ((long)c.Width * c.Height > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {c.Width}x{c.Height} exceeds MaxPixelCount.";
            return false;
        }

        byte[] rgba = new byte[checked(c.Width * c.Height * 4)];
        if (!TryDecodePixmapIntoCore(psdBytes, c, preferLayerComposite, rgba, PixelFormat.Rgba8888, c.Width * 4, preferLayerComposite, out _, out error))
            return false;

        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, c.Width, c.Height);
        image = new RgbaImage(c.Width, c.Height, rgba, hasAlpha);
        return true;
    }

    public static bool TryDecodeInto(
        ReadOnlySpan<byte> psdBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error,
        bool preferLayerComposite = false)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: preferLayerComposite, out PsdParsedContainer? c, out error))
            return false;

        if ((long)c.Width * c.Height > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {c.Width}x{c.Height} exceeds MaxPixelCount ({RgbaImage.MaxPixelCount}).";
            return false;
        }

        width = c.Width;
        height = c.Height;
        int need = checked(width * height * 4);
        if (destinationRgba.Length < need)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {destinationRgba.Length}.";
            return false;
        }
        if (!TryDecodePixmapIntoCore(psdBytes, c, preferLayerComposite, destinationRgba[..need], PixelFormat.Rgba8888, width * 4, preferLayerComposite, out _, out error))
            return false;

        hasNonOpaqueAlpha = RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba[..need], width, height);
        return true;
    }

    /// <summary>零配置解碼指定索引之單一 PSD / PSB 圖層像素至 <paramref name="destination"/>（保留圖層原始高色深）。</summary>
    public static bool TryDecodeLayerPixmapInto(
        ReadOnlySpan<byte> psdBytes,
        int layerIndex,
        Span<byte> destination,
        out PixmapInfo info,
        out PsdLayerInfo layerInfo,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0,
        bool applyLayerMask = true)
    {
        info = default;
        layerInfo = default;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: true, out PsdParsedContainer? c, out error))
            return false;
        return PsdLayerCompositor.TryDecodeSingleLayerInto(
            psdBytes, c, layerIndex, applyLayerMask, destination, targetFormat, destinationRowBytes, out info, out layerInfo, out error);
    }

    public static bool TryDecodeLayerPixmap(
        ReadOnlySpan<byte> psdBytes,
        int layerIndex,
        [NotNullWhen(true)] out Pixmap? layerPixmap,
        out PsdLayerInfo layerInfo,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        bool applyLayerMask = true)
    {
        layerPixmap = null;
        layerInfo = default;
        if (!PsdParser.TryParseContainer(psdBytes, parseLayers: true, out PsdParsedContainer? c, out error))
            return false;
        if ((uint)layerIndex >= (uint)c.Layers.Length)
        {
            error = $"PSD_LAYER_INDEX_OUT_OF_RANGE: {layerIndex}";
            return false;
        }

        layerInfo = c.Layers[layerIndex].Info;
        if (layerInfo.Bounds.IsEmpty)
        {
            error = "PSD_LAYER_EMPTY_BOUNDS";
            return false;
        }

        PixelFormat fmt = targetFormat ?? (c.BitsPerChannel == 32 ? PixelFormat.RgbaF32 : c.BitsPerChannel == 16 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
        var pm = Pixmap.Allocate(new PixmapInfo(layerInfo.Bounds.Width, layerInfo.Bounds.Height, fmt, AlphaType.Unpremultiplied, c.ColorSpace));
        if (!PsdLayerCompositor.TryDecodeSingleLayerInto(psdBytes, c, layerIndex, applyLayerMask, pm.Span, fmt, pm.RowBytes, out PixmapInfo actual, out layerInfo, out error))
            return false;

        layerPixmap = actual == pm.Info ? pm : new Pixmap(actual, pm.PixelMemory, pm.RowBytes);
        return true;
    }

    public static bool TryDecodeLayer(
        ReadOnlySpan<byte> psdBytes,
        int layerIndex,
        [NotNullWhen(true)] out RgbaImage? layerImage,
        out PsdLayerInfo layerInfo,
        [NotNullWhen(false)] out string? error,
        bool applyLayerMask = true)
    {
        layerImage = null;
        layerInfo = default;
        if (!TryDecodeLayerPixmap(psdBytes, layerIndex, out Pixmap? pm, out layerInfo, out error, PixelFormat.Rgba8888, applyLayerMask))
            return false;

        byte[] rgba = pm.Span.ToArray();
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, pm.Width, pm.Height);
        layerImage = new RgbaImage(pm.Width, pm.Height, rgba, hasAlpha);
        return true;
    }

    public static byte[] Encode(RgbaImage image, in PsdEncodeOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width, image.Height, PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        return PsdEncoder.EncodePixmap(image.Pixels, in info, image.Width * 4, in options);
    }

    public static byte[] Encode(ReadOnlySpan<byte> rgbaPixels, int width, int height, in PsdEncodeOptions options = default)
    {
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgbaPixels, width, height);
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        return PsdEncoder.EncodePixmap(rgbaPixels, in info, width * 4, in options);
    }

    public static byte[] Encode(Pixmap pixmap, in PsdEncodeOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return PsdEncoder.EncodePixmap(pixmap.Span, pixmap.Info, pixmap.RowBytes, in options);
    }

    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error,
        in PsdEncodeOptions options = default,
        int sourceRowBytes = 0)
    {
        bytesWritten = 0;
        if (!SoftwareCodecSpanFallback.TryValidateSource(sourcePixels, in sourceInfo, sourceRowBytes, out _, out error))
            return false;

        byte[] encoded = PsdEncoder.EncodePixmap(sourcePixels, in sourceInfo, sourceRowBytes, in options);
        if (destination.Length < encoded.Length)
        {
            error = $"ENCODE_BUFFER_TOO_SMALL: Required {encoded.Length} bytes, got {destination.Length}.";
            return false;
        }
        encoded.CopyTo(destination);
        bytesWritten = encoded.Length;
        error = null;
        return true;
    }

    /// <summary>將多個具偏移座標、混合模式、不透明度與 Unicode 名稱之 <see cref="PsdLayerInput"/> 編碼為標準多圖層 PSD / PSB 檔案。</summary>
    public static byte[] EncodeLayered(
        int canvasWidth,
        int canvasHeight,
        ReadOnlySpan<PsdLayerInput> layers,
        in PsdEncodeOptions options = default) =>
        PsdEncoder.EncodeLayered(canvasWidth, canvasHeight, layers, in options);

    private static bool TryDecodeMergedSectionInto(
        ReadOnlySpan<byte> psdBytes,
        PsdParsedContainer c,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error)
    {
        info = default;
        int neededChannels = c.ColorMode switch
        {
            PsdColorMode.Bitmap or PsdColorMode.Indexed => 1,
            PsdColorMode.Grayscale or PsdColorMode.Duotone => Math.Min(c.Channels, 2),
            PsdColorMode.Cmyk => Math.Min(c.Channels, 5),
            _ => Math.Min(c.Channels, 4)
        };
        bool hasAlphaPlane = (c.ColorMode is PsdColorMode.Grayscale or PsdColorMode.Duotone && neededChannels >= 2) ||
                             (c.ColorMode is PsdColorMode.Rgb or PsdColorMode.Lab && neededChannels >= 4) ||
                             (c.ColorMode == PsdColorMode.Cmyk && neededChannels >= 5) ||
                             (c.ColorMode == PsdColorMode.Indexed && c.TransparencyPaletteIndex >= 0);

        int rowBytes = PsdChannelCompression.GetScanlineByteLength(c.Width, c.BitsPerChannel);
        int planeBytes = checked(rowBytes * c.Height);
        int allPlanarBytes = checked(planeBytes * neededChannels);
        byte[] planarRent = ArrayPool<byte>.Shared.Rent(allPlanarBytes);
        try
        {
            ReadOnlySpan<byte> mergedSpan = psdBytes.Slice(c.MergedImageOffset, c.MergedImageLength);
            if (!PsdChannelCompression.TryDecodeMergedChannels(
                    mergedSpan, c.IsPsb, c.Width, c.Height, neededChannels, c.Channels, c.BitsPerChannel,
                    planarRent.AsSpan(0, allPlanarBytes), out error))
            {
                return false;
            }

            ReadOnlySpan<byte> pal = c.ColorMode == PsdColorMode.Indexed
                ? psdBytes.Slice(c.ColorModeDataOffset, c.ColorModeDataLength)
                : [];

            return PsdPixelAssembly.TryAssembleNativeAndConvert(
                planarRent.AsSpan(0, allPlanarBytes), planeBytes, neededChannels,
                c.Width, c.Height, c.BitsPerChannel, c.ColorMode, c.ColorSpace,
                pal, c.TransparencyPaletteIndex, hasAlphaPlane,
                destination, targetFormat, destinationRowBytes, out info, out error);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planarRent);
        }
    }
}
