using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// macOS ImageIO / CoreGraphics 原生影像編解碼提供者（透過 P/Invoke 呼叫系統 Framework；於非 macOS 平台 <see cref="IsAvailable"/> 回報 <c>false</c>）。
/// <para><b>⚠ 未於 macOS 實機驗證：</b>開發環境無 macOS 主機，此類別僅在 Windows / Linux 上通過編譯，所有 ImageIO / CoreGraphics P/Invoke 簽章與行為皆未在 Mac 上實測。</para>
/// <para>解碼走 <c>CGImageSource</c>（可解碼格式取決於該 macOS 版本的 ImageIO，例如 HEIC/AVIF 支援視系統版本而定，未逐一驗證）；僅解碼第一張影像，<c>TryDecodeAnimated</c> 只回傳單一影格（不支援動畫）。編碼僅對應 PNG / JPEG / BMP / GIF / HEIF(<c>public.heic</c>)，<c>CodecOptions</c>（品質等）目前被忽略。</para>
/// <para>其餘格式（如 JPEG XL、WebP 編碼）此類別不處理，回報錯誤並由上層其他編解碼器處理。</para>
/// </summary>
[SupportedOSPlatform("macos")]
public sealed unsafe partial class MacOsImageIOHardwareCodec : IHardwareImageCodec
{
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ImageIOLib = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const uint kCFStringEncodingUTF8 = 0x08000100;

    private bool? _available;

