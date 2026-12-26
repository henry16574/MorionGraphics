using System.Buffers;
using System.Buffers.Binary;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views;

/// <summary>局部放大鏡（Pixel Loupe）呈現選項。</summary>
public readonly record struct MorionPixelLoupeOptions(
    int ZoomFactor = 8,
    bool ShowPixelGrid = true,
    bool ShowCrosshair = true,
    Color? GridColor = null,
    Color? CrosshairColor = null,
    Color? OutOfBoundsColor = null,
    Color? BorderColor = null)
{
    public static MorionPixelLoupeOptions Default => new(8, true, true);
    public int ClampedZoom => Math.Clamp(ZoomFactor <= 0 ? 8 : ZoomFactor, 2, 64);
}

/// <summary>局部放大取樣結果（同時提供 8-bit sRGB 與 16-bit 高色深中心像素讀值）。</summary>
public readonly record struct MorionLoupeSample(
    PointI SourcePixel,
    RectI SourceRegion,
    int ZoomFactor,
    Color CenterColor,
    ushort R16,
    ushort G16,
    ushort B16,
    ushort A16);

/// <summary>
/// 跨控制項、跨視窗與畫布內嵌之零配置局部像素放大鏡（Pixel Loupe）引擎。
/// </summary>
public static class MorionPixelLoupe
{
    /// <summary>從來源控制器之邏輯座標擷取局部區域，放大並直接呈現至目標控制器（支援同視窗雙控件或跨視窗同步放大）。</summary>
    public static bool TryPresentFromLogicalPoint(
        MorionSurfaceController source,
        PointF sourceLogicalPoint,
        MorionSurfaceController target,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample,
        int targetPixelWidth = 0,
        int targetPixelHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        PointI px = source.MapLogicalToPresentedPixel(sourceLogicalPoint);
        return TryPresentFromController(source, px, target, in options, out sample, targetPixelWidth, targetPixelHeight);
    }

    /// <summary>從來源控制器之指定實體像素中心擷取局部區域，執行最近鄰放大、像素格線與中心準星繪製後直呈至目標控制器。</summary>
    public static bool TryPresentFromController(
        MorionSurfaceController source,
        PointI centerPixel,
        MorionSurfaceController target,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample,
        int targetPixelWidth = 0,
        int targetPixelHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        sample = default;

        int dstW = targetPixelWidth > 0 ? targetPixelWidth : Math.Max(16, (int)MathF.Round(target.LogicalWidth * target.DpiScale));
        int dstH = targetPixelHeight > 0 ? targetPixelHeight : Math.Max(16, (int)MathF.Round(target.LogicalHeight * target.DpiScale));
        int zoom = options.ClampedZoom;
        int srcCols = Math.Max(1, (dstW + zoom - 1) / zoom);
        int srcRows = Math.Max(1, (dstH + zoom - 1) / zoom);
        if ((srcCols & 1) == 0) srcCols++;
        if ((srcRows & 1) == 0) srcRows++;

        var srcRect = new RectI(centerPixel.X - (srcCols / 2), centerPixel.Y - (srcRows / 2), srcCols, srcRows);
        int srcBytes = checked(srcCols * srcRows * 4);
        int dstBytes = checked(dstW * dstH * 4);
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(srcBytes);
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(dstBytes);
        try
        {
            if (!source.TryCopyRegionRgba(srcRect, srcBuf.AsSpan(0, srcBytes), out Color centerColor, options.OutOfBoundsColor))
                return false;

            RenderMagnifiedRgba(srcBuf.AsSpan(0, srcBytes), srcCols, srcRows, dstBuf.AsSpan(0, dstBytes), dstW, dstH, in options);
            var dstInfo = new PixmapInfo(dstW, dstH, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            target.PresentPixmap(dstBuf.AsSpan(0, dstBytes), in dstInfo, dstW * 4);

            ushort r16 = (ushort)(centerColor.R * 257), g16 = (ushort)(centerColor.G * 257);
            ushort b16 = (ushort)(centerColor.B * 257), a16 = (ushort)(centerColor.A * 257);
            int clampedX = Math.Clamp(centerPixel.X, 0, Math.Max(0, source.PresentedWidth - 1));
            int clampedY = Math.Clamp(centerPixel.Y, 0, Math.Max(0, source.PresentedHeight - 1));
            sample = new MorionLoupeSample(new PointI(clampedX, clampedY), srcRect, zoom, centerColor, r16, g16, b16, a16);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            ArrayPool<byte>.Shared.Return(dstBuf);
        }
    }

    /// <summary>直接從任意色深（含 16-bit DNG / Rgba16161616 / FP16 HDR）之 <see cref="PixmapInfo"/> 局部放大呈現，並保留完整 16-bit 中心讀值。</summary>
    public static bool TryPresentFromPixmap(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        PointI centerPixel,
        MorionSurfaceController target,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample,
        int sourceRowBytes = 0,
        int targetPixelWidth = 0,
        int targetPixelHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        sample = default;
        if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, false, out int srcStride, out _))
            return false;

