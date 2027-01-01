using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Avc.AvcCodecBootstrap), nameof(Morion.Graphics.Codecs.Avc.AvcCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Avc;

/// <summary>
/// 純託管 ITU-T H.264（<c>avc1</c>）Constrained-Baseline 編解碼套件啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class AvcCodecBootstrap
{
    /// <summary>將純託管 AVC 編碼器與解碼器以預設軟體優先權（0）註冊至 <see cref="VideoEncoderRegistry"/> 與 <see cref="VideoCodecRegistry"/>。</summary>
    public static void Register()
    {
        VideoEncoderRegistry.Register(AvcVideoFrameEncoderFactory.Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
        VideoCodecRegistry.Register(AvcVideoTrackDecoderFactory.Instance, priority: 0);
    }

    /// <summary>僅當 <c>avc1</c> 尚未註冊時才註冊純託管 AVC 編碼器與解碼器（絕不覆寫硬體或自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        VideoEncoderRegistry.RegisterIfUnset(AvcVideoFrameEncoderFactory.Instance, VideoEncoderRegistry.DefaultSoftwarePriority);
        VideoCodecRegistry.RegisterIfUnset(AvcVideoTrackDecoderFactory.Instance, priority: 0);
    }

    /// <summary>自 <see cref="VideoEncoderRegistry"/> 與 <see cref="VideoCodecRegistry"/> 移除純託管 AVC 編解碼器註冊。</summary>
    public static void Unregister()
    {
        VideoEncoderRegistry.Unregister(AvcVideoFrameEncoderFactory.Instance);
        VideoCodecRegistry.Unregister(AvcVideoTrackDecoderFactory.Instance);
    }
}
