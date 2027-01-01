using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>公開 YUV 像素佈局格式。</summary>
public enum YuvPixelFormat : byte
{
    /// <summary>YUV 4:2:0 半平面（Y 平面 + 交錯 UV 平面）。</summary>
    Nv12 = 0,
    /// <summary>YUV 4:2:0 半平面（Y 平面 + 交錯 VU 平面）。</summary>
    Nv21 = 1,
    /// <summary>YUV 4:2:0 全平面（Y + U + V 三平面）。</summary>
    I420 = 2,
    /// <summary>YUV 4:2:0 全平面（Y + V + U 三平面）。</summary>
    Yv12 = 3,
    /// <summary>YUV 4:2:2 緊密交錯（Y0 U Y1 V）。</summary>
    Yuy2 = 4,
    /// <summary>YUV 4:2:2 緊密交錯（U Y0 V Y1）。</summary>
    Uyvy = 5
}

/// <summary>YUV 色彩轉換矩陣與動態範圍標準。</summary>
public enum YuvColorMatrix : byte
{
    /// <summary>ITU-R BT.601 有限範圍（Y: 16..235, UV: 16..240）。</summary>
    Bt601Limited = 0,
    /// <summary>ITU-R BT.601 完整範圍（Y/UV: 0..255）。</summary>
    Bt601Full = 1,
    /// <summary>ITU-R BT.709 有限範圍（Y: 16..235, UV: 16..240）。</summary>
    Bt709Limited = 2,
    /// <summary>ITU-R BT.709 完整範圍（Y/UV: 0..255）。</summary>
    Bt709Full = 3
}

/// <summary>
/// 統一公開、純安全、零配置且支援跨 ISA SIMD（AVX2 → 可攜式 Vector128 → Scalar）的 YUV ↔ 封裝色彩轉換器。
/// </summary>
public static partial class YuvPixelConverter
{
    /// <summary>查詢封裝像素格式是否受 <see cref="YuvPixelConverter"/> 支援。</summary>
    public static bool IsSupportedPackedFormat(PixelFormat format) =>
        format is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgb888 or PixelFormat.Bgr888;

