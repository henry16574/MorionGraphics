using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Av1.Av1CodecBootstrap), nameof(Morion.Graphics.Codecs.Av1.Av1CodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 純託管 AV1 / AVIF 編解碼套件啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class Av1CodecBootstrap
{
    /// <summary>將純託管 AV1 編解碼器註冊至 <see cref="ImageCodec"/>（AVIF/AVIS）與 <see cref="VideoCodecRegistry"/>（<c>av01</c>）。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(Av1SoftwareImageCodec.Instance);
        VideoCodecRegistry.Register(Av1VideoTrackDecoderFactory.Instance);
    }

    /// <summary>僅當對應格式尚未註冊時才註冊純託管 AV1 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(Av1SoftwareImageCodec.Instance);
        VideoCodecRegistry.RegisterIfUnset(Av1VideoTrackDecoderFactory.Instance);
    }

    /// <summary>自 <see cref="ImageCodec"/> 與 <see cref="VideoCodecRegistry"/> 移除純託管 AV1 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Avif);
        VideoCodecRegistry.Unregister("av01");
    }
}
