using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.CrossPlatform.AndroidImageDecoderNative;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Android NDK 原生影像編解碼提供者（直接呼叫 <c>libjnigraphics.so</c> 之 API 30+ <c>AImageDecoder</c>
/// 與 <c>AndroidBitmap_compress</c>，零 JVM / JNI 負擔且完全相容 NativeAOT）：
/// 支援 PNG / JPEG / WebP（無損與有損）/ GIF / BMP / ICO / WBMP / HEIF / DNG 解碼（視系統版本），
/// API 31+ 支援 GIF/WebP 多影格動畫解碼，編碼支援 JPEG / PNG / WebP 無損與有損。
/// 不支援之格式或環境不可用時皆安全回傳 <c>false</c>，由上層無縫回退純託管軟體編解碼器。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
public unsafe class AndroidImageDecoderCodec : IHardwareImageCodec
{
    private const long MaxPixelCount = 67_108_864L;
    private const long MaxAnimatedTotalPixels = 268_435_456L;
    private const int MaxAnimatedFrames = 1024;

    private bool? _nativeAvailable;

    public string BackendName => "Android.Ndk.ImageDecoder";

    public bool IsAvailable
    {
        get
        {
            if (!IsAndroidPlatform()) return false;
            return _nativeAvailable ??= TryProbeNativeLibrary();
        }
    }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!IsAvailable)
        {
            error = "ANDROID_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }
        if (encodedBytes.IsEmpty)
        {
            error = "ANDROID_NATIVE_EMPTY_INPUT";
            return false;
        }
        if (ImageCodec.DetectFormat(encodedBytes) == ImageFormat.Avif)
        {
            // Android 15 AImageDecoder 對 AVIF matrix_coefficients（特別是 Identity/GBR 無損與 BT.601）存在嚴重色偏（實測 14~30 dB），
            // 明確回退至純託管 Av1SoftwareImageCodec 以確保色彩精確合規。
            error = "ANDROID_NATIVE_AVIF_FALLBACK_TO_MANAGED";
            return false;
        }

        nint decoder = 0;
        try
        {
            fixed (byte* pData = encodedBytes)
            {
                int createRc = AImageDecoder_createFromBuffer(pData, (nuint)encodedBytes.Length, &decoder);
                if (createRc != ResultSuccess || decoder == 0)
                {
                    error = $"ANDROID_IMAGEDECODER_CREATE_FAILED: {createRc}";
                    return false;
                }

                nint header = AImageDecoder_getHeaderInfo(decoder);
                int w = AImageDecoderHeaderInfo_getWidth(header);
                int h = AImageDecoderHeaderInfo_getHeight(header);
                if (w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
                {
                    error = "ANDROID_IMAGEDECODER_INVALID_DIMENSIONS";
                    return false;
                }

                if (AImageDecoder_setAndroidBitmapFormat(decoder, BitmapFormatRgba8888) != ResultSuccess)
                {
                    error = "ANDROID_IMAGEDECODER_SET_FORMAT_FAILED";
                    return false;
                }
                bool unpremulHandledByDecoder = AImageDecoder_setUnpremultipliedRequired(decoder, true) == ResultSuccess;

                nuint minStride = AImageDecoder_getMinimumStride(decoder);
                int stride = checked((int)minStride);
                if (stride < w * 4)
                {
                    error = "ANDROID_IMAGEDECODER_INVALID_STRIDE";
                    return false;
                }

                byte[] decoded = new byte[stride * h];
                fixed (byte* pDst = decoded)
                {
                    int decodeRc = AImageDecoder_decodeImage(decoder, pDst, minStride, (nuint)decoded.Length);
                    if (decodeRc != ResultSuccess)
                    {
                        error = $"ANDROID_IMAGEDECODER_DECODE_FAILED: {decodeRc}";
                        return false;
                    }
                }

                byte[] tight = ExtractTightRgba(decoded, w, h, stride, unpremultiply: !unpremulHandledByDecoder);
                var rawImg = new RgbaImage(w, h, tight, RgbaImage.HasAnyNonOpaqueAlpha(tight, w, h));
                image = ApplyDecodeOptions(rawImg, in options, out error);
                return image is not null;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            error = "ANDROID_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }
        finally
        {
            if (decoder != 0) AImageDecoder_delete(decoder);
        }
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        if (!IsAvailable)
        {
            error = "ANDROID_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }
        if (encodedBytes.IsEmpty)
        {
            error = "ANDROID_NATIVE_EMPTY_INPUT";
            return false;
        }
        if (ImageCodec.DetectFormat(encodedBytes) == ImageFormat.Avif)
        {
            // Android 15 AImageDecoder 對 AVIF matrix_coefficients（特別是 Identity/GBR 無損與 BT.601）存在嚴重色偏（實測 14~30 dB），
            // 明確回退至純託管 Av1SoftwareImageCodec 以確保色彩精確合規。
            error = "ANDROID_NATIVE_AVIF_FALLBACK_TO_MANAGED";
            return false;
        }

        if (TryDecodeAnimatedNative(encodedBytes, in options, out animated, out error))
        {
            return true;
        }

        // 誠實回傳 false 讓上層回退純託管多影格動畫解碼器（例如 API 30 或 APNG），避免截斷為單幀。
        error ??= "ANDROID_IMAGEDECODER_ANIMATED_FALLBACK_TO_MANAGED";
        return false;
    }

    public bool TryEncode(
        RgbaImage image,
        ImageFormat format,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        ArgumentNullException.ThrowIfNull(image);

        if (!IsAvailable)
        {
            error = "ANDROID_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }

        if (!TryMapCompressFormat(format, options.Quality, out int nativeFmt, out int quality))
        {
            error = $"ANDROID_NATIVE_ENCODE_UNSUPPORTED: {format}";
            return false;
        }

        try
        {
            if (!image.HasNonOpaqueAlpha)
            {
                return TryCompressRgba(image.RgbaPixels, image.Width, image.Height, BitmapFlagsAlphaOpaque, nativeFmt, quality, out encoded, out error);
            }

            if (TryCompressRgba(image.RgbaPixels, image.Width, image.Height, BitmapFlagsAlphaUnpremul, nativeFmt, quality, out encoded, out _))
            {
                error = null;
                return true;
            }

            byte[] premul = PremultiplyCopy(image.RgbaPixels, image.Width, image.Height);
            return TryCompressRgba(premul, image.Width, image.Height, BitmapFlagsAlphaPremul, nativeFmt, quality, out encoded, out error);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            error = "ANDROID_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }
    }

    /// <summary>偵測是否運行於 Android 平台（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool IsAndroidPlatform() => AndroidHostEnvironment.IsAndroidRuntime();

    /// <summary>探測 <c>libjnigraphics.so</c> 與 API 30+ <c>AImageDecoder_createFromBuffer</c> 是否可用（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TryProbeNativeLibrary() =>
        TryLoadJniGraphics(out nint lib) &&
        NativeLibrary.TryGetExport(lib, "AImageDecoder_createFromBuffer", out _) &&
        NativeLibrary.TryGetExport(lib, "AndroidBitmap_compress", out _);

    internal static bool TryMapCompressFormat(ImageFormat format, int requestedQuality, out int nativeFormat, out int quality)
    {
        int clamped = Math.Clamp(requestedQuality, 0, 100);
        switch (format)
        {
            case ImageFormat.Jpeg:
                nativeFormat = CompressFormatJpeg;
                quality = clamped;
                return true;

            case ImageFormat.Png:
                nativeFormat = CompressFormatPng;
                quality = 100;
                return true;

            case ImageFormat.WebP:
                if (clamped >= 100)
                {
                    nativeFormat = CompressFormatWebPLossless;
                    quality = 100;
                }
                else
                {
                    nativeFormat = CompressFormatWebPLossy;
                    quality = clamped;
                }
                return true;

            default:
                nativeFormat = -1;
                quality = 0;
                return false;
        }
    }

    private static bool TryDecodeAnimatedNative(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        error = null;
        if (!TryGetAnimatedExports(out AnimatedExports anim))
        {
            return false;
        }

        nint decoder = 0;
        nint frameInfo = 0;
        try
        {
            fixed (byte* pData = encodedBytes)
            {
                if (AImageDecoder_createFromBuffer(pData, (nuint)encodedBytes.Length, &decoder) != ResultSuccess || decoder == 0)
                {
                    return false;
                }

                if (anim.IsAnimated(decoder) == 0)
                {
                    return false;
                }

                nint header = AImageDecoder_getHeaderInfo(decoder);
                int w = AImageDecoderHeaderInfo_getWidth(header);
                int h = AImageDecoderHeaderInfo_getHeight(header);
                if (w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
                {
                    return false;
                }

                if (AImageDecoder_setAndroidBitmapFormat(decoder, BitmapFormatRgba8888) != ResultSuccess)
                {
                    error = "ANDROID_IMAGEDECODER_SET_FORMAT_FAILED";
                    return false;
                }
                // 動畫影格交由解碼器維持預乘畫布以支援混合疊加，再於每影格複製後反預乘。
                nuint minStride = AImageDecoder_getMinimumStride(decoder);
                int stride = checked((int)minStride);
                if (stride < w * 4) return false;

                frameInfo = anim.FrameInfoCreate();
                if (frameInfo == 0) return false;

                int rawRepeat = anim.GetRepeatCount(decoder);
                int loopCount = rawRepeat == int.MaxValue ? 0 : Math.Max(0, rawRepeat + 1);

                byte[] workingCanvas = new byte[stride * h];
                var frames = new List<ImageFrame>(16);
                long totalPixels = 0;
                int outW = 0, outH = 0;

                fixed (byte* pCanvas = workingCanvas)
                {
                    for (int frameIndex = 0; frameIndex < MaxAnimatedFrames; frameIndex++)
                    {
                        int decodeRc = AImageDecoder_decodeImage(decoder, pCanvas, minStride, (nuint)workingCanvas.Length);
                        if (decodeRc == ResultFinished) break;
                        if (decodeRc != ResultSuccess) return false;

                        int delayMs = 0;
                        if (anim.GetFrameInfo(decoder, frameInfo) == ResultSuccess)
                        {
                            long durationNs = anim.FrameInfoGetDuration(frameInfo);
                            if (durationNs > 0)
                            {
                                delayMs = (int)Math.Clamp(durationNs / 1_000_000L, 0L, int.MaxValue);
                            }
                        }

                        byte[] tight = ExtractTightRgba(workingCanvas, w, h, stride, unpremultiply: true);
                        var rawFrame = new RgbaImage(w, h, tight, RgbaImage.HasAnyNonOpaqueAlpha(tight, w, h));
                        RgbaImage? finalFrame = ApplyDecodeOptions(rawFrame, in options, out error);
                        if (finalFrame is null) return false;

                        totalPixels += (long)finalFrame.Width * finalFrame.Height;
                        if (totalPixels > MaxAnimatedTotalPixels)
                        {
                            error = "ANDROID_IMAGEDECODER_ANIMATION_TOO_LARGE";
                            return false;
                        }

                        if (frames.Count == 0) { outW = finalFrame.Width; outH = finalFrame.Height; }
                        frames.Add(new ImageFrame(finalFrame, delayMs));

                        int advRc = anim.AdvanceFrame(decoder);
                        if (advRc == ResultFinished) break;
                        if (advRc != ResultSuccess) break;
                    }
                }

                if (frames.Count <= 1)
                {
                    return false;
                }

                animated = new AnimatedImage(outW, outH, loopCount, frames);
                error = null;
                return true;
            }
        }
        finally
        {
            if (frameInfo != 0) anim.FrameInfoDelete(frameInfo);
            if (decoder != 0) AImageDecoder_delete(decoder);
        }
    }

    private static bool TryCompressRgba(
        byte[] rgba,
        int width,
        int height,
        uint alphaFlags,
        int nativeFormat,
        int quality,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        int stride = checked(width * 4);
        if (rgba.Length < stride * height)
        {
            error = "ANDROID_BITMAP_INVALID_BUFFER";
            return false;
        }

        var info = new AndroidBitmapInfo
        {
            Width = (uint)width,
            Height = (uint)height,
            Stride = (uint)stride,
            Format = BitmapFormatRgba8888,
            Flags = alphaFlags
        };

        using var ms = new MemoryStream(Math.Max(256, (width * height) / 2));
        GCHandle gch = GCHandle.Alloc(ms);
        try
        {
            fixed (byte* pPx = rgba)
            {
                int rc = AndroidBitmap_compress(&info, DataSpaceSrgb, pPx, nativeFormat, quality, (void*)GCHandle.ToIntPtr(gch), &WriteCallback);
                if (rc != ResultSuccess || ms.Length == 0)
                {
                    error = $"ANDROID_BITMAP_COMPRESS_FAILED: {rc}";
                    return false;
                }
            }

            encoded = ms.ToArray();
            error = null;
            return true;
        }
        finally
        {
            gch.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte WriteCallback(void* userContext, void* data, nuint size)
    {
        try
        {
            var ms = (MemoryStream)GCHandle.FromIntPtr((nint)userContext).Target!;
            ms.Write(new ReadOnlySpan<byte>(data, checked((int)size)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private static byte[] ExtractTightRgba(byte[] src, int width, int height, int srcStride, bool unpremultiply)
    {
        int dstStride = width * 4;
        byte[] dst = new byte[dstStride * height];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(src, y * srcStride, dst, y * dstStride, dstStride);
        }

        if (unpremultiply)
        {
            for (int i = 0; i < dst.Length; i += 4)
            {
                uint a = dst[i + 3];
                if (a == 255u) continue;
                if (a == 0u)
                {
                    dst[i] = 0;
                    dst[i + 1] = 0;
                    dst[i + 2] = 0;
                    continue;
                }
                uint half = a >> 1;
                dst[i] = (byte)Math.Min(255u, ((dst[i] * 255u) + half) / a);
                dst[i + 1] = (byte)Math.Min(255u, ((dst[i + 1] * 255u) + half) / a);
                dst[i + 2] = (byte)Math.Min(255u, ((dst[i + 2] * 255u) + half) / a);
            }
        }

        return dst;
    }

    private static byte[] PremultiplyCopy(byte[] src, int width, int height)
    {
        int len = width * height * 4;
        byte[] dst = new byte[len];
        for (int i = 0; i < len; i += 4)
        {
            uint a = src[i + 3];
            dst[i + 3] = (byte)a;
            if (a == 255u)
            {
                dst[i] = src[i];
                dst[i + 1] = src[i + 1];
                dst[i + 2] = src[i + 2];
            }
            else if (a != 0u)
            {
                dst[i] = (byte)(((src[i] * a) + 127u) / 255u);
                dst[i + 1] = (byte)(((src[i + 1] * a) + 127u) / 255u);
                dst[i + 2] = (byte)(((src[i + 2] * a) + 127u) / 255u);
            }
        }
        return dst;
    }

    private static RgbaImage? ApplyDecodeOptions(RgbaImage image, in CodecOptions options, out string? error)
    {
        error = null;
        if (options.Subset.HasValue)
        {
            RectI clamped = options.Subset.Value.Intersect(new RectI(0, 0, image.Width, image.Height));
            if (clamped.IsEmpty)
            {
                error = "SUBSET_EMPTY: Requested decode subset does not intersect image bounds.";
                return null;
            }
            byte[] sub = new byte[clamped.Width * clamped.Height * 4];
            for (int y = 0; y < clamped.Height; y++)
            {
                int srcOff = (((clamped.Top + y) * image.Width) + clamped.Left) * 4;
                image.RgbaPixels.AsSpan(srcOff, clamped.Width * 4).CopyTo(sub.AsSpan(y * clamped.Width * 4));
            }
            image = new RgbaImage(clamped.Width, clamped.Height, sub, RgbaImage.HasAnyNonOpaqueAlpha(sub, clamped.Width, clamped.Height));
        }

        if (options.TargetSize.HasValue && options.TargetSize.Value.X > 0 && options.TargetSize.Value.Y > 0 &&
            (options.TargetSize.Value.X != image.Width || options.TargetSize.Value.Y != image.Height))
        {
            image = ImageResizer.Resize(image, options.TargetSize.Value.X, options.TargetSize.Value.Y, SamplingOptions.LinearMipmap);
        }

        return image;
    }
}