    /// <summary>將 YUV 平面／交錯緩衝區轉換為封裝 RGB/BGR/RGBA/BGRA/RGBx（穩態 0 B 配置）。</summary>
    public static bool TryConvertToPackedInto(
        ReadOnlySpan<byte> yOrPackedPlane, int yOrPackedRowBytes,
        ReadOnlySpan<byte> uvOrUPlane, int uvOrURowBytes,
        ReadOnlySpan<byte> vPlane, int vRowBytes,
        YuvPixelFormat srcFormat,
        Span<byte> dstPixels, in PixmapInfo dstInfo, int dstRowBytes = 0,
        YuvColorMatrix matrix = YuvColorMatrix.Bt601Limited)
    {
        if (!IsSupportedPackedFormat(dstInfo.Format)) return false;
        int w = dstInfo.Width;
        int h = dstInfo.Height;
        if (w <= 0 || h <= 0) return false;
        int bpp = dstInfo.BytesPerPixel;
        int dStride = dstRowBytes <= 0 ? dstInfo.MinimumRowBytes : dstRowBytes;
        if (dStride < dstInfo.MinimumRowBytes) return false;
        if (dstPixels.Length < ((long)(h - 1) * dStride) + dstInfo.MinimumRowBytes) return false;
        if (dstPixels.Overlaps(yOrPackedPlane) || dstPixels.Overlaps(uvOrUPlane) || dstPixels.Overlaps(vPlane))
            return false;

        YuvCoefficients c = SelectCoefficients(matrix);
        int uvW = (w + 1) >> 1;
        int uvH = (h + 1) >> 1;

        if (srcFormat is YuvPixelFormat.Nv12 or YuvPixelFormat.Nv21)
        {
            if (yOrPackedRowBytes < w || yOrPackedPlane.Length < ((long)(h - 1) * yOrPackedRowBytes) + w) return false;
            int minUvRow = uvW * 2;
            if (uvOrURowBytes < minUvRow || uvOrUPlane.Length < ((long)(uvH - 1) * uvOrURowBytes) + minUvRow) return false;
            bool swapUv = srcFormat == YuvPixelFormat.Nv21;
            ConvertSemiPlanarToPackedCore(yOrPackedPlane, yOrPackedRowBytes, uvOrUPlane, uvOrURowBytes, w, h, dstPixels, dStride, dstInfo.Format, in c, swapUv);
            return true;
        }

        if (srcFormat is YuvPixelFormat.I420 or YuvPixelFormat.Yv12)
        {
            if (yOrPackedRowBytes < w || yOrPackedPlane.Length < ((long)(h - 1) * yOrPackedRowBytes) + w) return false;
            if (uvOrURowBytes < uvW || uvOrUPlane.Length < ((long)(uvH - 1) * uvOrURowBytes) + uvW) return false;
            if (vRowBytes < uvW || vPlane.Length < ((long)(uvH - 1) * vRowBytes) + uvW) return false;
            ReadOnlySpan<byte> uSrc = srcFormat == YuvPixelFormat.Yv12 ? vPlane : uvOrUPlane;
            int uStride = srcFormat == YuvPixelFormat.Yv12 ? vRowBytes : uvOrURowBytes;
            ReadOnlySpan<byte> vSrc = srcFormat == YuvPixelFormat.Yv12 ? uvOrUPlane : vPlane;
            int vStride = srcFormat == YuvPixelFormat.Yv12 ? uvOrURowBytes : vRowBytes;
            ConvertPlanar420ToPackedScalar(yOrPackedPlane, yOrPackedRowBytes, uSrc, uStride, vSrc, vStride, w, h, dstPixels, dStride, dstInfo.Format, in c);
            return true;
        }

        if (srcFormat is YuvPixelFormat.Yuy2 or YuvPixelFormat.Uyvy)
        {
            if ((w & 1) != 0) return false;
            int minRow = w * 2;
            if (yOrPackedRowBytes < minRow || yOrPackedPlane.Length < ((long)(h - 1) * yOrPackedRowBytes) + minRow) return false;
            ConvertPacked422ToPackedScalar(yOrPackedPlane, yOrPackedRowBytes, w, h, dstPixels, dStride, dstInfo.Format, in c, uyvy: srcFormat == YuvPixelFormat.Uyvy);
            return true;
        }

        return false;
    }

