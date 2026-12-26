using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// <c>Morion.Graphics.Codecs.Av1</c> 直接公開入口（不依賴全域註冊亦可直接編解碼靜態 AVIF 與 <c>avis</c> 影像序列）。
/// </summary>
public static class AvifCodec
{
    /// <summary>將 RGBA8888 影像編碼為標準靜態 AVIF。</summary>
    public static byte[] EncodeAvif(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90) =>
        AvifContainerCodec.EncodeAvif(rgba, width, height, quality);

    /// <summary>將 RGBA8888 影像以零堆積配置直寫為標準靜態 AVIF 至呼叫端緩衝區 <paramref name="destination"/>。</summary>
    public static bool TryEncodeAvifInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 90) =>
        AvifContainerCodec.TryEncodeAvifInto(rgba, width, height, destination, out bytesWritten, quality);

    /// <summary>解碼靜態 AVIF（或純軌道 <c>avis</c> 首幀）。</summary>
    public static bool TryDecodeAvif(ReadOnlySpan<byte> avifBytes, [NotNullWhen(true)] out RgbaImage? image) =>
        Av1SoftwareImageCodec.Instance.TryDecode(avifBytes, out image, out _);

    /// <summary>將靜態 AVIF（或純軌道 <c>avis</c> 首幀）直接解碼至呼叫端緩衝區 <paramref name="destinationRgba"/>（零輸出像素陣列配置）。</summary>
    public static bool TryDecodeAvifInto(
        ReadOnlySpan<byte> avifBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha) =>
        Av1SoftwareImageCodec.Instance.TryDecodeInto(avifBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out _);

    /// <summary>
    /// 將多幀 RGBA 影像編碼為標準 All-Intra <c>avis</c> 影像序列（每幀皆為獨立 AV1 Keyframe，支援可選無損 Alpha 雙軌與相容靜態預覽 <c>meta</c>）。
    /// </summary>
    public static byte[] EncodeAvifAnimated(IReadOnlyList<ImageFrame> frames, int loopCount = 0, int quality = 90)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            throw new ArgumentException("At least one frame is required.", nameof(frames));

        int w = frames[0].Image.Width;
        int h = frames[0].Image.Height;
        bool hasAnyAlpha = false;
        for (int i = 0; i < frames.Count; i++)
        {
            RgbaImage img = frames[i].Image;
            if (img.Width != w || img.Height != h)
                throw new ArgumentException($"All frames must share the same dimensions ({w}x{h}).", nameof(frames));
            if (RgbaImage.HasAnyNonOpaqueAlpha(img.Pixels, w, h))
                hasAnyAlpha = true;
        }

        byte[]? primaryAv1C = null;
        byte[]? alphaAv1C = null;
        Av1EncodedMetadata primaryMeta = default;
        var trackFrames = new IsoBmffTrackFrameInput[frames.Count];

        for (int i = 0; i < frames.Count; i++)
        {
            RgbaImage img = frames[i].Image;
            byte[] primaryObu = Av1IntraEncoder.EncodeRgbaToObuStream(
                img.Pixels, w, h, quality, out byte[] cfg, out Av1EncodedMetadata meta, stillPicture: false);
            if (i == 0)
            {
                primaryAv1C = cfg;
                primaryMeta = meta;
            }

            byte[]? alphaObu = null;
            if (hasAnyAlpha)
            {
                alphaObu = Av1IntraEncoder.EncodeAlphaToObuStream(img.Pixels, w, h, out byte[] aCfg, stillPicture: false);
                alphaAv1C ??= aCfg;
            }

            int delayMs = frames[i].DelayMs > 0 ? frames[i].DelayMs : 100;
            trackFrames[i] = new IsoBmffTrackFrameInput(primaryObu, alphaObu, delayMs, IsSyncSample: true);
        }

        return IsoBmffTrackBuilder.BuildAvifSequenceContainer(
            w, h, primaryAv1C!, trackFrames,
            loopCount: loopCount,
            alphaCodecConfig: alphaAv1C,
            writeNclxColr: true,
            colorPrimaries: primaryMeta.ColorPrimaries,
            transferCharacteristics: primaryMeta.TransferCharacteristics,
            matrixCoefficients: primaryMeta.MatrixCoefficients,
            fullRange: primaryMeta.FullRange,
            includePrimaryMetaBox: true);
    }

    /// <summary>將多幀 <c>avis</c>（或單幀 AVIF）完整解碼為 <see cref="AnimatedImage"/>。</summary>
    public static bool TryDecodeAvifAnimated(
        ReadOnlySpan<byte> avifBytes, [NotNullWhen(true)] out AnimatedImage? animated, out string? error) =>
        Av1SoftwareImageCodec.Instance.TryDecodeAnimated(avifBytes, out animated, out error);

    /// <summary>開啟串流式逐幀 <c>avis</c> / AVIF 動畫解碼器。</summary>
    public static bool TryOpenAvifAnimation(
        ReadOnlyMemory<byte> avifBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder, out string? error) =>
        Av1SoftwareImageCodec.Instance.TryOpenAnimation(avifBytes, out decoder, out error);
}
