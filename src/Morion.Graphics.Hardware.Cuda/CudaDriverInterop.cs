using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.Cuda;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CuMemcpy2D
{
    public nuint SrcXInBytes;
    public nuint SrcY;
    public int SrcMemoryType;
    public void* SrcHost;
    public ulong SrcDevice;
    public nint SrcArray;
    public nuint SrcPitch;

    public nuint DstXInBytes;
    public nuint DstY;
    public int DstMemoryType;
    public void* DstHost;
    public ulong DstDevice;
    public nint DstArray;
    public nuint DstPitch;

    public nuint WidthInBytes;
    public nuint Height;
}

/// <summary>
/// 精簡版 NVIDIA CUDA Driver API（<c>nvcuda.dll</c> / <c>libcuda.so.1</c>）動態載入器，僅綁定硬體視訊編解碼所需符號（NativeAOT 相容）。
/// </summary>
internal sealed unsafe class CudaVideoDriverApi
{
    internal const int CudaSuccess = 0;
    internal const int CuMemoryTypeHost = 1;
    internal const int CuMemoryTypeDevice = 2;
    internal const uint CuStreamNonBlocking = 1u;

    private static readonly Lock LoadLock = new();
    private static CudaVideoDriverApi? s_instance;
    private static bool s_loadAttempted;

    internal readonly delegate* unmanaged<uint, int> CuInit;
    internal readonly delegate* unmanaged<int*, int> CuDeviceGetCount;
    internal readonly delegate* unmanaged<int*, int, int> CuDeviceGet;
    internal readonly delegate* unmanaged<nint*, int, int> CuDevicePrimaryCtxRetain;
    internal readonly delegate* unmanaged<int, int> CuDevicePrimaryCtxRelease;
    internal readonly delegate* unmanaged<nint, int> CuCtxSetCurrent;
    internal readonly delegate* unmanaged<ulong*, nuint, int> CuMemAlloc;
    internal readonly delegate* unmanaged<ulong, int> CuMemFree;
    internal readonly delegate* unmanaged<ulong, void*, nuint, int> CuMemcpyHtoD;
    internal readonly delegate* unmanaged<void*, ulong, nuint, int> CuMemcpyDtoH;
    internal readonly delegate* unmanaged<CuMemcpy2D*, int> CuMemcpy2D;
    internal readonly delegate* unmanaged<nint*, void*, int> CuModuleLoadData;
    internal readonly delegate* unmanaged<nint, int> CuModuleUnload;
    internal readonly delegate* unmanaged<nint*, nint, byte*, int> CuModuleGetFunction;
    internal readonly delegate* unmanaged<nint, uint, uint, uint, uint, uint, uint, uint, nint, void**, void**, int> CuLaunchKernel;
    internal readonly delegate* unmanaged<nint*, uint, int> CuStreamCreate;
    internal readonly delegate* unmanaged<nint, int> CuStreamDestroy;
    internal readonly delegate* unmanaged<nint, int> CuStreamSynchronize;

    private CudaVideoDriverApi(
        delegate* unmanaged<uint, int> cuInit,
        delegate* unmanaged<int*, int> cuDeviceGetCount,
        delegate* unmanaged<int*, int, int> cuDeviceGet,
        delegate* unmanaged<nint*, int, int> cuDevicePrimaryCtxRetain,
        delegate* unmanaged<int, int> cuDevicePrimaryCtxRelease,
        delegate* unmanaged<nint, int> cuCtxSetCurrent,
        delegate* unmanaged<ulong*, nuint, int> cuMemAlloc,
        delegate* unmanaged<ulong, int> cuMemFree,
        delegate* unmanaged<ulong, void*, nuint, int> cuMemcpyHtoD,
        delegate* unmanaged<void*, ulong, nuint, int> cuMemcpyDtoH,
        delegate* unmanaged<CuMemcpy2D*, int> cuMemcpy2D,
        delegate* unmanaged<nint*, void*, int> cuModuleLoadData,
        delegate* unmanaged<nint, int> cuModuleUnload,
        delegate* unmanaged<nint*, nint, byte*, int> cuModuleGetFunction,
        delegate* unmanaged<nint, uint, uint, uint, uint, uint, uint, uint, nint, void**, void**, int> cuLaunchKernel,
        delegate* unmanaged<nint*, uint, int> cuStreamCreate,
        delegate* unmanaged<nint, int> cuStreamDestroy,
        delegate* unmanaged<nint, int> cuStreamSynchronize)
    {
        CuInit = cuInit;
        CuDeviceGetCount = cuDeviceGetCount;
        CuDeviceGet = cuDeviceGet;
        CuDevicePrimaryCtxRetain = cuDevicePrimaryCtxRetain;
        CuDevicePrimaryCtxRelease = cuDevicePrimaryCtxRelease;
        CuCtxSetCurrent = cuCtxSetCurrent;
        CuMemAlloc = cuMemAlloc;
        CuMemFree = cuMemFree;
        CuMemcpyHtoD = cuMemcpyHtoD;
        CuMemcpyDtoH = cuMemcpyDtoH;
        CuMemcpy2D = cuMemcpy2D;
        CuModuleLoadData = cuModuleLoadData;
        CuModuleUnload = cuModuleUnload;
        CuModuleGetFunction = cuModuleGetFunction;
        CuLaunchKernel = cuLaunchKernel;
        CuStreamCreate = cuStreamCreate;
        CuStreamDestroy = cuStreamDestroy;
        CuStreamSynchronize = cuStreamSynchronize;
    }

