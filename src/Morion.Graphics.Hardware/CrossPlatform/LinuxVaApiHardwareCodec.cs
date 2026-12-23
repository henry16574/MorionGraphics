using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux VA-API (<c>libva.so.2</c> + <c>libva-drm.so.2</c> DRM Render Node) 硬體影像編解碼探測提供者：
/// 執行期探測 <c>vaInitialize</c> / <c>vaQueryConfigProfiles</c> 取得 JPEG Baseline / HEVC Main / AV1 Profile0 解碼 Profile，
/// 並以 <c>vaCreateConfig</c> + <c>vaCreateSurfaces</c> + <c>vaCreateContext</c> 驗證可建立解碼 Context。
/// <b>目前不提交位元流</b>：<see cref="TryDecode"/> 在 Context 驗證通過後回報 <c>LINUX_VAAPI_BITSTREAM_FALLBACK_TO_SOFTWARE</c>，
/// 實際解碼由 <see cref="LinuxNativeImageCodec"/> 或純託管軟體管線完成；<see cref="TryEncode"/> 恆回報 <c>LINUX_VAAPI_ENCODE_SOFTWARE_FALLBACK</c>。
/// 已於 WSL2 Ubuntu-24.04 實測：<c>vaInitialize</c> 對 Mesa <c>d3d12_drv_video.so</c> 回傳失敗，故該環境 <see cref="IsAvailable"/> 為 false。
/// 保留 <c>protected virtual</c> Seam 以便於跨平台單元測試隔離驗證。
/// </summary>
[SupportedOSPlatform("linux")]
public unsafe partial class LinuxVaApiHardwareCodec : IHardwareImageCodec
{
    private const string LibVa = "libva.so.2";
    private const string LibVaDrm = "libva-drm.so.2";

    internal const int VAProfileJPEGBaseline = 14;
    internal const int VAProfileHEVCMain = 17;
    internal const int VAProfileAV1Profile0 = 32;

    private bool? _available;
    private int[] _supportedProfiles = [];
    private readonly Lock _contextProbeLock = new();
    private readonly Dictionary<int, bool> _verifiedContexts = new();

    public string BackendName => "Linux.VAAPI.DRM";

    public bool IsAvailable
    {
        get
        {
            if (!IsLinuxPlatform()) return false;
            if (_available.HasValue) return _available.Value;
            _available = TryProbeVaApiProfiles(out int[] profiles);
            _supportedProfiles = profiles;
            return _available.Value;
        }
    }

    public IReadOnlyList<int> SupportedProfiles => _supportedProfiles;

