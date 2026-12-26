using System.Runtime.Versioning;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.DesktopSample;

/// <summary>
/// WinUI 3 <c>SwapChainPanel</c> 整合範例配接器：
/// 在 WinUI 3 / CsWinRT 2.x 或 NativeAOT 環境中建議直接呼叫 <see cref="AttachFromHandle"/> 傳入
/// <c>((WinRT.IWinRTObject)panel).NativeObject.ThisPtr</c>；亦相容 <see cref="AttachToSwapChainPanel"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinUi3SwapChainSample : IDisposable
{
    private readonly Lock _stateSync = new();
    private readonly MorionWinUiView _view;
    private readonly DemoCanvasScene _scene = new("WinUI 3");
    private bool _showingStaticImage;

    private WinUi3SwapChainSample(MorionWinUiView view)
    {
        _view = view;
        _view.TickSurface += (_, tick) => _scene.OnTick(tick);
        _view.PaintSurface += c =>
        {
            bool showStatic;
            lock (_stateSync) showStatic = _showingStaticImage;
            if (!showStatic)
                _scene.Render(c, _view.LogicalWidth, _view.LogicalHeight, _view.UseHardware, _view.Presenter.DpiScale, _view.FrameCount);
        };
        _view.PointerMovedLogical += e => _scene.OnPointerMove(e);
        _view.PointerPressedLogical += e =>
        {
            lock (_stateSync) _showingStaticImage = false;
            _scene.OnPointerPress(e);
            _view.InvalidateSurface();
        };
        _view.PointerWheelLogical += e =>
        {
            lock (_stateSync) _showingStaticImage = false;
            _scene.OnWheel(e);
            _view.InvalidateSurface();
        };
    }

    public MorionWinUiView View => _view;

    public static WinUi3SwapChainSample AttachFromHandle(
        nint swapChainPanelUnknown, double actualWidth, double actualHeight, float scaleX = 1f, float scaleY = 1f, bool useHardware = true)
    {
        MorionWinUiView view = MorionWinUiView.FromHandle(swapChainPanelUnknown, actualWidth, actualHeight, scaleX, scaleY, useHardware);
        return new WinUi3SwapChainSample(view);
    }

    public static WinUi3SwapChainSample AttachToSwapChainPanel(
        object winUiSwapChainPanel, double actualWidth, double actualHeight, float scaleX = 1f, float scaleY = 1f, bool useHardware = true)
    {
        MorionWinUiView view = MorionWinUiView.Attach(winUiSwapChainPanel, actualWidth, actualHeight, scaleX, scaleY, useHardware);
        return new WinUi3SwapChainSample(view);
    }

    public void OnLoaded() => _view.NotifyLoaded();
    public void OnUnloaded() => _view.NotifyUnloaded();
    public void OnSizeChanged(double actualWidth, double actualHeight) => _view.NotifySizeChanged(actualWidth, actualHeight);
    public void OnCompositionScaleChanged(float scaleX, float scaleY, double actualWidth, double actualHeight) =>
        _view.NotifyCompositionScaleChanged(scaleX, scaleY, actualWidth, actualHeight);

    public bool TryDisplayEncodedImage(ReadOnlySpan<byte> encodedBytes, out PixmapInfo info, out string? error)
    {
        bool ok = _view.TryDisplayImage(encodedBytes, out info, out error);
        if (ok)
        {
            lock (_stateSync) _showingStaticImage = true;
        }
        return ok;
    }

    public void Dispose() => _view.Dispose();
}
