using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

public sealed unsafe partial class LinuxNativeImageCodec
{
    /// <summary>libwebp 之最大影像邊長（WebP 位元流規格上限 16383）。</summary>
    private const int WebPMaxDimension = 16383;

    /// <summary>
    /// 以官方 <c>libwebp.so.7</c> 簡易編碼 API 編碼 WebP：<c>Quality &lt; 100</c> 走 <c>WebPEncodeRGBA</c>（VP8 有損 + 可選 ALPH），
    /// <c>Quality &gt;= 100</c> 走 <c>WebPEncodeLosslessRGBA</c>（VP8L 無損），語意與純託管 <c>ImageCodec.Encode</c> 一致。
    /// </summary>
    private bool TryEncodeWebP(RgbaImage image, in CodecOptions options, [NotNullWhen(true)] out byte[]? encoded, out string? error)
    {
        encoded = null;
        if (!HasWebP)
        {
            error = "LINUX_NATIVE_CODEC_UNAVAILABLE: WebP";
            return false;
        }
        if (image.Width <= 0 || image.Height <= 0 || image.Width > WebPMaxDimension || image.Height > WebPMaxDimension)
        {
            error = "LIBWEBP_ENCODE_INVALID_DIMENSIONS";
            return false;
        }

        nint output = 0;
        try
        {
            nuint size;
            fixed (byte* pRgba = image.RgbaPixels)
            {
                int stride = image.Width * 4;
                size = options.Quality >= 100
                    ? WebPEncodeLosslessRGBA(pRgba, image.Width, image.Height, stride, &output)
                    : WebPEncodeRGBA(pRgba, image.Width, image.Height, stride, Math.Clamp(options.Quality, 0, 100), &output);
            }

            if (size == 0 || output == 0 || size > int.MaxValue)
            {
                error = "LIBWEBP_ENCODE_FAILED";
                return false;
            }

            byte[] bytes = new byte[(int)size];
            Marshal.Copy(output, bytes, 0, bytes.Length);
            encoded = bytes;
            error = null;
            return true;
        }
        finally
        {
            if (output != 0) WebPFree(output);
        }
    }

    [LibraryImport(LibWebP)] private static partial nuint WebPEncodeRGBA(byte* rgba, int width, int height, int stride, float qualityFactor, nint* output);
    [LibraryImport(LibWebP, EntryPoint = "WebPEncodeLosslessRGBA")] private static partial nuint WebPEncodeLosslessRGBA(byte* rgba, int width, int height, int stride, nint* output);
}
