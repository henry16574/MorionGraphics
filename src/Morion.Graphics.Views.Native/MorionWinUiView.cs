using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 開箱即用之 WinUI 3 <c>SwapChainPanel</c> 完整視圖控制器（零第三方相依、相容 NativeAOT 與 CsWinRT 2.x）：
/// 自動擷取 <c>ComWrappers</c> 原生 COM 指標，整合 <see cref="WinUiSwapChainPanelPresenter"/>、<see cref="MorionSurfaceController"/>、
/// DPI 合成縮放同步、視覺樹掛載／卸載自動釋放重綁、非同步動畫迴圈與邏輯輸入座標轉換。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MorionWinUiView : IDisposable, IAsyncDisposable
{
    private readonly Lock _loopSync = new();
    private readonly WinUiSwapChainPanelPresenter _presenter;
    private readonly MorionSurfaceController _controller;
    private MorionRenderLoop? _loop;
    private Action<FrameCanvas>? _renderCallback;
    private long _animStartTicks, _animLastTicks;
    private bool _disposed;

    public MorionWinUiView(WinUiSwapChainPanelPresenter presenter, bool useHardware = true)
    {
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _controller = new MorionSurfaceController(_presenter, useHardware);
    }

    public static MorionWinUiView FromHandle(nint swapChainPanelUnknown, double actualWidth, double actualHeight, float scaleX = 1f, float scaleY = 1f, bool useHardware = true)
    {
        ComputePixelSize(actualWidth, actualHeight, scaleX, scaleY, out int pw, out int ph);
        var p = new WinUiSwapChainPanelPresenter(swapChainPanelUnknown, pw, ph, MathF.Max(0.25f, float.IsFinite(scaleX) ? scaleX : 1f));
        p.UpdateCompositionScale(scaleX, scaleY);
        return new MorionWinUiView(p, useHardware);
    }

    public static MorionWinUiView Attach(object swapChainPanel, double actualWidth, double actualHeight, float scaleX = 1f, float scaleY = 1f, bool useHardware = true)
    {
        ArgumentNullException.ThrowIfNull(swapChainPanel);
        if (swapChainPanel is nint rawPtr)
            return FromHandle(rawPtr, actualWidth, actualHeight, scaleX, scaleY, useHardware);

        if (ComWrappers.TryGetComInstance(swapChainPanel, out nint comPtr) && comPtr != 0)
        {
            try { return FromHandle(comPtr, actualWidth, actualHeight, scaleX, scaleY, useHardware); }
            finally { _ = Marshal.Release(comPtr); }
        }

        nint unk = 0;
        try
        {
            unk = Marshal.GetIUnknownForObject(swapChainPanel);
            return FromHandle(unk, actualWidth, actualHeight, scaleX, scaleY, useHardware);
        }
        catch (Exception ex) when (ex is NotSupportedException or PlatformNotSupportedException or ArgumentException)
        {
            throw new NotSupportedException(
                "Unable to extract a native COM pointer from the supplied SwapChainPanel object. " +
                "For WinUI 3 / CsWinRT 2.x or NativeAOT, pass ((WinRT.IWinRTObject)panel).NativeObject.ThisPtr to MorionWinUiView.FromHandle(...).",
                ex);
        }
        finally
        {
            if (unk != 0) _ = Marshal.Release(unk);
        }
    }
}
