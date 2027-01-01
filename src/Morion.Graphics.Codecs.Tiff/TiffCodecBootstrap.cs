using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Tiff.TiffCodecBootstrap), nameof(Morion.Graphics.Codecs.Tiff.TiffCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Tiff;

/// <summary>
/// 純託管 TIFF 6.0 / BigTIFF 編解碼外掛啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class TiffCodecBootstrap
{
    /// <summary>將純託管 TIFF / BigTIFF 編解碼器註冊至 <see cref="ImageCodec"/>。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(TiffSoftwareImageCodec.Instance);
    }

    /// <summary>僅當 <see cref="ImageFormat.Tiff"/> 尚未註冊時才註冊純託管 TIFF 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(TiffSoftwareImageCodec.Instance);
    }

    /// <summary>自 <see cref="ImageCodec"/> 移除純託管 TIFF 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Tiff);
    }
}
