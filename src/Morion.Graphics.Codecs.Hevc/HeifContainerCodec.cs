using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// HEIF / HEIC 容器編解碼橋接層：負責 ISOBMFF 拆包／封裝（<c>hvcC</c>、<c>colr</c>、<c>grid</c>、<c>auxl</c> Alpha、<c>clap</c>/<c>irot</c>/<c>imir</c>），
/// 將純 H.265 NAL 位元流委派給 <see cref="HevcDecoderSession"/> 與 <see cref="HevcSpecIntraEncoder"/>。
/// </summary>
internal static class HeifContainerCodec
{
    public static byte[] EncodeHeic(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90)
    {
        HevcSpecIntraEncoder.EncodedMeta main = HevcSpecIntraEncoder.EncodeRgba(rgba, width, height, quality);

        bool hasAlpha = false;
        for (int i = 3; i < width * height * 4; i += 4)
        {
            if (rgba[i] != 255) { hasAlpha = true; break; }
        }

        byte[]? alphaPayload = null;
        byte[]? alphaHvcC = null;
        if (hasAlpha)
        {
            HevcSpecIntraEncoder.EncodedMeta alpha = HevcSpecIntraEncoder.EncodeAlphaMonochrome(rgba, width, height);
            alphaPayload = alpha.PrimaryBitStream;
            alphaHvcC = alpha.HvcC;
        }

        return IsoBmffContainer.BuildSingleItemContainer(
            majorBrand: "heic",
            compatBrand: "heic",
            itemType: "hvc1",
            configBoxTag: "hvcC",
            configPayload: main.HvcC,
            width: width,
            height: height,
            primaryPayload: main.PrimaryBitStream,
            alphaPayload: alphaPayload,
            alphaConfigPayload: alphaHvcC,
            writeNclxColr: true,
            colorPrimaries: main.ColorPrimaries,
            transferCharacteristics: main.TransferCharacteristics,
            matrixCoefficients: main.MatrixCoefficients,
            fullRange: main.FullRange);
    }

