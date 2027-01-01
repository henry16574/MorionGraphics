using System.Buffers.Binary;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public enum PixelFormat : byte
{
    Rgba8888 = 0,
    Bgra8888 = 1,
    Rgb565 = 2,
    Rgb888x = 3,
    Rgba1010102 = 4,
    RgbaF16 = 5,
    RgbaF32 = 6,
    Gray8 = 7,
    Alpha8 = 8,
    Rgba16161616 = 9,
    Gray16 = 10,
    Rgb888 = 11,
    Rgb161616 = 12,
    Bgr888 = 13,
    Bgr161616 = 14,
    GrayF32 = 15,
    RgbF32 = 16
}

public enum AlphaType : byte
{
    Opaque = 0,
    Premultiplied = 1,
    Unpremultiplied = 2
}

public readonly record struct PixmapInfo(
    int Width,
    int Height,
    PixelFormat Format = PixelFormat.Rgba8888,
    AlphaType AlphaType = AlphaType.Unpremultiplied,
    ColorSpace? ColorSpace = null)
{
    public int BytesPerPixel => Format switch
    {
        PixelFormat.Rgba8888 => 4,
        PixelFormat.Bgra8888 => 4,
        PixelFormat.Rgb565 => 2,
        PixelFormat.Rgb888x => 4,
        PixelFormat.Rgba1010102 => 4,
        PixelFormat.RgbaF16 => 8,
        PixelFormat.RgbaF32 => 16,
        PixelFormat.Gray8 => 1,
        PixelFormat.Alpha8 => 1,
        PixelFormat.Rgba16161616 => 8,
        PixelFormat.Gray16 => 2,
        PixelFormat.Rgb888 => 3,
        PixelFormat.Rgb161616 => 6,
        PixelFormat.Bgr888 => 3,
        PixelFormat.Bgr161616 => 6,
        PixelFormat.GrayF32 => 4,
        PixelFormat.RgbF32 => 12,
        _ => throw new ArgumentOutOfRangeException(nameof(Format), Format, "Unsupported pixel format.")
    };

    public int MinimumRowBytes => checked(Width * BytesPerPixel);
    public ColorSpace EffectiveColorSpace => ColorSpace ?? ColorManagement.ColorSpace.Srgb;
}

/// <summary>零拷貝外部像素緩衝區包裝（對應 Skia <c>SKPixmap</c>），支援 9 種像素格式與色彩空間轉換。</summary>
public sealed class Pixmap
{
    private readonly Memory<byte> _pixels;

    public Pixmap(PixmapInfo info, Memory<byte> pixels, int rowBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(info.Width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(info.Height, 0);

        int minRow = info.MinimumRowBytes;
        int stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow)
            throw new ArgumentOutOfRangeException(nameof(rowBytes), "RowBytes cannot be smaller than Width * BytesPerPixel.");

        long required = ((long)(info.Height - 1) * stride) + minRow;
        if (pixels.Length < required)
            throw new ArgumentException($"Pixel buffer length {pixels.Length} is smaller than required {required}.", nameof(pixels));

        Info = info;
        _pixels = pixels;
        RowBytes = stride;
    }

    public PixmapInfo Info { get; }
    public int Width => Info.Width;
    public int Height => Info.Height;
    public int RowBytes { get; }
    public Span<byte> Span => _pixels.Span;
    public ReadOnlySpan<byte> ReadOnlySpan => _pixels.Span;
    internal Memory<byte> PixelMemory => _pixels;

    public static Pixmap Allocate(PixmapInfo info)
    {
        byte[] buffer = new byte[checked(info.Height * info.MinimumRowBytes)];
        return new Pixmap(info, buffer, info.MinimumRowBytes);
    }

