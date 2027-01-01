using System.Runtime.InteropServices;

namespace Morion.Graphics.Views;

/// <summary>
/// 純託管、零 UI 相依、穩態零配置之互動影像檢視器視口狀態控制器：
/// 集中管理游標錨點縮放（Zoom-at-Cursor）、平移（Pan）、Fit/Reset、座標雙向換算、ROI 框選狀態機與 32-bit 最近鄰視口渲染。
/// </summary>
public sealed class MorionImageViewportController
{
    private const uint DefaultBackgroundRgba = 0xFF1C1818u; // ABGR for RGBA (24, 24, 28, 255)
    private const uint DefaultBackgroundBgra = 0xFF18181Cu; // BGRA for RGBA (24, 24, 28, 255)
    private const uint DefaultRoiOuterRgba = 0xFF0A0A0Au;
    private const uint DefaultRoiInnerRgba = 0xFFFFD200u;   // ABGR for RGBA (0, 210, 255, 255)
    private const uint DefaultRoiInnerBgra = 0xFF00D2FFu;   // BGRA for RGBA (0, 210, 255, 255)

    private int[] _srcXMap = [];
    private float _minZoom = 0.1f;
    private float _maxZoom = 64f;
    private float _zoomFactor = 1f;
    private float _panX;
    private float _panY;
    private int _imageWidth;
    private int _imageHeight;
    private bool _enableRoiSelection = true;
    private bool _isSelectingRoi;
    private float _roiStartX;
    private float _roiStartY;
    private float _roiCurrentX;
    private float _roiCurrentY;

    /// <summary>目前來源影像寬度（像素）。</summary>
    public int ImageWidth => _imageWidth;

    /// <summary>目前來源影像高度（像素）。</summary>
    public int ImageHeight => _imageHeight;

    /// <summary>允許之最小縮放倍率（相對 Fit-to-View 比例）。</summary>
    public float MinZoom
    {
        get => _minZoom;
        set
        {
            if (!float.IsFinite(value) || !(value > 0f)) return;
            _minZoom = MathF.Min(value, _maxZoom);
            _zoomFactor = Math.Clamp(_zoomFactor, _minZoom, _maxZoom);
        }
    }

    /// <summary>允許之最大縮放倍率（相對 Fit-to-View 比例）。</summary>
    public float MaxZoom
    {
        get => _maxZoom;
        set
        {
            if (!float.IsFinite(value) || !(value > 0f)) return;
            _maxZoom = MathF.Max(value, _minZoom);
            _zoomFactor = Math.Clamp(_zoomFactor, _minZoom, _maxZoom);
        }
    }

    /// <summary>目前相對符合視口比例（Fit-to-View）之縮放倍率。</summary>
    public float ZoomFactor
    {
        get => _zoomFactor;
        set
        {
            if (!float.IsFinite(value) || !(value > 0f)) return;
            _zoomFactor = Math.Clamp(value, _minZoom, _maxZoom);
        }
    }

    /// <summary>目前水平平移偏移（視口像素）。</summary>
    public float PanX
    {
        get => _panX;
        set
        {
            if (!float.IsFinite(value)) return;
            _panX = value;
        }
    }

    /// <summary>目前垂直平移偏移（視口像素）。</summary>
    public float PanY
    {
        get => _panY;
        set
        {
            if (!float.IsFinite(value)) return;
            _panY = value;
        }
    }

    /// <summary>是否啟用 ROI 拖曳框選模式。</summary>
    public bool EnableRoiSelection
    {
        get => _enableRoiSelection;
        set
        {
            _enableRoiSelection = value;
            if (!value) _isSelectingRoi = false;
        }
    }

    /// <summary>是否正在進行 ROI 框選拖曳。</summary>
    public bool IsSelectingRoi => _isSelectingRoi;

