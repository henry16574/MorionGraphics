using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Views.Native;

/// <summary>WinUI 3 / DXGI 髒矩形座標（左、上、右、下，單位：像素）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WinUiDirtyRect(int left, int top, int right, int bottom)
{
    public int Left = left;
    public int Top = top;
    public int Right = right;
    public int Bottom = bottom;
}

/// <summary>WinUI 3 <c>ISwapChainPanelNative</c> 與 D3D11/DXGI 互動介面（供單元測試隔離原生 COM 呼叫）。</summary>
internal interface IWinUiSwapChainBridge
{
    bool TryQueryPanelNative(nint panelUnknown, out nint panelNative, out int hresult);
    void AddRef(nint comObject);
    void Release(nint comObject);
    bool TryCreateDeviceAndSwapChain(
        int width,
        int height,
        out nint device,
        out nint context,
        out nint swapChain1,
        out nint swapChain2,
        out int hresult);
    int SetSwapChain(nint panelNative, nint swapChain);
    int SetMatrixTransform(nint swapChain2, float scaleX, float scaleY);
    int ResizeBuffers(nint swapChain1, int width, int height);
    int UploadAndPresent(
        nint context,
        nint swapChain1,
        byte[] bgraPixels,
        int width,
        int height,
        uint syncInterval,
        WinUiDirtyRect? dirtyRect);
}

