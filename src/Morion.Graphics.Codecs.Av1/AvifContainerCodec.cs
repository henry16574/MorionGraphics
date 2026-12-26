using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AVIF 容器編解碼橋接層：負責 ISOBMFF 拆包／封裝（<c>av1C</c>、<c>colr</c>、<c>Grid</c>、<c>auxl</c> Alpha、<c>clap</c>/<c>irot</c>/<c>imir</c>），
/// 將純 AV1 OBU 位元串委派給與容器解耦的 <see cref="Av1DecoderSession"/>。
/// </summary>
internal static partial class AvifContainerCodec
{
    /// <summary>將 RGBA8888 影像編碼為標準 AV1 Intra（AVIF）容器位元組（含 <c>av1C</c>、<c>colr nclx</c> 與可選單色無損 Alpha）。</summary>
    [ThreadStatic]
    private static Av1DecoderSession? t_pooledSession;

    public static byte[] EncodeAvif(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90, int superresDenom = 8)
    {
        _ = TryEncodeAvifCore(rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality, superresDenom);
        return allocated!;
    }

    public static bool TryEncodeAvifInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 90, int superresDenom = 8) =>
        TryEncodeAvifCore(rgba, width, height, destination, allocateArray: false, out _, out bytesWritten, quality, superresDenom);

    private static bool TryEncodeAvifCore(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten, int quality, int superresDenom)
    {
        Span<byte> av1C = stackalloc byte[96];
        int obuLen = Av1IntraEncoder.EncodeRgbaToPooledObu(
            rgba, width, height, quality, av1C, out int av1CLen,
            out ushort cp, out ushort tc, out ushort mc, out bool fr,
            out byte[] rentedObu, superresDenom);
        try
        {
            bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
            byte[]? alphaObu = null;
            byte[]? alphaAv1C = null;
            if (hasAlpha)
                alphaObu = Av1IntraEncoder.EncodeAlphaToObuStream(rgba, width, height, out alphaAv1C);

            ReadOnlySpan<byte> primarySpan = rentedObu.AsSpan(0, obuLen);
            ReadOnlySpan<byte> av1CSpan = av1C[..av1CLen];
            ReadOnlySpan<byte> aPaySpan = alphaObu;
            ReadOnlySpan<byte> aCfgSpan = alphaAv1C;

            int totalLen = IsoBmffContainer.GetSingleItemContainerLength(av1CSpan, primarySpan, aPaySpan, aCfgSpan, writeNclxColr: true);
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
                majorBrand: "avif", compatBrand: "avif", itemType: "av01", configBoxTag: "av1C",
                configPayload: av1CSpan, width: width, height: height,
                primaryPayload: primarySpan, alphaPayload: aPaySpan, alphaConfigPayload: aCfgSpan,
                writeNclxColr: true, colorPrimaries: cp, transferCharacteristics: tc,
                matrixCoefficients: mc, fullRange: fr);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rentedObu);
        }
    }

    [ThreadStatic]
    private static Av1DecoderSession? t_pooledAlphaSession;

    /// <summary>解碼完整 AVIF 容器位元組為 <see cref="RgbaImage"/>。</summary>
    public static bool TryDecodeAvif(ReadOnlySpan<byte> avifBytes, out RgbaImage image, bool allowParallel = true)
    {
        image = null!;
        if (IsoBmffFastView.TryParsePrimary(avifBytes, out IsoBmffView fv) && !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty && !fv.HasClap && fv.RotationDegrees == 0 && !fv.HasMirror)
        {
            ReadOnlySpan<byte> cs = fv.CodecConfig.Length > 4 ? fv.CodecConfig[4..] : default;
            Av1DecoderSession s = t_pooledSession ?? new();
            t_pooledSession = null;
            s.Reset();
            s.AllowParallelTiles = allowParallel;
            s.SingleFrameMode = true;
            try
            {
                if (!s.TryDecodeObuStream(fv.PrimaryBitstream, out Av1DecodedFrame? mf, cs) || mf is null)
                    return false;
                RgbaImage m;
                using (mf)
                    m = mf.ToRgba(fv.MatrixCoefficients, fv.FullRange, fv.HasColr);
                if (!fv.AlphaBitstream.IsEmpty && !TryApplyAlpha(ref m, fv.AlphaBitstream, fv.AlphaCodecConfig.Length > 4 ? fv.AlphaCodecConfig[4..] : default))
                    return false;
                image = m;
                return true;
            }
            finally
            {
                s.Reset();
                t_pooledSession ??= s;
            }
        }
        if (!IsoBmffContainer.TryParse(avifBytes, out IsoBmffParsedItem? item))
            return false;

        if (item.PrimaryItemType is "grid" && item.Grid is not null && item.Grid.Tiles.Count > 0)
            return TryDecodeGrid(item, out image, allowParallel);

        if (item.PrimaryBitstream.Length == 0)
            return false;

        ReadOnlySpan<byte> configObus = ExtractConfigObus(item.CodecConfig);
        using var session = new Av1DecoderSession { AllowParallelTiles = allowParallel, SingleFrameMode = true };
        if (!session.TryDecodeObuStream(item.PrimaryBitstream, out Av1DecodedFrame? mainFrame, configObus) || mainFrame is null)
            return false;

        RgbaImage main;
        using (mainFrame)
            main = mainFrame.ToRgba(item.MatrixCoefficients, item.FullRange, hasContainerColor: item.HasColr);

        if (item.AlphaBitstream is { Length: > 0 } && !TryApplyAlpha(ref main, item.AlphaBitstream, ExtractConfigObus(item.AlphaCodecConfig)))
            return false;

        image = IsoBmffGridHelper.ApplyPostTransforms(main, item.CleanAperture, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    /// <summary>將完整 AVIF 容器直接解碼寫入呼叫端 <paramref name="dstRgba"/>（零輸出像素陣列配置）。</summary>
    public static bool TryDecodeAvifInto(
        ReadOnlySpan<byte> avifBytes,
        Span<byte> dstRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        out string? error,
        bool allowParallel = true)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        error = null;

        if (IsoBmffFastView.TryParsePrimary(avifBytes, out IsoBmffView fv) &&
            !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty &&
            !fv.HasClap && fv.RotationDegrees == 0 && !fv.HasMirror)
        {
            ReadOnlySpan<byte> cs = fv.CodecConfig.Length > 4 ? fv.CodecConfig[4..] : default;
            Av1DecoderSession s = t_pooledSession ?? new();
            t_pooledSession = null;
            s.Reset();
            s.AllowParallelTiles = allowParallel;
            s.SingleFrameMode = true;
            try
            {
                if (!s.TryDecodeObuStream(fv.PrimaryBitstream, out Av1DecodedFrame? mf, cs) || mf is null)
                {
                    error = "AVIF_DECODE_FAILED: Invalid or unsupported AVIF/AV1 bitstream.";
                    return false;
                }
                int w, h;
                using (mf)
                {
                    w = mf.Width;
                    h = mf.Height;
                    long need = (long)w * h * 4L;
                    if (need <= 0 || need > int.MaxValue || dstRgba.Length < need)
                    {
                        error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {dstRgba.Length}.";
                        return false;
                    }
                    if (!mf.TryWriteRgbaInto(dstRgba, fv.MatrixCoefficients, fv.FullRange, fv.HasColr))
                    {
                        error = "AVIF_DECODE_FAILED: Failed to convert AV1 frame to RGBA.";
                        return false;
                    }
                }

                bool nonOpaque = false;
                if (!fv.AlphaBitstream.IsEmpty)
                {
                    ReadOnlySpan<byte> acs = fv.AlphaCodecConfig.Length > 4 ? fv.AlphaCodecConfig[4..] : default;
                    Av1DecoderSession aSession = t_pooledAlphaSession ?? new();
                    t_pooledAlphaSession = null;
                    aSession.Reset();
                    aSession.AllowParallelTiles = allowParallel;
                    aSession.SingleFrameMode = true;
                    try
                    {
                        if (!aSession.TryDecodeObuStream(fv.AlphaBitstream, out Av1DecodedFrame? af, acs) || af is null)
                        {
                            error = "AVIF_DECODE_FAILED: Invalid AVIF auxiliary alpha stream.";
                            return false;
                        }
                        using (af)
                            af.ApplyAsAlphaToSpan(dstRgba, w, h, out nonOpaque, fallbackFullRange: true);
                    }
                    finally
                    {
                        aSession.Reset();
                        t_pooledAlphaSession ??= aSession;
                    }
                }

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

        if (!TryDecodeAvif(avifBytes, out RgbaImage fallbackImg, allowParallel))
        {
            error = "AVIF_DECODE_FAILED: Invalid or unsupported AVIF/AV1 bitstream.";
            return false;
        }
        int needFallback = checked(fallbackImg.Width * fallbackImg.Height * 4);
        if (dstRgba.Length < needFallback)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needFallback} bytes, got {dstRgba.Length}.";
            return false;
        }
        fallbackImg.Pixels.Slice(0, needFallback).CopyTo(dstRgba);
        width = fallbackImg.Width;
        height = fallbackImg.Height;
        hasNonOpaqueAlpha = fallbackImg.HasNonOpaqueAlpha;
        return true;
    }

    private static bool TryDecodeGrid(IsoBmffParsedItem item, out RgbaImage image, bool allowParallel)
    {
        image = null!;
        IsoBmffImageGrid grid = item.Grid!;
        int rows = grid.Rows;
        int cols = grid.Columns;
        int outW = grid.OutputWidth;
        int outH = grid.OutputHeight;
        if (outW <= 0 || outH <= 0 || grid.Tiles.Count < rows * cols)
            return false;

        IsoBmffGridTile firstTile = grid.Tiles[0];
        using var firstSession = new Av1DecoderSession { AllowParallelTiles = allowParallel };
        if (!firstSession.TryDecodeObuStream(firstTile.Bitstream, out Av1DecodedFrame? firstFrame, ExtractConfigObus(firstTile.CodecConfig)) || firstFrame is null)
            return false;

        RgbaImage? stitched;
        using (firstFrame)
        {
            stitched = firstFrame.DisplayBuffer switch
            {
                Av1FrameBuffer<byte> b8 => StitchGridYuv(item, grid, firstFrame.SequenceHeader, b8, allowParallel),
                Av1FrameBuffer<ushort> b16 => StitchGridYuv(item, grid, firstFrame.SequenceHeader, b16, allowParallel),
                _ => null
            };
        }

        if (stitched is null)
            return TryDecodeGridRgbaFallback(item, out image, allowParallel);

        if (item.AlphaBitstream is { Length: > 0 } && !TryApplyAlpha(ref stitched, item.AlphaBitstream, ExtractConfigObus(item.AlphaCodecConfig)))
            return false;

        image = IsoBmffGridHelper.ApplyPostTransforms(stitched, item.CleanAperture, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    private static RgbaImage? StitchGridYuv<TPixel>(
        IsoBmffParsedItem item,
        IsoBmffImageGrid grid,
        Av1SequenceHeader firstSeq,
        Av1FrameBuffer<TPixel> firstBuf,
        bool allowParallel)
        where TPixel : unmanaged
    {
        int rows = grid.Rows;
        int cols = grid.Columns;
        int outW = grid.OutputWidth;
        int outH = grid.OutputHeight;
        int tileW = firstBuf.UpscaledWidth;
        int tileH = firstBuf.Height;
        int ssX = firstBuf.SubX;
        int ssY = firstBuf.SubY;
        bool isMono = firstBuf.IsMono;
        int bitDepth = firstBuf.BitDepth;

        int alignedW = Math.Max(outW, (outW + 15) & ~15);
        int alignedH = Math.Max(outH, (outH + 15) & ~15);
        using var canvas = new Av1FrameBuffer<TPixel>(outW, outW, outH, ssX, ssY, bitDepth, isMono, alignedW, alignedH);

        CopyTileToCanvas(firstBuf, canvas, 0, 0, outW, outH);

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (r == 0 && c == 0) continue;
                IsoBmffGridTile tile = grid.Tiles[(r * cols) + c];
                using var session = new Av1DecoderSession { AllowParallelTiles = allowParallel };
                if (!session.TryDecodeObuStream(tile.Bitstream, out Av1DecodedFrame? tf, ExtractConfigObus(tile.CodecConfig)) || tf is null)
                    return null;

                using (tf)
                {
                    if (tf.DisplayBuffer is not Av1FrameBuffer<TPixel> tBuf ||
                        tBuf.BitDepth != bitDepth || tBuf.SubX != ssX || tBuf.SubY != ssY || tBuf.IsMono != isMono)
                        return null;

                    CopyTileToCanvas(tBuf, canvas, c * tileW, r * tileH, outW, outH);
                }
            }
        }

        int mc = firstSeq.ColorDescriptionPresent || !item.HasColr ? firstSeq.MatrixCoefficients : item.MatrixCoefficients;
        bool fullRange = firstSeq.MatrixCoefficients == 0 || (firstSeq.ColorDescriptionPresent || !item.HasColr ? firstSeq.FullRange : item.FullRange);
        return Av1ColorConverter.ConvertToRgba(
            canvas, 0, 0, outW, outH,
            firstSeq.ColorPrimaries, firstSeq.TransferCharacteristics, mc, fullRange, firstSeq.ChromaSamplePosition);
    }

    private static void CopyTileToCanvas<TPixel>(
        Av1FrameBuffer<TPixel> src,
        Av1FrameBuffer<TPixel> dst,
        int dstX0,
        int dstY0,
        int outW,
        int outH)
        where TPixel : unmanaged
    {
        int copyW = Math.Min(src.UpscaledWidth, outW - dstX0);
        int copyH = Math.Min(src.Height, outH - dstY0);
        if (copyW <= 0 || copyH <= 0) return;

        CopyPlane(src.PlaneY, dst.PlaneY, dstX0, dstY0, copyW, copyH);
        if (!src.IsMono && src.PlaneU is not null && src.PlaneV is not null && dst.PlaneU is not null && dst.PlaneV is not null)
        {
            int ssX = src.SubX, ssY = src.SubY;
            int uvX0 = dstX0 >> ssX, uvY0 = dstY0 >> ssY;
            int uvOutW = (outW + ssX) >> ssX, uvOutH = (outH + ssY) >> ssY;
            int uvCopyW = Math.Min((src.UpscaledWidth + ssX) >> ssX, uvOutW - uvX0);
            int uvCopyH = Math.Min((src.Height + ssY) >> ssY, uvOutH - uvY0);
            if (uvCopyW > 0 && uvCopyH > 0)
            {
                CopyPlane(src.PlaneU, dst.PlaneU, uvX0, uvY0, uvCopyW, uvCopyH);
                CopyPlane(src.PlaneV, dst.PlaneV, uvX0, uvY0, uvCopyW, uvCopyH);
            }
        }
    }

    private static void CopyPlane<TPixel>(
        Av1PlaneBuffer<TPixel> src,
        Av1PlaneBuffer<TPixel> dst,
        int dstX0,
        int dstY0,
        int copyW,
        int copyH)
        where TPixel : unmanaged
    {
        Span<TPixel> sSpan = src.Span;
        Span<TPixel> dSpan = dst.Span;
        int sStr = src.Stride, sOrig = src.OriginOffset;
        int dStr = dst.Stride, dOrig = dst.OriginOffset;
        for (int y = 0; y < copyH; y++)
            sSpan.Slice(sOrig + (y * sStr), copyW).CopyTo(dSpan.Slice(dOrig + ((dstY0 + y) * dStr) + dstX0, copyW));
    }

    private static bool TryDecodeGridRgbaFallback(IsoBmffParsedItem item, out RgbaImage image, bool allowParallel)
    {
        image = null!;
        IsoBmffImageGrid grid = item.Grid!;
        int rows = grid.Rows, cols = grid.Columns, outW = grid.OutputWidth, outH = grid.OutputHeight;
        byte[] dstRgba = new byte[outW * outH * 4];
        int tileW = 0, tileH = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                IsoBmffGridTile tile = grid.Tiles[(r * cols) + c];
                using var session = new Av1DecoderSession { AllowParallelTiles = allowParallel };
                if (!session.TryDecodeObuStream(tile.Bitstream, out Av1DecodedFrame? tileFrame, ExtractConfigObus(tile.CodecConfig)) || tileFrame is null)
                    return false;

                RgbaImage tileImg;
                using (tileFrame)
                    tileImg = tileFrame.ToRgba(item.MatrixCoefficients, item.FullRange, hasContainerColor: item.HasColr);

                if (r == 0 && c == 0) { tileW = tileImg.Width; tileH = tileImg.Height; }
                int dstX0 = c * tileW, dstY0 = r * tileH;
                int copyW = Math.Min(tileImg.Width, outW - dstX0);
                int copyH = Math.Min(tileImg.Height, outH - dstY0);
                if (copyW <= 0 || copyH <= 0) continue;

                for (int y = 0; y < copyH; y++)
                {
                    tileImg.RgbaPixels.AsSpan(y * tileImg.Width * 4, copyW * 4)
                        .CopyTo(dstRgba.AsSpan((((dstY0 + y) * outW) + dstX0) * 4, copyW * 4));
                }
            }
        }

        var stitched = new RgbaImage(outW, outH, dstRgba, hasNonOpaqueAlpha: false);
        if (item.AlphaBitstream is { Length: > 0 } && !TryApplyAlpha(ref stitched, item.AlphaBitstream, ExtractConfigObus(item.AlphaCodecConfig)))
            return false;

        image = IsoBmffGridHelper.ApplyPostTransforms(stitched, item.CleanAperture, item.RotationDegrees, item.MirrorAxis);
        return true;
    }

    private static bool TryApplyAlpha(ref RgbaImage target, ReadOnlySpan<byte> alphaBitstream, ReadOnlySpan<byte> alphaConfigObus)
    {
        Av1DecoderSession alphaSession = t_pooledAlphaSession ?? new();
        t_pooledAlphaSession = null;
        alphaSession.Reset();
        alphaSession.AllowParallelTiles = true;
        alphaSession.SingleFrameMode = true;
        try
        {
            if (alphaSession.TryDecodeObuStream(alphaBitstream, out Av1DecodedFrame? alphaFrame, alphaConfigObus) && alphaFrame is not null)
            {
                using (alphaFrame)
                    target = alphaFrame.ApplyAsAlphaTo(target, fallbackFullRange: true);
                return true;
            }
            return false;
        }
        finally
        {
            alphaSession.Reset();
            t_pooledAlphaSession ??= alphaSession;
        }
    }

    internal static ReadOnlySpan<byte> ExtractConfigObus(byte[]? av1C) =>
        av1C is { Length: > 4 } ? av1C.AsSpan(4) : ReadOnlySpan<byte>.Empty;

    /// <summary>將完整 AVIF 容器解碼為保留 10/12-bit 精度之 <see cref="Pixmap"/>。</summary>
    public static bool TryDecodeAvifPixmap(ReadOnlySpan<byte> avifBytes, PixelFormat? targetFormat, out Pixmap? pixmap, bool allowParallel = true)
    {
        pixmap = null;
        if (!IsoBmffContainer.TryParse(avifBytes, out IsoBmffParsedItem? item))
            return false;

        if (item.PrimaryItemType is "grid" && item.Grid is not null && item.Grid.Tiles.Count > 0)
        {
            if (!TryDecodeGrid(item, out RgbaImage gridImg, allowParallel))
                return false;
            Pixmap gridPm = Pixmap.FromRgbaImage(gridImg);
            pixmap = targetFormat.HasValue && targetFormat.Value != gridPm.Info.Format
                ? gridPm.ConvertTo(gridPm.Info with { Format = targetFormat.Value })
                : gridPm;
            return true;
        }

        if (item.PrimaryBitstream.Length == 0)
            return false;

        ReadOnlySpan<byte> configObus = ExtractConfigObus(item.CodecConfig);
        using var session = new Av1DecoderSession { AllowParallelTiles = allowParallel };
        if (!session.TryDecodeObuStream(item.PrimaryBitstream, out Av1DecodedFrame? mainFrame, configObus) || mainFrame is null)
            return false;

        Pixmap mainPm;
        PixelFormat? preAlphaFmt = item.AlphaBitstream is { Length: > 0 } ? PixelFormat.Rgba16161616 : targetFormat;
        using (mainFrame)
            mainPm = mainFrame.ToPixmap(item.MatrixCoefficients, item.FullRange, hasContainerColor: item.HasColr, preAlphaFmt);

        if (item.AlphaBitstream is { Length: > 0 })
        {
            using var alphaSession = new Av1DecoderSession { AllowParallelTiles = true };
            if (alphaSession.TryDecodeObuStream(item.AlphaBitstream, out Av1DecodedFrame? alphaFrame, ExtractConfigObus(item.AlphaCodecConfig)) && alphaFrame is not null)
            {
                using (alphaFrame)
                    mainPm = alphaFrame.ApplyAsAlphaToPixmap(mainPm, fallbackFullRange: true);
            }
            if (targetFormat.HasValue && targetFormat.Value != mainPm.Info.Format)
                mainPm = mainPm.ConvertTo(mainPm.Info with { Format = targetFormat.Value });
        }

        pixmap = IsoBmffGridHelper.ApplyPostTransforms(mainPm, item.CleanAperture, item.RotationDegrees, item.MirrorAxis);
        return true;
    }
}
