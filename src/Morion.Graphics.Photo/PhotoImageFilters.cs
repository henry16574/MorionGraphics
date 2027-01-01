using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Photo;

/// <summary>將 <c>Morion.Graphics.Photo</c> 濾鏡包覆為非破壞 <see cref="ImageFilter"/> 節點的工廠類別。</summary>
public static class PhotoImageFilters
{
    private const string UnsupportedSerializationMessage =
        "Morion.Graphics.Photo filters do not support RecordedPicture binary serialization.";

    /// <summary>建立雙邊保邊平滑 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateBilateral(int diameter = 5, double sigmaColor = 50.0, double sigmaSpace = 50.0, PhotoBorderMode border = PhotoBorderMode.Reflect101, ImageFilter? input = null) =>
        new BilateralImageFilter(diameter, sigmaColor, sigmaSpace, border, input);

    /// <summary>建立中值濾波 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateMedian(int kSize = 3, ImageFilter? input = null) =>
        new MedianImageFilter(kSize, input);

    /// <summary>建立油畫風格化 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateOilPainting(int radius = 3, int dynamicRatio = 1, ImageFilter? input = null) =>
        new OilPaintingImageFilter(radius, dynamicRatio, input);

    /// <summary>建立域變換保邊平滑 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateEdgePreserving(PhotoEdgePreservingMode mode = PhotoEdgePreservingMode.Recursive, float sigmaS = 60f, float sigmaR = 0.4f, ImageFilter? input = null) =>
        new EdgePreservingImageFilter(mode, sigmaS, sigmaR, input);

    /// <summary>建立細節增強 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateDetailEnhance(float sigmaS = 10f, float sigmaR = 0.15f, ImageFilter? input = null) =>
        new DetailEnhanceImageFilter(sigmaS, sigmaR, input);

    /// <summary>建立風格化非真實感渲染 <see cref="ImageFilter"/>。</summary>
    public static ImageFilter CreateStylization(float sigmaS = 60f, float sigmaR = 0.45f, ImageFilter? input = null) =>
        new StylizationImageFilter(sigmaS, sigmaR, input);

    private abstract class PhotoImageFilterBase(ImageFilter? input) : ImageFilter
    {
        protected abstract void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride);

        public override RgbaImage Process(RgbaImage source)
        {
            ArgumentNullException.ThrowIfNull(source);
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height, stride = checked(w * 4), len = checked(stride * h);
            byte[] dst = GC.AllocateUninitializedArray<byte>(len);
            ApplyCore(src.RgbaPixels.AsSpan(0, len), dst, w, h, stride);
            return new RgbaImage(w, h, dst, src.HasNonOpaqueAlpha);
        }

        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height, stride = checked(w * 4), len = checked(stride * h);
            if (destinationRgba.Length < len)
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            ApplyCore(src.RgbaPixels.AsSpan(0, len), destinationRgba.AsSpan(0, len), w, h, stride);
            hasNonOpaqueAlpha = src.HasNonOpaqueAlpha;
            return true;
        }

        public override bool TryProcessInto(
            ReadOnlySpan<byte> sourceRgba, int width, int height, bool sourceHasNonOpaqueAlpha,
            Span<byte> destinationRgba, out bool hasNonOpaqueAlpha)
        {
            hasNonOpaqueAlpha = false;
            if (width <= 0 || height <= 0) return false;
            long lenLong = (long)width * height * 4L;
            if (lenLong > int.MaxValue || sourceRgba.Length < lenLong || destinationRgba.Length < lenLong) return false;
            if (sourceRgba.Slice(0, (int)lenLong).Overlaps(destinationRgba.Slice(0, (int)lenLong))) return false;
            if (input is not null)
            {
                return base.TryProcessInto(sourceRgba, width, height, sourceHasNonOpaqueAlpha, destinationRgba, out hasNonOpaqueAlpha);
            }
            int stride = width * 4, len = (int)lenLong;
            ApplyCore(sourceRgba.Slice(0, len), destinationRgba.Slice(0, len), width, height, stride);
            hasNonOpaqueAlpha = sourceHasNonOpaqueAlpha;
            return true;
        }

        protected override bool TryProcessRawInto(byte[] srcBytes, int w, int h, bool srcHasAlpha, byte[] dstBytes, out bool outHasAlpha) =>
            input is null
                ? TryProcessInto(srcBytes.AsSpan(), w, h, srcHasAlpha, dstBytes.AsSpan(), out outHasAlpha)
                : base.TryProcessRawInto(srcBytes, w, h, srcHasAlpha, dstBytes, out outHasAlpha);
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w) =>
            throw new NotSupportedException(UnsupportedSerializationMessage);
    }

    private sealed class BilateralImageFilter(int diameter, double sigmaColor, double sigmaSpace, PhotoBorderMode border, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoFilters.BilateralFilterInto(src, width, height, 4, stride, dst, stride, diameter, sigmaColor, sigmaSpace, border);
    }

    private sealed class MedianImageFilter(int kSize, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoFilters.MedianBlurInto(src, width, height, 4, stride, dst, stride, kSize);
    }

    private sealed class OilPaintingImageFilter(int radius, int dynamicRatio, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoEffects.OilPaintingInto(src, stride, dst, stride, width, height, 4, radius, dynamicRatio);
    }

    private sealed class EdgePreservingImageFilter(PhotoEdgePreservingMode mode, float sigmaS, float sigmaR, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoEffects.EdgePreservingFilterInto(src, stride, dst, stride, width, height, 4, mode, sigmaS, sigmaR);
    }

    private sealed class DetailEnhanceImageFilter(float sigmaS, float sigmaR, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoEffects.DetailEnhanceInto(src, stride, dst, stride, width, height, 4, sigmaS, sigmaR);
    }

    private sealed class StylizationImageFilter(float sigmaS, float sigmaR, ImageFilter? input)
        : PhotoImageFilterBase(input)
    {
        protected override void ApplyCore(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, int stride) =>
            PhotoEffects.StylizationInto(src, stride, dst, stride, width, height, 4, sigmaS, sigmaR);
    }
}