    public static bool TryDecodeHeif(ReadOnlySpan<byte> heifBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (!IsoBmffContainer.TryParse(heifBytes, out IsoBmffParsedItem? item))
            return false;

        if (item.PrimaryItemType is "grid" && item.Grid is not null && item.Grid.Tiles.Count > 0)
            return TryDecodeGrid(item, out image);

        if (item.PrimaryBitstream.Length == 0)
            return false;

        using var session = new HevcDecoderSession();
        ReadOnlySpan<byte> hvcC = item.CodecConfig is null ? ReadOnlySpan<byte>.Empty : item.CodecConfig.AsSpan();
        if (!session.TryDecodeAccessUnit(item.PrimaryBitstream, out HevcFrameBuffer? frame, hvcC) || frame is null)
            return false;

        RgbaImage main = HevcColorConverter.ToRgba(frame, item.MatrixCoefficients, item.FullRange, item.HasColr);
        if (item.AlphaBitstream is { Length: > 0 })
            main = TryApplyAlpha(main, item.AlphaBitstream, item.AlphaCodecConfig);

        IsoBmffCleanAperture? effectiveClap = ResolveEffectiveClap(frame.Sps, main.Width, main.Height, item);
        image = IsoBmffGridHelper.ApplyPostTransforms(main, effectiveClap, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    private static bool TryDecodeGrid(IsoBmffParsedItem item, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        IsoBmffImageGrid grid = item.Grid!;
        if (!IsoBmffGridHelper.TryStitchTiles(grid, tile =>
        {
            using var session = new HevcDecoderSession();
            ReadOnlySpan<byte> hvcC = tile.CodecConfig is null ? ReadOnlySpan<byte>.Empty : tile.CodecConfig.AsSpan();
            if (!session.TryDecodeAccessUnit(tile.Bitstream, out HevcFrameBuffer? tf, hvcC) || tf is null)
                return null;
            RgbaImage tileImg = HevcColorConverter.ToRgba(tf, item.MatrixCoefficients, item.FullRange, item.HasColr);
            // Crop ONLY to the tile's own ISPE dimensions when the coded SPS is CTU-padded (never to ceil(outW/cols)!).
            if (tile.Width > 0 && tile.Height > 0 && (tileImg.Width > tile.Width || tileImg.Height > tile.Height))
            {
                int cw = Math.Min(tileImg.Width, tile.Width);
                int ch = Math.Min(tileImg.Height, tile.Height);
                byte[] cropped = new byte[cw * ch * 4];
                for (int y = 0; y < ch; y++)
                    tileImg.RgbaPixels.AsSpan(y * tileImg.Width * 4, cw * 4).CopyTo(cropped.AsSpan(y * cw * 4, cw * 4));
                tileImg = new RgbaImage(cw, ch, cropped, tileImg.HasNonOpaqueAlpha);
            }
            return IsoBmffGridHelper.ApplyPostTransforms(tileImg, null, tile.RotationDegrees, tile.MirrorAxis);
        }, out RgbaImage? stitched) || stitched is null)
        {
            return false;
        }

        if (item.AlphaBitstream is { Length: > 0 })
            stitched = TryApplyAlpha(stitched, item.AlphaBitstream, item.AlphaCodecConfig);

        image = IsoBmffGridHelper.ApplyPostTransforms(stitched, item.CleanAperture, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    public static bool TryDecodeHeifPixmap(ReadOnlySpan<byte> heifBytes, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? pixmap)
    {
        pixmap = null;
        if (!IsoBmffContainer.TryParse(heifBytes, out IsoBmffParsedItem? item))
            return false;

        if (item.PrimaryItemType is "grid" && item.Grid is not null && item.Grid.Tiles.Count > 0)
        {
            if (!TryDecodeGrid(item, out RgbaImage? gridImg) || gridImg is null)
                return false;
            Pixmap gridPm = Pixmap.FromRgbaImage(gridImg);
            pixmap = targetFormat.HasValue && targetFormat.Value != gridPm.Info.Format
                ? gridPm.ConvertTo(gridPm.Info with { Format = targetFormat.Value })
                : gridPm;
            return true;
        }

        if (item.PrimaryBitstream.Length == 0)
            return false;

        using var session = new HevcDecoderSession();
        ReadOnlySpan<byte> hvcC = item.CodecConfig is null ? ReadOnlySpan<byte>.Empty : item.CodecConfig.AsSpan();
        if (!session.TryDecodeAccessUnit(item.PrimaryBitstream, out HevcFrameBuffer? frame, hvcC) || frame is null)
            return false;

        PixelFormat? preAlphaFmt = item.AlphaBitstream is { Length: > 0 } ? PixelFormat.Rgba16161616 : targetFormat;
        Pixmap mainPm = HevcColorConverter.ToPixmap(frame, item.MatrixCoefficients, item.FullRange, item.HasColr, preAlphaFmt);
        if (item.AlphaBitstream is { Length: > 0 })
        {
            using var alphaSession = new HevcDecoderSession();
            ReadOnlySpan<byte> cfg = item.AlphaCodecConfig is null ? ReadOnlySpan<byte>.Empty : item.AlphaCodecConfig.AsSpan();
            if (alphaSession.TryDecodeAccessUnit(item.AlphaBitstream, out HevcFrameBuffer? alphaFrame, cfg) && alphaFrame is not null)
                mainPm = HevcColorConverter.ApplyAsAlphaToPixmap(alphaFrame, mainPm, fallbackFullRange: true);
            if (targetFormat.HasValue && targetFormat.Value != mainPm.Info.Format)
                mainPm = mainPm.ConvertTo(mainPm.Info with { Format = targetFormat.Value });
        }

        IsoBmffCleanAperture? effectiveClap = ResolveEffectiveClap(frame.Sps, mainPm.Width, mainPm.Height, item);
        pixmap = IsoBmffGridHelper.ApplyPostTransforms(mainPm, effectiveClap, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    private static RgbaImage TryApplyAlpha(RgbaImage target, ReadOnlySpan<byte> alphaBitstream, byte[]? alphaHvcC)
    {
        using var alphaSession = new HevcDecoderSession();
        ReadOnlySpan<byte> cfg = alphaHvcC is null ? ReadOnlySpan<byte>.Empty : alphaHvcC.AsSpan();
        if (alphaSession.TryDecodeAccessUnit(alphaBitstream, out HevcFrameBuffer? alphaFrame, cfg) && alphaFrame is not null)
            return HevcColorConverter.ApplyAsAlpha(alphaFrame, target, fallbackFullRange: true);
        return target;
    }

    /// <summary>
    /// 避免 SPS conformance window 與 ISOBMFF <c>clap</c> 雙重裁切：
    /// 若 SPS 已裁切至目標 <c>clap</c> 尺寸（或小於 <c>ispe</c> 原始尺寸），則不再重複套用 <c>clap</c>。
    /// </summary>
    internal static IsoBmffCleanAperture? ResolveEffectiveClap(
        HevcSps sps, int decodedW, int decodedH, IsoBmffParsedItem item)
    {
        if (item.CleanAperture is not { } clap)
            return null;
        if (sps.ConformanceWindowFlag && decodedW == clap.Width && decodedH == clap.Height)
            return null;
        if (sps.ConformanceWindowFlag && item.Width == sps.Width && item.Height == sps.Height &&
            (decodedW < sps.Width || decodedH < sps.Height))
        {
            return null;
        }
        return clap;
    }
}