/// <summary>
/// Windows D3D11 / DXGI 1.2–1.3 Composition 交換鏈與 WinUI 3 <c>ISwapChainPanelNative</c> 零配置 COM VTable 實作。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WinUiDirectXSwapChainBridge : IWinUiSwapChainBridge
{
    internal static readonly Guid IID_ISwapChainPanelNative_WinUi3 = new("63aad0b8-7c24-40ff-85a8-640d944cc325");
    internal static readonly Guid IID_ISwapChainPanelNative_Uwp = new("f92f19d2-3ade-45a6-a20c-f6f1ea90554b");

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid IID_IDXGISwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const uint DXGI_SCALING_STRETCH = 0;
    private const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
    private const uint DXGI_ALPHA_MODE_PREMULTIPLIED = 1;
    private const uint SwapChainBufferCount = 2;

    private const int E_POINTER = unchecked((int)0x80004003);
    private const int E_FAIL = unchecked((int)0x80004005);

    internal static WinUiDirectXSwapChainBridge Instance { get; } = new();

    public bool TryQueryPanelNative(nint panelUnknown, out nint panelNative, out int hresult)
    {
        panelNative = 0;
        if (!OperatingSystem.IsWindows() || panelUnknown == 0)
        {
            hresult = E_POINTER;
            return false;
        }

        hresult = QueryInterface(panelUnknown, in IID_ISwapChainPanelNative_WinUi3, out panelNative);
        if (hresult >= 0 && panelNative != 0)
        {
            return true;
        }

        hresult = QueryInterface(panelUnknown, in IID_ISwapChainPanelNative_Uwp, out panelNative);
        return hresult >= 0 && panelNative != 0;
    }

    public void AddRef(nint comObject)
    {
        if (comObject == 0) return;
        nint* vtbl = *(nint**)comObject;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[1])(comObject);
    }

    public void Release(nint comObject)
    {
        if (comObject == 0) return;
        nint* vtbl = *(nint**)comObject;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(comObject);
    }

    public bool TryCreateDeviceAndSwapChain(
        int width,
        int height,
        out nint device,
        out nint context,
        out nint swapChain1,
        out nint swapChain2,
        out int hresult)
    {
        device = 0;
        context = 0;
        swapChain1 = 0;
        swapChain2 = 0;

        if (!OperatingSystem.IsWindows() || width <= 0 || height <= 0)
        {
            hresult = E_FAIL;
            return false;
        }

        hresult = D3D11CreateDevice(
            0, D3D_DRIVER_TYPE_HARDWARE, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            null, 0, D3D11_SDK_VERSION, out device, out _, out context);

        if (hresult < 0 || device == 0 || context == 0)
        {
            Release(context);
            Release(device);
            device = 0;
            context = 0;
            hresult = D3D11CreateDevice(
                0, D3D_DRIVER_TYPE_WARP, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                null, 0, D3D11_SDK_VERSION, out device, out _, out context);
        }

        if (hresult < 0 || device == 0 || context == 0)
        {
            Release(context);
            Release(device);
            device = 0;
            context = 0;
            return false;
        }

        nint dxgiDevice = 0;
        nint adapter = 0;
        nint factory2 = 0;
        try
        {
            hresult = QueryInterface(device, in IID_IDXGIDevice, out dxgiDevice);
            if (hresult < 0 || dxgiDevice == 0) return FailCleanup(ref device, ref context, ref swapChain1, ref swapChain2);

            // IDXGIDevice::GetAdapter (slot 7)
            nint* dxgiDevVtbl = *(nint**)dxgiDevice;
            hresult = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)dxgiDevVtbl[7])(dxgiDevice, &adapter);
            if (hresult < 0 || adapter == 0) return FailCleanup(ref device, ref context, ref swapChain1, ref swapChain2);

            // IDXGIAdapter::GetParent (slot 6)
            Guid factoryIid = IID_IDXGIFactory2;
            nint* adapterVtbl = *(nint**)adapter;
            hresult = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)adapterVtbl[6])(adapter, &factoryIid, &factory2);
            if (hresult < 0 || factory2 == 0) return FailCleanup(ref device, ref context, ref swapChain1, ref swapChain2);

            var desc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = 0,
                SampleCount = 1,
                SampleQuality = 0,
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = SwapChainBufferCount,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                Flags = 0
            };

            // IDXGIFactory2::CreateSwapChainForComposition (slot 24)
            nint* factoryVtbl = *(nint**)factory2;
            nint outSwapChain = 0;
            hresult = ((delegate* unmanaged[Stdcall]<nint, nint, DXGI_SWAP_CHAIN_DESC1*, nint, nint*, int>)factoryVtbl[24])(
                factory2, device, &desc, 0, &outSwapChain);
            if (hresult < 0 || outSwapChain == 0) return FailCleanup(ref device, ref context, ref swapChain1, ref swapChain2);

            swapChain1 = outSwapChain;
            if (QueryInterface(swapChain1, in IID_IDXGISwapChain2, out nint sc2) < 0)
            {
                swapChain2 = 0;
            }
            else
            {
                swapChain2 = sc2;
            }

            return true;
        }
        finally
        {
            Release(factory2);
            Release(adapter);
            Release(dxgiDevice);
        }
    }

    public int SetSwapChain(nint panelNative, nint swapChain)
    {
        if (panelNative == 0) return E_POINTER;
        // ISwapChainPanelNative::SetSwapChain (slot 3)
        nint* vtbl = *(nint**)panelNative;
        return ((delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[3])(panelNative, swapChain);
    }

    public int SetMatrixTransform(nint swapChain2, float scaleX, float scaleY)
    {
        if (swapChain2 == 0) return 0;
        var matrix = new DXGI_MATRIX_3X2_F
        {
            M11 = scaleX,
            M12 = 0f,
            M21 = 0f,
            M22 = scaleY,
            M31 = 0f,
            M32 = 0f
        };
        // IDXGISwapChain2::SetMatrixTransform (slot 34 per Windows SDK 10.0.26100.0 dxgi1_3.h)
        nint* vtbl = *(nint**)swapChain2;
        return ((delegate* unmanaged[Stdcall]<nint, DXGI_MATRIX_3X2_F*, int>)vtbl[34])(swapChain2, &matrix);
    }

    public int ResizeBuffers(nint swapChain1, int width, int height)
    {
        if (swapChain1 == 0) return E_POINTER;
        // IDXGISwapChain::ResizeBuffers (slot 13)
        nint* vtbl = *(nint**)swapChain1;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)vtbl[13])(
            swapChain1, SwapChainBufferCount, (uint)width, (uint)height, DXGI_FORMAT_B8G8R8A8_UNORM, 0);
    }

    public int UploadAndPresent(
        nint context,
        nint swapChain1,
        byte[] bgraPixels,
        int width,
        int height,
        uint syncInterval,
        WinUiDirtyRect? dirtyRect)
    {
        if (context == 0 || swapChain1 == 0 || bgraPixels is null) return E_POINTER;

        Guid texIid = IID_ID3D11Texture2D;
        nint backBuffer = 0;
        nint* scVtbl = *(nint**)swapChain1;
        // IDXGISwapChain::GetBuffer (slot 9)
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)scVtbl[9])(swapChain1, 0, &texIid, &backBuffer);
        if (hr < 0 || backBuffer == 0) return hr < 0 ? hr : E_FAIL;

        try
        {
            fixed (byte* pData = bgraPixels)
            {
                // ID3D11DeviceContext::UpdateSubresource (slot 48)
                nint* ctxVtbl = *(nint**)context;
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)ctxVtbl[48])(
                    context, backBuffer, 0, 0, pData, (uint)(width * 4), 0);
            }
        }
        finally
        {
            Release(backBuffer);
        }

        // IDXGISwapChain1::Present1 (slot 22)
        if (dirtyRect.HasValue)
        {
            WinUiDirtyRect rect = dirtyRect.Value;
            var presentParams = new DXGI_PRESENT_PARAMETERS
            {
                DirtyRectsCount = 1,
                pDirtyRects = &rect,
                pScrollRect = 0,
                pScrollOffset = 0
            };
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, DXGI_PRESENT_PARAMETERS*, int>)scVtbl[22])(
                swapChain1, syncInterval, 0, &presentParams);
        }

        var fullParams = default(DXGI_PRESENT_PARAMETERS);
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint, DXGI_PRESENT_PARAMETERS*, int>)scVtbl[22])(
            swapChain1, syncInterval, 0, &fullParams);
    }

    private bool FailCleanup(ref nint device, ref nint context, ref nint swapChain1, ref nint swapChain2)
    {
        Release(swapChain2);
        Release(swapChain1);
        Release(context);
        Release(device);
        swapChain2 = 0;
        swapChain1 = 0;
        context = 0;
        device = 0;
        return false;
    }

    private static int QueryInterface(nint ptr, in Guid iid, out nint ppv)
    {
        ppv = 0;
        if (ptr == 0) return E_POINTER;
        nint* vtbl = *(nint**)ptr;
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &ppv)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0])(ptr, pIid, pOut);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public uint SampleCount;
        public uint SampleQuality;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_MATRIX_3X2_F
    {
        public float M11;
        public float M12;
        public float M21;
        public float M22;
        public float M31;
        public float M32;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_PRESENT_PARAMETERS
    {
        public uint DirtyRectsCount;
        public WinUiDirtyRect* pDirtyRects;
        public nint pScrollRect;
        public nint pScrollOffset;
    }

    [LibraryImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3D11CreateDevice(
        nint pAdapter,
        int driverType,
        nint software,
        uint flags,
        int* pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out nint ppDevice,
        out int pFeatureLevel,
        out nint ppImmediateContext);
}
