using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public enum ImageFormat : byte
{
    Unknown = 0,
    Png = 1,
    Jpeg = 2,
    Bmp = 3,
    Gif = 4,
    WebP = 5,
    Svg = 6,
    Ico = 7,
    Avif = 8,
    Heif = 9,
    Jxl = 10,
    Wbmp = 11,
    Dng = 12,
    Psd = 13,
    Tiff = 14,
    Exr = 15,
    Hdr = 16,
    Pnm = 17,
    Jpeg2000 = 18
}

public readonly record struct ImageInfo(
    ImageFormat Format,
    int Width,
    int Height,
    string ContentType,
    string Extension);

/// <summary>純託管 32-bit Straight RGBA 點陣圖（Row-major，上至下排列）。</summary>
public sealed class RgbaImage
{
    internal const int MaxPixelCount = 64_000_000;

    public RgbaImage(int width, int height, byte[] rgbaPixels, bool hasNonOpaqueAlpha = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        ArgumentNullException.ThrowIfNull(rgbaPixels);

        long expected = (long)width * height * 4;
        if (rgbaPixels.Length < expected)
        {
            throw new ArgumentException($"RGBA buffer length ({rgbaPixels.Length}) is smaller than required ({expected}).", nameof(rgbaPixels));
        }

        Width = width;
        Height = height;
        RgbaPixels = rgbaPixels;
        HasNonOpaqueAlpha = hasNonOpaqueAlpha;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] RgbaPixels { get; }
    public bool HasNonOpaqueAlpha { get; }
    public ReadOnlySpan<byte> Pixels => RgbaPixels.AsSpan(0, Width * Height * 4);

    public static bool HasAnyNonOpaqueAlpha(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        int len = Math.Min(rgbaPixels.Length, width * height * 4);
        int pxCount = len >> 2;
        if (pxCount >= Vector<uint>.Count && BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(rgbaPixels.Slice(0, pxCount * 4));
            var alphaMask = new Vector<uint>(0xFF000000u);
            int simdW = Vector<uint>.Count;
            int i = 0;
            while (i + simdW <= words.Length)
            {
                var v = new Vector<uint>(words.Slice(i, simdW));
                if (!Vector.EqualsAll(v & alphaMask, alphaMask)) return true;
                i += simdW;
            }
            for (int k = i; k < words.Length; k++)
            {
                if ((words[k] & 0xFF000000u) != 0xFF000000u) return true;
            }
            return false;
        }

        for (int i = 3; i < len; i += 4)
        {
            if (rgbaPixels[i] < 255) return true;
        }
        return false;
    }

    internal static void SetRgba(Span<byte> dst, int di, byte r, byte g, byte b, byte a)
    {
        dst[di] = r;
        dst[di + 1] = g;
        dst[di + 2] = b;
        dst[di + 3] = a;
    }
}