    /// <summary>最近一次真實 VA-API 探測失敗之原因（成功或尚未探測時為 null）。</summary>
    public string? ProbeDiagnostic { get; private set; }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!IsAvailable || encodedBytes.IsEmpty)
        {
            error = "LINUX_VAAPI_UNAVAILABLE";
            return false;
        }

        ImageFormat fmt = ImageCodec.DetectFormat(encodedBytes);
        if (fmt is not (ImageFormat.Jpeg or ImageFormat.Avif or ImageFormat.Heif))
        {
            error = $"LINUX_VAAPI_UNSUPPORTED_FORMAT: {fmt}";
            return false;
        }

        return TryDecodeWithVaApiSurface(encodedBytes, fmt, in options, out image, out error);
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        if (TryDecode(encodedBytes, in options, out RgbaImage? single, out error))
        {
            animated = new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)]);
            return true;
        }
        animated = null;
        return false;
    }

    public bool TryEncode(
        RgbaImage image,
        ImageFormat format,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        if (!IsAvailable)
        {
            error = "LINUX_VAAPI_UNAVAILABLE";
            return false;
        }

        _ = image;
        _ = format;
        _ = options;
        error = "LINUX_VAAPI_ENCODE_SOFTWARE_FALLBACK";
        return false;
    }

    /// <summary>偵測是否運行於 Linux 平台（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool IsLinuxPlatform() => OperatingSystem.IsLinux() && !AndroidHostEnvironment.IsAndroidBionicHost();

    /// <summary>探測 <c>/dev/dri/renderD128</c> 與 VA-API 硬體解碼 Profile（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TryProbeVaApiProfiles(out int[] profiles)
    {
        profiles = [];
        SafeFileHandle? drmHandle = null;
        nint vaDpy = 0;
        try
        {
            if (!NativeLibrary.TryLoad(LibVa, out _) || !NativeLibrary.TryLoad(LibVaDrm, out _))
            {
                ProbeDiagnostic = "LIBVA_NOT_INSTALLED";
                return false;
            }

            drmHandle = TryOpenDrmRenderNode();
            if (drmHandle is null || drmHandle.IsInvalid)
            {
                ProbeDiagnostic = "DRM_RENDER_NODE_UNAVAILABLE";
                return false;
            }

            vaDpy = vaGetDisplayDRM(checked((int)drmHandle.DangerousGetHandle()));
            if (vaDpy == 0)
            {
                ProbeDiagnostic = "VA_DISPLAY_UNAVAILABLE";
                return false;
            }

            int initStatus = vaInitialize(vaDpy, out _, out _);
            if (initStatus != 0)
            {
                ProbeDiagnostic = $"VA_INITIALIZE_FAILED: VAStatus={initStatus}";
                return false;
            }

            int capacity = Math.Clamp(vaMaxNumProfiles(vaDpy), 1, 256);
            int[] buf = new int[capacity];
            fixed (int* pBuf = buf)
            {
                if (vaQueryConfigProfiles(vaDpy, pBuf, out int count) != 0 || count <= 0)
                {
                    ProbeDiagnostic = "VA_QUERY_PROFILES_FAILED";
                    return false;
                }
                profiles = buf[..Math.Min(count, buf.Length)];
                ProbeDiagnostic = null;
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            ProbeDiagnostic = $"VA_PROBE_EXCEPTION: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            if (vaDpy != 0) _ = vaTerminate(vaDpy);
            drmHandle?.Dispose();
        }
    }

    /// <summary>使用 VA-API 配置／Surface／Context 驗證硬體支援之格式；目前不提交位元流，必定觸發純軟體／原生函式庫回退。</summary>
    protected virtual bool TryDecodeWithVaApiSurface(
        ReadOnlySpan<byte> encodedBytes,
        ImageFormat format,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        int requiredProfile = format switch
        {
            ImageFormat.Jpeg => VAProfileJPEGBaseline,
            ImageFormat.Heif => VAProfileHEVCMain,
            ImageFormat.Avif => VAProfileAV1Profile0,
            _ => -1
        };

        bool hasProfile = false;
        for (int i = 0; i < _supportedProfiles.Length; i++)
        {
            if (_supportedProfiles[i] == requiredProfile)
            {
                hasProfile = true;
                break;
            }
        }
        if (!hasProfile)
        {
            error = $"LINUX_VAAPI_PROFILE_UNSUPPORTED: {format}";
            return false;
        }

        // 若實際執行於 Linux VA-API 環境，確認能成功建立 VAConfig 與 Surface（依 Profile 快取探測結果）
        if (IsLinuxPlatform())
        {
            bool ctxOk;
            lock (_contextProbeLock)
            {
                if (!_verifiedContexts.TryGetValue(requiredProfile, out ctxOk))
                {
                    ctxOk = TryVerifyVaContextCreation(requiredProfile);
                    _verifiedContexts[requiredProfile] = ctxOk;
                }
            }
            if (!ctxOk)
            {
                error = "LINUX_VAAPI_CONTEXT_FAILED";
                return false;
            }
        }

        _ = encodedBytes;
        _ = options;
        error = "LINUX_VAAPI_BITSTREAM_FALLBACK_TO_SOFTWARE";
        return false;
    }

    private static SafeFileHandle? TryOpenDrmRenderNode()
    {
        try
        {
            return File.OpenHandle("/dev/dri/renderD128", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryVerifyVaContextCreation(int profile)
    {
        using SafeFileHandle? drmHandle = TryOpenDrmRenderNode();
        if (drmHandle is null || drmHandle.IsInvalid) return false;
        nint dpy = 0;
        uint configId = 0, surfaceId = 0, contextId = 0;
        try
        {
            dpy = vaGetDisplayDRM(checked((int)drmHandle.DangerousGetHandle()));
            if (dpy == 0 || vaInitialize(dpy, out _, out _) != 0) return false;
            if (vaCreateConfig(dpy, profile, 1 /* VAEntrypointVLD */, null, 0, &configId) != 0) return false;
            if (vaCreateSurfaces(dpy, 0x00000001 /* VA_RT_FORMAT_YUV420 */, 64, 64, &surfaceId, 1, null, 0) != 0) return false;
            if (vaCreateContext(dpy, configId, 64, 64, 1, &surfaceId, 1, &contextId) != 0) return false;
            return contextId != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            if (dpy != 0)
            {
                if (contextId != 0) _ = vaDestroyContext(dpy, contextId);
                if (surfaceId != 0) _ = vaDestroySurfaces(dpy, &surfaceId, 1);
                if (configId != 0) _ = vaDestroyConfig(dpy, configId);
                _ = vaTerminate(dpy);
            }
        }
    }

    [LibraryImport(LibVaDrm)]
    private static partial nint vaGetDisplayDRM(int fd);

    [LibraryImport(LibVa)]
    private static partial int vaInitialize(nint dpy, out int majorVersion, out int minorVersion);

    [LibraryImport(LibVa)]
    private static partial int vaTerminate(nint dpy);

    [LibraryImport(LibVa)]
    private static partial int vaMaxNumProfiles(nint dpy);

    [LibraryImport(LibVa)]
    private static partial int vaQueryConfigProfiles(nint dpy, int* profileList, out int numProfiles);

    [LibraryImport(LibVa)]
    private static partial int vaCreateConfig(nint dpy, int profile, int entrypoint, void* attribList, int numAttribs, uint* configId);

    [LibraryImport(LibVa)]
    private static partial int vaDestroyConfig(nint dpy, uint configId);

    [LibraryImport(LibVa)]
    private static partial int vaCreateSurfaces(nint dpy, uint format, uint width, uint height, uint* surfaces, uint numSurfaces, void* attribList, uint numAttribs);

    [LibraryImport(LibVa)]
    private static partial int vaDestroySurfaces(nint dpy, uint* surfaces, int numSurfaces);

    [LibraryImport(LibVa)]
    private static partial int vaCreateContext(nint dpy, uint configId, int pictureWidth, int pictureHeight, int flag, uint* renderTargets, int numRenderTargets, uint* context);

    [LibraryImport(LibVa)]
    private static partial int vaDestroyContext(nint dpy, uint context);
}
