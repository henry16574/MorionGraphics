using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// 執行緒安全之 D3D11 Video 共享裝置與已編譯 HLSL Compute Shader 單例快取
/// （大幅降低每次開啟新影片時的 DXGI 裝置列舉、D3D11 裝置建立與 <c>D3DCompile</c> 冷啟動耗時）。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class D3D11SharedVideoContext
{
    private static readonly Lock InitLock = new();
    private static D3D11SharedVideoContext? _instance;
    private static string? _lastError;

    public readonly Lock ContextLock = new();
    public readonly nint Device;
    public readonly nint Context;
    public readonly nint VideoDevice;
    public readonly nint VideoContext;
    public readonly nint CsShader;

    private D3D11SharedVideoContext(nint device, nint context, nint videoDevice, nint videoContext, nint csShader)
    {
        Device = device;
        Context = context;
        VideoDevice = videoDevice;
        VideoContext = videoContext;
        CsShader = csShader;
    }

    public static bool TryGet(out D3D11SharedVideoContext? shared, out string? error)
    {
        if (_instance is not null)
        {
            shared = _instance;
            error = null;
            return true;
        }
        lock (InitLock)
        {
            if (_instance is not null)
            {
                shared = _instance;
                error = null;
                return true;
            }
            if (!TryCreate(out _instance, out _lastError))
            {
                shared = null;
                error = _lastError;
                return false;
            }
            shared = _instance;
            error = null;
            return true;
        }
    }

    private static bool TryCreate(out D3D11SharedVideoContext? ctxOut, out string? error)
    {
        ctxOut = null;
        error = null;
        ComNative.EnsureComInitialized();
        var adapters = Av1DxvaStructs.EnumerateAdapters();
        try
        {
            for (int i = 0; i < adapters.Count; i++)
            {
                if (Av1DxvaStructs.IsSoftwareAdapter(adapters[i])) continue;
                if (!TryCreateDevice(adapters[i], out nint dev, out nint ctx, out nint vDev, out nint vCtx))
                    continue;
                if (!SupportsAv1Profile0(vDev))
                {
                    ComNative.ComRelease(vCtx); ComNative.ComRelease(vDev); ComNative.ComRelease(ctx); ComNative.ComRelease(dev);
                    continue;
                }
                if (!Nv12ToRgbaColorShader.TryCompileCs50(out nint blob, out string? compileErr))
                {
                    ComNative.ComRelease(vCtx); ComNative.ComRelease(vDev); ComNative.ComRelease(ctx); ComNative.ComRelease(dev);
                    error = compileErr;
                    return false;
                }
                try
                {
                    nint* bv = *(nint**)blob;
                    nint codePtr = ((delegate* unmanaged[Stdcall]<nint, nint>)bv[3])(blob);
                    nuint codeSz = ((delegate* unmanaged[Stdcall]<nint, nuint>)bv[4])(blob);
                    nint* dv = *(nint**)dev;
                    nint cs = 0;
                    int hrCs = ((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)dv[18])(dev, codePtr, codeSz, 0, &cs);
                    if (hrCs < 0 || cs == 0)
                    {
                        ComNative.ComRelease(vCtx); ComNative.ComRelease(vDev); ComNative.ComRelease(ctx); ComNative.ComRelease(dev);
                        error = $"CreateComputeShader hr=0x{hrCs:X8}";
                        return false;
                    }
                    ctxOut = new D3D11SharedVideoContext(dev, ctx, vDev, vCtx, cs);
                    return true;
                }
                finally
                {
                    ComNative.ComRelease(blob);
                }
            }
            error = "No hardware adapter with D3D11 AV1 Profile 0 support";
            return false;
        }
        finally
        {
            Av1DxvaStructs.ReleaseAdapters(adapters);
        }
    }

    private static bool TryCreateDevice(nint adapter, out nint dev, out nint ctx, out nint vDev, out nint vCtx)
    {
        dev = ctx = vDev = vCtx = 0;
        if (ComNative.D3D11CreateDevice(adapter, D3D11VideoInterop.D3D_DRIVER_TYPE_UNKNOWN, 0,
            D3D11VideoInterop.D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11VideoInterop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            null, 0, D3D11VideoInterop.D3D11_SDK_VERSION, out dev, out _, out ctx) < 0 || dev == 0) return false;
        if (ComNative.ComQueryInterface(dev, D3D11VideoInterop.VideoDeviceIid, out vDev) < 0 ||
            ComNative.ComQueryInterface(ctx, D3D11VideoInterop.VideoContextIid, out vCtx) < 0)
        {
            ComNative.ComRelease(vCtx); ComNative.ComRelease(vDev); ComNative.ComRelease(ctx); ComNative.ComRelease(dev);
            dev = ctx = vDev = vCtx = 0;
            return false;
        }
        return true;
    }

    private static bool SupportsAv1Profile0(nint vDev)
    {
        nint* v = *(nint**)vDev;
        uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)v[11])(vDev);
        Guid g = default;
        for (uint i = 0; i < count; i++)
        {
            if (((delegate* unmanaged[Stdcall]<nint, uint, Guid*, int>)v[12])(vDev, i, &g) == 0 && g == Av1DxvaStructs.Av1VldProfile0Guid)
            {
                int sup = 0;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int*, int>)v[13])(vDev, &g, Av1DxvaStructs.DXGI_FORMAT_NV12, &sup) == 0 && sup != 0)
                    return true;
            }
        }
        return false;
    }
}
