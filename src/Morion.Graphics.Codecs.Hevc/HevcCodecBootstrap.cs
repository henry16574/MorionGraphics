using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Hevc.HevcCodecBootstrap), nameof(Morion.Graphics.Codecs.Hevc.HevcCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// 純託管 ITU-T H.265 / HEIF 編解碼套件啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class HevcCodecBootstrap
{
    /// <summary>將純託管 HEVC 編解碼器註冊至 <see cref="ImageCodec"/>（HEIF/HEIC）、<see cref="VideoCodecRegistry"/> 與 <see cref="VideoEncoderRegistry"/>（<c>hvc1</c> 與 <c>hev1</c>）。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(HevcSoftwareImageCodec.Instance);
        VideoCodecRegistry.Register(HevcVideoTrackDecoderFactory.Hvc1Instance);
        VideoCodecRegistry.Register(HevcVideoTrackDecoderFactory.Hev1Instance);
        VideoEncoderRegistry.Register(HevcVideoFrameEncoderFactory.Hvc1Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
        VideoEncoderRegistry.Register(HevcVideoFrameEncoderFactory.Hev1Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
    }

    /// <summary>僅當對應格式尚未註冊時才註冊純託管 HEVC 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(HevcSoftwareImageCodec.Instance);
        VideoCodecRegistry.RegisterIfUnset(HevcVideoTrackDecoderFactory.Hvc1Instance);
        VideoCodecRegistry.RegisterIfUnset(HevcVideoTrackDecoderFactory.Hev1Instance);
        VideoEncoderRegistry.RegisterIfUnset(HevcVideoFrameEncoderFactory.Hvc1Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
        VideoEncoderRegistry.RegisterIfUnset(HevcVideoFrameEncoderFactory.Hev1Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
    }

    /// <summary>自 <see cref="ImageCodec"/>、<see cref="VideoCodecRegistry"/> 與 <see cref="VideoEncoderRegistry"/> 移除純託管 HEVC 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Heif);
        VideoCodecRegistry.Unregister("hvc1");
        VideoCodecRegistry.Unregister("hev1");
        VideoEncoderRegistry.Unregister(HevcVideoFrameEncoderFactory.Hvc1Instance);
        VideoEncoderRegistry.Unregister(HevcVideoFrameEncoderFactory.Hev1Instance);
    }
}
