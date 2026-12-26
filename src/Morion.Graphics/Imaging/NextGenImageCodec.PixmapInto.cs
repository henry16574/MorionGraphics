using System.Buffers;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Imaging;

public static partial class NextGenImageCodec
{
    public static bool TryDecodeAvifPixmapInto(ReadOnlySpan<byte> avifBytes, Span<byte> destination, out PixmapInfo info, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? c))
            return c.TryDecodePixmapInto(avifBytes, destination, targetFormat, destinationRowBytes, out info, out _);
        info = default;
        return false;
    }
    public static bool TryEncodeAvifPixmapInto(ReadOnlySpan<byte> src, in PixmapInfo info, Span<byte> dst, out int written, int quality = 90, int srcRowBytes = 0)
    {
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? c))
        {
            written = 0;
            return false;
        }
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        return c.TryEncodePixmapInto(src, in info, srcRowBytes, in opt, dst, out written, out _);
    }
    public static bool TryDecodeHeifPixmapInto(ReadOnlySpan<byte> heifBytes, Span<byte> destination, out PixmapInfo info, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? c))
            return c.TryDecodePixmapInto(heifBytes, destination, targetFormat, destinationRowBytes, out info, out _);
        info = default;
        return false;
    }

    public static bool TryEncodeHeifPixmapInto(ReadOnlySpan<byte> src, in PixmapInfo info, Span<byte> dst, out int written, int quality = 90, int srcRowBytes = 0)
    {
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? c))
        {
            written = 0;
            return false;
        }
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        return c.TryEncodePixmapInto(src, in info, srcRowBytes, in opt, dst, out written, out _);
    }
    public static bool TryDecodeJxlPixmapInto(ReadOnlySpan<byte> jxlBytes, Span<byte> destination, out PixmapInfo info, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? c))
            return c.TryDecodePixmapInto(jxlBytes, destination, targetFormat, destinationRowBytes, out info, out _);
        info = default;
        return false;
    }

    public static bool TryEncodeJxlPixmapInto(ReadOnlySpan<byte> src, in PixmapInfo info, Span<byte> dst, out int written, bool wrapContainer = false, int quality = 100, int srcRowBytes = 0)
    {
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? c))
        {
            written = 0;
            return false;
        }
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        if (!wrapContainer) return c.TryEncodePixmapInto(src, in info, srcRowBytes, in opt, dst, out written, out _);
        if (dst.Length <= 40) { written = 0; return false; }
        long rawBudget = Math.Max(4096L, (long)info.Width * info.Height * Math.Max(4, info.BytesPerPixel) + 1024L);
        int rentSize = (int)Math.Min(dst.Length - 40, Math.Min(int.MaxValue, rawBudget));
        byte[] bare = ArrayPool<byte>.Shared.Rent(rentSize);
        try
        {
            if (!c.TryEncodePixmapInto(src, in info, srcRowBytes, in opt, bare.AsSpan(0, rentSize), out int bareLen, out _))
            { written = 0; return false; }
            byte[] wrapped = JxlContainerParser.WrapInContainer(bare.AsSpan(0, bareLen));
            if (dst.Length < wrapped.Length) { written = 0; return false; }
            wrapped.CopyTo(dst);
            written = wrapped.Length;
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(bare); }
    }
    public static bool TryDecodeDngPixmapInto(ReadOnlySpan<byte> dngBytes, Span<byte> destination, out PixmapInfo info, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? c))
            return c.TryDecodePixmapInto(dngBytes, destination, targetFormat, destinationRowBytes, out info, out _);
        info = default;
        return false;
    }

    public static bool TryEncodeDngPixmapInto(
        ReadOnlySpan<byte> src, in PixmapInfo info, Span<byte> dst, out int written,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1, int srcRowBytes = 0)
    {
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? c))
        {
            written = 0;
            return false;
        }
        if (c is IDngSoftwareImageCodec dng)
            return dng.TryEncodeDngPixmapInto(src, in info, srcRowBytes, dst, out written, bayerCfa, useDeflate, bigEndian, orientation);
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        return c.TryEncodePixmapInto(src, in info, srcRowBytes, in opt, dst, out written, out _);
    }
}
