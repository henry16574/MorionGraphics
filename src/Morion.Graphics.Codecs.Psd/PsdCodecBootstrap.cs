using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Psd.PsdCodecBootstrap), nameof(Morion.Graphics.Codecs.Psd.PsdCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Psd;

/// <summary>
/// 純託管 Adobe Photoshop (PSD / PSB) 編解碼外掛啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class PsdCodecBootstrap
{
    /// <summary>將純託管 PSD / PSB 編解碼器註冊至 <see cref="ImageCodec"/>。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(PsdSoftwareImageCodec.Instance);
    }

    /// <summary>僅當 <see cref="ImageFormat.Psd"/> 尚未註冊時才註冊純託管 PSD 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(PsdSoftwareImageCodec.Instance);
    }

    /// <summary>自 <see cref="ImageCodec"/> 移除純託管 PSD 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Psd);
    }
}
