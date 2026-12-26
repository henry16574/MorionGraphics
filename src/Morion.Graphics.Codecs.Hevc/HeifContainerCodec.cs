using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// HEIF / HEIC 容器編解碼橋接層：負責 ISOBMFF 拆包／封裝（<c>hvcC</c>、<c>colr</c>、<c>grid</c>、<c>auxl</c> Alpha、<c>clap</c>/<c>irot</c>/<c>imir</c>），
/// 將純 H.265 NAL 位元流委派給 <see cref="HevcDecoderSession"/> 與 <see cref="HevcSpecIntraEncoder"/>。
/// </summary>
internal static partial class HeifContainerCodec
{
    [ThreadStatic]
    private static HevcDecoderSession? t_pooledSession;

    public static byte[] EncodeHeic(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90)
    {
        _ = TryEncodeHeicCore(rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality);
        return allocated!;
    }

    public static bool TryEncodeHeicInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 90) =>
        TryEncodeHeicCore(rgba, width, height, destination, allocateArray: false, out _, out bytesWritten, quality);

    private static bool TryEncodeHeicCore(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten, int quality)
    {
        Span<byte> hvcC = stackalloc byte[384];
        Span<byte> alphaHvcC = stackalloc byte[384];
        int primaryLen = HevcSpecIntraEncoder.EncodeRgbaPooled(
            rgba, width, height, quality, hvcC, out int hvcCLen,
            out ushort cp, out ushort tc, out ushort mc, out bool fr,
            out byte[] rentedPrimary);
        byte[]? rentedAlpha = null;
        int alphaLen = 0;
        int alphaHvcCLen = 0;
        try
        {
            if (RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height))
            {
                alphaLen = HevcSpecIntraEncoder.EncodeAlphaMonochromePooled(
                    rgba, width, height, alphaHvcC, out alphaHvcCLen, out rentedAlpha);
            }

            ReadOnlySpan<byte> primarySpan = rentedPrimary.AsSpan(0, primaryLen);
            ReadOnlySpan<byte> hvcCSpan = hvcC[..hvcCLen];
            ReadOnlySpan<byte> aPaySpan = rentedAlpha is null ? default : rentedAlpha.AsSpan(0, alphaLen);
            ReadOnlySpan<byte> aCfgSpan = rentedAlpha is null ? default : alphaHvcC[..alphaHvcCLen];

            int totalLen = IsoBmffContainer.GetSingleItemContainerLength(hvcCSpan, primarySpan, aPaySpan, aCfgSpan, writeNclxColr: true);
            Span<byte> outSpan;
            if (allocateArray)
            {
                allocated = GC.AllocateUninitializedArray<byte>(totalLen);
                outSpan = allocated;
            }
            else
            {
                allocated = null;
                if (destination.Length < totalLen)
                {
                    bytesWritten = 0;
                    return false;
                }
                outSpan = destination.Slice(0, totalLen);
            }

            return IsoBmffContainer.TryWriteSingleItemContainerInto(
                outSpan, out bytesWritten,
                majorBrand: "heic", compatBrand: "heic", itemType: "hvc1", configBoxTag: "hvcC",
                configPayload: hvcCSpan, width: width, height: height,
                primaryPayload: primarySpan, alphaPayload: aPaySpan, alphaConfigPayload: aCfgSpan,
                writeNclxColr: true, colorPrimaries: cp, transferCharacteristics: tc,
                matrixCoefficients: mc, fullRange: fr);
        }
        finally
        {
            if (rentedAlpha is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rentedAlpha);
            System.Buffers.ArrayPool<byte>.Shared.Return(rentedPrimary);
        }
    }

    [ThreadStatic]
    private static HevcDecoderSession? t_pooledAlphaSession;

    public static bool TryDecodeHeif(ReadOnlySpan<byte> heifBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (IsoBmffFastView.TryParsePrimary(heifBytes, out IsoBmffView fv) &&
            !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty &&
            fv.RotationDegrees == 0 && !fv.HasMirror)
        {
            HevcDecoderSession s = t_pooledSession ?? new HevcDecoderSession();
            t_pooledSession = null;
            s.ResetForStillDecode(fv.CodecConfig);
            try
            {
                if (!s.TryDecodeAccessUnit(fv.PrimaryBitstream, out HevcFrameBuffer? fastFrame, fv.CodecConfig, poolFrame: true) || fastFrame is null)
                    return false;
                RgbaImage fastMain;
                using (fastFrame)
                {
                    ResolveFastClapCrop(fastFrame, in fv, out int exX, out int exY, out int outW, out int outH);
                    fastMain = HevcColorConverter.ToRgba(fastFrame, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, exX, exY, outW, outH);
                }
                if (!fv.AlphaBitstream.IsEmpty)
                    fastMain = TryApplyAlphaSpan(fastMain, fv.AlphaBitstream, fv.AlphaCodecConfig);
                image = fastMain;
                return true;
            }
            finally
            {
                s.Reset();
                t_pooledSession ??= s;
            }
        }

        if (!IsoBmffContainer.TryParse(heifBytes, out IsoBmffParsedItem? item))
            return false;

        if (item.PrimaryItemType is "grid" && item.Grid is not null && item.Grid.Tiles.Count > 0)
            return TryDecodeGrid(item, out image);

        if (item.PrimaryBitstream.Length == 0)
            return false;

        ReadOnlySpan<byte> hvcC = item.CodecConfig is null ? ReadOnlySpan<byte>.Empty : item.CodecConfig.AsSpan();
        HevcDecoderSession session = t_pooledSession ?? new HevcDecoderSession();
        t_pooledSession = null;
        session.ResetForStillDecode(hvcC);
        try
        {
            if (!session.TryDecodeAccessUnit(item.PrimaryBitstream, out HevcFrameBuffer? frame, hvcC, poolFrame: true) || frame is null)
                return false;

            RgbaImage main;
            IsoBmffCleanAperture? effectiveClap;
            using (frame)
            {
                main = HevcColorConverter.ToRgba(frame, item.MatrixCoefficients, item.FullRange, item.HasColr);
                effectiveClap = ResolveEffectiveClap(frame.Sps, main.Width, main.Height, item);
            }
            if (item.AlphaBitstream is { Length: > 0 })
                main = TryApplyAlphaSpan(main, item.AlphaBitstream, item.AlphaCodecConfig);

            image = IsoBmffGridHelper.ApplyPostTransforms(main, effectiveClap, item.RotationDegrees, item.MirrorAxis);
            return true;
        }
        finally
        {
            session.Reset();
            t_pooledSession ??= session;
        }
    }

    private static bool TryDecodeGrid(IsoBmffParsedItem item, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        IsoBmffImageGrid grid = item.Grid!;
        if (!IsoBmffGridHelper.TryStitchTiles(grid, tile =>
        {
            HevcDecoderSession session = t_pooledSession ?? new HevcDecoderSession();
            t_pooledSession = null;
            session.ResetAll();
            try
            {
                ReadOnlySpan<byte> hvcC = tile.CodecConfig is null ? ReadOnlySpan<byte>.Empty : tile.CodecConfig.AsSpan();
                if (!session.TryDecodeAccessUnit(tile.Bitstream, out HevcFrameBuffer? tf, hvcC, poolFrame: true) || tf is null)
                    return null;
                RgbaImage tileImg;
                using (tf)
                    tileImg = HevcColorConverter.ToRgba(tf, item.MatrixCoefficients, item.FullRange, item.HasColr);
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
            }
            finally
            {
                session.ResetAll();
                t_pooledSession ??= session;
            }
        }, out RgbaImage? stitched) || stitched is null)
        {
            return false;
        }

        if (item.AlphaBitstream is { Length: > 0 })
            stitched = TryApplyAlphaSpan(stitched, item.AlphaBitstream, item.AlphaCodecConfig);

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

        HevcDecoderSession session = t_pooledSession ?? new HevcDecoderSession();
        t_pooledSession = null;
        session.ResetAll();
        try
        {
            ReadOnlySpan<byte> hvcC = item.CodecConfig is null ? ReadOnlySpan<byte>.Empty : item.CodecConfig.AsSpan();
            if (!session.TryDecodeAccessUnit(item.PrimaryBitstream, out HevcFrameBuffer? frame, hvcC, poolFrame: true) || frame is null)
                return false;

            Pixmap mainPm;
            IsoBmffCleanAperture? effectiveClap;
            using (frame)
            {
                PixelFormat? preAlphaFmt = item.AlphaBitstream is { Length: > 0 } ? PixelFormat.Rgba16161616 : targetFormat;
                mainPm = HevcColorConverter.ToPixmap(frame, item.MatrixCoefficients, item.FullRange, item.HasColr, preAlphaFmt);
                effectiveClap = ResolveEffectiveClap(frame.Sps, mainPm.Width, mainPm.Height, item);
            }
            if (item.AlphaBitstream is { Length: > 0 })
            {
                session.ResetAll();
                ReadOnlySpan<byte> cfg = item.AlphaCodecConfig is null ? ReadOnlySpan<byte>.Empty : item.AlphaCodecConfig.AsSpan();
                if (session.TryDecodeAccessUnit(item.AlphaBitstream, out HevcFrameBuffer? alphaFrame, cfg, poolFrame: true) && alphaFrame is not null)
                {
                    using (alphaFrame)
                        mainPm = HevcColorConverter.ApplyAsAlphaToPixmap(alphaFrame, mainPm, fallbackFullRange: true);
                }
                if (targetFormat.HasValue && targetFormat.Value != mainPm.Info.Format)
                    mainPm = mainPm.ConvertTo(mainPm.Info with { Format = targetFormat.Value });
            }

            pixmap = IsoBmffGridHelper.ApplyPostTransforms(mainPm, effectiveClap, item.RotationDegrees, item.MirrorAxis);
            return true;
        }
        finally
        {
            session.ResetAll();
            t_pooledSession ??= session;
        }
    }

    public static bool TryDecodeHeifInto(
        ReadOnlySpan<byte> heifBytes,
        Span<byte> dstRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        error = null;

        if (IsoBmffFastView.TryParsePrimary(heifBytes, out IsoBmffView fv) &&
            !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty &&
            fv.RotationDegrees == 0 && !fv.HasMirror)
        {
            HevcDecoderSession s = t_pooledSession ?? new HevcDecoderSession();
            t_pooledSession = null;
            s.ResetForStillDecode(fv.CodecConfig);
            try
            {
                if (!s.TryDecodeAccessUnit(fv.PrimaryBitstream, out HevcFrameBuffer? fastFrame, fv.CodecConfig, poolFrame: true) || fastFrame is null)
                {
                    error = "HEIF_DECODE_FAILED: Invalid or unsupported HEIF/HEVC bitstream.";
                    return false;
                }
                int w, h;
                using (fastFrame)
                {
                    ResolveFastClapCrop(fastFrame, in fv, out int exX, out int exY, out int outW, out int outH);
                    long need = (long)outW * outH * 4L;
                    if (need <= 0 || need > int.MaxValue || dstRgba.Length < need)
                    {
                        error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {dstRgba.Length}.";
                        return false;
                    }
                    _ = HevcColorConverter.TryWriteRgbaInto(fastFrame, dstRgba, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, out w, out h, exX, exY, outW, outH);
                }

                bool nonOpaque = false;
                if (!fv.AlphaBitstream.IsEmpty)
                    TryApplyAlphaIntoSpan(dstRgba, w, h, fv.AlphaBitstream, fv.AlphaCodecConfig, out nonOpaque);

                width = w;
                height = h;
                hasNonOpaqueAlpha = nonOpaque;
                return true;
            }
            finally
            {
                s.Reset();
                t_pooledSession ??= s;
            }
        }

        if (!TryDecodeHeif(heifBytes, out RgbaImage? fallbackImg) || fallbackImg is null)
        {
            error = "HEIF_DECODE_FAILED: Invalid or unsupported HEIF/HEVC bitstream.";
            return false;
        }
        int needFb = checked(fallbackImg.Width * fallbackImg.Height * 4);
        if (dstRgba.Length < needFb)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needFb} bytes, got {dstRgba.Length}.";
            return false;
        }
        fallbackImg.Pixels.Slice(0, needFb).CopyTo(dstRgba);
        width = fallbackImg.Width;
        height = fallbackImg.Height;
        hasNonOpaqueAlpha = fallbackImg.HasNonOpaqueAlpha;
        return true;
    }

    private static void TryApplyAlphaIntoSpan(
        Span<byte> dstRgba, int w, int h, ReadOnlySpan<byte> alphaBitstream, ReadOnlySpan<byte> alphaHvcC, out bool hasNonOpaque)
    {
        hasNonOpaque = false;
        HevcDecoderSession alphaSession = t_pooledAlphaSession ?? new HevcDecoderSession();
        t_pooledAlphaSession = null;
        alphaSession.ResetForStillDecode(alphaHvcC);
        try
        {
            if (alphaSession.TryDecodeAccessUnit(alphaBitstream, out HevcFrameBuffer? alphaFrame, alphaHvcC, poolFrame: true) && alphaFrame is not null)
            {
                using (alphaFrame)
                    HevcColorConverter.ApplyAsAlphaInto(alphaFrame, dstRgba, w, h, out hasNonOpaque, fallbackFullRange: true);
            }
        }
        finally
        {
            alphaSession.Reset();
            t_pooledAlphaSession ??= alphaSession;
        }
    }

    private static RgbaImage TryApplyAlphaSpan(RgbaImage target, ReadOnlySpan<byte> alphaBitstream, ReadOnlySpan<byte> alphaHvcC)
    {
        TryApplyAlphaIntoSpan(target.RgbaPixels, target.Width, target.Height, alphaBitstream, alphaHvcC, out bool nonOpaque);
        bool hasNonOpaque = target.HasNonOpaqueAlpha || nonOpaque;
        return hasNonOpaque != target.HasNonOpaqueAlpha
            ? new RgbaImage(target.Width, target.Height, target.RgbaPixels, hasNonOpaque)
            : target;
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
        return IsFastClapSatisfiedBySps(sps, decodedW, decodedH, item.Width, item.Height, clap.Width, clap.Height)
            ? null
            : clap;
    }

    private static void ResolveFastClapCrop(
        HevcFrameBuffer fb, in IsoBmffView fv, out int extraCropX, out int extraCropY, out int outW, out int outH)
    {
        HevcSps sps = fb.Sps;
        int cx = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1));
        int cy = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int w = Math.Clamp(sps.CroppedWidth, 1, fb.Width - cx);
        int h = Math.Clamp(sps.CroppedHeight, 1, fb.Height - cy);
        if (!fv.HasClap || IsFastClapSatisfiedBySps(sps, w, h, fv.Width, fv.Height, fv.ClapWidth, fv.ClapHeight) ||
            (fv.ClapWidth >= w && fv.ClapHeight >= h))
        {
            extraCropX = 0;
            extraCropY = 0;
            outW = w;
            outH = h;
            return;
        }
        int cw = Math.Clamp(fv.ClapWidth, 1, w);
        int ch = Math.Clamp(fv.ClapHeight, 1, h);
        extraCropX = Math.Clamp(((w - cw) / 2) + fv.ClapHorizOff, 0, w - cw);
        extraCropY = Math.Clamp(((h - ch) / 2) + fv.ClapVertOff, 0, h - ch);
        outW = cw;
        outH = ch;
    }

    private static bool IsFastClapSatisfiedBySps(
        HevcSps sps, int decodedW, int decodedH, int itemW, int itemH, int clapW, int clapH)
    {
        if (sps.ConformanceWindowFlag && decodedW == clapW && decodedH == clapH)
            return true;
        if (sps.ConformanceWindowFlag && itemW == sps.Width && itemH == sps.Height &&
            (decodedW < sps.Width || decodedH < sps.Height))
        {
            return true;
        }
        return false;
    }
}
