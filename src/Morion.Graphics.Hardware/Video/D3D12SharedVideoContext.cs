using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// 執行緒安全之 D3D12 Video 共享裝置、<c>RootSignature</c> 與 Compute <c>PSO</c> 單例快取
/// （大幅降低多檔案播放與每次開啟解碼器時的 DXGI / D3D12 裝置與著色器編譯冷啟動耗時）。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class D3D12SharedVideoContext
{
    private static readonly Lock InitLock = new();
    private static D3D12SharedVideoContext? _instance;
    private static string? _lastError;

    public readonly nint Device;
    public readonly nint VideoDevice;
    public readonly nint RootSig;
    public readonly nint CsPso;
    public readonly uint DescInc;
    public readonly bool RefOnlyRequired;

    private D3D12SharedVideoContext(nint device, nint videoDevice, nint rootSig, nint csPso, uint descInc, bool refOnlyRequired)
    {
        Device = device;
        VideoDevice = videoDevice;
        RootSig = rootSig;
        CsPso = csPso;
        DescInc = descInc;
        RefOnlyRequired = refOnlyRequired;
    }

    public static bool TryGet(out D3D12SharedVideoContext? shared, out string? error)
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

    private static bool TryCreate(out D3D12SharedVideoContext? ctxOut, out string? error)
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
                if (!TryCreateVideoDevice(adapters[i], out nint dev, out nint vDev, out bool refOnly))
                    continue;
                if (!TryCreateComputePipeline(dev, out nint rootSig, out nint csPso, out error))
                {
                    ComNative.ComRelease(vDev); ComNative.ComRelease(dev);
                    return false;
                }
                nint* dv = *(nint**)dev;
                uint descInc = ((delegate* unmanaged[Stdcall]<nint, int, uint>)dv[15])(dev, D3D12VideoInterop.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
                ctxOut = new D3D12SharedVideoContext(dev, vDev, rootSig, csPso, descInc, refOnly);
                return true;
            }
            error = "No hardware adapter with D3D12 AV1 Profile 0 support";
            return false;
        }
        finally
        {
            Av1DxvaStructs.ReleaseAdapters(adapters);
        }
    }

    private static bool TryCreateVideoDevice(nint adapter, out nint dev, out nint vDev, out bool refOnly)
    {
        dev = vDev = 0; refOnly = false;
        if (D3D12VideoInterop.D3D12CreateDevice(adapter, D3D12VideoInterop.D3D_FEATURE_LEVEL_11_0, D3D12VideoInterop.DeviceIid, out dev) < 0 || dev == 0) return false;
        if (ComNative.ComQueryInterface(dev, D3D12VideoInterop.VideoDeviceIid, out vDev) < 0 || vDev == 0)
        { ComNative.ComRelease(dev); dev = 0; return false; }

        D3D12VideoInterop.D3D12_FEATURE_DATA_VIDEO_DECODE_SUPPORT sup = new()
        {
            Configuration = new D3D12VideoInterop.D3D12_VIDEO_DECODE_CONFIGURATION { DecodeProfile = Av1DxvaStructs.Av1VldProfile0Guid },
            Width = 1920, Height = 1080, DecodeFormat = Av1DxvaStructs.DXGI_FORMAT_NV12
        };
        nint* vv = *(nint**)vDev;
        if (((delegate* unmanaged[Stdcall]<nint, int, void*, uint, int>)vv[3])(vDev, D3D12VideoInterop.D3D12_FEATURE_VIDEO_DECODE_SUPPORT, &sup, (uint)sizeof(D3D12VideoInterop.D3D12_FEATURE_DATA_VIDEO_DECODE_SUPPORT)) < 0 ||
            (sup.SupportFlags & D3D12VideoInterop.D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED) == 0)
        { ComNative.ComRelease(vDev); ComNative.ComRelease(dev); dev = vDev = 0; return false; }
        refOnly = (sup.ConfigurationFlags & D3D12VideoInterop.D3D12_VIDEO_DECODE_CONFIG_FLAG_REFERENCE_ONLY) != 0;
        return true;
    }

    private static bool TryCreateComputePipeline(nint device, out nint rootSig, out nint csPso, out string? error)
    {
        rootSig = csPso = 0;
        error = null;
        nint* dv = *(nint**)device;

        var rSrvY = new D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE { RangeType = D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE_TYPE_SRV, NumDescriptors = 1, BaseShaderRegister = 0 };
        var rSrvUv = new D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE { RangeType = D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE_TYPE_SRV, NumDescriptors = 1, BaseShaderRegister = 1 };
        var rUav = new D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE { RangeType = D3D12VideoInterop.D3D12_DESCRIPTOR_RANGE_TYPE_UAV, NumDescriptors = 1, BaseShaderRegister = 0 };
        D3D12VideoInterop.D3D12_ROOT_PARAMETER* rps = stackalloc D3D12VideoInterop.D3D12_ROOT_PARAMETER[4];
        rps[0] = new D3D12VideoInterop.D3D12_ROOT_PARAMETER { ParameterType = D3D12VideoInterop.D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS, Constants = new D3D12VideoInterop.D3D12_ROOT_CONSTANTS { ShaderRegister = 0, Num32BitValues = 20 } };
        rps[1] = new D3D12VideoInterop.D3D12_ROOT_PARAMETER { ParameterType = D3D12VideoInterop.D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE, DescriptorTable = new D3D12VideoInterop.D3D12_ROOT_DESCRIPTOR_TABLE { NumDescriptorRanges = 1, pDescriptorRanges = (nint)(&rSrvY) } };
        rps[2] = new D3D12VideoInterop.D3D12_ROOT_PARAMETER { ParameterType = D3D12VideoInterop.D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE, DescriptorTable = new D3D12VideoInterop.D3D12_ROOT_DESCRIPTOR_TABLE { NumDescriptorRanges = 1, pDescriptorRanges = (nint)(&rSrvUv) } };
        rps[3] = new D3D12VideoInterop.D3D12_ROOT_PARAMETER { ParameterType = D3D12VideoInterop.D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE, DescriptorTable = new D3D12VideoInterop.D3D12_ROOT_DESCRIPTOR_TABLE { NumDescriptorRanges = 1, pDescriptorRanges = (nint)(&rUav) } };
        var rsDesc = new D3D12VideoInterop.D3D12_ROOT_SIGNATURE_DESC { NumParameters = 4, pParameters = (nint)rps };
        int hrRs = D3D12VideoInterop.D3D12SerializeRootSignature(&rsDesc, D3D12VideoInterop.D3D_ROOT_SIGNATURE_VERSION_1_0, out nint rsBlob, out nint rsErr);
        ComNative.ComRelease(rsErr);
        if (hrRs < 0 || rsBlob == 0) { error = $"D3D12SerializeRootSignature hr=0x{hrRs:X8}"; return false; }
        try
        {
            nint* rbv = *(nint**)rsBlob;
            nint rsPtr = ((delegate* unmanaged[Stdcall]<nint, nint>)rbv[3])(rsBlob);
            nuint rsSz = ((delegate* unmanaged[Stdcall]<nint, nuint>)rbv[4])(rsBlob);
            Guid rsIid = D3D12VideoInterop.RootSignatureIid;
            nint rs = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint, nuint, Guid*, nint*, int>)dv[16])(device, 0, rsPtr, rsSz, &rsIid, &rs);
            if (hr < 0) { error = $"CreateRootSignature hr=0x{hr:X8}"; return false; }
            rootSig = rs;
        }
        finally { ComNative.ComRelease(rsBlob); }

        if (!Nv12ToRgbaColorShader.TryCompileCs50(out nint csBlob, out string? compileErr))
        {
            ComNative.ComRelease(rootSig); rootSig = 0;
            error = compileErr;
            return false;
        }
        try
        {
            nint* cbv = *(nint**)csBlob;
            nint csPtr = ((delegate* unmanaged[Stdcall]<nint, nint>)cbv[3])(csBlob);
            nuint csSz = ((delegate* unmanaged[Stdcall]<nint, nuint>)cbv[4])(csBlob);
            var psoDesc = new D3D12VideoInterop.D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rootSig, CsBytecode = csPtr, CsBytecodeLength = csSz };
            Guid psoIid = D3D12VideoInterop.PipelineStateIid;
            nint pso = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_COMPUTE_PIPELINE_STATE_DESC*, Guid*, nint*, int>)dv[11])(device, &psoDesc, &psoIid, &pso);
            if (hr < 0) { ComNative.ComRelease(rootSig); rootSig = 0; error = $"CreateComputePipelineState hr=0x{hr:X8}"; return false; }
            csPso = pso;
            return true;
        }
        finally { ComNative.ComRelease(csBlob); }
    }
}
