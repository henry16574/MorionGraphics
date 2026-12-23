using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

[SupportedOSPlatform("windows")]
internal static unsafe partial class ComNative
{
    public const uint COINIT_MULTITHREADED = 0x0;
    public const uint COINIT_APARTMENTTHREADED = 0x2;
    public const uint CLSCTX_INPROC_SERVER = 0x1;

    public const int S_OK = 0;
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("ole32.dll")]
    public static partial int CreateStreamOnHGlobal(nint hGlobal, int fDeleteOnRelease, out nint ppstm);

    [LibraryImport("ole32.dll")]
    public static partial int GetHGlobalFromStream(nint pstm, out nint phglobal);

    [LibraryImport("kernel32.dll")]
    public static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll")]
    public static partial int GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll")]
    public static partial nuint GlobalSize(nint hMem);

    [LibraryImport("d3d11.dll")]
    public static partial int D3D11CreateDevice(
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

    [LibraryImport("d2d1.dll")]
    public static partial int D2D1CreateFactory(
        int factoryType,
        in Guid riid,
        nint pFactoryOptions,
        out nint ppIFactory);

    [ThreadStatic]
    private static bool t_comInitialized;

    public static void EnsureComInitialized()
    {
        if (t_comInitialized) return;
        int hr = CoInitializeEx(0, COINIT_MULTITHREADED);
        if (hr == RPC_E_CHANGED_MODE)
        {
            _ = CoInitializeEx(0, COINIT_APARTMENTTHREADED);
        }
        t_comInitialized = true;
    }

    /// <summary>呼叫 IStream::Seek(dlibMove, dwOrigin, plibNewPosition)（vtable slot 5）。</summary>
    public static int StreamSeek(nint stream, long move, uint origin, out ulong newPos)
    {
        newPos = 0;
        if (stream == 0) return unchecked((int)0x80004003);
        nint* vtbl = *(nint**)stream;
        fixed (ulong* pOut = &newPos)
        {
            return ((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)vtbl[5])(stream, move, origin, pOut);
        }
    }

    public static void ComRelease(nint ptr)
    {
        if (ptr == 0) return;
        nint* vtbl = *(nint**)ptr;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(ptr);
    }

    public static int ComQueryInterface(nint ptr, in Guid iid, out nint ppv)
    {
        ppv = 0;
        if (ptr == 0) return unchecked((int)0x80004003);
        nint* vtbl = *(nint**)ptr;
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &ppv)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0])(ptr, pIid, pOut);
        }
    }
}