    /// <summary>將封裝 RGB/BGR/RGBA/BGRA/RGBx 轉換為 YUV 4:2:0（NV12 / NV21 / I420 / Yv12，穩態 0 B 配置）。</summary>
    public static bool TryConvertPackedToYuv420Into(
        ReadOnlySpan<byte> srcPixels, in PixmapInfo srcInfo, int srcRowBytes,
        Span<byte> dstY, int dstYRowBytes,
        Span<byte> dstUvOrU, int dstUvOrURowBytes,
        Span<byte> dstV, int dstVRowBytes,
        YuvPixelFormat dstFormat,
        YuvColorMatrix matrix = YuvColorMatrix.Bt601Limited)
    {
        if (!IsSupportedPackedFormat(srcInfo.Format)) return false;
        if (dstFormat is not (YuvPixelFormat.Nv12 or YuvPixelFormat.Nv21 or YuvPixelFormat.I420 or YuvPixelFormat.Yv12))
            return false;

        int w = srcInfo.Width;
        int h = srcInfo.Height;
        if (w <= 0 || h <= 0) return false;
        int sStride = srcRowBytes <= 0 ? srcInfo.MinimumRowBytes : srcRowBytes;
        if (sStride < srcInfo.MinimumRowBytes) return false;
        if (srcPixels.Length < ((long)(h - 1) * sStride) + srcInfo.MinimumRowBytes) return false;
        if (dstYRowBytes < w || dstY.Length < ((long)(h - 1) * dstYRowBytes) + w) return false;
        if (srcPixels.Overlaps(dstY) || srcPixels.Overlaps(dstUvOrU) || srcPixels.Overlaps(dstV))
            return false;

        int uvW = (w + 1) >> 1;
        int uvH = (h + 1) >> 1;
        YuvCoefficients c = SelectCoefficients(matrix);

        if (dstFormat is YuvPixelFormat.Nv12 or YuvPixelFormat.Nv21)
        {
            int minUvRow = uvW * 2;
            if (dstUvOrURowBytes < minUvRow || dstUvOrU.Length < ((long)(uvH - 1) * dstUvOrURowBytes) + minUvRow) return false;
            ConvertPackedToSemiPlanar420Core(srcPixels, sStride, srcInfo.Format, w, h, dstY, dstYRowBytes, dstUvOrU, dstUvOrURowBytes, in c, swapUv: dstFormat == YuvPixelFormat.Nv21);
            return true;
        }

        if (dstUvOrURowBytes < uvW || dstUvOrU.Length < ((long)(uvH - 1) * dstUvOrURowBytes) + uvW) return false;
        if (dstVRowBytes < uvW || dstV.Length < ((long)(uvH - 1) * dstVRowBytes) + uvW) return false;
        Span<byte> uDst = dstFormat == YuvPixelFormat.Yv12 ? dstV : dstUvOrU;
        int uStride = dstFormat == YuvPixelFormat.Yv12 ? dstVRowBytes : dstUvOrURowBytes;
        Span<byte> vDst = dstFormat == YuvPixelFormat.Yv12 ? dstUvOrU : dstV;
        int vStride = dstFormat == YuvPixelFormat.Yv12 ? dstUvOrURowBytes : dstVRowBytes;
        ConvertPackedToPlanar420Scalar(srcPixels, sStride, srcInfo.Format, w, h, dstY, dstYRowBytes, uDst, uStride, vDst, vStride, in c);
        return true;
    }

    /// <summary>將 YUV 平面／交錯緩衝區轉換為封裝像素緩衝區；驗證失敗時拋出例外。</summary>
    public static void ConvertToPackedInto(
        ReadOnlySpan<byte> yOrPackedPlane, int yOrPackedRowBytes,
        ReadOnlySpan<byte> uvOrUPlane, int uvOrURowBytes,
        ReadOnlySpan<byte> vPlane, int vRowBytes,
        YuvPixelFormat srcFormat,
        Span<byte> dstPixels, in PixmapInfo dstInfo, int dstRowBytes = 0,
        YuvColorMatrix matrix = YuvColorMatrix.Bt601Limited)
    {
        if (!TryConvertToPackedInto(yOrPackedPlane, yOrPackedRowBytes, uvOrUPlane, uvOrURowBytes, vPlane, vRowBytes, srcFormat, dstPixels, in dstInfo, dstRowBytes, matrix))
            throw new ArgumentException($"Invalid YUV conversion parameters or overlapping buffers for {srcFormat} -> {dstInfo.Format}.");
    }

    /// <summary>將封裝像素緩衝區轉換為 YUV 4:2:0 平面；驗證失敗時拋出例外。</summary>
    public static void ConvertPackedToYuv420Into(
        ReadOnlySpan<byte> srcPixels, in PixmapInfo srcInfo, int srcRowBytes,
        Span<byte> dstY, int dstYRowBytes,
        Span<byte> dstUvOrU, int dstUvOrURowBytes,
        Span<byte> dstV, int dstVRowBytes,
        YuvPixelFormat dstFormat,
        YuvColorMatrix matrix = YuvColorMatrix.Bt601Limited)
    {
        if (!TryConvertPackedToYuv420Into(srcPixels, in srcInfo, srcRowBytes, dstY, dstYRowBytes, dstUvOrU, dstUvOrURowBytes, dstV, dstVRowBytes, dstFormat, matrix))
            throw new ArgumentException($"Invalid YUV conversion parameters or overlapping buffers for {srcInfo.Format} -> {dstFormat}.");
    }