    public static Pixmap FromRgbaImage(RgbaImage image, ColorSpace? colorSpace = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width,
            image.Height,
            PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            colorSpace ?? ColorSpace.Srgb);
        return new Pixmap(info, image.RgbaPixels.AsMemory(0, image.Width * image.Height * 4), image.Width * 4);
    }

    public ColorF GetPixelColorF(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException(nameof(x));

        int offset = (y * RowBytes) + (x * Info.BytesPerPixel);
        ColorF raw = PixelConverter.ReadPixel(_pixels.Span[offset..], Info.Format);
        return Info.AlphaType switch
        {
            AlphaType.Opaque => raw with { A = 1f },
            AlphaType.Premultiplied => raw.Unpremultiply(),
            _ => raw
        };
    }

    public void SetPixelColorF(int x, int y, ColorF color)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException(nameof(x));

        ColorF encoded = Info.AlphaType switch
        {
            AlphaType.Opaque => color with { A = 1f },
            AlphaType.Premultiplied => color.Premultiply(),
            _ => color
        };

        int offset = (y * RowBytes) + (x * Info.BytesPerPixel);
        PixelConverter.WritePixel(_pixels.Span[offset..], Info.Format, encoded);
    }

    public Pixmap ConvertTo(PixmapInfo targetInfo)
    {
        Pixmap dst = Allocate(targetInfo);
        PixelConverter.Convert(this, dst);
        return dst;
    }

    public RgbaImage ToRgbaImage()
    {
        var rgbaInfo = new PixmapInfo(Width, Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        byte[] outBytes = new byte[Width * Height * 4];
        var dst = new Pixmap(rgbaInfo, outBytes, Width * 4);
        PixelConverter.Convert(this, dst);
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(outBytes, Width, Height);
        return new RgbaImage(Width, Height, outBytes, hasAlpha);
    }
}

public static partial class PixelConverter
{
    public static void Convert(Pixmap src, Pixmap dst)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(dst);
        if (src.Width != dst.Width || src.Height != dst.Height)
            throw new ArgumentException("Source and destination pixmaps must have identical dimensions.");

        int w = src.Width;
        int h = src.Height;
        int srcBpp = src.Info.BytesPerPixel;
        int dstBpp = dst.Info.BytesPerPixel;
        ColorSpace srcCs = src.Info.EffectiveColorSpace;
        ColorSpace dstCs = dst.Info.EffectiveColorSpace;
        bool sameCs = ReferenceEquals(srcCs, dstCs);

        Span<byte> srcSpan = src.Span;
        Span<byte> dstSpan = dst.Span;

        if (sameCs && src.Info.Format == dst.Info.Format && src.Info.AlphaType == dst.Info.AlphaType)
        {
            int rowLen = w * srcBpp;
            if (src.RowBytes == rowLen && dst.RowBytes == rowLen)
            {
                srcSpan[..(rowLen * h)].CopyTo(dstSpan);
                return;
            }
            for (int y = 0; y < h; y++)
            {
                srcSpan.Slice(y * src.RowBytes, rowLen).CopyTo(dstSpan.Slice(y * dst.RowBytes, rowLen));
            }
            return;
        }

