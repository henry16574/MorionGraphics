using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Jp2.Jp2CodecBootstrap), nameof(Morion.Graphics.Codecs.Jp2.Jp2CodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Jp2;

/// <summary>
/// 純託管 ISO/IEC 15444-1 JPEG 2000（.jp2 / .j2k）編解碼外掛啟動註冊入口（顯式、無反射、完全相容 NativeAOT）。
/// </summary>
public static class Jp2CodecBootstrap
{
    /// <summary>將純託管 JPEG 2000 編解碼器註冊至 <see cref="ImageCodec"/>。</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(Jp2SoftwareImageCodec.Instance);
    }

    /// <summary>僅當 <see cref="ImageFormat.Jpeg2000"/> 尚未註冊時才註冊純託管 JPEG 2000 編解碼器（供編譯期自動探索使用，絕不覆寫自訂實作）。</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(Jp2SoftwareImageCodec.Instance);
    }

    /// <summary>自 <see cref="ImageCodec"/> 移除純託管 JPEG 2000 編解碼器註冊。</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Jpeg2000);
    }
}