        int dstW = targetPixelWidth > 0 ? targetPixelWidth : Math.Max(16, (int)MathF.Round(target.LogicalWidth * target.DpiScale));
        int dstH = targetPixelHeight > 0 ? targetPixelHeight : Math.Max(16, (int)MathF.Round(target.LogicalHeight * target.DpiScale));
        int zoom = options.ClampedZoom;
        int srcCols = Math.Max(1, (dstW + zoom - 1) / zoom) | 1;
        int srcRows = Math.Max(1, (dstH + zoom - 1) / zoom) | 1;
        var srcRect = new RectI(centerPixel.X - (srcCols / 2), centerPixel.Y - (srcRows / 2), srcCols, srcRows);

        int bpp = sourceInfo.BytesPerPixel;
        int patchRawLen = checked(srcCols * srcRows * bpp);
        int patchRgbaLen = checked(srcCols * srcRows * 4);
        int dstBytes = checked(dstW * dstH * 4);
        byte[] patchRaw = ArrayPool<byte>.Shared.Rent(patchRawLen);
        byte[] patchRgba = ArrayPool<byte>.Shared.Rent(patchRgbaLen);
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(dstBytes);
        try
        {
            patchRaw.AsSpan(0, patchRawLen).Clear();
            for (int ry = 0; ry < srcRows; ry++)
            {
                int sy = Math.Clamp(srcRect.Y + ry, 0, sourceInfo.Height - 1);
                for (int rx = 0; rx < srcCols; rx++)
                {
                    int sx = Math.Clamp(srcRect.X + rx, 0, sourceInfo.Width - 1);
                    sourcePixels.Slice((sy * srcStride) + (sx * bpp), bpp)
                        .CopyTo(patchRaw.AsSpan(((ry * srcCols) + rx) * bpp, bpp));
                }
            }

            var patchSrcInfo = new PixmapInfo(srcCols, srcRows, sourceInfo.Format, sourceInfo.AlphaType, sourceInfo.ColorSpace);
            var patchRgbaInfo = new PixmapInfo(srcCols, srcRows, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(patchRaw.AsSpan(0, patchRawLen), in patchSrcInfo, patchRgba.AsSpan(0, patchRgbaLen), in patchRgbaInfo, srcCols * bpp, srcCols * 4);

            Span<byte> center16 = stackalloc byte[8];
            var c1Info = new PixmapInfo(1, 1, sourceInfo.Format, sourceInfo.AlphaType, sourceInfo.ColorSpace);
            var c16Info = new PixmapInfo(1, 1, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            int midIdx = (((srcRows / 2) * srcCols) + (srcCols / 2)) * bpp;
            PixelConverter.Convert(patchRaw.AsSpan(midIdx, bpp), in c1Info, center16, in c16Info, bpp, 8);
            ushort r16 = BinaryPrimitives.ReadUInt16LittleEndian(center16[..2]);
            ushort g16 = BinaryPrimitives.ReadUInt16LittleEndian(center16.Slice(2, 2));
            ushort b16 = BinaryPrimitives.ReadUInt16LittleEndian(center16.Slice(4, 2));
            ushort a16 = BinaryPrimitives.ReadUInt16LittleEndian(center16.Slice(6, 2));

            int c8Idx = (((srcRows / 2) * srcCols) + (srcCols / 2)) * 4;
            var centerColor = new Color(patchRgba[c8Idx], patchRgba[c8Idx + 1], patchRgba[c8Idx + 2], patchRgba[c8Idx + 3]);

            RenderMagnifiedRgba(patchRgba.AsSpan(0, patchRgbaLen), srcCols, srcRows, dstBuf.AsSpan(0, dstBytes), dstW, dstH, in options);
            var dstInfo = new PixmapInfo(dstW, dstH, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            target.PresentPixmap(dstBuf.AsSpan(0, dstBytes), in dstInfo, dstW * 4);

            int cx = Math.Clamp(centerPixel.X, 0, sourceInfo.Width - 1);
            int cy = Math.Clamp(centerPixel.Y, 0, sourceInfo.Height - 1);
            sample = new MorionLoupeSample(new PointI(cx, cy), srcRect, zoom, centerColor, r16, g16, b16, a16);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(patchRaw);
            ArrayPool<byte>.Shared.Return(patchRgba);
            ArrayPool<byte>.Shared.Return(dstBuf);
        }
    }

    /// <summary>於單一 <see cref="FrameCanvas"/> 內直接繪製跟隨游標之浮動局部放大鏡疊層（In-Canvas Lens Overlay）。</summary>
    public static bool DrawCanvasOverlay(
        FrameCanvas canvas,
        MorionSurfaceController source,
        PointF cursorLogical,
        float viewportLogicalWidth,
        float viewportLogicalHeight,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample,
        float lensSizeDip = 144f)
    {
        ArgumentNullException.ThrowIfNull(source);
        sample = default;
        if (!float.IsFinite(lensSizeDip) || lensSizeDip <= 0f ||
            !float.IsFinite(viewportLogicalWidth) || !float.IsFinite(viewportLogicalHeight))
            return false;

        int zoom = Math.Clamp(options.ClampedZoom, 4, 24);
        int cells = Math.Max(5, ((int)(lensSizeDip / zoom)) | 1);
        float cellDip = lensSizeDip / cells;
        PointI centerPx = source.MapLogicalToPresentedPixel(cursorLogical);
        var srcRect = new RectI(centerPx.X - (cells / 2), centerPx.Y - (cells / 2), cells, cells);

        int need = checked(cells * cells * 4);
        byte[] patch = ArrayPool<byte>.Shared.Rent(need);
        try
        {
            if (!source.TryCopyRegionRgba(srcRect, patch.AsSpan(0, need), out Color centerColor, options.OutOfBoundsColor))
                return false;

            float lx = cursorLogical.X + 20f;
            float ly = cursorLogical.Y + 20f;
            if (lx + lensSizeDip + 8f > viewportLogicalWidth) lx = MathF.Max(8f, cursorLogical.X - lensSizeDip - 20f);
            if (ly + lensSizeDip + 8f > viewportLogicalHeight) ly = MathF.Max(8f, cursorLogical.Y - lensSizeDip - 20f);

            canvas.FillRect(new RectF(lx - 3f, ly - 3f, lensSizeDip + 6f, lensSizeDip + 6f), options.BorderColor ?? Color.Rgba(72, 224, 255, 235));
            for (int ry = 0; ry < cells; ry++)
            {
                for (int rx = 0; rx < cells; rx++)
                {
                    int idx = ((ry * cells) + rx) * 4;
                    var col = new Color(patch[idx], patch[idx + 1], patch[idx + 2], 255);
                    float pad = (options.ShowPixelGrid && cellDip >= 5f) ? 0.6f : 0f;
                    canvas.FillRect(new RectF(lx + (rx * cellDip), ly + (ry * cellDip), cellDip - pad, cellDip - pad), col);
                }
            }

            if (options.ShowCrosshair)
            {
                int mid = cells / 2;
                float cx = lx + (mid * cellDip), cy = ly + (mid * cellDip);
                Color hi = options.CrosshairColor ?? Color.Rgb(255, 230, 64);
                canvas.FillRect(new RectF(cx - 1f, cy - 1f, cellDip + 2f, 2f), hi);
                canvas.FillRect(new RectF(cx - 1f, cy + cellDip - 1f, cellDip + 2f, 2f), hi);
                canvas.FillRect(new RectF(cx - 1f, cy - 1f, 2f, cellDip + 2f), hi);
                canvas.FillRect(new RectF(cx + cellDip - 1f, cy - 1f, 2f, cellDip + 2f), hi);
            }

            ushort r16 = (ushort)(centerColor.R * 257), g16 = (ushort)(centerColor.G * 257);
            ushort b16 = (ushort)(centerColor.B * 257), a16 = (ushort)(centerColor.A * 257);
            sample = new MorionLoupeSample(centerPx, srcRect, zoom, centerColor, r16, g16, b16, a16);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(patch);
        }
    }

    public static void RenderMagnifiedRgba(
        ReadOnlySpan<byte> srcRgba, int srcCols, int srcRows,
        Span<byte> dstRgba, int dstW, int dstH, in MorionPixelLoupeOptions options)
    {
        int zoom = options.ClampedZoom;
        float totalW = srcCols * zoom, totalH = srcRows * zoom;
        int offX = (int)MathF.Floor((totalW - dstW) * 0.5f);
        int offY = (int)MathF.Floor((totalH - dstH) * 0.5f);
        bool grid = options.ShowPixelGrid && zoom >= 4;
        Color gridCol = options.GridColor ?? Color.Rgba(255, 255, 255, 44);
        Color borderCol = options.BorderColor ?? Color.Rgb(64, 210, 255);

        for (int y = 0; y < dstH; y++)
        {
            int vy = y + offY;
            int sy = Math.Clamp(vy / zoom, 0, srcRows - 1);
            bool isGridY = grid && (vy >= 0) && ((vy % zoom) == 0);
            int dstRow = y * dstW * 4;
            int srcRow = sy * srcCols * 4;

            for (int x = 0; x < dstW; x++)
            {
                int dIdx = dstRow + (x * 4);
                if (x < 2 || x >= dstW - 2 || y < 2 || y >= dstH - 2)
                {
                    WriteColor(dstRgba, dIdx, borderCol);
                    continue;
                }

                int vx = x + offX;
                int sx = Math.Clamp(vx / zoom, 0, srcCols - 1);
                int sIdx = srcRow + (sx * 4);
                byte r = srcRgba[sIdx], g = srcRgba[sIdx + 1], b = srcRgba[sIdx + 2], a = 255;

                if (isGridY || (grid && (vx >= 0) && ((vx % zoom) == 0)))
                {
                    int ga = gridCol.A;
                    r = (byte)(((r * (255 - ga)) + (gridCol.R * ga)) / 255);
                    g = (byte)(((g * (255 - ga)) + (gridCol.G * ga)) / 255);
                    b = (byte)(((b * (255 - ga)) + (gridCol.B * ga)) / 255);
                }

                dstRgba[dIdx] = r; dstRgba[dIdx + 1] = g; dstRgba[dIdx + 2] = b; dstRgba[dIdx + 3] = a;
            }
        }

        if (options.ShowCrosshair)
        {
            Color ch = options.CrosshairColor ?? Color.Rgb(255, 224, 56);
            int cx0 = ((srcCols / 2) * zoom) - offX;
            int cy0 = ((srcRows / 2) * zoom) - offY;
            int cx1 = cx0 + zoom;
            int cy1 = cy0 + zoom;
            DrawBoxOutline(dstRgba, dstW, dstH, cx0, cy0, cx1, cy1, ch);
            DrawBoxOutline(dstRgba, dstW, dstH, cx0 - 1, cy0 - 1, cx1 + 1, cy1 + 1, Color.Rgb(12, 16, 22));
        }
    }

    private static void DrawBoxOutline(Span<byte> buf, int w, int h, int x0, int y0, int x1, int y1, Color c)
    {
        for (int x = Math.Max(2, x0); x <= Math.Min(w - 3, x1); x++)
        {
            if (y0 >= 2 && y0 < h - 2) WriteColor(buf, ((y0 * w) + x) * 4, c);
            if (y1 >= 2 && y1 < h - 2) WriteColor(buf, ((y1 * w) + x) * 4, c);
        }
        for (int y = Math.Max(2, y0); y <= Math.Min(h - 3, y1); y++)
        {
            if (x0 >= 2 && x0 < w - 2) WriteColor(buf, ((y * w) + x0) * 4, c);
            if (x1 >= 2 && x1 < w - 2) WriteColor(buf, ((y * w) + x1) * 4, c);
        }
    }

    private static void WriteColor(Span<byte> buf, int idx, Color c)
    {
        buf[idx] = c.R; buf[idx + 1] = c.G; buf[idx + 2] = c.B; buf[idx + 3] = c.A;
    }
}
