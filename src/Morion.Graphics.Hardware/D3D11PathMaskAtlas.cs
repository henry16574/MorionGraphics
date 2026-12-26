using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using static Morion.Graphics.Hardware.Interop.D3D11BatchInterop;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Direct3D 11 向量路徑 8-bit 覆蓋率圖集快取（<c>2048×2048 DXGI_FORMAT_R8_UNORM</c>）：
/// 依路徑內容版本（<c>ContentId</c>/<c>ContentVersion</c>）、填充／描邊參數、線性矩陣與 1/16 像素次像素偏移快取解析式抗鋸齒覆蓋率圖塊，
/// 使同幀多組向量路徑於單一 <c>DrawInstanced</c> 批次中直接完成 GPU 著色，免除 Direct2D 狀態切換負擔（穩態 0 B GC）。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class D3D11PathMaskAtlas : IDisposable
{
    private const int AtlasSize = 2048;
    private const float InvAtlasSize = 1f / AtlasSize;
    private const int MaxTileSize = 768;

    private readonly struct PathMaskKey : IEquatable<PathMaskKey>
    {
        public readonly long ContentId;
        public readonly int ContentVersion;
        public readonly int StrokeWidthBits;
        public readonly int StrokeMiterBits;
        public readonly int M11Bits;
        public readonly int M12Bits;
        public readonly int M21Bits;
        public readonly int M22Bits;
        public readonly byte Flags;
        public readonly byte StrokeCapJoin;
        public readonly byte SubQx;
        public readonly byte SubQy;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public PathMaskKey(VectorPath vp, Paint paint, in Transform2D xf, byte subQx, byte subQy)
        {
            ContentId = vp.ContentId;
            ContentVersion = vp.ContentVersion;
            Flags = (byte)((byte)vp.FillType | (paint.IsStroke ? 0x10 : 0) | (paint.Antialias ? 0x20 : 0));
            if (paint.IsStroke)
            {
                StrokeCapJoin = (byte)(((int)paint.StrokeCap & 0xF) | (((int)paint.StrokeJoin & 0xF) << 4));
                StrokeWidthBits = FloatBits(paint.StrokeWidth);
                StrokeMiterBits = FloatBits(paint.MiterLimit);
            }
            else
            {
                StrokeCapJoin = 0;
                StrokeWidthBits = 0;
                StrokeMiterBits = 0;
            }
            M11Bits = FloatBits(xf.M11);
            M12Bits = FloatBits(xf.M12);
            M21Bits = FloatBits(xf.M21);
            M22Bits = FloatBits(xf.M22);
            SubQx = subQx;
            SubQy = subQy;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FloatBits(float f) => f == 0f ? 0 : BitConverter.SingleToInt32Bits(f);

        public bool Equals(PathMaskKey other) =>
            ContentId == other.ContentId &&
            ContentVersion == other.ContentVersion &&
            Flags == other.Flags &&
            StrokeCapJoin == other.StrokeCapJoin &&
            StrokeWidthBits == other.StrokeWidthBits &&
            StrokeMiterBits == other.StrokeMiterBits &&
            M11Bits == other.M11Bits &&
            M12Bits == other.M12Bits &&
            M21Bits == other.M21Bits &&
            M22Bits == other.M22Bits &&
            SubQx == other.SubQx &&
            SubQy == other.SubQy;

        public override bool Equals(object? obj) => obj is PathMaskKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(ContentId);
            hc.Add(ContentVersion);
            hc.Add(Flags);
            hc.Add(StrokeCapJoin);
            hc.Add(StrokeWidthBits);
            hc.Add(StrokeMiterBits);
            hc.Add(M11Bits);
            hc.Add(M12Bits);
            hc.Add(M21Bits);
            hc.Add(M22Bits);
            hc.Add((SubQx << 8) | SubQy);
            return hc.ToHashCode();
        }
    }

    private readonly struct AtlasEntry(int originX, int originY, ushort width, ushort height, ushort atlasX, ushort atlasY, bool isEmpty)
    {
        public readonly int OriginX = originX;
        public readonly int OriginY = originY;
        public readonly ushort Width = width;
        public readonly ushort Height = height;
        public readonly ushort AtlasX = atlasX;
        public readonly ushort AtlasY = atlasY;
        public readonly bool IsEmpty = isEmpty;
    }

    private readonly nint _d3dDevice;
    private readonly nint _d3dContext;
    private readonly Dictionary<PathMaskKey, AtlasEntry> _entries = new(128);
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    private nint _atlasTex;
    private nint _atlasSrv;
    private bool _initFailed;
    private int _shelfX;
    private int _shelfY;
    private int _shelfHeight;
    private byte[] _uploadScratch = [];
    private bool _disposed;

    internal D3D11PathMaskAtlas(nint d3dDevice, nint d3dContext)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsEligibleSolidPath(VectorPath vp, Paint paint) =>
        paint.Shader is null &&
        paint.MaskFilter is null &&
        paint.ImageFilter is null &&
        paint.ColorFilter is null &&
        paint.PathEffect is null &&
        paint.BlendMode == BlendMode.SrcOver &&
        paint.Blender is null &&
        paint.ColorF is null &&
        (paint.ColorSpace is null || paint.ColorSpace.Kind == ColorSpaceKind.Srgb) &&
        vp.FillType is PathFillType.Winding or PathFillType.EvenOdd;

    /// <summary>
    /// 嘗試將純色 <c>SrcOver</c> 向量路徑排入 D3D11 實例化批次佇列（命中圖集時直接排入，未命中時光柵化並上傳）。
    /// 不支援之畫筆或超大圖塊回傳 <c>false</c>，交由呼叫端無縫回退至 Direct2D 幾何快取。
    /// </summary>
    internal bool TryEnqueuePath(
        D3D11Batch2DPipeline batch,
        VectorPath vp,
        Paint paint,
        in Transform2D curXf,
        float opacity,
        RectF clipRect,
        bool hasClipRect,
        in AnalyticClipRoundRect? clipRR)
    {
        if (_disposed || _initFailed) return false;
        if (!IsEligibleSolidPath(vp, paint))
            return false;
        if (vp.IsEmpty || paint.Color.A == 0 || opacity <= 0.0001f)
            return true;

        int baseTx = (int)MathF.Floor(curXf.Tx);
        int baseTy = (int)MathF.Floor(curXf.Ty);
        int subQx = (int)MathF.Round((curXf.Tx - baseTx) * 16f);
        if (subQx >= 16) { baseTx++; subQx = 0; }
        int subQy = (int)MathF.Round((curXf.Ty - baseTy) * 16f);
        if (subQy >= 16) { baseTy++; subQy = 0; }

        var key = new PathMaskKey(vp, paint, in curXf, (byte)subQx, (byte)subQy);
        if (!_entries.TryGetValue(key, out AtlasEntry entry))
        {
            if (!EnsureAtlasCreated()) return false;

            Transform2D linearSubCtm = new(curXf.M11, curXf.M12, curXf.M21, curXf.M22, subQx * (1f / 16f), subQy * (1f / 16f));
            if (!VectorPathRasterizer.TryRasterizeAnalyticCoverageTile(
                    vp, paint, in linearSubCtm, MaxTileSize,
                    out int originX, out int originY, out int tileW, out int tileH,
                    ref _uploadScratch))
            {
                return false;
            }

            if (tileW <= 0 || tileH <= 0)
            {
                entry = new AtlasEntry(0, 0, 0, 0, 0, 0, isEmpty: true);
                _entries[key] = entry;
                return true;
            }

            int paddedW = tileW + 2;
            int paddedH = tileH + 2;
            if (!TryAllocateShelfRect(batch, paddedW, paddedH, out int ax, out int ay))
            {
                return false;
            }

            var box = new D3D11_BOX
            {
                Left = (uint)ax,
                Top = (uint)ay,
                Front = 0,
                Right = (uint)(ax + paddedW),
                Bottom = (uint)(ay + paddedH),
                Back = 1
            };
            fixed (byte* pUpload = _uploadScratch)
            {
                UpdateSubresource(_d3dContext, _atlasTex, 0, &box, (nint)pUpload, (uint)paddedW, (uint)(paddedW * paddedH));
            }

            entry = new AtlasEntry(originX, originY, (ushort)tileW, (ushort)tileH, (ushort)ax, (ushort)ay, isEmpty: false);
            _entries[key] = entry;
        }

        if (entry.IsEmpty) return true;

        batch.EnqueueAlphaMaskQuad(
            baseTx + entry.OriginX,
            baseTy + entry.OriginY,
            entry.Width,
            entry.Height,
            entry.AtlasX,
            entry.AtlasY,
            InvAtlasSize,
            _atlasSrv,
            paint.Color,
            opacity,
            clipRect,
            hasClipRect,
            in clipRR);
        return true;
    }

    private bool TryAllocateShelfRect(D3D11Batch2DPipeline batch, int paddedW, int paddedH, out int ax, out int ay)
    {
        if (paddedW > AtlasSize || paddedH > AtlasSize)
        {
            ax = 0;
            ay = 0;
            return false;
        }

        if (_shelfX + paddedW > AtlasSize)
        {
            _shelfX = 0;
            _shelfY += _shelfHeight;
            _shelfHeight = 0;
        }

        if (_shelfY + paddedH > AtlasSize)
        {
            // 先提交已排入且可能參考舊圖塊的批次，再重置圖集空間
            batch.Flush();
            _entries.Clear();
            _shelfX = 0;
            _shelfY = 0;
            _shelfHeight = 0;
        }

        ax = _shelfX;
        ay = _shelfY;
        _shelfX += paddedW;
        if (paddedH > _shelfHeight) _shelfHeight = paddedH;
        return true;
    }

    private bool EnsureAtlasCreated()
    {
        if (_atlasTex != 0 && _atlasSrv != 0) return true;
        if (_initFailed || _d3dDevice == 0) return false;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = AtlasSize,
            Height = AtlasSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8_UNORM,
            SampleCount = 1,
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE
        };
        if (CreateTexture2D(_d3dDevice, in desc, null, out _atlasTex) < 0 || _atlasTex == 0)
        {
            _initFailed = true;
            return false;
        }

        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_R8_UNORM,
            ViewDimension = D3D_SRV_DIMENSION_TEXTURE2D,
            Param0 = 0,
            Param1 = 1
        };
        if (CreateShaderResourceView(_d3dDevice, _atlasTex, &srvDesc, out _atlasSrv) < 0 || _atlasSrv == 0)
        {
            ComNative.ComRelease(_atlasTex);
            _atlasTex = 0;
            _initFailed = true;
            return false;
        }

        _memoryPressure.Update((long)AtlasSize * AtlasSize);
        return true;
    }

    ~D3D11PathMaskAtlas() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        if (disposing) _entries.Clear();
        try
        {
            ComNative.ComRelease(Interlocked.Exchange(ref _atlasSrv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _atlasTex, 0));
        }
        catch when (!disposing) { }
        _memoryPressure.Release();
    }
}
