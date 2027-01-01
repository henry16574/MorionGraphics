using System.Buffers;
using System.Numerics;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Filters;

public enum ColorChannel : byte
{
    R = 0,
    G = 1,
    B = 2,
    A = 3
}

/// <summary>可組合影像濾鏡節點圖（對標 Skia <c>SKImageFilter</c>），支援真正高斯模糊、任意核心卷積、形態學、位移、算術混合與 3D 光照。</summary>
public abstract partial class ImageFilter
{
    public abstract RgbaImage Process(RgbaImage source);

    internal abstract void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w);

    /// <summary>將濾鏡結果直接由 <see cref="ReadOnlySpan{T}"/> 寫入呼叫端 <see cref="Span{T}"/> 緩衝區（支援零配置熱路徑）。</summary>
    public virtual bool TryProcessInto(
        ReadOnlySpan<byte> sourceRgba, int width, int height, bool sourceHasNonOpaqueAlpha,
        Span<byte> destinationRgba, out bool hasNonOpaqueAlpha)
    {
        hasNonOpaqueAlpha = false;
        if (width <= 0 || height <= 0) return false;
        long lenLong = (long)width * height * 4L;
        if (lenLong > int.MaxValue || sourceRgba.Length < lenLong || destinationRgba.Length < lenLong) return false;
        int len = (int)lenLong;
        byte[] srcCopy = sourceRgba.Slice(0, len).ToArray();
        byte[] dstArr = new byte[len];
        if (!TryProcessRawInto(srcCopy, width, height, sourceHasNonOpaqueAlpha, dstArr, out hasNonOpaqueAlpha)) return false;
        dstArr.AsSpan(0, len).CopyTo(destinationRgba);
        return true;
    }
    /// <summary>將濾鏡結果直接寫入呼叫端緩衝區 <paramref name="destinationRgba"/>（對支援零 LOH 之濾鏡免除全幀配置）。</summary>
    public virtual bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destinationRgba);
        int need = checked(source.Width * source.Height * 4);
        if (destinationRgba.Length < need)
        {
            hasNonOpaqueAlpha = false;
            return false;
        }
        RgbaImage res = Process(source);
        int outNeed = checked(res.Width * res.Height * 4);
        if (destinationRgba.Length < outNeed)
        {
            hasNonOpaqueAlpha = false;
            return false;
        }
        res.Pixels.Slice(0, outNeed).CopyTo(destinationRgba);
        hasNonOpaqueAlpha = res.HasNonOpaqueAlpha;
        return true;
    }

    /// <summary>直接從原始像素緩衝區執行濾鏡並寫入 <paramref name="dstBytes"/>（供 <c>ComposeImageFilter</c> 零配置串接）。</summary>
    protected virtual bool TryProcessRawInto(
        byte[] srcBytes, int w, int h, bool srcHasAlpha, byte[] dstBytes, out bool outHasAlpha)
    {
        int len = checked(w * h * 4);
        if (srcBytes.Length == len)
        {
            return TryProcessInto(new RgbaImage(w, h, srcBytes, srcHasAlpha), dstBytes, out outHasAlpha);
        }
        byte[] exact = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            srcBytes.AsSpan(0, len).CopyTo(exact);
            return TryProcessInto(new RgbaImage(w, h, exact, srcHasAlpha), dstBytes, out outHasAlpha);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(exact);
        }
    }

    public static ImageFilter CreateBlur(float sigmaX, float sigmaY, TileMode tileMode = TileMode.Clamp, ImageFilter? input = null) =>
        new GaussianBlurImageFilter(sigmaX, sigmaY, tileMode, input);

    public static ImageFilter CreateDropShadow(float dx, float dy, float sigmaX, float sigmaY, Color color, ImageFilter? input = null) =>
        new DropShadowImageFilter(dx, dy, sigmaX, sigmaY, color, shadowOnly: false, input);

    public static ImageFilter CreateDropShadowOnly(float dx, float dy, float sigmaX, float sigmaY, Color color, ImageFilter? input = null) =>
        new DropShadowImageFilter(dx, dy, sigmaX, sigmaY, color, shadowOnly: true, input);

    public static ImageFilter CreateMatrixConvolution(
        int kernelWidth, int kernelHeight, ReadOnlySpan<float> kernel,
        float gain = 1f, float bias = 0f, PointI kernelOffset = default,
        TileMode tileMode = TileMode.Clamp, bool convolveAlpha = false, ImageFilter? input = null) =>
        new MatrixConvolutionImageFilter(kernelWidth, kernelHeight, kernel.ToArray(), gain, bias, kernelOffset, tileMode, convolveAlpha, input);

    public static ImageFilter CreateDilate(int radiusX, int radiusY, ImageFilter? input = null) =>
        new MorphologyImageFilter(radiusX, radiusY, dilate: true, input);

    public static ImageFilter CreateErode(int radiusX, int radiusY, ImageFilter? input = null) =>
        new MorphologyImageFilter(radiusX, radiusY, dilate: false, input);

    public static ImageFilter CreateColorFilter(ColorFilter colorFilter, ImageFilter? input = null) =>
        new ColorFilterImageFilter(colorFilter, input);

    public static ImageFilter CreateOffset(float dx, float dy, ImageFilter? input = null) =>
        new OffsetImageFilter(dx, dy, input);

    public static ImageFilter CreateMatrixTransform(in Transform2D matrix, SamplingOptions? sampling = null, ImageFilter? input = null) =>
        new MatrixTransformImageFilter(matrix, sampling ?? SamplingOptions.Bilinear, input);

    public static ImageFilter CreateBlendMode(BlendMode mode, ImageFilter? background, ImageFilter? foreground = null) =>
        new BlendImageFilter(mode, background, foreground);

    public static ImageFilter CreateArithmetic(float k1, float k2, float k3, float k4, bool enforcePremul, ImageFilter? background, ImageFilter? foreground = null) =>
        new ArithmeticImageFilter(k1, k2, k3, k4, enforcePremul, background, foreground);

    public static ImageFilter CreateDisplacementMap(ColorChannel xChannel, ColorChannel yChannel, float scale, ImageFilter displacement, ImageFilter? color = null) =>
        new DisplacementMapImageFilter(xChannel, yChannel, scale, displacement, color);

    public static ImageFilter CreateShader(Shader shader) => new ShaderImageFilter(shader);

    public static ImageFilter CreateCompose(ImageFilter outer, ImageFilter inner) =>
        new ComposeImageFilter(outer, inner);

    public static ImageFilter CreateMerge(params ImageFilter[] filters) =>
        new MergeImageFilter(filters);

    protected static bool ResolveCoord(int c, int size, TileMode tile, out int resolved)
    {
        switch (tile)
        {
            case TileMode.Clamp:
                resolved = Math.Clamp(c, 0, size - 1);
                return true;
            case TileMode.Repeat:
                resolved = ((c % size) + size) % size;
                return true;
            case TileMode.Mirror:
            {
                int p = size <= 1 ? 0 : (((c % (2 * size)) + (2 * size)) % (2 * size));
                resolved = p < size ? p : (2 * size) - 1 - p;
                return true;
            }
            case TileMode.Decal:
                resolved = c;
                return (uint)c < (uint)size;
            default:
                resolved = Math.Clamp(c, 0, size - 1);
                return true;
        }
    }

    internal virtual (float PadX, float PadY) GetBoundsPadding() => (0f, 0f);

    private sealed class GaussianBlurImageFilter(float sx, float sy, TileMode tile, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(1); w.WriteSingle(sx); w.WriteSingle(sy); w.WriteByte((byte)tile); WriteTo(ref w, input);
        }
        internal override (float PadX, float PadY) GetBoundsPadding()
        {
            (float ix, float iy) = input is not null ? input.GetBoundsPadding() : (0f, 0f);
            return (ix + MathF.Ceiling(MathF.Max(0f, sx) * 3f), iy + MathF.Ceiling(MathF.Max(0f, sy) * 3f));
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            if (TryProcessGaussianBlurInto(src, destinationRgba, sx, sy, tile, out hasNonOpaqueAlpha))
                return true;
            return base.TryProcessInto(src, destinationRgba, out hasNonOpaqueAlpha);
        }

        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            return ProcessGaussianBlur(src, sx, sy, tile);
        }
    }

    private sealed class DropShadowImageFilter(float dx, float dy, float sx, float sy, Color color, bool shadowOnly, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(2); w.WriteSingle(dx); w.WriteSingle(dy); w.WriteSingle(sx); w.WriteSingle(sy);
            Drawing.RecordedPicture.WriteColor(ref w, color); w.WriteBool(shadowOnly); WriteTo(ref w, input);
        }
        internal override (float PadX, float PadY) GetBoundsPadding()
        {
            (float ix, float iy) = input is not null ? input.GetBoundsPadding() : (0f, 0f);
            return (
                ix + MathF.Ceiling(MathF.Abs(dx) + (MathF.Max(0f, sx) * 3f)),
                iy + MathF.Ceiling(MathF.Abs(dy) + (MathF.Max(0f, sy) * 3f)));
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height, n = w * h;
            if (destinationRgba.Length < checked(n * 4))
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            if (sx >= 1.5f && sy >= 1.5f && sx <= 16f && sy <= 16f && w >= 16 && h >= 16 && n >= 4096)
            {
                hasNonOpaqueAlpha = ProcessFastDropShadowInto(src, destinationRgba, dx, dy, sx, sy, color, shadowOnly);
                return true;
            }
            return base.TryProcessInto(src, destinationRgba, out hasNonOpaqueAlpha);
        }

        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height, n = w * h;
            if (sx >= 1.5f && sy >= 1.5f && sx <= 16f && sy <= 16f && w >= 16 && h >= 16 && n >= 4096)
            {
                return ProcessFastDropShadow(src, dx, dy, sx, sy, color, shadowOnly);
            }

            byte[] s = src.RgbaPixels;
            float[] shA = ArrayPool<float>.Shared.Rent(n);
            try
            {
                Array.Clear(shA, 0, n);
                int idxDx = (int)MathF.Round(dx), idxDy = (int)MathF.Round(dy);

                if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && n >= 4096 && Environment.ProcessorCount > 1)
                {
                    CopyShiftedAlphaParallel(s, shA, w, h, idxDx, idxDy);
                }
                else
                {
                    for (int y = 0; y < h; y++) CopyShiftedAlphaRow(s, shA, w, h, y, idxDx, idxDy);
                }

                if (sx > 0.05f || sy > 0.05f)
                {
                    GaussianBlurFloatChannel(shA, w, h, sx, sy, TileMode.Decal);
                }

                byte[] dst = new byte[n * 4];
                float shScale = color.A / 255f;
                if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && n >= 4096 && Environment.ProcessorCount > 1)
                {
                    CompositeShadowParallel(s, shA, dst, w, h, color, shScale, shadowOnly);
                }
                else
                {
                    for (int y = 0; y < h; y++) CompositeShadowRow(s, shA, dst, w, y, color, shScale, shadowOnly);
                }
                return new RgbaImage(w, h, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h));
            }
            finally
            {
                ArrayPool<float>.Shared.Return(shA);
            }
        }

        private static void CopyShiftedAlphaParallel(byte[] s, float[] shA, int w, int h, int idxDx, int idxDy) =>
            Parallel.For(0, h, y => CopyShiftedAlphaRow(s, shA, w, h, y, idxDx, idxDy));

        private static void CompositeShadowParallel(byte[] s, float[] shA, byte[] dst, int w, int h, Color color, float shScale, bool shadowOnly) =>
            Parallel.For(0, h, y => CompositeShadowRow(s, shA, dst, w, y, color, shScale, shadowOnly));

        private static void CopyShiftedAlphaRow(byte[] s, float[] shA, int w, int h, int y, int idxDx, int idxDy)
        {
            int sy0 = y - idxDy;
            if ((uint)sy0 >= (uint)h) return;
            int xStart = Math.Max(0, idxDx);
            int xEnd = Math.Min(w, w + idxDx);
            const float inv255 = 1f / 255f;
            int dstRow = y * w;
            int srcRow = sy0 * w;
            for (int x = xStart; x < xEnd; x++)
            {
                shA[dstRow + x] = s[((srcRow + (x - idxDx)) * 4) + 3] * inv255;
            }
        }

        private static void CompositeShadowRow(byte[] s, float[] shA, byte[] dst, int w, int y, Color color, float shScale, bool shadowOnly)
        {
            int rowStart = y * w;
            float alphaFactor = shScale * 255f;
            for (int x = 0; x < w; x++)
            {
                int i = rowStart + x;
                int pi = i * 4;
                byte sa = (byte)Math.Clamp(MathF.Round(shA[i] * alphaFactor), 0f, 255f);
                if (sa > 0)
                {
                    dst[pi] = color.R; dst[pi + 1] = color.G; dst[pi + 2] = color.B; dst[pi + 3] = sa;
                }
                if (!shadowOnly && s[pi + 3] > 0)
                {
                    SoftwareGraphicsRasterizer.BlendPixel(dst, pi, new Color(s[pi], s[pi + 1], s[pi + 2], s[pi + 3]));
                }
            }
        }
    }

    private sealed class MatrixConvolutionImageFilter(int kw, int kh, float[] kernel, float gain, float bias, PointI offset, TileMode tile, bool convolveAlpha, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(3); w.WriteInt32(kw); w.WriteInt32(kh); w.WriteInt32(kernel.Length);
            for (int i = 0; i < kernel.Length; i++) w.WriteSingle(kernel[i]);
            w.WriteSingle(gain); w.WriteSingle(bias); w.WriteInt32(offset.X); w.WriteInt32(offset.Y);
            w.WriteByte((byte)tile); w.WriteBool(convolveAlpha); WriteTo(ref w, input);
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            if (kw <= 0 || kh <= 0 || kernel.Length != kw * kh)
                throw new ArgumentException("Kernel length must match kernelWidth * kernelHeight.");
            RgbaImage src = input is not null ? input.Process(source) : source;
            if (destinationRgba.Length < checked(src.Width * src.Height * 4))
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            if (TryProcessSimd3x3ConvolutionInto(src, destinationRgba, kw, kh, kernel, gain, bias, offset, tile, convolveAlpha, out hasNonOpaqueAlpha))
                return true;
            return base.TryProcessInto(src, destinationRgba, out hasNonOpaqueAlpha);
        }

        public override RgbaImage Process(RgbaImage source)
        {
            if (kw <= 0 || kh <= 0 || kernel.Length != kw * kh)
                throw new ArgumentException("Kernel length must match kernelWidth * kernelHeight.");

            RgbaImage src = input is not null ? input.Process(source) : source;
            if (TryProcessSimd3x3Convolution(src, kw, kh, kernel, gain, bias, offset, tile, convolveAlpha, out RgbaImage fastResult))
            {
                return fastResult;
            }

            int w = src.Width, h = src.Height;
            byte[] s = src.RgbaPixels;
            byte[] dst = new byte[w * h * 4];
            float bias255 = bias * 255f;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
            {
                ProcessRowsParallel(s, dst, w, h, kw, kh, kernel, gain, bias255, offset, tile, convolveAlpha);
            }
            else
            {
                for (int y = 0; y < h; y++) ProcessRow(s, dst, w, h, y, kw, kh, kernel, gain, bias255, offset, tile, convolveAlpha);
            }
            return new RgbaImage(w, h, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h));
        }

        private static void ProcessRowsParallel(
            byte[] s, byte[] dst, int w, int h, int kw, int kh, float[] kernel, float gain, float bias255, PointI offset, TileMode tile, bool convolveAlpha) =>
            Parallel.For(0, h, y => ProcessRow(s, dst, w, h, y, kw, kh, kernel, gain, bias255, offset, tile, convolveAlpha));

        private static void ProcessRow(
            byte[] s, byte[] dst, int w, int h, int y,
            int kw, int kh, float[] kernel, float gain, float bias255, PointI offset, TileMode tile, bool convolveAlpha)
        {
            long topYLong = (long)y - offset.Y;
            long bottomYLong = topYLong + kh - 1;
            bool interiorY = topYLong >= 0 && bottomYLong < h;
            int xIntStart = (int)Math.Clamp((long)offset.X, 0, w);
            long rightExt = Math.Max(0L, (long)kw - 1 - offset.X);
            int xIntEnd = interiorY ? (int)Math.Max(xIntStart, w - rightExt) : xIntStart;

            for (int x = 0; x < xIntStart; x++)
                ConvolveBoundaryPixel(s, dst, w, h, x, y, kw, kh, kernel, gain, bias255, offset, tile, convolveAlpha);

            int rowBase = y * w * 4;
            for (int x = xIntStart; x < xIntEnd; x++)
            {
                float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
                int kIdx = 0;
                int topY = y - offset.Y;
                int leftX = x - offset.X;
                for (int ky = 0; ky < kh; ky++)
                {
                    int si = (((topY + ky) * w) + leftX) * 4;
                    for (int kx = 0; kx < kw; kx++, kIdx++, si += 4)
                    {
                        float wgt = kernel[kIdx];
                        sr += s[si] * wgt;
                        sg += s[si + 1] * wgt;
                        sb += s[si + 2] * wgt;
                        if (convolveAlpha) sa += s[si + 3] * wgt;
                    }
                }
                int di = rowBase + (x * 4);
                dst[di] = (byte)Math.Clamp(MathF.Round((sr * gain) + bias255), 0f, 255f);
                dst[di + 1] = (byte)Math.Clamp(MathF.Round((sg * gain) + bias255), 0f, 255f);
                dst[di + 2] = (byte)Math.Clamp(MathF.Round((sb * gain) + bias255), 0f, 255f);
                dst[di + 3] = convolveAlpha
                    ? (byte)Math.Clamp(MathF.Round((sa * gain) + bias255), 0f, 255f)
                    : s[di + 3];
            }

            for (int x = xIntEnd; x < w; x++)
                ConvolveBoundaryPixel(s, dst, w, h, x, y, kw, kh, kernel, gain, bias255, offset, tile, convolveAlpha);
        }

        internal static void ConvolveBoundaryPixel(
            byte[] s, byte[] dst, int w, int h, int x, int y,
            int kw, int kh, float[] kernel, float gain, float bias255, PointI offset, TileMode tile, bool convolveAlpha)
        {
            float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
            for (int ky = 0; ky < kh; ky++)
            {
                if (!ResolveCoord(y + ky - offset.Y, h, tile, out int py)) continue;
                int pyRow = py * w;
                for (int kx = 0; kx < kw; kx++)
                {
                    if (!ResolveCoord(x + kx - offset.X, w, tile, out int px)) continue;
                    float wgt = kernel[(ky * kw) + kx];
                    int si = (pyRow + px) * 4;
                    sr += s[si] * wgt;
                    sg += s[si + 1] * wgt;
                    sb += s[si + 2] * wgt;
                    if (convolveAlpha) sa += s[si + 3] * wgt;
                }
            }

            int di = ((y * w) + x) * 4;
            dst[di] = (byte)Math.Clamp(MathF.Round((sr * gain) + bias255), 0f, 255f);
            dst[di + 1] = (byte)Math.Clamp(MathF.Round((sg * gain) + bias255), 0f, 255f);
            dst[di + 2] = (byte)Math.Clamp(MathF.Round((sb * gain) + bias255), 0f, 255f);
            dst[di + 3] = convolveAlpha
                ? (byte)Math.Clamp(MathF.Round((sa * gain) + bias255), 0f, 255f)
                : s[di + 3];
        }
    }

    private sealed class MorphologyImageFilter(int rx, int ry, bool dilate, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(4); w.WriteInt32(rx); w.WriteInt32(ry); w.WriteBool(dilate); WriteTo(ref w, input);
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            int need = checked(src.Width * src.Height * 4);
            if (destinationRgba.Length < need)
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            hasNonOpaqueAlpha = ProcessMorphologySimdInto(src, destinationRgba, rx, ry, dilate);
            return true;
        }

        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            return ProcessMorphologySimd(src, rx, ry, dilate);
        }
    }

    private sealed class ColorFilterImageFilter(ColorFilter cf, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(5); ColorFilter.WriteTo(ref w, cf); WriteTo(ref w, input);
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            return ApplyColorFilterRaw(src.RgbaPixels, src.Width, src.Height, destinationRgba, out hasNonOpaqueAlpha);
        }

        protected override bool TryProcessRawInto(
            byte[] srcBytes, int w, int h, bool srcHasAlpha, byte[] dstBytes, out bool outHasAlpha)
        {
            if (input is not null)
                return base.TryProcessRawInto(srcBytes, w, h, srcHasAlpha, dstBytes, out outHasAlpha);

            return ApplyColorFilterRaw(srcBytes, w, h, dstBytes, out outHasAlpha);
        }

        private bool ApplyColorFilterRaw(byte[] srcBytes, int w, int h, byte[] dstBytes, out bool outHasAlpha)
        {
            int byteLen = checked(w * h * 4);
            if (srcBytes.Length < byteLen || dstBytes.Length < byteLen)
            {
                outHasAlpha = false;
                return false;
            }

            if (cf.TryGetColorMatrix(out float[] m))
            {
                if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
                {
                    outHasAlpha = ApplyColorMatrixParallel(srcBytes, dstBytes, w, h, m);
                }
                else
                {
                    ApplyColorMatrixSimd(srcBytes, dstBytes, 0, w * h, m, out outHasAlpha);
                }
                return true;
            }

            if (cf.TryGetTables(out byte[]? lutA, out byte[]? lutR, out byte[]? lutG, out byte[]? lutB))
            {
                outHasAlpha = ApplyTableLutFast(srcBytes, dstBytes, byteLen, lutA, lutR, lutG, lutB);
                return true;
            }

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
            {
                ApplyColorFilterParallel(srcBytes, dstBytes, w, h, cf);
            }
            else
            {
                for (int i = 0; i < byteLen; i += 4)
                {
                    Color c = cf.Apply(new ColorF(srcBytes[i] / 255f, srcBytes[i + 1] / 255f, srcBytes[i + 2] / 255f, srcBytes[i + 3] / 255f)).ToColor();
                    dstBytes[i] = c.R; dstBytes[i + 1] = c.G; dstBytes[i + 2] = c.B; dstBytes[i + 3] = c.A;
                }
            }
            outHasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(dstBytes, w, h);
            return true;
        }

        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height;
            byte[] dst = GC.AllocateUninitializedArray<byte>(src.RgbaPixels.Length);
            ApplyColorFilterRaw(src.RgbaPixels, w, h, dst, out bool hasAlpha);
            return new RgbaImage(w, h, dst, hasAlpha);
        }

        private static bool ApplyColorMatrixParallel(byte[] s, byte[] dst, int w, int h, float[] m)
        {
            int anyAlpha = 0;
            Parallel.For(0, h, y =>
            {
                ApplyColorMatrixSimd(s, dst, y * w * 4, w, m, out bool rowAlpha);
                if (rowAlpha) Interlocked.Exchange(ref anyAlpha, 1);
            });
            return anyAlpha != 0;
        }

        private static void ApplyColorFilterParallel(byte[] s, byte[] dst, int w, int h, ColorFilter cf)
        {
            Parallel.For(0, h, y =>
            {
                int row = y * w * 4;
                int end = row + (w * 4);
                for (int i = row; i < end; i += 4)
                {
                    Color c = cf.Apply(new ColorF(s[i] / 255f, s[i + 1] / 255f, s[i + 2] / 255f, s[i + 3] / 255f)).ToColor();
                    dst[i] = c.R; dst[i + 1] = c.G; dst[i + 2] = c.B; dst[i + 3] = c.A;
                }
            });
        }
    }

    private sealed class OffsetImageFilter(float dx, float dy, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(6); w.WriteSingle(dx); w.WriteSingle(dy); WriteTo(ref w, input);
        }
        internal override (float PadX, float PadY) GetBoundsPadding()
        {
            (float ix, float iy) = input is not null ? input.GetBoundsPadding() : (0f, 0f);
            return (ix + MathF.Ceiling(MathF.Abs(dx)), iy + MathF.Ceiling(MathF.Abs(dy)));
        }
        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height;
            int ox = (int)MathF.Round(dx), oy = (int)MathF.Round(dy);
            byte[] s = src.RgbaPixels;
            byte[] dst = new byte[s.Length];
            for (int y = 0; y < h; y++)
            {
                int sy = y - oy;
                if ((uint)sy >= (uint)h) continue;
                for (int x = 0; x < w; x++)
                {
                    int sx = x - ox;
                    if ((uint)sx >= (uint)w) continue;
                    int si = ((sy * w) + sx) * 4, di = ((y * w) + x) * 4;
                    dst[di] = s[si]; dst[di + 1] = s[si + 1]; dst[di + 2] = s[si + 2]; dst[di + 3] = s[si + 3];
                }
            }
            return new RgbaImage(w, h, dst, true);
        }
    }

    private sealed class MatrixTransformImageFilter(Transform2D matrix, SamplingOptions sampling, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(7); Drawing.RecordedPicture.WriteTransform2D(ref w, in matrix);
            Drawing.RecordedPicture.WriteSampling(ref w, in sampling); WriteTo(ref w, input);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height;
            byte[] dst = new byte[w * h * 4];
            if (!matrix.TryInvert(out Transform2D inv)) return src;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    PointF sp = inv.TransformPoint(new PointF(x + 0.5f, y + 0.5f));
                    if (sp.X < 0f || sp.Y < 0f || sp.X >= w || sp.Y >= h) continue;
                    Color c = ImageResizer.SampleRgba(src, sp.X, sp.Y, in sampling);
                    int di = ((y * w) + x) * 4;
                    dst[di] = c.R; dst[di + 1] = c.G; dst[di + 2] = c.B; dst[di + 3] = c.A;
                }
            }
            return new RgbaImage(w, h, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h));
        }
    }

    private sealed class BlendImageFilter(BlendMode mode, ImageFilter? bg, ImageFilter? fg) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(8); w.WriteByte((byte)mode); WriteTo(ref w, bg); WriteTo(ref w, fg);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage bgImg = bg is not null ? bg.Process(source) : source;
            RgbaImage fgImg = fg is not null ? fg.Process(source) : source;
            byte[] dst = (byte[])bgImg.RgbaPixels.Clone();
            byte[] f = fgImg.RgbaPixels;
            int n = Math.Min(dst.Length, f.Length);
            for (int i = 0; i < n; i += 4)
            {
                PixelBlender.BlendRgba8888(dst, i, new Color(f[i], f[i + 1], f[i + 2], f[i + 3]), mode);
            }
            return new RgbaImage(bgImg.Width, bgImg.Height, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, bgImg.Width, bgImg.Height));
        }
    }

    private sealed class ArithmeticImageFilter(float k1, float k2, float k3, float k4, bool enforcePm, ImageFilter? bg, ImageFilter? fg) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(9); w.WriteSingle(k1); w.WriteSingle(k2); w.WriteSingle(k3); w.WriteSingle(k4);
            w.WriteBool(enforcePm); WriteTo(ref w, bg); WriteTo(ref w, fg);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage bgImg = bg is not null ? bg.Process(source) : source;
            RgbaImage fgImg = fg is not null ? fg.Process(source) : source;
            byte[] b = bgImg.RgbaPixels, f = fgImg.RgbaPixels;
            byte[] dst = new byte[b.Length];
            int n = Math.Min(b.Length, f.Length);

            for (int i = 0; i < n; i += 4)
            {
                float sa = f[i + 3] / 255f, da = b[i + 3] / 255f;
                float sr = f[i] / 255f, sg = f[i + 1] / 255f, sb = f[i + 2] / 255f;
                float dr = b[i] / 255f, dg = b[i + 1] / 255f, db = b[i + 2] / 255f;
                if (enforcePm)
                {
                    sr *= sa; sg *= sa; sb *= sa;
                    dr *= da; dg *= da; db *= da;
                }
                float oa = Math.Clamp((k1 * sa * da) + (k2 * sa) + (k3 * da) + k4, 0f, 1f);
                float or = Math.Clamp((k1 * sr * dr) + (k2 * sr) + (k3 * dr) + k4, 0f, 1f);
                float og = Math.Clamp((k1 * sg * dg) + (k2 * sg) + (k3 * dg) + k4, 0f, 1f);
                float ob = Math.Clamp((k1 * sb * db) + (k2 * sb) + (k3 * db) + k4, 0f, 1f);
                if (enforcePm && oa > 1e-5f)
                {
                    or = Math.Clamp(or / oa, 0f, 1f);
                    og = Math.Clamp(og / oa, 0f, 1f);
                    ob = Math.Clamp(ob / oa, 0f, 1f);
                }
                dst[i] = (byte)MathF.Round(or * 255f);
                dst[i + 1] = (byte)MathF.Round(og * 255f);
                dst[i + 2] = (byte)MathF.Round(ob * 255f);
                dst[i + 3] = (byte)MathF.Round(oa * 255f);
            }
            return new RgbaImage(bgImg.Width, bgImg.Height, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, bgImg.Width, bgImg.Height));
        }
    }

    private sealed class DisplacementMapImageFilter(ColorChannel xChan, ColorChannel yChan, float scale, ImageFilter disp, ImageFilter? color) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(10); w.WriteByte((byte)xChan); w.WriteByte((byte)yChan); w.WriteSingle(scale);
            WriteTo(ref w, disp); WriteTo(ref w, color);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage cImg = color is not null ? color.Process(source) : source;
            RgbaImage dImg = disp.Process(source);
            int w = cImg.Width, h = cImg.Height;
            byte[] d = dImg.RgbaPixels;
            byte[] dst = new byte[w * h * 4];

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int dxIdx = Math.Clamp(x, 0, dImg.Width - 1);
                    int dyIdx = Math.Clamp(y, 0, dImg.Height - 1);
                    int di = ((dyIdx * dImg.Width) + dxIdx) * 4;
                    float cx = (d[di + (int)xChan] / 255f) - 0.5f;
                    float cy = (d[di + (int)yChan] / 255f) - 0.5f;
                    float sx = x + 0.5f + (cx * scale);
                    float sy = y + 0.5f + (cy * scale);
                    if (sx < 0f || sy < 0f || sx >= w || sy >= h) continue;
                    Color sampled = ImageResizer.SampleRgba(cImg, sx, sy, SamplingOptions.Bilinear);
                    int oi = ((y * w) + x) * 4;
                    dst[oi] = sampled.R; dst[oi + 1] = sampled.G; dst[oi + 2] = sampled.B; dst[oi + 3] = sampled.A;
                }
            }
            return new RgbaImage(w, h, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h));
        }
    }

    private sealed class ShaderImageFilter(Shader shader) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(11); Drawing.RecordedPicture.WriteShader(ref w, shader);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            int w = source.Width, h = source.Height;
            byte[] dst = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Color c = shader.Sample(x + 0.5f, y + 0.5f).ToColor();
                    int di = ((y * w) + x) * 4;
                    dst[di] = c.R; dst[di + 1] = c.G; dst[di + 2] = c.B; dst[di + 3] = c.A;
                }
            }
            return new RgbaImage(w, h, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h));
        }
    }

    private sealed class ComposeImageFilter(ImageFilter outer, ImageFilter inner) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(12); WriteTo(ref w, outer); WriteTo(ref w, inner);
        }
        internal override (float PadX, float PadY) GetBoundsPadding()
        {
            (float ox, float oy) = outer.GetBoundsPadding();
            (float ix, float iy) = inner.GetBoundsPadding();
            return (ox + ix, oy + iy);
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            int w = source.Width, h = source.Height;
            int len = checked(w * h * 4);
            if (destinationRgba.Length < len)
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            byte[] mid = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                if (!inner.TryProcessInto(source, mid, out bool midAlpha))
                {
                    hasNonOpaqueAlpha = false;
                    return false;
                }
                return outer.TryProcessRawInto(mid, w, h, midAlpha, destinationRgba, out hasNonOpaqueAlpha);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(mid);
            }
        }

        public override RgbaImage Process(RgbaImage source) => outer.Process(inner.Process(source));
    }

    private sealed class MergeImageFilter(ImageFilter[] filters) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(13); w.WriteInt32(filters.Length);
            for (int i = 0; i < filters.Length; i++) WriteTo(ref w, filters[i]);
        }
        public override RgbaImage Process(RgbaImage source)
        {
            if (filters.Length == 0) return source;
            RgbaImage first = filters[0].Process(source);
            byte[] dst = (byte[])first.RgbaPixels.Clone();
            for (int f = 1; f < filters.Length; f++)
            {
                RgbaImage layer = filters[f].Process(source);
                byte[] l = layer.RgbaPixels;
                int n = Math.Min(dst.Length, l.Length);
                for (int i = 0; i < n; i += 4)
                {
                    SoftwareGraphicsRasterizer.BlendPixel(dst, i, new Color(l[i], l[i + 1], l[i + 2], l[i + 3]));
                }
            }
            return new RgbaImage(first.Width, first.Height, dst, RgbaImage.HasAnyNonOpaqueAlpha(dst, first.Width, first.Height));
        }
    }
}
