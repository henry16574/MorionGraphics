using System.Buffers;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 跨平台原生視窗互動式矩形 ROI 框選工具（對標 <c>cv::selectROI</c> / <c>cv::selectROIs</c>，純託管零 CV 相依）。
/// 按 Enter / Space 確認，按 Esc / <c>c</c> 取消。
/// </summary>
public static class NativeWindowRoiSelector
{
    private const int KeyEnter = 13;
    private const int KeySpace = 32;
    private const int KeyEscape = 27;
    private const int KeyLowerC = 'c';
    private const int KeyUpperC = 'C';
    private const int PollDelayMs = 15;

    /// <summary>在指定 <see cref="INativeWindowHost"/> 視窗進行單一矩形 ROI 互動框選。</summary>
    public static RectI SelectRoi(
        INativeWindowHost host,
        string windowName,
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        int rowBytes = 0,
        bool showCrosshair = true,
        bool fromCenter = false)
    {
        int stride = ValidateInputs(host, windowName, pixels, in info, rowBytes);
        int scratchLen = checked(info.Height * stride);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(scratchLen);
        var state = new DragState(info.Width, info.Height, fromCenter);

        try
        {
            host.SetMouseCallback(windowName, state.OnMouse);
            RenderOverlay(host, windowName, pixels, scratch.AsSpan(0, scratchLen), in info, stride, state.CurrentRect, committedRois: null, showCrosshair);

            while (true)
            {
                if (host.TryGetWindowProperty(windowName, NativeWindowProperty.Visible, out double visible) && !(visible >= 0.5))
                    return RectI.Empty;

                if (state.ConsumeDirty())
                    RenderOverlay(host, windowName, pixels, scratch.AsSpan(0, scratchLen), in info, stride, state.CurrentRect, committedRois: null, showCrosshair);

                NativeWindowKeyEvent key = host.PollKey(PollDelayMs);
                if (!key.HasKey) continue;
                if (IsCancelKey(in key)) return RectI.Empty;
                if (IsConfirmKey(in key)) return state.CurrentRect;
            }
        }
        finally
        {
            host.SetMouseCallback(windowName, null);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>在指定 <see cref="INativeWindowHost"/> 視窗進行多個矩形 ROI 互動框選。</summary>
    public static RectI[] SelectRois(
        INativeWindowHost host,
        string windowName,
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        int rowBytes = 0,
        bool showCrosshair = true,
        bool fromCenter = false)
    {
        int stride = ValidateInputs(host, windowName, pixels, in info, rowBytes);
        int scratchLen = checked(info.Height * stride);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(scratchLen);
        var state = new DragState(info.Width, info.Height, fromCenter);
        var selected = new List<RectI>(4);

        try
        {
            host.SetMouseCallback(windowName, state.OnMouse);
            RenderOverlay(host, windowName, pixels, scratch.AsSpan(0, scratchLen), in info, stride, state.CurrentRect, selected, showCrosshair);

            while (true)
            {
                if (host.TryGetWindowProperty(windowName, NativeWindowProperty.Visible, out double visible) && !(visible >= 0.5))
                    return selected.ToArray();

                if (state.ConsumeDirty())
                    RenderOverlay(host, windowName, pixels, scratch.AsSpan(0, scratchLen), in info, stride, state.CurrentRect, selected, showCrosshair);

                NativeWindowKeyEvent key = host.PollKey(PollDelayMs);
                if (!key.HasKey) continue;
                if (IsCancelKey(in key)) return selected.ToArray();
                if (IsConfirmKey(in key))
                {
                    RectI roi = state.CurrentRect;
                    if (!roi.IsEmpty) selected.Add(roi);
                    state.ResetSelection();
                    RenderOverlay(host, windowName, pixels, scratch.AsSpan(0, scratchLen), in info, stride, RectI.Empty, selected, showCrosshair);
                }
            }
        }
        finally
        {
            host.SetMouseCallback(windowName, null);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    internal static RectI ComputeRoiRect(
        int anchorX,
        int anchorY,
        int currentX,
        int currentY,
        int imageWidth,
        int imageHeight,
        bool fromCenter)
    {
        int x0, y0, x1, y1;
        if (fromCenter)
        {
            int halfW = Math.Abs(currentX - anchorX);
            int halfH = Math.Abs(currentY - anchorY);
            x0 = anchorX - halfW;
            x1 = anchorX + halfW;
            y0 = anchorY - halfH;
            y1 = anchorY + halfH;
        }
        else
        {
            x0 = Math.Min(anchorX, currentX);
            x1 = Math.Max(anchorX, currentX);
            y0 = Math.Min(anchorY, currentY);
            y1 = Math.Max(anchorY, currentY);
        }

        x0 = Math.Clamp(x0, 0, imageWidth);
        x1 = Math.Clamp(x1, 0, imageWidth);
        y0 = Math.Clamp(y0, 0, imageHeight);
        y1 = Math.Clamp(y1, 0, imageHeight);
        int w = x1 - x0;
        int h = y1 - y0;
        return w <= 0 || h <= 0 ? RectI.Empty : new RectI(x0, y0, w, h);
    }

    private static int ValidateInputs(INativeWindowHost host, string windowName, ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        if (info.Width <= 0 || info.Height <= 0)
            throw new ArgumentException("Image dimensions must be positive.", nameof(info));
        int bpp = info.Format switch
        {
            PixelFormat.Gray8 => 1,
            PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
            PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x => 4,
            _ => throw new NotSupportedException($"Unsupported pixel format for ROI selection: {info.Format}.")
        };
        int minStride = checked(info.Width * bpp);
        int stride = rowBytes <= 0 ? minStride : rowBytes;
        if (stride < minStride)
            throw new ArgumentOutOfRangeException(nameof(rowBytes), rowBytes, $"RowBytes must be at least {minStride}.");
        long required = ((long)(info.Height - 1) * stride) + minStride;
        if (pixels.Length < required)
            throw new ArgumentException($"Pixel buffer length ({pixels.Length}) is smaller than required ({required}).", nameof(pixels));
        return stride;
    }

    private static void RenderOverlay(
        INativeWindowHost host,
        string windowName,
        ReadOnlySpan<byte> source,
        Span<byte> scratch,
        in PixmapInfo info,
        int stride,
        RectI activeRect,
        List<RectI>? committedRois,
        bool showCrosshair)
    {
        int totalCopy = Math.Min(source.Length, scratch.Length);
        source.Slice(0, totalCopy).CopyTo(scratch);
        int bpp = info.BytesPerPixel;
        bool isBgr = info.Format is PixelFormat.Bgr888 or PixelFormat.Bgra8888;

        (byte c0, byte c1, byte c2, byte c3) active = bpp == 1
            ? ((byte)255, (byte)255, (byte)255, (byte)255)
            : (isBgr ? ((byte)255, (byte)160, (byte)0, (byte)255) : ((byte)0, (byte)160, (byte)255, (byte)255));
        (byte c0, byte c1, byte c2, byte c3) committed = bpp == 1
            ? ((byte)200, (byte)200, (byte)200, (byte)255)
            : ((byte)0, (byte)220, (byte)64, (byte)255);

        if (committedRois is not null)
        {
            for (int i = 0; i < committedRois.Count; i++)
                DrawRectBorder(scratch, info.Width, info.Height, bpp, stride, committedRois[i], committed, thickness: 2);
        }

        if (!activeRect.IsEmpty)
        {
            DrawRectBorder(scratch, info.Width, info.Height, bpp, stride, activeRect, active, thickness: 2);
            if (showCrosshair)
            {
                int cx = activeRect.X + (activeRect.Width / 2);
                int cy = activeRect.Y + (activeRect.Height / 2);
                for (int x = Math.Max(0, activeRect.Left); x < Math.Min(info.Width, activeRect.Right); x++)
                    SetPixel(scratch, stride, bpp, x, cy, active);
                for (int y = Math.Max(0, activeRect.Top); y < Math.Min(info.Height, activeRect.Bottom); y++)
                    SetPixel(scratch, stride, bpp, cx, y, active);
            }
        }

        host.Show(windowName, scratch, in info, stride);
    }

    private static void DrawRectBorder(Span<byte> buf, int w, int h, int bpp, int stride, RectI rect, (byte C0, byte C1, byte C2, byte C3) col, int thickness)
    {
        int x0 = Math.Clamp(rect.Left, 0, w - 1);
        int y0 = Math.Clamp(rect.Top, 0, h - 1);
        int x1 = Math.Clamp(rect.Right - 1, 0, w - 1);
        int y1 = Math.Clamp(rect.Bottom - 1, 0, h - 1);

        for (int t = 0; t < thickness; t++)
        {
            int ty = Math.Min(y1, y0 + t);
            int by = Math.Max(y0, y1 - t);
            int lx = Math.Min(x1, x0 + t);
            int rx = Math.Max(x0, x1 - t);
            for (int x = x0; x <= x1; x++)
            {
                SetPixel(buf, stride, bpp, x, ty, col);
                SetPixel(buf, stride, bpp, x, by, col);
            }
            for (int y = y0; y <= y1; y++)
            {
                SetPixel(buf, stride, bpp, lx, y, col);
                SetPixel(buf, stride, bpp, rx, y, col);
            }
        }
    }

    private static void SetPixel(Span<byte> buf, int stride, int bpp, int x, int y, (byte C0, byte C1, byte C2, byte C3) col)
    {
        int idx = (y * stride) + (x * bpp);
        buf[idx] = col.C0;
        if (bpp >= 3)
        {
            buf[idx + 1] = col.C1;
            buf[idx + 2] = col.C2;
        }
        if (bpp == 4) buf[idx + 3] = col.C3;
    }

    private static bool IsConfirmKey(in NativeWindowKeyEvent key) =>
        key.KeyCode is KeyEnter or KeySpace;

    private static bool IsCancelKey(in NativeWindowKeyEvent key) =>
        key.KeyCode is KeyEscape or KeyLowerC or KeyUpperC;

    private sealed class DragState(int imageWidth, int imageHeight, bool fromCenter)
    {
        private readonly Lock _sync = new();
        private int _anchorX;
        private int _anchorY;
        private bool _dragging;
        private RectI _currentRect = RectI.Empty;
        private bool _dirty;

        public RectI CurrentRect
        {
            get { lock (_sync) return _currentRect; }
        }

        public bool ConsumeDirty()
        {
            lock (_sync)
            {
                if (!_dirty) return false;
                _dirty = false;
                return true;
            }
        }

        public void ResetSelection()
        {
            lock (_sync)
            {
                _dragging = false;
                _currentRect = RectI.Empty;
                _dirty = false;
            }
        }

        public void OnMouse(NativeWindowMouseEvent ev)
        {
            int x = Math.Clamp(ev.X, 0, imageWidth);
            int y = Math.Clamp(ev.Y, 0, imageHeight);
            lock (_sync)
            {
                switch (ev.Kind)
                {
                    case NativeMouseEventKind.LeftButtonDown:
                        _anchorX = x;
                        _anchorY = y;
                        _dragging = true;
                        _currentRect = RectI.Empty;
                        _dirty = true;
                        break;
                    case NativeMouseEventKind.MouseMove:
                        if (!_dragging) return;
                        _currentRect = ComputeRoiRect(_anchorX, _anchorY, x, y, imageWidth, imageHeight, fromCenter);
                        _dirty = true;
                        break;
                    case NativeMouseEventKind.LeftButtonUp:
                        if (!_dragging) return;
                        _dragging = false;
                        _currentRect = ComputeRoiRect(_anchorX, _anchorY, x, y, imageWidth, imageHeight, fromCenter);
                        _dirty = true;
                        break;
                }
            }
        }
    }
}