    public string BackendName => "macOS.ImageIO.CoreGraphics";

    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return false;
            if (_available.HasValue) return _available.Value;
            _available = NativeLibrary.TryLoad(ImageIOLib, out _) &&
                         NativeLibrary.TryLoad(CoreGraphicsLib, out _) &&
                         NativeLibrary.TryLoad(CoreFoundationLib, out _);
            return _available.Value;
        }
    }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!IsAvailable || encodedBytes.IsEmpty)
        {
            error = "MACOS_IMAGEIO_UNAVAILABLE";
            return false;
        }

        nint cfData = 0, imgSrc = 0, cgImg = 0, cs = 0, ctx = 0;
        try
        {
            fixed (byte* pData = encodedBytes)
            {
                cfData = CFDataCreate(0, (nint)pData, encodedBytes.Length);
            }
            if (cfData == 0) { error = "CFDATA_FAILED"; return false; }

            imgSrc = CGImageSourceCreateWithData(cfData, 0);
            if (imgSrc == 0) { error = "CGIMAGESOURCE_FAILED"; return false; }

            cgImg = CGImageSourceCreateImageAtIndex(imgSrc, 0, 0);
            if (cgImg == 0) { error = "CGIMAGE_FAILED"; return false; }

            int w = checked((int)CGImageGetWidth(cgImg));
            int h = checked((int)CGImageGetHeight(cgImg));
            if (w <= 0 || h <= 0 || (long)w * h > RgbaImage.MaxPixelCount) { error = "INVALID_DIMENSIONS"; return false; }

            cs = CGColorSpaceCreateDeviceRGB();
            int needed = checked(w * h * 4);
            byte[] rgba = new byte[needed];
            fixed (byte* pRgba = rgba)
            {
                ctx = CGBitmapContextCreate((nint)pRgba, (nuint)w, (nuint)h, 8, (nuint)(w * 4), cs, 1 /* kCGImageAlphaPremultipliedLast */);
                if (ctx == 0) { error = "CGBITMAPCONTEXT_FAILED"; return false; }
                CGContextDrawImage(ctx, new CGRect(0, 0, w, h), cgImg);
                CGContextRelease(ctx);
                ctx = 0;
            }

            bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h);
            if (hasAlpha)
            {
                for (int i = 0; i < needed; i += 4)
                {
                    uint a = rgba[i + 3];
                    if (a == 0) { rgba[i] = 0; rgba[i + 1] = 0; rgba[i + 2] = 0; }
                    else if (a < 255)
                    {
                        uint half = a >> 1;
                        rgba[i] = (byte)Math.Min(255u, ((rgba[i] * 255u) + half) / a);
                        rgba[i + 1] = (byte)Math.Min(255u, ((rgba[i + 1] * 255u) + half) / a);
                        rgba[i + 2] = (byte)Math.Min(255u, ((rgba[i + 2] * 255u) + half) / a);
                    }
                }
            }

            error = null;
            var decoded = new RgbaImage(w, h, rgba, hasAlpha);
            if (options.ApplyExifOrientation &&
                ImageHeaderInspector.TryReadHeader(encodedBytes, out ImageHeaderInfo hdrInfo) &&
                hdrInfo.Origin != EncodedOrigin.TopLeft)
            {
                decoded = ExifOrientationHelper.ApplyOrigin(decoded, hdrInfo.Origin);
            }
            if (options.Subset.HasValue)
            {
                RectI clamped = options.Subset.Value.Intersect(new RectI(0, 0, decoded.Width, decoded.Height));
                if (clamped.IsEmpty)
                {
                    error = "SUBSET_EMPTY: Requested decode subset does not intersect image bounds.";
                    return false;
                }
                byte[] sub = new byte[checked(clamped.Width * clamped.Height * 4)];
                for (int y = 0; y < clamped.Height; y++)
                {
                    int srcOff = (((clamped.Top + y) * decoded.Width) + clamped.Left) * 4;
                    decoded.RgbaPixels.AsSpan(srcOff, clamped.Width * 4).CopyTo(sub.AsSpan(y * clamped.Width * 4));
                }
                decoded = new RgbaImage(clamped.Width, clamped.Height, sub, RgbaImage.HasAnyNonOpaqueAlpha(sub, clamped.Width, clamped.Height));
            }
            if (options.TargetSize.HasValue && options.TargetSize.Value.X > 0 && options.TargetSize.Value.Y > 0 &&
                (options.TargetSize.Value.X != decoded.Width || options.TargetSize.Value.Y != decoded.Height))
            {
                decoded = ImageResizer.Resize(decoded, options.TargetSize.Value.X, options.TargetSize.Value.Y, SamplingOptions.LinearMipmap);
            }
            image = decoded;
            return true;
        }
        finally
        {
            if (ctx != 0) CGContextRelease(ctx);
            if (cs != 0) CGColorSpaceRelease(cs);
            if (cgImg != 0) CGImageRelease(cgImg);
            if (imgSrc != 0) CFRelease(imgSrc);
            if (cfData != 0) CFRelease(cfData);
        }
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        // macOS ImageIO 路徑目前僅解碼單一影格，誠實回傳 false 讓上層回退純託管多幀解碼器。
        _ = encodedBytes;
        _ = options;
        animated = null;
        error = "MACOS_IMAGEIO_ANIMATED_FALLBACK_TO_MANAGED";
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
        if (!IsAvailable) { error = "MACOS_IMAGEIO_UNAVAILABLE"; return false; }

        string? uti = format switch
        {
            ImageFormat.Png => "public.png",
            ImageFormat.Jpeg => "public.jpeg",
            ImageFormat.Bmp => "com.microsoft.bmp",
            ImageFormat.Gif => "com.compuserve.gif",
            ImageFormat.Heif => "public.heic",
            _ => null
        };
        if (uti is null)
        {
            error = $"MACOS_IMAGEIO_UNSUPPORTED_ENCODE: {format}";
            return false;
        }

        nint cfOut = 0, cfUti = 0, dst = 0, cs = 0, ctx = 0, cgImg = 0;
        nint cfQualKey = 0, cfQualNum = 0, cfProps = 0;
        try
        {
            cfOut = CFDataCreateMutable(0, 0);
            cfUti = CFStringCreateWithCString(0, uti, kCFStringEncodingUTF8);
            if (cfOut == 0 || cfUti == 0) { error = "MACOS_CF_ALLOC_FAILED"; return false; }

            dst = CGImageDestinationCreateWithData(cfOut, cfUti, 1, 0);
            if (dst == 0) { error = "MACOS_IMGDEST_CREATE_FAILED"; return false; }

            cs = CGColorSpaceCreateDeviceRGB();
            int byteCount = checked(image.Width * image.Height * 4);
            byte[] srcBuf = image.RgbaPixels;
            byte[]? premulBuf = null;
            if (image.HasNonOpaqueAlpha)
            {
                premulBuf = new byte[byteCount];
                for (int i = 0; i < byteCount; i += 4)
                {
                    uint a = srcBuf[i + 3];
                    premulBuf[i] = (byte)(((srcBuf[i] * a) + 127u) / 255u);
                    premulBuf[i + 1] = (byte)(((srcBuf[i + 1] * a) + 127u) / 255u);
                    premulBuf[i + 2] = (byte)(((srcBuf[i + 2] * a) + 127u) / 255u);
                    premulBuf[i + 3] = (byte)a;
                }
                srcBuf = premulBuf;
            }

            // 保持像素陣列釘選至 AddImage、Finalize 與釋放 CoreGraphics 物件完成為止，避免 GC 搬移懸空指標。
            fixed (byte* pRgba = srcBuf)
            {
                ctx = CGBitmapContextCreate((nint)pRgba, (nuint)image.Width, (nuint)image.Height, 8,
                    (nuint)(image.Width * 4), cs, 1);
                if (ctx == 0) { error = "CGBITMAPCONTEXT_FAILED"; return false; }
                cgImg = CGBitmapContextCreateImage(ctx);
                if (cgImg == 0) { error = "CGIMAGE_CREATE_FAILED"; return false; }

                if (format is ImageFormat.Jpeg or ImageFormat.Heif)
                {
                    double qNorm = Math.Clamp(options.Quality, 1, 100) / 100.0;
                    nint imageIoLib = NativeLibrary.Load(ImageIOLib);
                    nint cfLib = NativeLibrary.Load(CoreFoundationLib);
                    nint qualKeySym = NativeLibrary.GetExport(imageIoLib, "kCGImageDestinationLossyCompressionQuality");
                    nint keyCbSym = NativeLibrary.GetExport(cfLib, "kCFTypeDictionaryKeyCallBacks");
                    nint valCbSym = NativeLibrary.GetExport(cfLib, "kCFTypeDictionaryValueCallBacks");
                    nint qualKeyPtr = *(nint*)qualKeySym;
                    cfQualNum = CFNumberCreate(0, 13, (nint)(&qNorm));
                    if (qualKeyPtr != 0 && cfQualNum != 0)
                    {
                        nint k = qualKeyPtr, v = cfQualNum;
                        cfProps = CFDictionaryCreate(0, (nint)(&k), (nint)(&v), 1, keyCbSym, valCbSym);
                    }
                }
                CGImageDestinationAddImage(dst, cgImg, cfProps);
                byte ok = CGImageDestinationFinalize(dst);
                CGImageRelease(cgImg); cgImg = 0;
                CGContextRelease(ctx); ctx = 0;
                if (ok == 0) { error = "MACOS_IMGDEST_FINALIZE_FAILED"; return false; }
            }

            nint byteLen = CFDataGetLength(cfOut);
            nint bytePtr = CFDataGetBytePtr(cfOut);
            if (bytePtr == 0 || byteLen <= 0) { error = "MACOS_CFDATA_EMPTY"; return false; }

            encoded = new byte[(int)byteLen];
            Marshal.Copy(bytePtr, encoded, 0, encoded.Length);
            error = null;
            return true;
        }
        finally
        {
            if (cgImg != 0) CGImageRelease(cgImg);
            if (ctx != 0) CGContextRelease(ctx);
            if (cs != 0) CGColorSpaceRelease(cs);
            if (dst != 0) CFRelease(dst);
            if (cfProps != 0) CFRelease(cfProps);
            if (cfQualNum != 0) CFRelease(cfQualNum);
            if (cfQualKey != 0) CFRelease(cfQualKey);
            if (cfUti != 0) CFRelease(cfUti);
            if (cfOut != 0) CFRelease(cfOut);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGRect(double x, double y, double w, double h)
    {
        public readonly double X = x, Y = y, Width = w, Height = h;
    }

    [LibraryImport(CoreFoundationLib)] private static partial nint CFDataCreate(nint allocator, nint bytes, nint length);
    [LibraryImport(CoreFoundationLib)] private static partial nint CFDataCreateMutable(nint allocator, nint capacity);
    [LibraryImport(CoreFoundationLib)] private static partial nint CFDataGetLength(nint theData);
    [LibraryImport(CoreFoundationLib)] private static partial nint CFDataGetBytePtr(nint theData);
    [LibraryImport(CoreFoundationLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint alloc, string cStr, uint encoding);
    [LibraryImport(CoreFoundationLib)] private static partial nint CFNumberCreate(nint allocator, nint theType, nint valuePtr);
    [LibraryImport(CoreFoundationLib)] private static partial nint CFDictionaryCreate(nint allocator, nint keys, nint values, nint numValues, nint keyCallBacks, nint valueCallBacks);
    [LibraryImport(CoreFoundationLib)] private static partial void CFRelease(nint cf);

    [LibraryImport(ImageIOLib)] private static partial nint CGImageSourceCreateWithData(nint data, nint options);
    [LibraryImport(ImageIOLib)] private static partial nint CGImageSourceCreateImageAtIndex(nint isrc, nuint index, nint options);
    [LibraryImport(ImageIOLib)] private static partial nint CGImageDestinationCreateWithData(nint data, nint type, nuint count, nint options);
    [LibraryImport(ImageIOLib)] private static partial void CGImageDestinationAddImage(nint idst, nint image, nint properties);
    [LibraryImport(ImageIOLib)] private static partial byte CGImageDestinationFinalize(nint idst);

    [LibraryImport(CoreGraphicsLib)] private static partial nuint CGImageGetWidth(nint image);
    [LibraryImport(CoreGraphicsLib)] private static partial nuint CGImageGetHeight(nint image);
    [LibraryImport(CoreGraphicsLib)] private static partial nint CGColorSpaceCreateDeviceRGB();
    [LibraryImport(CoreGraphicsLib)] private static partial void CGColorSpaceRelease(nint space);
    [LibraryImport(CoreGraphicsLib)] private static partial nint CGBitmapContextCreate(nint data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);
    [LibraryImport(CoreGraphicsLib)] private static partial nint CGBitmapContextCreateImage(nint context);
    [LibraryImport(CoreGraphicsLib)] private static partial void CGContextDrawImage(nint c, CGRect rect, nint image);
    [LibraryImport(CoreGraphicsLib)] private static partial void CGContextRelease(nint c);
    [LibraryImport(CoreGraphicsLib)] private static partial void CGImageRelease(nint image);
}