    /// <summary>供 <c>Morion.Graphics.Hardware</c> 呼叫之 8-bit 精確 NV12 轉封裝入口。</summary>
    internal static bool ConvertNv12ToPackedExact(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format,
        bool bt709, bool fullRange, bool forceVector128 = false, bool forceScalar = false)
    {
        if (!IsSupportedPackedFormat(format) || width <= 0 || height <= 0) return false;
        int bpp = GetBpp(format);
        if (srcYStride < width || srcY.Length < ((long)(height - 1) * srcYStride) + width) return false;
        int uvW = (width + 1) >> 1, uvH = (height + 1) >> 1;
        if (srcUvStride < uvW * 2 || srcUv.Length < ((long)(uvH - 1) * srcUvStride) + (uvW * 2)) return false;
        if (dstRowBytes < (long)width * bpp || dst.Length < ((long)(height - 1) * dstRowBytes) + ((long)width * bpp)) return false;

        YuvCoefficients c = SelectCoefficients((bt709, fullRange) switch
        {
            (false, false) => YuvColorMatrix.Bt601Limited,
            (false, true) => YuvColorMatrix.Bt601Full,
            (true, false) => YuvColorMatrix.Bt709Limited,
            (true, true) => YuvColorMatrix.Bt709Full
        });
        if (forceScalar)
        {
            ConvertSemiPlanarToPackedScalar(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, in c, swapUv: false);
            return true;
        }
        if (forceVector128)
        {
            if (!BitConverter.IsLittleEndian || bpp != 4)
                ConvertSemiPlanarToPackedScalar(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, in c, swapUv: false);
            else
                ConvertSemiPlanarTo4BppVector128(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, in c, swapRb: format == PixelFormat.Bgra8888, swapUv: false);
            return true;
        }
        ConvertSemiPlanarToPackedCore(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, in c, swapUv: false);
        return true;
    }

    /// <summary>供 <c>Morion.Graphics.Hardware</c> 呼叫之 8-bit 精確封裝轉 NV12 入口。</summary>
    internal static bool ConvertPackedToNv12Exact(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        bool bt709, bool fullRange, bool forceVector128 = false, bool forceScalar = false)
    {
        if (!IsSupportedPackedFormat(format) || width <= 0 || height <= 0) return false;
        int bpp = GetBpp(format);
        if (srcRowBytes < (long)width * bpp || src.Length < ((long)(height - 1) * srcRowBytes) + ((long)width * bpp)) return false;
        if (dstYStride < width || dstY.Length < ((long)(height - 1) * dstYStride) + width) return false;
        int uvW = (width + 1) >> 1, uvH = (height + 1) >> 1;
        if (dstUvStride < uvW * 2 || dstUv.Length < ((long)(uvH - 1) * dstUvStride) + (uvW * 2)) return false;

        YuvCoefficients c = SelectCoefficients((bt709, fullRange) switch
        {
            (false, false) => YuvColorMatrix.Bt601Limited,
            (false, true) => YuvColorMatrix.Bt601Full,
            (true, false) => YuvColorMatrix.Bt709Limited,
            (true, true) => YuvColorMatrix.Bt709Full
        });
        if (forceScalar)
        {
            ConvertPackedToSemiPlanar420Scalar(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapUv: false);
            return true;
        }
        if (forceVector128)
        {
            if (!BitConverter.IsLittleEndian || bpp != 4)
                ConvertPackedToSemiPlanar420Scalar(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapUv: false);
            else
                Convert4BppToSemiPlanar420Vector128(src, srcRowBytes, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapRb: format == PixelFormat.Bgra8888, swapUv: false);
            return true;
        }
        ConvertPackedToSemiPlanar420Core(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, in c, swapUv: false);
        return true;
    }

    internal static int GetBpp(PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x => 4,
        PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
        _ => 0
    };
}
