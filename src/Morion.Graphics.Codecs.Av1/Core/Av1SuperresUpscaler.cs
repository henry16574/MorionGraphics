// Ported from dav1d 1.4.1 src/mc_tmpl.c (resize_c) & src/decode.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 超解析度 8-tap 水平放大器（對標 <c>dav1d/src/mc_tmpl.c</c> <c>resize_c</c>）。</summary>
internal static class Av1SuperresUpscaler
{
    /// <summary>若啟用 Superres，將 <paramref name="st"/> 的影格緩衝區與 pre-CDEF 邊界快照一併水平放大。</summary>
    public static void Apply<TPixel>(Av1FrameState<TPixel> st, ref Av1PreCdefBoundaries<TPixel>? preCdef)
        where TPixel : unmanaged
    {
        if (!st.Fh.SuperresEnabled || st.Width == st.UpscaledWidth)
            return;

        int srcW = st.Width;
        int dstW = st.UpscaledWidth;
        int h = st.Height;
        int ssX = st.SubX, ssY = st.SubY;
        int alignedDstW = Math.Max((dstW + 7) & ~7, (dstW + 127) & ~127);
        int alignedH = Math.Max((h + 7) & ~7, (h + 127) & ~127);

        var upscaled = new Av1FrameBuffer<TPixel>(dstW, dstW, h, ssX, ssY, st.Seq.BitDepth, st.IsMono, alignedDstW, alignedH);
        int stepY = ComputeScaleFactor(srcW, dstW);
        int startY = ComputeStartX0(srcW, dstW, stepY);

        ResizePlane(upscaled.PlaneY, st.PlaneY, dstW, srcW, h, stepY, startY, st.MaxSample);

        int inCw = (srcW + ssX) >> ssX;
        int outCw = (dstW + ssX) >> ssX;
        int ch = (h + ssY) >> ssY;
        int stepUv = ComputeScaleFactor(inCw, outCw);
        int startUv = ComputeStartX0(inCw, outCw, stepUv);

        if (!st.IsMono && st.PlaneU is not null && st.PlaneV is not null && upscaled.PlaneU is not null && upscaled.PlaneV is not null)
        {
            ResizePlane(upscaled.PlaneU, st.PlaneU, outCw, inCw, ch, stepUv, startUv, st.MaxSample);
            ResizePlane(upscaled.PlaneV, st.PlaneV, outCw, inCw, ch, stepUv, startUv, st.MaxSample);
        }

        if (preCdef is not null)
        {
            var nextSnap = new Av1PreCdefBoundaries<TPixel>(preCdef.NumStripes, dstW, outCw, st.IsMono);
            int nRows = preCdef.NumStripes * 4;
            ResizeRows(nextSnap.LinesY, 0, dstW, preCdef.LinesY, 0, srcW, nRows, dstW, srcW, stepY, startY, st.MaxSample);
            if (!st.IsMono)
            {
                ResizeRows(nextSnap.LinesU, 0, outCw, preCdef.LinesU, 0, inCw, nRows, outCw, inCw, stepUv, startUv, st.MaxSample);
                ResizeRows(nextSnap.LinesV, 0, outCw, preCdef.LinesV, 0, inCw, nRows, outCw, inCw, stepUv, startUv, st.MaxSample);
            }
            preCdef.Dispose();
            preCdef = nextSnap;
        }

        st.ReplaceFrameBuffer(upscaled);
    }

    internal static int ComputeScaleFactor(int srcW, int dstW) =>
        ((srcW << 14) + (dstW >> 1)) / dstW;

    internal static int ComputeStartX0(int srcW, int dstW, int step)
    {
        int err = (dstW * step) - (srcW << 14);
        int x0 = ((-((dstW - srcW) << 13) + (dstW >> 1)) / dstW) + 128 - (err / 2);
        return x0 & 0x3FFF;
    }

    internal static void ResizePlane<TPixel>(
        Av1PlaneBuffer<TPixel> dst, Av1PlaneBuffer<TPixel> src,
        int dstW, int srcW, int h, int dx, int mx0, int maxSample)
        where TPixel : unmanaged =>
        ResizeRows(dst.Span, dst.OriginOffset, dst.Stride, src.Span, src.OriginOffset, src.Stride, h, dstW, srcW, dx, mx0, maxSample);

    internal static void ResizeRows<TPixel>(
        Span<TPixel> dst, int dstOrigin, int dstStride,
        ReadOnlySpan<TPixel> src, int srcOrigin, int srcStride,
        int h, int dstW, int srcW, int dx, int mx0, int maxSample)
        where TPixel : unmanaged
    {
        ReadOnlySpan<sbyte> filter = Av1Tables.ResizeFilter;
        for (int y = 0; y < h; y++)
        {
            int dRow = dstOrigin + (y * dstStride);
            int sRow = srcOrigin + (y * srcStride);
            int mx = mx0;
            int srcX = -1;
            for (int x = 0; x < dstW; x++)
            {
                int fOff = (mx >> 8) * 8;
                int sum = 0;
                for (int k = 0; k < 8; k++)
                {
                    int sx = Math.Clamp(srcX + k - 3, 0, srcW - 1);
                    sum += filter[fOff + k] * ReadPx(src, sRow + sx);
                }
                WritePx(dst, dRow + x, Av1Constants.ClipBitDepth((-sum + 64) >> 7, maxSample));
                mx += dx;
                srcX += mx >> 14;
                mx &= 0x3FFF;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx)))
            : Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePx<TPixel>(Span<TPixel> buf, int idx, int value) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (byte)value;
        else
            Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (ushort)value;
    }
}
