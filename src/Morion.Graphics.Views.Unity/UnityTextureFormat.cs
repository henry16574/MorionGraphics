using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Unity;

/// <summary>Unity <c>Texture2D</c> 原始像素緩衝區格式列舉（零外部依賴）。</summary>
public enum UnityTextureFormat : byte
{
    /// <summary>每像素 4 位元組，順序 R, G, B, A（對應 <c>TextureFormat.RGBA32</c>）。</summary>
    Rgba32 = 0,

    /// <summary>每像素 4 位元組，順序 B, G, R, A（對應 <c>TextureFormat.BGRA32</c>）。</summary>
    Bgra32 = 1,

    /// <summary>每像素 3 位元組，順序 R, G, B（對應 <c>TextureFormat.RGB24</c>）。</summary>
    Rgb24 = 2,

    /// <summary>每像素 1 位元組單通道（對應 <c>TextureFormat.R8</c>）。</summary>
    R8 = 3,

    /// <summary>每像素 2 位元組 16-bit 無號單通道，Little-Endian（對應 <c>TextureFormat.R16</c>）。</summary>
    R16 = 4,

    /// <summary>每像素 4 位元組 32-bit 浮點單通道，Little-Endian（對應 <c>TextureFormat.RFloat</c>）。</summary>
    RFloat = 5,

    /// <summary>每像素 16 位元組 32-bit 浮點四通道，Little-Endian（對應 <c>TextureFormat.RGBAFloat</c>）。</summary>
    RgbaFloat = 6
}

/// <summary>與 <c>UnityEngine.Color32</c> 二進位配置完全相同的 4 位元組值型別（R, G, B, A）。</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct UnityColor32(byte R, byte G, byte B, byte A);

/// <summary>提供 <see cref="UnityTextureFormat"/> 之位元組寬度與 <see cref="PixelFormat"/> 對應查詢。</summary>
public static class UnityTextureFormatInfo
{
    /// <summary>取得指定 <see cref="UnityTextureFormat"/> 的每像素位元組數。</summary>
    /// <exception cref="ArgumentOutOfRangeException">當 <paramref name="format"/> 非已定義格式時擲出。</exception>
    public static int GetBytesPerPixel(UnityTextureFormat format) => format switch
    {
        UnityTextureFormat.Rgba32 => 4,
        UnityTextureFormat.Bgra32 => 4,
        UnityTextureFormat.Rgb24 => 3,
        UnityTextureFormat.R8 => 1,
        UnityTextureFormat.R16 => 2,
        UnityTextureFormat.RFloat => 4,
        UnityTextureFormat.RgbaFloat => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported Unity texture format.")
    };

    /// <summary>取得與指定 <see cref="UnityTextureFormat"/> 位元組配置等價的 Morion <see cref="PixelFormat"/>。</summary>
    /// <exception cref="ArgumentOutOfRangeException">當 <paramref name="format"/> 非已定義格式時擲出。</exception>
    public static PixelFormat ToMorionPixelFormat(UnityTextureFormat format) => format switch
    {
        UnityTextureFormat.Rgba32 => PixelFormat.Rgba8888,
        UnityTextureFormat.Bgra32 => PixelFormat.Bgra8888,
        UnityTextureFormat.Rgb24 => PixelFormat.Rgb888,
        UnityTextureFormat.R8 => PixelFormat.Gray8,
        UnityTextureFormat.R16 => PixelFormat.Gray16,
        UnityTextureFormat.RFloat => PixelFormat.GrayF32,
        UnityTextureFormat.RgbaFloat => PixelFormat.RgbaF32,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported Unity texture format.")
    };
}