    /// <summary>設定來源影像尺寸（非正值將清除影像尺寸）。</summary>
    public void SetImageSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            ClearImage();
            return;
        }
        _imageWidth = width;
        _imageHeight = height;
    }

    /// <summary>清除影像尺寸與進行中之 ROI 框選狀態。</summary>
    public void ClearImage()
    {
        _imageWidth = 0;
        _imageHeight = 0;
        _isSelectingRoi = false;
    }

    /// <summary>重設縮放倍率為 <c>1.0</c> 並清除平移偏移與進行中框選。</summary>
    public void ResetView()
    {
        _zoomFactor = 1f;
        _panX = 0f;
        _panY = 0f;
        _isSelectingRoi = false;
    }

    /// <summary>將縮放與平移重設為完整符合視口比例（Fit-to-View）。</summary>
    public void ZoomToFit() => ResetView();

    /// <summary>計算目前視口之 Fit 比例、有效縮放比例與影像左上角視口原點。</summary>
    public bool TryComputeTransform(
        int viewWidth,
        int viewHeight,
        out float fitScale,
        out float effectiveScale,
        out float originX,
        out float originY)
    {
        fitScale = 0f;
        effectiveScale = 0f;
        originX = 0f;
        originY = 0f;

        if (_imageWidth <= 0 || _imageHeight <= 0 || viewWidth <= 0 || viewHeight <= 0)
            return false;

        fitScale = MathF.Min((float)viewWidth / _imageWidth, (float)viewHeight / _imageHeight);
        effectiveScale = fitScale * _zoomFactor;
        if (!float.IsFinite(effectiveScale) || !(effectiveScale > 0f))
            return false;

        originX = ((viewWidth - (_imageWidth * effectiveScale)) * 0.5f) + _panX;
        originY = ((viewHeight - (_imageHeight * effectiveScale)) * 0.5f) + _panY;
        return float.IsFinite(originX) && float.IsFinite(originY);
    }

    /// <summary>將來源影像像素座標轉換為視口座標。</summary>
    public PointF ImageToViewport(PointF imagePoint, int viewWidth, int viewHeight)
    {
        if (!TryComputeTransform(viewWidth, viewHeight, out _, out float scale, out float originX, out float originY))
            return default;
        return new PointF(originX + (imagePoint.X * scale), originY + (imagePoint.Y * scale));
    }

    /// <summary>將視口座標轉換為來源影像像素座標。</summary>
    public PointF ViewportToImage(PointF viewportPoint, int viewWidth, int viewHeight)
    {
        if (!TryComputeTransform(viewWidth, viewHeight, out _, out float scale, out float originX, out float originY))
            return default;
        return new PointF((viewportPoint.X - originX) / scale, (viewportPoint.Y - originY) / scale);
    }

    /// <summary>以指定視口錨點套用相對縮放乘數，並保持錨點下之影像像素不動。</summary>
    public bool ApplyZoomAt(float zoomMultiplier, float anchorX, float anchorY, int viewWidth, int viewHeight)
    {
        if (!float.IsFinite(zoomMultiplier) || !(zoomMultiplier > 0f) ||
            !float.IsFinite(anchorX) || !float.IsFinite(anchorY))
        {
            return false;
        }

        if (!TryComputeTransform(viewWidth, viewHeight, out float fitScale, out float oldScale, out float oldOriginX, out float oldOriginY))
            return false;

        float anchorIx = (anchorX - oldOriginX) / oldScale;
        float anchorIy = (anchorY - oldOriginY) / oldScale;

        float newZoom = Math.Clamp(_zoomFactor * zoomMultiplier, _minZoom, _maxZoom);
        if (MathF.Abs(newZoom - _zoomFactor) <= 1e-5f)
            return false;

        _zoomFactor = newZoom;
        float newScale = fitScale * _zoomFactor;
        float newOriginX = anchorX - (anchorIx * newScale);
        float newOriginY = anchorY - (anchorIy * newScale);
        _panX = newOriginX - ((viewWidth - (_imageWidth * newScale)) * 0.5f);
        _panY = newOriginY - ((viewHeight - (_imageHeight * newScale)) * 0.5f);
        return true;
    }

    /// <summary>以滾輪增量（正值放大 1.25×、負值縮小 0.8×）套用錨點縮放。</summary>
    public bool ApplyWheelZoomAt(float wheelDelta, float anchorX, float anchorY, int viewWidth, int viewHeight)
    {
        if (!float.IsFinite(wheelDelta) || wheelDelta == 0f) return false;
        float factor = wheelDelta > 0f ? 1.25f : 0.8f;
        return ApplyZoomAt(factor, anchorX, anchorY, viewWidth, viewHeight);
    }

    /// <summary>套用平移位移增量（視口像素）。</summary>
    public bool ApplyPanDelta(float deltaX, float deltaY)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY)) return false;
        _panX += deltaX;
        _panY += deltaY;
        return true;
    }

    /// <summary>開始於指定視口座標進行 ROI 拖曳框選。</summary>
    public bool BeginRoiDrag(float x, float y)
    {
        if (!_enableRoiSelection || _imageWidth <= 0 || _imageHeight <= 0 ||
            !float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }
        _isSelectingRoi = true;
        _roiStartX = x;
        _roiStartY = y;
        _roiCurrentX = x;
        _roiCurrentY = y;
        return true;
    }

    /// <summary>更新進行中之 ROI 拖曳框選終點座標。</summary>
    public bool UpdateRoiDrag(float x, float y)
    {
        if (!_isSelectingRoi || !float.IsFinite(x) || !float.IsFinite(y)) return false;
        _roiCurrentX = x;
        _roiCurrentY = y;
        return true;
    }

    /// <summary>結束 ROI 拖曳框選；若選區有效（視口位移 &gt;= 2 px 且影像尺寸 &gt;= 1 px）回傳 <c>true</c> 與來源影像空間 ROI。</summary>
    public bool EndRoiDrag(float x, float y, int viewWidth, int viewHeight, out RectF selectedRoi)
    {
        selectedRoi = default;
        if (!_isSelectingRoi) return false;

        if (float.IsFinite(x) && float.IsFinite(y))
        {
            _roiCurrentX = x;
            _roiCurrentY = y;
        }
        _isSelectingRoi = false;

        float dx = MathF.Abs(_roiCurrentX - _roiStartX);
        float dy = MathF.Abs(_roiCurrentY - _roiStartY);
        if (dx < 2f || dy < 2f) return false;
        if (!TryComputeTransform(viewWidth, viewHeight, out _, out float scale, out float originX, out float originY))
            return false;

        float x0 = Math.Clamp((MathF.Min(_roiStartX, _roiCurrentX) - originX) / scale, 0f, _imageWidth);
        float y0 = Math.Clamp((MathF.Min(_roiStartY, _roiCurrentY) - originY) / scale, 0f, _imageHeight);
        float x1 = Math.Clamp((MathF.Max(_roiStartX, _roiCurrentX) - originX) / scale, 0f, _imageWidth);
        float y1 = Math.Clamp((MathF.Max(_roiStartY, _roiCurrentY) - originY) / scale, 0f, _imageHeight);
        RectF roi = RectF.FromLtrb(x0, y0, x1, y1);
        if (roi.IsEmpty || roi.Width < 1f || roi.Height < 1f) return false;

        selectedRoi = roi;
        return true;
    }

    /// <summary>
    /// 將 32-bit 來源影像像素（RGBA8888 或 BGRA8888）以零配置最近鄰縮放與 ROI 外框渲染至目標視口緩衝區。
    /// </summary>
    public void RenderViewportInto(
        ReadOnlySpan<byte> srcPixels32,
        Span<byte> dstViewport32,
        int viewWidth,
        int viewHeight,
        bool isBgra = false)
    {
        if (_imageWidth <= 0 || _imageHeight <= 0 || viewWidth <= 0 || viewHeight <= 0)
            return;

        int srcNeed = checked(_imageWidth * _imageHeight * 4);
        int dstNeed = checked(viewWidth * viewHeight * 4);
        if (srcPixels32.Length < srcNeed)
            throw new ArgumentException($"Source buffer ({srcPixels32.Length}) is smaller than required ({srcNeed}).", nameof(srcPixels32));
        if (dstViewport32.Length < dstNeed)
            throw new ArgumentException($"Destination viewport buffer ({dstViewport32.Length}) is smaller than required ({dstNeed}).", nameof(dstViewport32));

        if (_srcXMap.Length < viewWidth)
            _srcXMap = new int[viewWidth];

        uint bg = isBgra ? DefaultBackgroundBgra : DefaultBackgroundRgba;
        uint outer = DefaultRoiOuterRgba;
        uint inner = isBgra ? DefaultRoiInnerBgra : DefaultRoiInnerRgba;

        ReadOnlySpan<uint> srcU32 = MemoryMarshal.Cast<byte, uint>(srcPixels32.Slice(0, srcNeed));
        Span<uint> dstU32 = MemoryMarshal.Cast<byte, uint>(dstViewport32.Slice(0, dstNeed));
        dstU32.Fill(bg);

        if (TryComputeTransform(viewWidth, viewHeight, out _, out float scale, out float originX, out float originY))
        {
            float invScale = 1f / scale;
            int dx0 = Math.Clamp((int)MathF.Floor(originX), 0, viewWidth);
            int dy0 = Math.Clamp((int)MathF.Floor(originY), 0, viewHeight);
            int dx1 = Math.Clamp((int)MathF.Ceiling(originX + (_imageWidth * scale)), 0, viewWidth);
            int dy1 = Math.Clamp((int)MathF.Ceiling(originY + (_imageHeight * scale)), 0, viewHeight);

            if (dx1 > dx0 && dy1 > dy0)
            {
                int maxSx = _imageWidth - 1;
                int maxSy = _imageHeight - 1;
                Span<int> map = _srcXMap.AsSpan(0, viewWidth);
                for (int x = dx0; x < dx1; x++)
                {
                    int sx = (int)MathF.Floor((x - originX) * invScale);
                    map[x] = Math.Clamp(sx, 0, maxSx);
                }

                for (int y = dy0; y < dy1; y++)
                {
                    int sy = Math.Clamp((int)MathF.Floor((y - originY) * invScale), 0, maxSy);
                    ReadOnlySpan<uint> sRow = srcU32.Slice(sy * _imageWidth, _imageWidth);
                    Span<uint> dRow = dstU32.Slice(y * viewWidth, viewWidth);
                    for (int x = dx0; x < dx1; x++)
                    {
                        dRow[x] = sRow[map[x]];
                    }
                }
            }
        }

        if (_isSelectingRoi)
        {
            int rx0 = Math.Clamp((int)MathF.Floor(MathF.Min(_roiStartX, _roiCurrentX)), 0, viewWidth - 1);
            int ry0 = Math.Clamp((int)MathF.Floor(MathF.Min(_roiStartY, _roiCurrentY)), 0, viewHeight - 1);
            int rx1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(_roiStartX, _roiCurrentX)), 0, viewWidth - 1);
            int ry1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(_roiStartY, _roiCurrentY)), 0, viewHeight - 1);
            DrawRectOutline(dstU32, viewWidth, viewHeight, rx0 - 1, ry0 - 1, rx1 + 1, ry1 + 1, outer);
            DrawRectOutline(dstU32, viewWidth, viewHeight, rx0, ry0, rx1, ry1, inner);
        }
    }

    private static void DrawRectOutline(Span<uint> buf, int w, int h, int x0, int y0, int x1, int y1, uint color)
    {
        if (x1 < 0 || y1 < 0 || x0 >= w || y0 >= h) return;
        int lx = Math.Max(0, x0);
        int rx = Math.Min(w - 1, x1);
        int ty = Math.Max(0, y0);
        int by = Math.Min(h - 1, y1);

        if (y0 >= 0 && y0 < h)
            buf.Slice((y0 * w) + lx, rx - lx + 1).Fill(color);
        if (y1 >= 0 && y1 < h)
            buf.Slice((y1 * w) + lx, rx - lx + 1).Fill(color);
        for (int y = ty; y <= by; y++)
        {
            int row = y * w;
            if (x0 >= 0 && x0 < w) buf[row + x0] = color;
            if (x1 >= 0 && x1 < w) buf[row + x1] = color;
        }
    }
}
