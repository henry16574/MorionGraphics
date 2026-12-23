using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux 原生影像解碼提供者：直接透過系統共享函式庫 P/Invoke 呼叫官方解碼器，
/// 支援 <c>libavif.so.16</c>（AVIF）、<c>libheif.so.1</c>（HEIF/HEIC）、
/// <c>libjxl.so.0.7</c>（JPEG XL）與 <c>libwebp.so.7</c>（WebP）。
/// 編碼目前僅支援 WebP（<c>WebPEncodeRGBA</c> 有損 / <c>WebPEncodeLosslessRGBA</c> 無損）；其餘格式回報
/// <c>LINUX_NATIVE_ENCODE_UNSUPPORTED</c> 由上層回退純託管編碼器。
/// 若函式庫未安裝或於非 Linux 平台執行，會安全回傳 <c>false</c> 由上層回退純軟體管線。
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe partial class LinuxNativeImageCodec : IHardwareImageCodec
{
    private const string LibWebP = "libwebp.so.7";
    private const string LibAvif = "libavif.so.16";
    private const string LibHeif = "libheif.so.1";
    private const string LibJxl = "libjxl.so.0.7";
    private const long MaxPixelCount = 67_108_864;

    private bool? _hasWebP;
    private bool? _hasAvif;
    private bool? _hasHeif;
    private bool? _hasJxl;

    public string BackendName => "Linux.NativeCodecs";

    public bool IsAvailable
    {
        get
        {
            if (!IsDesktopLinux()) return false;
            return HasWebP || HasAvif || HasHeif || HasJxl;
        }
    }

    private static bool IsDesktopLinux() => OperatingSystem.IsLinux() && !AndroidHostEnvironment.IsAndroidBionicHost();

    public bool HasWebP => _hasWebP ??= IsDesktopLinux() && NativeLibrary.TryLoad(LibWebP, out _);
    public bool HasAvif => _hasAvif ??= IsDesktopLinux() && NativeLibrary.TryLoad(LibAvif, out _);
    public bool HasHeif => _hasHeif ??= IsDesktopLinux() && NativeLibrary.TryLoad(LibHeif, out _);
    public bool HasJxl => _hasJxl ??= IsDesktopLinux() && NativeLibrary.TryLoad(LibJxl, out _);

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        error = null;
        if (!IsDesktopLinux() || encodedBytes.IsEmpty)
        {
            error = "LINUX_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }

        ImageFormat fmt = ImageCodec.DetectFormat(encodedBytes);
        bool ok = fmt switch
        {
            ImageFormat.WebP => HasWebP && TryDecodeWebP(encodedBytes, out image, out error),
            ImageFormat.Avif => HasAvif && TryDecodeAvif(encodedBytes, out image, out error),
            ImageFormat.Heif => HasHeif && TryDecodeHeif(encodedBytes, out image, out error),
            ImageFormat.Jxl => HasJxl && TryDecodeJxl(encodedBytes, out image, out error),
            _ => SetUnsupported(fmt, out error)
        };

        if (!ok || image is null)
        {
            error ??= $"LINUX_NATIVE_CODEC_UNAVAILABLE: {fmt}";
            return false;
        }

        if (options.Subset.HasValue)
        {
            RectI clamped = options.Subset.Value.Intersect(new RectI(0, 0, image.Width, image.Height));
            if (clamped.IsEmpty)
            {
                image = null;
                error = "SUBSET_EMPTY: Requested decode subset does not intersect image bounds.";
                return false;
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

        error = null;
        return true;
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        if (IsDesktopLinux() &&
            ImageCodec.DetectFormat(encodedBytes) == ImageFormat.Avif &&
            HasAvif &&
            TryDecodeAvifAnimated(encodedBytes, in options, out animated, out error))
        {
            return true;
        }

        // 非 AVIF 或多影格解碼失敗時誠實回傳 false，交由純託管多影格解碼器接手（避免 JXL/HEIF/WebP 動畫被截斷為單幀）。
        error = "LINUX_NATIVE_ANIMATED_FALLBACK_TO_MANAGED";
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
        if (!IsDesktopLinux())
        {
            error = "LINUX_NATIVE_CODEC_UNAVAILABLE";
            return false;
        }

        if (format == ImageFormat.WebP)
        {
            return TryEncodeWebP(image, in options, out encoded, out error);
        }

        error = $"LINUX_NATIVE_ENCODE_UNSUPPORTED: {format}";
        return false;
    }

    private static bool SetUnsupported(ImageFormat fmt, out string error)
    {
        error = $"LINUX_NATIVE_UNSUPPORTED_FORMAT: {fmt}";
        return false;
    }

    private static bool TryDecodeWebP(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        nint ptr = 0;
        try
        {
            fixed (byte* pData = data)
            {
                ptr = WebPDecodeRGBA(pData, (nuint)data.Length, out int w, out int h);
                if (ptr == 0 || w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
                {
                    error = "LIBWEBP_DECODE_FAILED";
                    return false;
                }

                byte[] rgba = new byte[w * h * 4];
                Marshal.Copy(ptr, rgba, 0, rgba.Length);
                image = new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
                error = null;
                return true;
            }
        }
        finally
        {
            if (ptr != 0) WebPFree(ptr);
        }
    }

    private const long MaxAnimatedTotalPixels = 268_435_456L;

    private static bool TryDecodeAvif(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        nint decoder = avifDecoderCreate();
        if (decoder == 0)
        {
            error = "LIBAVIF_CREATE_FAILED";
            return false;
        }

        try
        {
            fixed (byte* pData = data)
            {
                if (avifDecoderSetIOMemory(decoder, pData, (nuint)data.Length) != 0)
                {
                    error = "LIBAVIF_SET_IO_FAILED";
                    return false;
                }
                if (avifDecoderParse(decoder) != 0)
                {
                    error = "LIBAVIF_PARSE_FAILED";
                    return false;
                }
                if (avifDecoderNextImage(decoder) != 0)
                {
                    error = "LIBAVIF_NEXT_IMAGE_FAILED";
                    return false;
                }

                AvifDecoderHeader* header = (AvifDecoderHeader*)decoder;
                return ConvertAvifImageToRgba(header->image, out image, out error);
            }
        }
        finally
        {
            avifDecoderDestroy(decoder);
        }
    }

    private static bool TryDecodeAvifAnimated(
        ReadOnlySpan<byte> data,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        nint decoder = avifDecoderCreate();
        if (decoder == 0)
        {
            error = "LIBAVIF_CREATE_FAILED";
            return false;
        }

        try
        {
            fixed (byte* pData = data)
            {
                if (avifDecoderSetIOMemory(decoder, pData, (nuint)data.Length) != 0)
                {
                    error = "LIBAVIF_SET_IO_FAILED";
                    return false;
                }
                if (avifDecoderParse(decoder) != 0)
                {
                    error = "LIBAVIF_PARSE_FAILED";
                    return false;
                }

                AvifDecoderHeader* header = (AvifDecoderHeader*)decoder;
                int imageCount = header->imageCount;
                if (imageCount <= 0)
                {
                    error = "LIBAVIF_NO_IMAGES";
                    return false;
                }

                int loopCount = header->repetitionCount < 0 ? 0 : header->repetitionCount + 1;
                var frames = new List<ImageFrame>(Math.Min(imageCount, 1024));
                long totalPixels = 0;
                int w = 0, h = 0;

                while (avifDecoderNextImage(decoder) == 0)
                {
                    if (!ConvertAvifImageToRgba(header->image, out RgbaImage? frameImg, out error))
                        return false;

                    frameImg = ApplyDecodeOptions(frameImg, in options, out error);
                    if (frameImg is null) return false;

                    totalPixels += (long)frameImg.Width * frameImg.Height;
                    if (totalPixels > MaxAnimatedTotalPixels)
                    {
                        error = "LIBAVIF_ANIMATION_TOO_LARGE";
                        return false;
                    }

                    if (frames.Count == 0) { w = frameImg.Width; h = frameImg.Height; }
                    int delayMs = imageCount > 1 ? Math.Max(0, (int)Math.Round(header->imageTiming.duration * 1000.0)) : 0;
                    frames.Add(new ImageFrame(frameImg, delayMs));
                }

                if (frames.Count == 0)
                {
                    error = "LIBAVIF_NEXT_IMAGE_FAILED";
                    return false;
                }

                animated = new AnimatedImage(w, h, loopCount, frames);
                error = null;
                return true;
            }
        }
        finally
        {
            avifDecoderDestroy(decoder);
        }
    }

    private static bool ConvertAvifImageToRgba(nint avifImg, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        if (avifImg == 0)
        {
            error = "LIBAVIF_NULL_IMAGE";
            return false;
        }

        AvifRGBImage rgb = default;
        bool rgbAllocated = false;
        try
        {
            avifRGBImageSetDefaults(&rgb, avifImg);
            rgb.depth = 8;
            rgb.format = 1; // AVIF_RGB_FORMAT_RGBA
            if (avifRGBImageAllocatePixels(&rgb) != 0 || rgb.pixels == 0)
            {
                error = "LIBAVIF_ALLOC_RGB_FAILED";
                return false;
            }
            rgbAllocated = true;

            if (avifImageYUVToRGB(avifImg, &rgb) != 0)
            {
                error = "LIBAVIF_YUV_TO_RGB_FAILED";
                return false;
            }

            int w = checked((int)rgb.width);
            int h = checked((int)rgb.height);
            if (w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
            {
                error = "LIBAVIF_INVALID_DIMENSIONS";
                return false;
            }

            int dstStride = w * 4;
            int srcStride = checked((int)rgb.rowBytes);
            byte[] rgba = new byte[dstStride * h];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(rgb.pixels + (y * srcStride), rgba, y * dstStride, dstStride);
            }

            image = new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
            error = null;
            return true;
        }
        finally
        {
            if (rgbAllocated) avifRGBImageFreePixels(&rgb);
        }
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

    private static bool TryDecodeHeif(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        nint ctx = heif_context_alloc();
        if (ctx == 0)
        {
            error = "LIBHEIF_ALLOC_FAILED";
            return false;
        }

        nint handle = 0;
        nint img = 0;
        try
        {
            fixed (byte* pData = data)
            {
                HeifError err = heif_context_read_from_memory_without_copy(ctx, pData, (nuint)data.Length, 0);
                if (err.Code != 0)
                {
                    error = $"LIBHEIF_READ_FAILED: {err.Code}/{err.Subcode}";
                    return false;
                }

                err = heif_context_get_primary_image_handle(ctx, &handle);
                if (err.Code != 0 || handle == 0)
                {
                    error = $"LIBHEIF_HANDLE_FAILED: {err.Code}/{err.Subcode}";
                    return false;
                }

                // heif_colorspace_RGB = 1, heif_chroma_interleaved_RGBA = 11
                err = heif_decode_image(handle, &img, 1, 11, 0);
                if (err.Code != 0 || img == 0)
                {
                    error = $"LIBHEIF_DECODE_FAILED: {err.Code}/{err.Subcode}";
                    return false;
                }

                // heif_channel_interleaved = 10
                int w = heif_image_get_width(img, 10);
                int h = heif_image_get_height(img, 10);
                if (w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
                {
                    error = "LIBHEIF_INVALID_DIMENSIONS";
                    return false;
                }

                int stride = 0;
                nint plane = heif_image_get_plane_readonly(img, 10, &stride);
                if (plane == 0 || stride < w * 4)
                {
                    error = "LIBHEIF_NULL_PLANE";
                    return false;
                }

                int dstStride = w * 4;
                byte[] rgba = new byte[dstStride * h];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(plane + (y * stride), rgba, y * dstStride, dstStride);
                }

                image = new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
                error = null;
                return true;
            }
        }
        finally
        {
            if (img != 0) heif_image_release(img);
            if (handle != 0) heif_image_handle_release(handle);
            heif_context_free(ctx);
        }
    }

    private static bool TryDecodeJxl(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        nint dec = JxlDecoderCreate(0);
        if (dec == 0)
        {
            error = "LIBJXL_CREATE_FAILED";
            return false;
        }

        try
        {
            const int JxlDecSuccess = 0;
            const int JxlDecNeedImageOutBuffer = 5;
            const int JxlDecBasicInfo = 0x40;
            const int JxlDecFullImage = 0x1000;

            if (JxlDecoderSubscribeEvents(dec, JxlDecBasicInfo | JxlDecFullImage) != JxlDecSuccess)
            {
                error = "LIBJXL_SUBSCRIBE_FAILED";
                return false;
            }

            fixed (byte* pData = data)
            {
                if (JxlDecoderSetInput(dec, pData, (nuint)data.Length) != JxlDecSuccess)
                {
                    error = "LIBJXL_SET_INPUT_FAILED";
                    return false;
                }
                JxlDecoderCloseInput(dec);

                var fmt = new JxlPixelFormat
                {
                    NumChannels = 4,
                    DataType = 2,   // JXL_TYPE_UINT8
                    Endianness = 0, // JXL_NATIVE_ENDIAN
                    Align = 0
                };

                int w = 0, h = 0;
                byte[]? rgba = null;
                byte* basicInfoBuf = stackalloc byte[512];

                while (true)
                {
                    int status = JxlDecoderProcessInput(dec);
                    if (status == JxlDecBasicInfo)
                    {
                        if (JxlDecoderGetBasicInfo(dec, basicInfoBuf) != JxlDecSuccess)
                        {
                            error = "LIBJXL_BASIC_INFO_FAILED";
                            return false;
                        }
                        w = checked((int)*(uint*)(basicInfoBuf + 4));
                        h = checked((int)*(uint*)(basicInfoBuf + 8));
                        // JxlBasicInfo.orientation sits at offset 48 (12 x 4-byte fields before it); orientations 5..8 transpose W/H.
                        uint orientation = *(uint*)(basicInfoBuf + 48);
                        if (orientation is >= 5 and <= 8) (w, h) = (h, w);
                        if (w <= 0 || h <= 0 || (long)w * h > MaxPixelCount)
                        {
                            error = "LIBJXL_INVALID_DIMENSIONS";
                            return false;
                        }
                    }
                    else if (status == JxlDecNeedImageOutBuffer)
                    {
                        if (JxlDecoderImageOutBufferSize(dec, &fmt, out nuint bufSize) != JxlDecSuccess ||
                            w <= 0 || h <= 0 || (long)bufSize < (long)w * h * 4)
                        {
                            error = "LIBJXL_BUFFER_SIZE_FAILED";
                            return false;
                        }

                        rgba = new byte[(int)bufSize];
                        fixed (byte* pOut = rgba)
                        {
                            if (JxlDecoderSetImageOutBuffer(dec, &fmt, pOut, bufSize) != JxlDecSuccess)
                            {
                                error = "LIBJXL_SET_BUFFER_FAILED";
                                return false;
                            }
                            int nextStatus;
                            while (true)
                            {
                                nextStatus = JxlDecoderProcessInput(dec);
                                if (nextStatus == JxlDecFullImage || nextStatus == JxlDecSuccess)
                                    break;
                                if (nextStatus == JxlDecBasicInfo)
                                    continue;
                                error = $"LIBJXL_DECODE_STATUS_{nextStatus}";
                                return false;
                            }
                            break;
                        }
                    }
                    else if (status == JxlDecFullImage || status == JxlDecSuccess)
                    {
                        break;
                    }
                    else
                    {
                        error = $"LIBJXL_PROCESS_STATUS_{status}";
                        return false;
                    }
                }

                if (rgba is null || w <= 0 || h <= 0)
                {
                    error = "LIBJXL_NO_OUTPUT";
                    return false;
                }

                image = new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
                error = null;
                return true;
            }
        }
        finally
        {
            JxlDecoderDestroy(dec);
        }
    }

    // Matches libavif.so.16 avifImageTiming (LP64 Sequential layout).
    [StructLayout(LayoutKind.Sequential)]
    private struct AvifImageTiming
    {
        public ulong timescale;
        public double pts;
        public ulong ptsInTimescales;
        public double duration;
        public ulong durationInTimescales;
    }

    // Matches libavif.so.16 avifDecoder prefix (LP64: 11 * 4-byte input fields + 4-byte pad => image at offset 48).
    [StructLayout(LayoutKind.Sequential)]
    private struct AvifDecoderHeader
    {
        public int codecChoice;
        public int maxThreads;
        public int requestedSource;
        public int allowProgressive;
        public int allowIncremental;
        public int ignoreExif;
        public int ignoreXMP;
        public uint imageSizeLimit;
        public uint imageDimensionLimit;
        public uint imageCountLimit;
        public uint strictFlags;
        public nint image;
        public int imageIndex;
        public int imageCount;
        public int progressiveState;
        public AvifImageTiming imageTiming;
        public ulong timescale;
        public double duration;
        public ulong durationInTimescales;
        public int repetitionCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvifRGBImage
    {
        public uint width;
        public uint height;
        public uint depth;
        public int format;
        public int chromaUpsampling;
        public int chromaDownsampling;
        public int avoidLibYUV;
        public int ignoreAlpha;
        public int alphaPremultiplied;
        public int isFloat;
        public int maxThreads;
        public nint pixels;
        public uint rowBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeifError
    {
        public int Code;
        public int Subcode;
        public nint Message;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JxlPixelFormat
    {
        public uint NumChannels;
        public int DataType;
        public int Endianness;
        public nuint Align;
    }

    [LibraryImport(LibWebP)] private static partial nint WebPDecodeRGBA(byte* data, nuint dataSize, out int width, out int height);
    [LibraryImport(LibWebP)] private static partial void WebPFree(nint ptr);

    [LibraryImport(LibAvif)] private static partial nint avifDecoderCreate();
    [LibraryImport(LibAvif)] private static partial void avifDecoderDestroy(nint decoder);
    [LibraryImport(LibAvif)] private static partial int avifDecoderSetIOMemory(nint decoder, byte* data, nuint size);
    [LibraryImport(LibAvif)] private static partial int avifDecoderParse(nint decoder);
    [LibraryImport(LibAvif)] private static partial int avifDecoderNextImage(nint decoder);
    [LibraryImport(LibAvif)] private static partial void avifRGBImageSetDefaults(AvifRGBImage* rgb, nint image);
    [LibraryImport(LibAvif)] private static partial int avifRGBImageAllocatePixels(AvifRGBImage* rgb);
    [LibraryImport(LibAvif)] private static partial void avifRGBImageFreePixels(AvifRGBImage* rgb);
    [LibraryImport(LibAvif)] private static partial int avifImageYUVToRGB(nint image, AvifRGBImage* rgb);

    [LibraryImport(LibHeif)] private static partial nint heif_context_alloc();
    [LibraryImport(LibHeif)] private static partial void heif_context_free(nint ctx);
    [LibraryImport(LibHeif)] private static partial HeifError heif_context_read_from_memory_without_copy(nint ctx, byte* mem, nuint size, nint options);
    [LibraryImport(LibHeif)] private static partial HeifError heif_context_get_primary_image_handle(nint ctx, nint* handle);
    [LibraryImport(LibHeif)] private static partial HeifError heif_decode_image(nint handle, nint* outImg, int colorspace, int chroma, nint options);
    [LibraryImport(LibHeif)] private static partial int heif_image_get_width(nint img, int channel);
    [LibraryImport(LibHeif)] private static partial int heif_image_get_height(nint img, int channel);
    [LibraryImport(LibHeif)] private static partial nint heif_image_get_plane_readonly(nint img, int channel, int* outStride);
    [LibraryImport(LibHeif)] private static partial void heif_image_release(nint img);
    [LibraryImport(LibHeif)] private static partial void heif_image_handle_release(nint handle);

    [LibraryImport(LibJxl)] private static partial nint JxlDecoderCreate(nint memoryManager);
    [LibraryImport(LibJxl)] private static partial void JxlDecoderDestroy(nint dec);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderSubscribeEvents(nint dec, int eventsWanted);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderSetInput(nint dec, byte* data, nuint size);
    [LibraryImport(LibJxl)] private static partial void JxlDecoderCloseInput(nint dec);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderProcessInput(nint dec);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderGetBasicInfo(nint dec, byte* info);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderImageOutBufferSize(nint dec, JxlPixelFormat* format, out nuint size);
    [LibraryImport(LibJxl)] private static partial int JxlDecoderSetImageOutBuffer(nint dec, JxlPixelFormat* format, byte* buffer, nuint size);
}
