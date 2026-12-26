using System.Runtime.Versioning;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 零第三方相依 WinUI 3 <c>SwapChainPanel</c> 原生表面呈現器（NativeAOT 相容）：
/// 直接透過 D3D11、DXGI Composition 交換鏈（<c>IDXGISwapChain1</c>/<c>IDXGISwapChain2</c>）與
/// <c>ISwapChainPanelNative::SetSwapChain</c> 將 RGBA 幀緩衝預乘為 BGRA32 並呈現於 WinUI 3 / UWP 視覺樹。
/// </summary>
/// <remarks>
/// 請於擁有 <c>SwapChainPanel</c> 的 WinUI 3 UI 執行緒建立本執行個體或呼叫 <see cref="TryRebindSwapChain"/> 與 <see cref="Dispose()"/>。
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed partial class WinUiSwapChainPanelPresenter : IMorionSurfaceHost, IDisposable
{
    private readonly Lock _sync = new();
    private readonly IWinUiSwapChainBridge _bridge;
    private readonly Func<bool> _isWindowsHost;

    private nint _panelNative;
    private nint _device;
    private nint _context;
    private nint _swapChain1;
    private nint _swapChain2;
    private int _swapChainWidth;
    private int _swapChainHeight;
    private bool _hasPresentedFullFrame;
    private bool _usingPixmapTransform;
    private byte[] _bgraScratch = [];
    private uint _syncInterval = 1u;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    /// <summary>WinUI 3 <c>ISwapChainPanelNative</c> COM IID。</summary>
    public static Guid WinUi3SwapChainPanelNativeIid => WinUiDirectXSwapChainBridge.IID_ISwapChainPanelNative_WinUi3;

    /// <summary>UWP <c>ISwapChainPanelNative</c> COM IID（相容回退）。</summary>
    public static Guid UwpSwapChainPanelNativeIid => WinUiDirectXSwapChainBridge.IID_ISwapChainPanelNative_Uwp;

    /// <summary>
    /// 從 WinUI 3 <c>SwapChainPanel</c> 的 <c>IUnknown</c> / <c>IInspectable</c> 指標建立呈現器。
    /// 須於 UI 執行緒呼叫以執行 <c>ISwapChainPanelNative::SetSwapChain</c>。
    /// </summary>
    public WinUiSwapChainPanelPresenter(nint swapChainPanelUnknown, int pixelWidth, int pixelHeight, float dpiScale = 1f)
        : this(swapChainPanelUnknown, pixelWidth, pixelHeight, dpiScale, WinUiDirectXSwapChainBridge.Instance, OperatingSystem.IsWindows, alreadyPanelNative: false)
    {
    }

    /// <summary>
    /// 從已取得之 <c>ISwapChainPanelNative</c> COM 指標建立呈現器（會呼叫 <c>AddRef</c> 保留參考）。
    /// </summary>
    public static WinUiSwapChainPanelPresenter FromSwapChainPanelNative(nint swapChainPanelNative, int pixelWidth, int pixelHeight, float dpiScale = 1f) =>
        new(swapChainPanelNative, pixelWidth, pixelHeight, dpiScale, WinUiDirectXSwapChainBridge.Instance, OperatingSystem.IsWindows, alreadyPanelNative: true);

    internal WinUiSwapChainPanelPresenter(
        nint panelHandle,
        int pixelWidth,
        int pixelHeight,
        float dpiScale,
        IWinUiSwapChainBridge bridge,
        Func<bool> isWindowsHost,
        bool alreadyPanelNative = false)
    {
        if (panelHandle == 0)
            throw new ArgumentException("SwapChainPanel handle cannot be zero.", nameof(panelHandle));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelHeight, 0);
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(isWindowsHost);

        _bridge = bridge;
        _isWindowsHost = isWindowsHost;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;

        float clampedScale = float.IsFinite(dpiScale) ? MathF.Max(0.25f, dpiScale) : 1f;
        DpiScale = clampedScale;
        CompositionScaleX = clampedScale;
        CompositionScaleY = clampedScale;

        if (_isWindowsHost())
        {
            InitializeOnCurrentThread(panelHandle, pixelWidth, pixelHeight, alreadyPanelNative);
        }
        if (!ReferenceEquals(_bridge, WinUiDirectXSwapChainBridge.Instance))
        {
            GC.SuppressFinalize(this);
        }
    }

    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public float DpiScale { get; private set; }
    public float CompositionScaleX { get; private set; }
    public float CompositionScaleY { get; private set; }
    public bool IsSwapChainAttached { get; private set; }
    public nint SwapChainHandle => _swapChain1;
    public string? LastError { get; private set; }

    /// <summary>DXGI <c>Present1</c> 的垂直同步間隔（預設 1，範圍 0–4）。</summary>
    public uint SyncInterval
    {
        get => _syncInterval;
        set => _syncInterval = Math.Min(4u, value);
    }

    public void UpdateBounds(int pixelWidth, int pixelHeight, float dpiScale = 1f) =>
        UpdateBounds(pixelWidth, pixelHeight, dpiScale, dpiScale);

    public void UpdateBounds(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        lock (_sync)
        {
            if (_disposed) return;
            PixelWidth = Math.Max(1, pixelWidth);
            PixelHeight = Math.Max(1, pixelHeight);
        }
        UpdateCompositionScale(scaleX, scaleY);
    }

    /// <summary>更新 WinUI 3 <c>SwapChainPanel</c> 合成縮放比並同步套用反向 <c>DXGI_MATRIX_3X2_F</c>。</summary>
    public void UpdateCompositionScale(float scaleX, float scaleY)
    {
        float clampedX = float.IsFinite(scaleX) ? MathF.Max(0.25f, scaleX) : 1f;
        float clampedY = float.IsFinite(scaleY) ? MathF.Max(0.25f, scaleY) : 1f;

        lock (_sync)
        {
            if (_disposed) return;
            bool changed = MathF.Abs(CompositionScaleX - clampedX) > 1e-4f || MathF.Abs(CompositionScaleY - clampedY) > 1e-4f;
            CompositionScaleX = clampedX;
            CompositionScaleY = clampedY;
            DpiScale = clampedX;

            if (changed && IsSwapChainAttached && _swapChain2 != 0)
            {
                int hr = _bridge.SetMatrixTransform(_swapChain2, 1f / clampedX, 1f / clampedY);
                if (hr < 0)
                {
                    LastError = $"IDXGISwapChain2::SetMatrixTransform failed (0x{hr:X8}).";
                }
            }
        }
    }

    /// <summary>重新將交換鏈綁定至 <c>ISwapChainPanelNative</c>（例如 XAML 視覺樹重新掛載後呼叫，須於 UI 執行緒）。</summary>
    public bool TryRebindSwapChain()
    {
        lock (_sync)
        {
            if (_disposed || !_isWindowsHost() || _panelNative == 0 || _swapChain1 == 0)
            {
                return false;
            }

            int hr = _bridge.SetSwapChain(_panelNative, _swapChain1);
            if (hr < 0)
            {
                IsSwapChainAttached = false;
                LastError = $"ISwapChainPanelNative::SetSwapChain failed (0x{hr:X8}).";
                return false;
            }

            IsSwapChainAttached = true;
            LastError = null;
            return true;
        }
    }

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (!_isWindowsHost() || rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = checked(width * height * 4);
        if (rgbaPixels.Length < needed) return;

        lock (_sync)
        {
            if (_disposed || !IsSwapChainAttached || _context == 0 || _swapChain1 == 0) return;

            if (width != _swapChainWidth || height != _swapChainHeight || _usingPixmapTransform)
            {
                if (width != _swapChainWidth || height != _swapChainHeight)
                {
                    int resizeHr = _bridge.ResizeBuffers(_swapChain1, width, height);
                    if (resizeHr < 0)
                    {
                        LastError = $"IDXGISwapChain::ResizeBuffers failed (0x{resizeHr:X8}).";
                        return;
                    }

                    _swapChainWidth = width;
                    _swapChainHeight = height;
                    _hasPresentedFullFrame = false;
                }

                if (_swapChain2 != 0)
                {
                    _ = _bridge.SetMatrixTransform(_swapChain2, 1f / CompositionScaleX, 1f / CompositionScaleY);
                }
                _usingPixmapTransform = false;
            }

            bool recreatedScratch = false;
            if (_bgraScratch.Length != needed)
            {
                _bgraScratch = new byte[needed];
                recreatedScratch = true;
            }

            WinUiDirtyRect? dxDirty = null;
            RectI convRect = new(0, 0, width, height);
            if (!recreatedScratch && _hasPresentedFullFrame && dirtyRect.HasValue && !dirtyRect.Value.IsEmpty)
            {
                RectI clamped = dirtyRect.Value.Intersect(convRect);
                if (!clamped.IsEmpty)
                {
                    convRect = clamped;
                    dxDirty = new WinUiDirtyRect(clamped.Left, clamped.Top, clamped.Right, clamped.Bottom);
                }
            }

            Imaging.PixelConverter.ConvertRgbaToBgraSubRect(rgbaPixels, _bgraScratch, width, height, convRect.Left, convRect.Top, convRect.Width, convRect.Height, premultiplyAlpha: true);

            int presentHr = _bridge.UploadAndPresent(_context, _swapChain1, _bgraScratch, width, height, _syncInterval, dxDirty);
            if (presentHr < 0)
            {
                LastError = $"IDXGISwapChain1::Present1 failed (0x{presentHr:X8}).";
                return;
            }

            _hasPresentedFullFrame = true;
            LastError = null;
        }
    }

    ~WinUiSwapChainPanelPresenter() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        if (disposing)
        {
            lock (_sync)
            {
                if (IsSwapChainAttached && _panelNative != 0)
                {
                    _ = _bridge.SetSwapChain(_panelNative, 0);
                    IsSwapChainAttached = false;
                }

                ReleaseAllHandles();
            }
        }
        else
        {
            // Finalizer 執行於非 UI 執行緒：僅原子釋放非 STA 資源，避免在 GC 執行緒釋放 STA _panelNative
            try
            {
                ReleaseAllHandlesAtomic(includePanelNative: false);
            }
            catch
            {
                // Finalizer 路徑禁止拋出例外
            }
        }
    }

    private void InitializeOnCurrentThread(nint panelHandle, int width, int height, bool alreadyPanelNative)
    {
        if (alreadyPanelNative)
        {
            _bridge.AddRef(panelHandle);
            _panelNative = panelHandle;
        }
        else if (!_bridge.TryQueryPanelNative(panelHandle, out _panelNative, out int qiHr))
        {
            LastError = $"QueryInterface(ISwapChainPanelNative) failed (0x{qiHr:X8}).";
            return;
        }

        if (!_bridge.TryCreateDeviceAndSwapChain(width, height, out _device, out _context, out _swapChain1, out _swapChain2, out int createHr))
        {
            LastError = $"D3D11/DXGI CreateSwapChainForComposition failed (0x{createHr:X8}).";
            ReleaseAllHandles();
            return;
        }

        if (_swapChain2 != 0)
        {
            int matrixHr = _bridge.SetMatrixTransform(_swapChain2, 1f / CompositionScaleX, 1f / CompositionScaleY);
            if (matrixHr < 0)
            {
                LastError = $"IDXGISwapChain2::SetMatrixTransform failed (0x{matrixHr:X8}).";
            }
        }

        int bindHr = _bridge.SetSwapChain(_panelNative, _swapChain1);
        if (bindHr < 0)
        {
            LastError = $"ISwapChainPanelNative::SetSwapChain failed (0x{bindHr:X8}).";
            ReleaseAllHandles();
            return;
        }

        _swapChainWidth = width;
        _swapChainHeight = height;
        IsSwapChainAttached = true;
    }

    private void ReleaseAllHandles()
    {
        ReleaseAllHandlesAtomic();
        _swapChainWidth = 0;
        _swapChainHeight = 0;
        _hasPresentedFullFrame = false;
    }

    private void ReleaseAllHandlesAtomic(bool includePanelNative = true)
    {
        nint sc2 = Interlocked.Exchange(ref _swapChain2, 0);
        nint sc1 = Interlocked.Exchange(ref _swapChain1, 0);
        nint panel = includePanelNative ? Interlocked.Exchange(ref _panelNative, 0) : 0;
        nint ctx = Interlocked.Exchange(ref _context, 0);
        nint dev = Interlocked.Exchange(ref _device, 0);

        _bridge.Release(sc2);
        _bridge.Release(sc1);
        if (includePanelNative) _bridge.Release(panel);
        _bridge.Release(ctx);
        _bridge.Release(dev);
    }
}
