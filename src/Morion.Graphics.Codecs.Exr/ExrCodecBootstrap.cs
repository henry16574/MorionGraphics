using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Exr.ExrCodecBootstrap), nameof(Morion.Graphics.Codecs.Exr.ExrCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Exr;

/// <summary>
/// 純託管 OpenEXR 2.0 Scanline 編解碼外掛啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class ExrCodecBootstrap
{
    /// <summary>將純託管 OpenEXR 編解碼器註冊至 <see cref="ImageCodec"/>。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(ExrSoftwareImageCodec.Instance);
    }

    /// <summary>僅當 <see cref="ImageFormat.Exr"/> 尚未註冊時才註冊純託管 OpenEXR 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(ExrSoftwareImageCodec.Instance);
    }

    /// <summary>自 <see cref="ImageCodec"/> 移除純託管 OpenEXR 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Exr);
    }
}