        if (sameCs && TryConvertFast(src.PixelMemory, dst.PixelMemory, w, h, src.RowBytes, dst.RowBytes, src.Info.Format, dst.Info.Format, src.Info.AlphaType, dst.Info.AlphaType))
        {
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int sRow = y * src.RowBytes;
            int dRow = y * dst.RowBytes;
            for (int x = 0; x < w; x++)
            {
                ColorF c = ReadPixel(srcSpan[(sRow + (x * srcBpp))..], src.Info.Format);
                if (src.Info.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (src.Info.AlphaType == AlphaType.Premultiplied) c = c.Unpremultiply();

                if (!sameCs) c = srcCs.Convert(c, dstCs);

                if (dst.Info.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (dst.Info.AlphaType == AlphaType.Premultiplied) c = c.Premultiply();

                WritePixel(dstSpan[(dRow + (x * dstBpp))..], dst.Info.Format, c);
            }
        }
    }

    internal static ColorF ReadPixel(ReadOnlySpan<byte> src, PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888 => new ColorF(src[0] / 255f, src[1] / 255f, src[2] / 255f, src[3] / 255f),
        PixelFormat.Bgra8888 => new ColorF(src[2] / 255f, src[1] / 255f, src[0] / 255f, src[3] / 255f),
        PixelFormat.Rgb888x => new ColorF(src[0] / 255f, src[1] / 255f, src[2] / 255f, 1f),
        PixelFormat.Rgb565 => ReadRgb565(BinaryPrimitives.ReadUInt16LittleEndian(src)),
        PixelFormat.Rgba1010102 => ReadRgba1010102(BinaryPrimitives.ReadUInt32LittleEndian(src)),
        PixelFormat.RgbaF16 => new ColorF(
            (float)BinaryPrimitives.ReadHalfLittleEndian(src),
            (float)BinaryPrimitives.ReadHalfLittleEndian(src[2..]),
            (float)BinaryPrimitives.ReadHalfLittleEndian(src[4..]),
            (float)BinaryPrimitives.ReadHalfLittleEndian(src[6..])),
        PixelFormat.RgbaF32 => new ColorF(
            BinaryPrimitives.ReadSingleLittleEndian(src),
            BinaryPrimitives.ReadSingleLittleEndian(src[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(src[8..]),
            BinaryPrimitives.ReadSingleLittleEndian(src[12..])),
        PixelFormat.Gray8 => new ColorF(src[0] / 255f, src[0] / 255f, src[0] / 255f, 1f),
        PixelFormat.Alpha8 => new ColorF(0f, 0f, 0f, src[0] / 255f),
        PixelFormat.Rgba16161616 => new ColorF(
            BinaryPrimitives.ReadUInt16LittleEndian(src) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[2..]) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[6..]) / 65535f),
        PixelFormat.Gray16 => ReadGray16(BinaryPrimitives.ReadUInt16LittleEndian(src)),
        PixelFormat.Rgb888 => new ColorF(src[0] / 255f, src[1] / 255f, src[2] / 255f, 1f),
        PixelFormat.Rgb161616 => new ColorF(
            BinaryPrimitives.ReadUInt16LittleEndian(src) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[2..]) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) / 65535f,
            1f),
        PixelFormat.Bgr888 => new ColorF(src[2] / 255f, src[1] / 255f, src[0] / 255f, 1f),
        PixelFormat.Bgr161616 => new ColorF(
            BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src[2..]) / 65535f,
            BinaryPrimitives.ReadUInt16LittleEndian(src) / 65535f,
            1f),
        PixelFormat.GrayF32 => ReadGrayF32(BinaryPrimitives.ReadSingleLittleEndian(src)),
        PixelFormat.RgbF32 => new ColorF(
            BinaryPrimitives.ReadSingleLittleEndian(src),
            BinaryPrimitives.ReadSingleLittleEndian(src[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(src[8..]),
            1f),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };

    internal static void WritePixel(Span<byte> dst, PixelFormat format, ColorF c)
    {
        switch (format)
        {
            case PixelFormat.Rgba8888:
                dst[0] = ToByte(c.R); dst[1] = ToByte(c.G); dst[2] = ToByte(c.B); dst[3] = ToByte(c.A);
                break;

            case PixelFormat.Bgra8888:
                dst[0] = ToByte(c.B); dst[1] = ToByte(c.G); dst[2] = ToByte(c.R); dst[3] = ToByte(c.A);
                break;

            case PixelFormat.Rgb888x:
                dst[0] = ToByte(c.R); dst[1] = ToByte(c.G); dst[2] = ToByte(c.B); dst[3] = 255;
                break;

            case PixelFormat.Rgb565:
            {
                uint r5 = (uint)Math.Clamp(MathF.Round(c.R * 31f), 0f, 31f);
                uint g6 = (uint)Math.Clamp(MathF.Round(c.G * 63f), 0f, 63f);
                uint b5 = (uint)Math.Clamp(MathF.Round(c.B * 31f), 0f, 31f);
                ushort packed = (ushort)((r5 << 11) | (g6 << 5) | b5);
                BinaryPrimitives.WriteUInt16LittleEndian(dst, packed);
                break;
            }

            case PixelFormat.Rgba1010102:
            {
                uint r10 = (uint)Math.Clamp(MathF.Round(c.R * 1023f), 0f, 1023f);
                uint g10 = (uint)Math.Clamp(MathF.Round(c.G * 1023f), 0f, 1023f);
                uint b10 = (uint)Math.Clamp(MathF.Round(c.B * 1023f), 0f, 1023f);
                uint a2 = (uint)Math.Clamp(MathF.Round(c.A * 3f), 0f, 3f);
                uint packed = r10 | (g10 << 10) | (b10 << 20) | (a2 << 30);
                BinaryPrimitives.WriteUInt32LittleEndian(dst, packed);
                break;
            }

            case PixelFormat.RgbaF16:
                BinaryPrimitives.WriteHalfLittleEndian(dst, (Half)c.R);
                BinaryPrimitives.WriteHalfLittleEndian(dst[2..], (Half)c.G);
                BinaryPrimitives.WriteHalfLittleEndian(dst[4..], (Half)c.B);
                BinaryPrimitives.WriteHalfLittleEndian(dst[6..], (Half)c.A);
                break;

            case PixelFormat.RgbaF32:
                BinaryPrimitives.WriteSingleLittleEndian(dst, c.R);
                BinaryPrimitives.WriteSingleLittleEndian(dst[4..], c.G);
                BinaryPrimitives.WriteSingleLittleEndian(dst[8..], c.B);
                BinaryPrimitives.WriteSingleLittleEndian(dst[12..], c.A);
                break;

            case PixelFormat.Gray8:
                dst[0] = ToByte((0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B));
                break;

            case PixelFormat.Alpha8:
                dst[0] = ToByte(c.A);
                break;

            case PixelFormat.Rgba16161616:
                BinaryPrimitives.WriteUInt16LittleEndian(dst, ToUInt16(c.R));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[2..], ToUInt16(c.G));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], ToUInt16(c.B));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[6..], ToUInt16(c.A));
                break;

            case PixelFormat.Gray16:
                BinaryPrimitives.WriteUInt16LittleEndian(dst, ToUInt16((0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B)));
                break;

            case PixelFormat.Rgb888:
                dst[0] = ToByte(c.R); dst[1] = ToByte(c.G); dst[2] = ToByte(c.B);
                break;

            case PixelFormat.Rgb161616:
                BinaryPrimitives.WriteUInt16LittleEndian(dst, ToUInt16(c.R));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[2..], ToUInt16(c.G));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], ToUInt16(c.B));
                break;

            case PixelFormat.Bgr888:
                dst[0] = ToByte(c.B); dst[1] = ToByte(c.G); dst[2] = ToByte(c.R);
                break;

            case PixelFormat.Bgr161616:
                BinaryPrimitives.WriteUInt16LittleEndian(dst, ToUInt16(c.B));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[2..], ToUInt16(c.G));
                BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], ToUInt16(c.R));
                break;

            case PixelFormat.GrayF32:
                BinaryPrimitives.WriteSingleLittleEndian(dst, (0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B));
                break;

            case PixelFormat.RgbF32:
                BinaryPrimitives.WriteSingleLittleEndian(dst, c.R);
                BinaryPrimitives.WriteSingleLittleEndian(dst[4..], c.G);
                BinaryPrimitives.WriteSingleLittleEndian(dst[8..], c.B);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.");
        }
    }

    private static ColorF ReadRgb565(ushort v) => new(
        ((v >> 11) & 0x1F) / 31f,
        ((v >> 5) & 0x3F) / 63f,
        (v & 0x1F) / 31f,
        1f);

    private static ColorF ReadRgba1010102(uint v) => new(
        (v & 0x3FFu) / 1023f,
        ((v >> 10) & 0x3FFu) / 1023f,
        ((v >> 20) & 0x3FFu) / 1023f,
        ((v >> 30) & 0x3u) / 3f);

    private static ColorF ReadGray16(ushort v)
    {
        float f = v / 65535f;
        return new ColorF(f, f, f, 1f);
    }

    private static ColorF ReadGrayF32(float f) => new(f, f, f, 1f);

    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);

    private static ushort ToUInt16(float v) => (ushort)Math.Clamp(MathF.Round(v * 65535f), 0f, 65535f);
}