    internal static bool TryLoad([NotNullWhen(true)] out CudaVideoDriverApi? api)
    {
        api = Volatile.Read(ref s_instance);
        if (api is not null) return true;
        if (Volatile.Read(ref s_loadAttempted)) return false;

        lock (LoadLock)
        {
            if (s_instance is not null)
            {
                api = s_instance;
                return true;
            }
            if (s_loadAttempted) return false;
            s_loadAttempted = true;

            if (!CudaVideoFeatureSwitches.EnableCudaVideo || !Environment.Is64BitProcess) return false;
            // OperatingSystem.IsAndroid() 必須先於 OperatingSystem.IsLinux() 檢查
            if (OperatingSystem.IsAndroid()) return false;

            nint lib = 0;
            if (OperatingSystem.IsWindows())
            {
                if (!NativeLibrary.TryLoad("nvcuda.dll", out lib)) return false;
            }
            else if (OperatingSystem.IsLinux())
            {
                if (!NativeLibrary.TryLoad("libcuda.so.1", out lib)
                    && !NativeLibrary.TryLoad("libcuda.so", out lib))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if (!TryBind(lib, "cuInit", out nint pInit)
                || !TryBind(lib, "cuDeviceGetCount", out nint pGetCount)
                || !TryBind(lib, "cuDeviceGet", out nint pGetDev)
                || !TryBind(lib, "cuDevicePrimaryCtxRetain", out nint pRetain)
                || !TryBind(lib, "cuDevicePrimaryCtxRelease", out nint pRelease)
                || !TryBind(lib, "cuCtxSetCurrent", out nint pSetCtx)
                || !TryBind(lib, "cuMemAlloc_v2", out nint pAlloc) && !TryBind(lib, "cuMemAlloc", out pAlloc)
                || !TryBind(lib, "cuMemFree_v2", out nint pFree) && !TryBind(lib, "cuMemFree", out pFree)
                || !TryBind(lib, "cuMemcpyHtoD_v2", out nint pHtoD) && !TryBind(lib, "cuMemcpyHtoD", out pHtoD)
                || !TryBind(lib, "cuMemcpyDtoH_v2", out nint pDtoH) && !TryBind(lib, "cuMemcpyDtoH", out pDtoH)
                || !TryBind(lib, "cuMemcpy2D_v2", out nint p2D) && !TryBind(lib, "cuMemcpy2D", out p2D)
                || !TryBind(lib, "cuModuleLoadData", out nint pModLoad)
                || !TryBind(lib, "cuModuleUnload", out nint pModUnload)
                || !TryBind(lib, "cuModuleGetFunction", out nint pGetFn)
                || !TryBind(lib, "cuLaunchKernel", out nint pLaunch)
                || !TryBind(lib, "cuStreamCreate", out nint pStreamCreate)
                || !TryBind(lib, "cuStreamDestroy_v2", out nint pStreamDestroy) && !TryBind(lib, "cuStreamDestroy", out pStreamDestroy)
                || !TryBind(lib, "cuStreamSynchronize", out nint pStreamSync))
            {
                return false;
            }

            var loaded = new CudaVideoDriverApi(
                (delegate* unmanaged<uint, int>)pInit,
                (delegate* unmanaged<int*, int>)pGetCount,
                (delegate* unmanaged<int*, int, int>)pGetDev,
                (delegate* unmanaged<nint*, int, int>)pRetain,
                (delegate* unmanaged<int, int>)pRelease,
                (delegate* unmanaged<nint, int>)pSetCtx,
                (delegate* unmanaged<ulong*, nuint, int>)pAlloc,
                (delegate* unmanaged<ulong, int>)pFree,
                (delegate* unmanaged<ulong, void*, nuint, int>)pHtoD,
                (delegate* unmanaged<void*, ulong, nuint, int>)pDtoH,
                (delegate* unmanaged<CuMemcpy2D*, int>)p2D,
                (delegate* unmanaged<nint*, void*, int>)pModLoad,
                (delegate* unmanaged<nint, int>)pModUnload,
                (delegate* unmanaged<nint*, nint, byte*, int>)pGetFn,
                (delegate* unmanaged<nint, uint, uint, uint, uint, uint, uint, uint, nint, void**, void**, int>)pLaunch,
                (delegate* unmanaged<nint*, uint, int>)pStreamCreate,
                (delegate* unmanaged<nint, int>)pStreamDestroy,
                (delegate* unmanaged<nint, int>)pStreamSync);

            Volatile.Write(ref s_instance, loaded);
            api = loaded;
            return true;
        }
    }

    private static bool TryBind(nint lib, string name, out nint addr) =>
        NativeLibrary.TryGetExport(lib, name, out addr) && addr != 0;
}
