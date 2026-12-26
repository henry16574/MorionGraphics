namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管零相依 Google WebP 編碼器：支援壓縮無損 <c>VP8L</c>、多模式有損 <c>VP8 </c>（含 <c>VP8X</c>+<c>ALPH</c> Alpha 編碼）與動態 WebP（<c>ANIM</c>+<c>ANMF</c>）。
/// </summary>
public static class WebPEncoder
{
    /// <summary>將 RGBA8 影像編碼為有損 WebP（若含非不透明 Alpha 自動輸出 <c>VP8X</c>+<c>ALPH</c>+<c>VP8 </c>）。</summary>
    public static byte[] EncodeLossy(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 80) =>
        WebPLossyVp8Encoder.Encode(rgbaBytes, width, height, quality);

    /// <summary>將 RGBA8 影像以零輸出陣列配置直寫為有損 WebP 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeLossyInto(
        ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 80) =>
        WebPLossyVp8Encoder.TryEncodeInto(rgbaBytes, width, height, destination, out bytesWritten, quality);

    /// <summary>將 RGBA8 影像以有損 WebP 編碼寫入 <see cref="Stream"/>。</summary>
    public static void EncodeLossy(ReadOnlySpan<byte> rgbaBytes, int width, int height, Stream destination, int quality = 80)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = EncodeLossy(rgbaBytes, width, height, quality);
        destination.Write(bytes);
    }

    /// <summary>將 RGBA8 影像編碼為壓縮無損 <c>VP8L</c> WebP。</summary>
    public static byte[] EncodeLossless(ReadOnlySpan<byte> rgbaBytes, int width, int height) =>
        WebPLosslessEncoder.EncodeRiff(rgbaBytes, width, height);

    /// <summary>將 RGBA8 影像直寫為無損 <c>VP8L</c> WebP 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeLosslessInto(
        ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten) =>
        WebPLosslessEncoder.TryEncodeRiffInto(rgbaBytes, width, height, destination, out bytesWritten);

    /// <summary>將 RGBA8 影像以無損 WebP 編碼寫入 <see cref="Stream"/>。</summary>
    public static void EncodeLossless(ReadOnlySpan<byte> rgbaBytes, int width, int height, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = EncodeLossless(rgbaBytes, width, height);
        destination.Write(bytes);
    }

    /// <summary>將多幀影像序列編碼為動畫 WebP（<c>VP8X</c>+<c>ANIM</c>+<c>ANMF</c>）。</summary>
    public static byte[] EncodeAnimated(IReadOnlyList<ImageFrame> frames, int loopCount = 0, int quality = 100) =>
        WebPAnimationEncoder.EncodeAnimated(frames, loopCount, quality);

    /// <summary>將多幀影像序列以動畫 WebP 編碼寫入 <see cref="Stream"/>。</summary>
    public static void EncodeAnimated(IReadOnlyList<ImageFrame> frames, Stream destination, int loopCount = 0, int quality = 100)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = EncodeAnimated(frames, loopCount, quality);
        destination.Write(bytes);
    }
}
