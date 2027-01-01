using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    /// <summary>以零堆積配置在兩個任意 <see cref="PixelFormat"/> 與自訂列跨距的 <see cref="Span{T}"/> 緩衝區間轉換像素（緊密跨距自動走單通連續 SIMD 快路）。</summary>
    public static void Convert(
        ReadOnlySpan<byte> source,
        in PixmapInfo sourceInfo,
        Span<byte> destination,
        in PixmapInfo destinationInfo,
        int sourceRowBytes = 0,
        int destinationRowBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sourceInfo.Width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sourceInfo.Height, 0);
        if (sourceInfo.Width != destinationInfo.Width || sourceInfo.Height != destinationInfo.Height)
            throw new ArgumentException("Source and destination dimensions must match.");
        int w = sourceInfo.Width, h = sourceInfo.Height;
        int srcBpp = sourceInfo.BytesPerPixel, dstBpp = destinationInfo.BytesPerPixel;
        int minSrcRow = checked(w * srcBpp);
        int minDstRow = checked(w * dstBpp);
        int sStride = sourceRowBytes <= 0 ? minSrcRow : sourceRowBytes;
        int dStride = destinationRowBytes <= 0 ? minDstRow : destinationRowBytes;
        if (sStride < minSrcRow || dStride < minDstRow)
            throw new ArgumentOutOfRangeException(nameof(sourceRowBytes), "Row stride is smaller than minimum row bytes.");
        long sNeed = ((long)(h - 1) * sStride) + minSrcRow;
        long dNeed = ((long)(h - 1) * dStride) + minDstRow;
        if (source.Length < sNeed || destination.Length < dNeed)
            throw new ArgumentException("Source or destination buffer is smaller than required stride * height.");

        ColorSpace srcCs = sourceInfo.EffectiveColorSpace;
        ColorSpace dstCs = destinationInfo.EffectiveColorSpace;
        bool sameCs = ReferenceEquals(srcCs, dstCs);
        if (sameCs && sourceInfo.Format == destinationInfo.Format && sourceInfo.AlphaType == destinationInfo.AlphaType)
        {
            int rowLen = w * srcBpp;
            if (sStride == rowLen && dStride == rowLen)
            {
                source[..(rowLen * h)].CopyTo(destination);
                return;
            }
            for (int y = 0; y < h; y++)
                source.Slice(y * sStride, rowLen).CopyTo(destination.Slice(y * dStride, rowLen));
            return;
        }

        if (sameCs && TryConvertFastSpan(source, destination, w, h, sStride, dStride, sourceInfo.Format, destinationInfo.Format, sourceInfo.AlphaType, destinationInfo.AlphaType))
            return;

        if (sStride == w * srcBpp && dStride == w * dstBpp)
        {
            int total = w * h;
            for (int i = 0; i < total; i++)
            {
                ColorF c = ReadPixel(source[(i * srcBpp)..], sourceInfo.Format);
                if (sourceInfo.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (sourceInfo.AlphaType == AlphaType.Premultiplied) c = c.Unpremultiply();
                if (!sameCs) c = srcCs.Convert(c, dstCs);
                if (destinationInfo.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (destinationInfo.AlphaType == AlphaType.Premultiplied) c = c.Premultiply();
                WritePixel(destination[(i * dstBpp)..], destinationInfo.Format, c);
            }
            return;
        }

        for (int y = 0; y < h; y++)
        {
            int sRow = y * sStride, dRow = y * dStride;
            for (int x = 0; x < w; x++)
            {
                ColorF c = ReadPixel(source[(sRow + (x * srcBpp))..], sourceInfo.Format);
                if (sourceInfo.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (sourceInfo.AlphaType == AlphaType.Premultiplied) c = c.Unpremultiply();
                if (!sameCs) c = srcCs.Convert(c, dstCs);
                if (destinationInfo.AlphaType == AlphaType.Opaque) c = c with { A = 1f };
                else if (destinationInfo.AlphaType == AlphaType.Premultiplied) c = c.Premultiply();
                WritePixel(destination[(dRow + (x * dstBpp))..], destinationInfo.Format, c);
            }
        }
    }

    /// <summary>在原地以 SIMD 向量交換 32-bit RGBA 與 BGRA 紅藍通道，零額外緩衝區配置。</summary>
    public static void SwapRgbaBgraInPlace(Span<byte> pixels, int width, int height, int rowBytes = 0, bool forceOpaqueAlpha = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        int minRow = checked(width * 4);
        int stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow || pixels.Length < ((long)(height - 1) * stride) + minRow)
            throw new ArgumentOutOfRangeException(nameof(rowBytes));
        ref byte baseRef = ref MemoryMarshal.GetReference(pixels);
        if (stride == minRow && (long)width * height <= int.MaxValue)
        {
            SwapRbPixels(ref baseRef, ref baseRef, width * height, forceOpaqueAlpha);
            return;
        }
        for (int y = 0; y < height; y++)
            SwapRbPixels(ref Unsafe.Add(ref baseRef, (nint)y * stride), ref Unsafe.Add(ref baseRef, (nint)y * stride), width, forceOpaqueAlpha);
    }

    internal static bool TryConvertFastSpan(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride,
        PixelFormat srcFmt, PixelFormat dstFmt, AlphaType srcAlpha, AlphaType dstAlpha)
    {
        if ((srcAlpha == AlphaType.Premultiplied && dstAlpha != AlphaType.Premultiplied) ||
            (srcAlpha == AlphaType.Unpremultiplied && dstAlpha == AlphaType.Premultiplied))
            return false;
        bool forceOpaque = srcAlpha == AlphaType.Opaque || dstAlpha == AlphaType.Opaque ||
                           srcFmt == PixelFormat.Rgb888x || dstFmt == PixelFormat.Rgb888x;

        if ((srcFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Bgra8888) ||
            (srcFmt == PixelFormat.Bgra8888 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x))
        { ConvertSwapRbRows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }

        if ((srcFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x) ||
            (srcFmt == PixelFormat.Bgra8888 && dstFmt == PixelFormat.Bgra8888))
        { CopyOrForceOpaqueContiguousOrRows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }

        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Rgb565)
        { Convert8888ToRgb565Rows(src, dst, w, h, sStride, dStride, srcFmt == PixelFormat.Bgra8888); return true; }
        if (srcFmt == PixelFormat.Rgb565 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { ConvertRgb565To8888ContiguousOrRows(src, dst, w, h, sStride, dStride, dstFmt == PixelFormat.Bgra8888); return true; }

        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { ConvertRgba16To8888ContiguousOrRows(src, dst, w, h, sStride, dStride, dstFmt == PixelFormat.Bgra8888, forceOpaque); return true; }
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Rgba16161616)
        { Convert8888ToRgba16ContiguousOrRows(src, dst, w, h, sStride, dStride, srcFmt == PixelFormat.Bgra8888, forceOpaque); return true; }

        if (srcFmt is PixelFormat.Gray8 or PixelFormat.Alpha8 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { if (srcFmt == PixelFormat.Alpha8 && forceOpaque) return false; ConvertGray8OrAlpha8To8888ContiguousOrRows(src, dst, w, h, sStride, dStride, srcFmt == PixelFormat.Alpha8); return true; }
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt is PixelFormat.Gray8 or PixelFormat.Alpha8)
        {
            if (dstFmt == PixelFormat.Alpha8 && forceOpaque)
            {
                if (dStride == w && (long)w * h <= int.MaxValue)
                    dst[..checked(w * h)].Fill(255);
                else
                    for (int y = 0; y < h; y++)
                        dst.Slice(checked(y * dStride), w).Fill(255);
                return true;
            }
            Convert8888ToGray8OrAlpha8ContiguousOrRows(src, dst, w, h, sStride, dStride, srcFmt == PixelFormat.Bgra8888, dstFmt == PixelFormat.Alpha8);
            return true;
        }

        if (srcFmt == PixelFormat.Rgb888 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { ConvertRgb888To8888ContiguousOrRows(src, dst, w, h, sStride, dStride, dstFmt == PixelFormat.Bgra8888); return true; }
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Rgb888)
        { Convert8888ToRgb888ContiguousOrRows(src, dst, w, h, sStride, dStride, srcFmt == PixelFormat.Bgra8888); return true; }

        if (srcFmt == PixelFormat.Bgr888 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { ConvertRgb888To8888ContiguousOrRows(src, dst, w, h, sStride, dStride, dstFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x); return true; }
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Bgr888)
        { Convert8888ToRgb888ContiguousOrRows(src, dst, w, h, sStride, dStride, srcFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x); return true; }
        if ((srcFmt == PixelFormat.Rgb888 && dstFmt == PixelFormat.Bgr888) ||
            (srcFmt == PixelFormat.Bgr888 && dstFmt == PixelFormat.Rgb888))
        { ConvertSwapRgb24RbContiguousOrRows(src, dst, w, h, sStride, dStride); return true; }

        if (srcFmt == PixelFormat.Rgb161616 && dstFmt == PixelFormat.Rgba16161616)
        { ConvertRgb161616AndRgba16ContiguousOrRows(src, dst, w, h, sStride, dStride, true); return true; }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Rgb161616)
        { ConvertRgb161616AndRgba16ContiguousOrRows(src, dst, w, h, sStride, dStride, false); return true; }

        if (srcFmt == PixelFormat.RgbaF32 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x)
        { ConvertRgbaF32And8888ContiguousOrRows(src, dst, w, h, sStride, dStride, true, dstFmt == PixelFormat.Bgra8888, forceOpaque); return true; }
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.RgbaF32)
        { ConvertRgbaF32And8888ContiguousOrRows(src, dst, w, h, sStride, dStride, false, srcFmt == PixelFormat.Bgra8888, forceOpaque); return true; }

        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.RgbaF16)
        { ConvertRgba16ToRgbaF16Rows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }
        if (srcFmt == PixelFormat.RgbaF16 && dstFmt == PixelFormat.Rgba16161616)
        { ConvertRgbaF16ToRgba16Rows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Rgba1010102)
        { ConvertRgba16ToRgba1010102Rows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }
        if (srcFmt == PixelFormat.Rgba1010102 && dstFmt == PixelFormat.Rgba16161616)
        { ConvertRgba1010102ToRgba16Rows(src, dst, w, h, sStride, dStride, forceOpaque); return true; }
        if (srcFmt == PixelFormat.Gray16 && dstFmt == PixelFormat.Rgba16161616)
        { ConvertGray16ToRgba16Rows(src, dst, w, h, sStride, dStride); return true; }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Gray16)
        { ConvertRgba16ToGray16Rows(src, dst, w, h, sStride, dStride); return true; }
        return false;
    }

    public static bool TryValidateSpan(in PixmapInfo info, int rowBytes, int bufferLen, bool isDecode, out int stride, [NotNullWhen(false)] out string? error)
    {
        stride = 0;
        if (info.Width <= 0 || info.Height <= 0) { error = "INVALID_DIMENSIONS"; return false; }
        int minRow = checked(info.Width * info.BytesPerPixel);
        stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow) { error = $"INVALID_ROW_STRIDE: {stride} < {minRow}."; return false; }
        long need = ((long)(info.Height - 1) * stride) + minRow;
        if (bufferLen < need) { error = $"{(isDecode ? "DECODE" : "SOURCE")}_BUFFER_TOO_SMALL: Required {need} bytes, got {bufferLen}."; return false; }
        error = null;
        return true;
    }

    public static void ConvertRgbaToBgraSubRect(ReadOnlySpan<byte> srcRgba, Span<byte> dstBgra, int width, int height, int rx, int ry, int rw, int rh, bool premultiplyAlpha)
    {
        if (width <= 0 || height <= 0 || rw <= 0 || rh <= 0) return;
        long totalBytes = (long)width * height * 4L;
        if (totalBytes > int.MaxValue || srcRgba.Length < totalBytes || dstBgra.Length < totalBytes)
            throw new ArgumentOutOfRangeException(nameof(srcRgba), "Source or destination buffer is smaller than width * height * 4.");
        long x0 = Math.Max(0L, rx);
        long y0 = Math.Max(0L, ry);
        long x1 = Math.Min((long)width, (long)rx + rw);
        long y1 = Math.Min((long)height, (long)ry + rh);
        if (x1 <= x0 || y1 <= y0) return;
        int crx = (int)x0, cry = (int)y0, crw = (int)(x1 - x0), crh = (int)(y1 - y0);
        int stride = checked(width * 4);
        ref byte sBase = ref MemoryMarshal.GetReference(srcRgba), dBase = ref MemoryMarshal.GetReference(dstBgra);
        if (!premultiplyAlpha)
        {
            if (crx == 0 && crw == width)
            {
                SwapRbPixels(ref Unsafe.Add(ref sBase, (nint)cry * stride), ref Unsafe.Add(ref dBase, (nint)cry * stride), checked(width * crh), false);
                return;
            }
            for (int y = cry; y < cry + crh; y++)
            {
                nint rowOff = ((nint)y * stride) + (crx * 4);
                SwapRbPixels(ref Unsafe.Add(ref sBase, rowOff), ref Unsafe.Add(ref dBase, rowOff), crw, false);
            }
            return;
        }
        for (int y = cry; y < cry + crh; y++)
        {
            int off = (y * stride) + (crx * 4);
            SwapRbPixels(ref Unsafe.Add(ref sBase, off), ref Unsafe.Add(ref dBase, off), crw, false);
            for (int i = off, end = off + (crw * 4); i < end; i += 4)
            {
                byte a = Unsafe.Add(ref dBase, i + 3);
                if (a == 255) continue;
                if (a == 0) { Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, i), 0u); continue; }
                Unsafe.Add(ref dBase, i) = (byte)(((Unsafe.Add(ref dBase, i) * a) + 127) / 255);
                Unsafe.Add(ref dBase, i + 1) = (byte)(((Unsafe.Add(ref dBase, i + 1) * a) + 127) / 255);
                Unsafe.Add(ref dBase, i + 2) = (byte)(((Unsafe.Add(ref dBase, i + 2) * a) + 127) / 255);
            }
        }
    }
}
