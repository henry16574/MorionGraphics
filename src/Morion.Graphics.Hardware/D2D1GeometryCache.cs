using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Direct2D 1.2 向量路徑快取與共用實色筆刷管理：以 <see cref="VectorPath"/> 內容版本鍵值進行 LRU 快取，
/// 透過 <c>ID2D1DeviceContext1::CreateFilledGeometryRealization / CreateStrokedGeometryRealization</c>
/// 將複雜貝茲路徑預先三角化快取於 GPU，並在繪製時以 <c>SetColor</c> 重用單一筆刷（穩態 0 B GC 與零重複三角化）。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class D2D1GeometryCache : IDisposable
{
    private const int MaxEntries = 256;
    private const float GeometryFlatteningTolerance = 0.25f;

    private readonly record struct CacheKey(long ContentId, int ContentVersion, PathFillType FillType, bool IsStroke, int StrokeWidthBits);

    private struct CachedEntry
    {
        public nint PathGeometry;
        public nint Realization;
        public long Stamp;
    }

    private readonly nint _d2dFactory;
    private readonly nint _d2dContext;
    private nint _d2dContext1;
    private nint _reusableSolidBrush;

    private readonly Dictionary<CacheKey, CachedEntry> _cache = new(64);
    private readonly List<PointF> _flatPts = new(128);
    private readonly List<(int Start, int Count, bool IsClosed)> _flatContours = new(8);
    private long _stamp;
    private bool _disposed;

    internal D2D1GeometryCache(nint d2dFactory, nint d2dContext)
    {
        _d2dFactory = d2dFactory;
        _d2dContext = d2dContext;
        if (d2dContext != 0)
        {
            _ = ComNative.ComQueryInterface(d2dContext, D3D11BatchInterop.IID_ID2D1DeviceContext1, out _d2dContext1);
        }
    }

    /// <summary>取得並更新共用之實色筆刷（避免每筆繪圖指令建立／釋放 COM 筆刷）。</summary>
    internal nint GetSolidBrush(Color color, float alpha)
    {
        var d2dColor = new D2D1D3D11Interop.D2D1_COLOR_F(
            color.R * (1f / 255f),
            color.G * (1f / 255f),
            color.B * (1f / 255f),
            (color.A * (1f / 255f)) * alpha);

        if (_reusableSolidBrush == 0)
        {
            if (D2D1D3D11Interop.CreateSolidColorBrush(_d2dContext, in d2dColor, out _reusableSolidBrush) < 0)
                return 0;
            return _reusableSolidBrush;
        }

        D3D11BatchInterop.SolidBrushSetColor(_reusableSolidBrush, in d2dColor);
        return _reusableSolidBrush;
    }

    /// <summary>使用快取之 <c>ID2D1GeometryRealization</c>（或回退至 <c>ID2D1PathGeometry</c>）於 GPU 上繪製向量路徑。</summary>
    internal void DrawPath(VectorPath vp, Color color, float alpha, bool isStroke, float strokeWidth, bool cacheGeometry = true)
    {
        if (vp.IsEmpty || alpha <= 0.0001f || color.A == 0) return;

        float effStroke = isStroke ? MathF.Max(0.5f, strokeWidth) : 0f;
        nint brush = GetSolidBrush(color, alpha);
        if (brush == 0) return;

        if (!cacheGeometry)
        {
            nint transientGeo = BuildPathGeometry(vp, isStroke);
            if (transientGeo == 0) return;
            try
            {
                if (isStroke) D2D1D3D11Interop.DrawGeometry(_d2dContext, transientGeo, brush, effStroke);
                else D2D1D3D11Interop.FillGeometry(_d2dContext, transientGeo, brush);
            }
            finally
            {
                ComNative.ComRelease(transientGeo);
            }
            return;
        }

        var key = new CacheKey(vp.ContentId, vp.ContentVersion, vp.FillType, isStroke, BitConverter.SingleToInt32Bits(effStroke));

        ref CachedEntry existing = ref CollectionsMarshal.GetValueRefOrNullRef(_cache, key);
        nint geo;
        nint realization;
        if (!Unsafe.IsNullRef(ref existing))
        {
            existing.Stamp = ++_stamp;
            geo = existing.PathGeometry;
            realization = existing.Realization;
        }
        else
        {
            if (_cache.Count >= MaxEntries)
            {
                EvictOldest();
            }

            geo = BuildPathGeometry(vp, isStroke);
            if (geo == 0) return;

            realization = 0;
            if (_d2dContext1 != 0)
            {
                int hr = isStroke
                    ? D3D11BatchInterop.Dc1CreateStrokedGeometryRealization(_d2dContext1, geo, GeometryFlatteningTolerance, effStroke, 0, out realization)
                    : D3D11BatchInterop.Dc1CreateFilledGeometryRealization(_d2dContext1, geo, GeometryFlatteningTolerance, out realization);
                if (hr < 0) realization = 0;
            }

            _cache[key] = new CachedEntry
            {
                PathGeometry = geo,
                Realization = realization,
                Stamp = ++_stamp
            };
        }

        if (realization != 0 && _d2dContext1 != 0)
        {
            D3D11BatchInterop.Dc1DrawGeometryRealization(_d2dContext1, realization, brush);
        }
        else if (isStroke)
        {
            D2D1D3D11Interop.DrawGeometry(_d2dContext, geo, brush, effStroke);
        }
        else
        {
            D2D1D3D11Interop.FillGeometry(_d2dContext, geo, brush);
        }
    }

    /// <summary>取得快取之填滿用 <c>ID2D1PathGeometry</c>（供 SkSL 路徑遮罩等幾何圖層使用，呼叫端不可釋放）。</summary>
    internal nint GetOrBuildFillPathGeometry(VectorPath vp)
    {
        if (vp.IsEmpty) return 0;
        var key = new CacheKey(vp.ContentId, vp.ContentVersion, vp.FillType, IsStroke: false, StrokeWidthBits: 0);
        ref CachedEntry existing = ref CollectionsMarshal.GetValueRefOrNullRef(_cache, key);
        if (!Unsafe.IsNullRef(ref existing))
        {
            existing.Stamp = ++_stamp;
            return existing.PathGeometry;
        }

        if (_cache.Count >= MaxEntries)
        {
            EvictOldest();
        }

        nint geo = BuildPathGeometry(vp, isStroke: false);
        if (geo == 0) return 0;

        nint realization = 0;
        if (_d2dContext1 != 0)
        {
            if (D3D11BatchInterop.Dc1CreateFilledGeometryRealization(_d2dContext1, geo, GeometryFlatteningTolerance, out realization) < 0)
                realization = 0;
        }

        _cache[key] = new CachedEntry
        {
            PathGeometry = geo,
            Realization = realization,
            Stamp = ++_stamp
        };
        return geo;
    }

    private nint BuildPathGeometry(VectorPath vp, bool isStroke)
    {
        if (D2D1D3D11Interop.FactoryCreatePathGeometry(_d2dFactory, out nint geo) < 0 || geo == 0) return 0;
        nint sink = 0;
        try
        {
            if (D2D1D3D11Interop.PathGeometryOpen(geo, out sink) < 0 || sink == 0)
            {
                ComNative.ComRelease(geo);
                return 0;
            }

            D2D1D3D11Interop.SinkSetFillMode(sink, vp.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? 0u : 1u);
            vp.FlattenInto(GeometryFlatteningTolerance, _flatPts, _flatContours);
            uint figBegin = isStroke ? 1u : 0u;
            for (int c = 0; c < _flatContours.Count; c++)
            {
                (int start, int count, bool isClosed) = _flatContours[c];
                if (count == 0) continue;
                PointF p0 = _flatPts[start];
                D2D1D3D11Interop.SinkBeginFigure(sink, new D2D1D3D11Interop.D2D1_POINT_2F(p0.X, p0.Y), figBegin);
                for (int i = 1; i < count; i++)
                {
                    PointF pi = _flatPts[start + i];
                    D2D1D3D11Interop.SinkAddLine(sink, new D2D1D3D11Interop.D2D1_POINT_2F(pi.X, pi.Y));
                }
                D2D1D3D11Interop.SinkEndFigure(sink, isClosed ? 1u : 0u);
            }
            if (D2D1D3D11Interop.SinkClose(sink) < 0)
            {
                ComNative.ComRelease(geo);
                return 0;
            }
            return geo;
        }
        finally
        {
            ComNative.ComRelease(sink);
        }
    }

    private void EvictOldest()
    {
        CacheKey victim = default;
        bool found = false;
        long oldest = long.MaxValue;
        foreach (KeyValuePair<CacheKey, CachedEntry> kv in _cache)
        {
            if (kv.Value.Stamp < oldest)
            {
                oldest = kv.Value.Stamp;
                victim = kv.Key;
                found = true;
            }
        }
        if (found && _cache.Remove(victim, out CachedEntry entry))
        {
            ComNative.ComRelease(entry.Realization);
            ComNative.ComRelease(entry.PathGeometry);
        }
    }

    ~D2D1GeometryCache() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (disposing)
            {
                foreach (CachedEntry entry in _cache.Values)
                {
                    ComNative.ComRelease(entry.Realization);
                    ComNative.ComRelease(entry.PathGeometry);
                }
                _cache.Clear();
            }
            ComNative.ComRelease(Interlocked.Exchange(ref _reusableSolidBrush, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _d2dContext1, 0));
        }
        catch when (!disposing) { }
    }
}
