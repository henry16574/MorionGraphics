using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Codecs.Jxl.JxlCodecBootstrap), nameof(Morion.Graphics.Codecs.Jxl.JxlCodecBootstrap.RegisterIfUnset), 10)]

namespace Morion.Graphics.Codecs.Jxl;

/// <summary>
/// Explicit, reflection-free, NativeAOT-compatible registration entry point for the pure-managed JPEG XL codec plugin.
/// </summary>
public static class JxlCodecBootstrap
{
    /// <summary>Registers the pure-managed ISO/IEC 18181-1 JPEG XL codec with <see cref="ImageCodec"/>.</summary>
    public static void Register()
    {
        ImageCodec.RegisterSoftwareCodec(JxlSoftwareImageCodec.Instance);
    }

    /// <summary>Registers the pure-managed JPEG XL codec only if <see cref="ImageFormat.Jxl"/> is not already registered.</summary>
    public static void RegisterIfUnset()
    {
        ImageCodec.RegisterSoftwareCodecIfUnset(JxlSoftwareImageCodec.Instance);
    }

    /// <summary>Unregisters the pure-managed JPEG XL codec from <see cref="ImageCodec"/>.</summary>
    public static void Unregister()
    {
        ImageCodec.UnregisterSoftwareCodec(ImageFormat.Jxl);
    }
}
