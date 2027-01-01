using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// 管理硬體視訊編解碼共用之 CUDA <c>CUcontext</c>（支援參考計數之惰性主上下文或非擁有式外部上下文掛載）。
/// </summary>
public sealed unsafe class CudaSharedVideoContext : IDisposable
{
    private static readonly Lock SharedLock = new();
    private static CudaSharedVideoContext? s_shared;
    private static int s_sharedRefCount;

    private readonly CudaVideoDriverApi? _api;
    private readonly int _deviceOrdinal;
    private readonly bool _ownsContext;
    private readonly Lock _sync = new();
    private nint _context;
    private int _disposed;

    private CudaSharedVideoContext(CudaVideoDriverApi? api, int deviceOrdinal, nint context, bool ownsContext)
    {
        _api = api;
        _deviceOrdinal = deviceOrdinal;
        _context = context;
        _ownsContext = ownsContext;
    }

    /// <summary>底層 CUDA Driver 上下文控制代碼。</summary>
    public nint Context => Volatile.Read(ref _context);

    /// <summary>本實例是否擁有並負責釋放主上下文。</summary>
    public bool OwnsContext => _ownsContext;

    /// <summary>是否已完成釋放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>目前鎖定物件，供同一上下文之編解碼作業序列化 <c>cuCtxSetCurrent</c>。</summary>
    internal Lock SyncLock => _sync;

    /// <summary>CUDA Driver API 函式表（若僅於單元測試以模擬橋接使用則可能為 <c>null</c>）。</summary>
    internal CudaVideoDriverApi? DriverApi => _api;

    /// <summary>
    /// 附掛呼叫端既有的外部 <c>CUcontext</c>（不接管生命週期，避免重複 <c>PrimaryCtxRelease</c>）。
    /// </summary>
    public static CudaSharedVideoContext FromExternalContext(nint cudaContext)
    {
        if (cudaContext == 0)
            throw new ArgumentException("External CUDA context handle must be non-zero.", nameof(cudaContext));
        _ = CudaVideoDriverApi.TryLoad(out CudaVideoDriverApi? api);
        return new CudaSharedVideoContext(api, deviceOrdinal: -1, context: cudaContext, ownsContext: false);
    }

    /// <summary>供無實體 GPU 單元測試建立不綁定 Driver API 之外部上下文包裝。</summary>
    internal static CudaSharedVideoContext FromExternalContextForTest(nint cudaContext) =>
        new(api: null, deviceOrdinal: -1, context: cudaContext, ownsContext: false);

    /// <summary>
    /// 嘗試取得或遞增參考計數之共用 CUDA 主上下文（預設裝置 0）；若驅動或硬體不可用則回傳 <c>false</c>。
    /// </summary>
    public static bool TryAcquireShared(int deviceIndex, [NotNullWhen(true)] out CudaSharedVideoContext? context)
    {
        context = null;
        if (!CudaVideoFeatureSwitches.EnableCudaVideo || deviceIndex < 0) return false;
        if (!CudaVideoDriverApi.TryLoad(out CudaVideoDriverApi? api)) return false;

        lock (SharedLock)
        {
            if (deviceIndex == 0 && s_shared is not null && !s_shared.IsDisposed)
            {
                s_sharedRefCount++;
                context = s_shared;
                return true;
            }

            if (api.CuInit(0u) != CudaVideoDriverApi.CudaSuccess) return false;
            int count = 0;
            if (api.CuDeviceGetCount(&count) != CudaVideoDriverApi.CudaSuccess || deviceIndex >= count) return false;
            int dev = 0;
            if (api.CuDeviceGet(&dev, deviceIndex) != CudaVideoDriverApi.CudaSuccess) return false;
            nint ctx = 0;
            if (api.CuDevicePrimaryCtxRetain(&ctx, dev) != CudaVideoDriverApi.CudaSuccess || ctx == 0) return false;

            var created = new CudaSharedVideoContext(api, dev, ctx, ownsContext: true);
            if (deviceIndex == 0)
            {
                s_shared = created;
                s_sharedRefCount = 1;
            }
            context = created;
            return true;
        }
    }

    /// <summary>將目前上下文設為呼叫執行緒的現用 CUDA 上下文。</summary>
    internal bool MakeCurrent()
    {
        nint ctx = Volatile.Read(ref _context);
        return _api is not null && ctx != 0 && _api.CuCtxSetCurrent(ctx) == CudaVideoDriverApi.CudaSuccess;
    }

    /// <summary>釋放上下文引用；若為共用主上下文則於參考計數歸零時解除保留。</summary>
    public void Dispose()
    {
        if (!_ownsContext)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref _context, 0);
            }
            return;
        }

        lock (SharedLock)
        {
            if (ReferenceEquals(this, s_shared))
            {
                if (s_sharedRefCount > 1)
                {
                    s_sharedRefCount--;
                    return;
                }
                s_shared = null;
                s_sharedRefCount = 0;
            }
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        nint ctx = Interlocked.Exchange(ref _context, 0);
        if (_api is not null && ctx != 0 && _deviceOrdinal >= 0)
        {
            _ = _api.CuDevicePrimaryCtxRelease(_deviceOrdinal);
        }
    }
}
