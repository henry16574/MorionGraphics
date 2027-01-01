using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>
/// 零第三方相依 Windows Media Foundation 攝影機即時擷取來源。
/// 內部採用純 <see cref="System.Runtime.InteropServices.LibraryImportAttribute"/> 與 COM vtable 直呼（NativeAOT 相容），
/// 並提供 <c>protected virtual</c> Extract-and-Override 接縫供無攝影機環境單元測試使用。
/// </summary>
[SupportedOSPlatform("windows")]
public unsafe class WindowsMediaFoundationCameraSource : ICameraCaptureSource
{
    private readonly PixelFormat _defaultTargetFormat;
    private nint _sourceReader;
    private nint _mediaSource;
    private nint _videoProcAmp;
    private nint _cameraControl;
    private bool _mfStarted;
    private bool _comInitialized;
    private int _comInitThreadId = -1;
    private bool _inFinalizer;
    private byte[]? _bgraScratch;
    private int _disposed;

    /// <summary>開啟指定索引與選項之 Windows Media Foundation 攝影機裝置。</summary>
    public WindowsMediaFoundationCameraSource(int deviceIndex = 0, in CameraCaptureOptions options = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deviceIndex);
        _defaultTargetFormat = options.PreferredFormat;

        try
        {
            bool opened = OpenNativeCamera(
                deviceIndex,
                options.Width,
                options.Height,
                options.Fps,
                out int actualWidth,
                out int actualHeight,
                out double actualFps,
                out string deviceName);

            if (!opened || actualWidth <= 0 || actualHeight <= 0)
            {
                throw new InvalidOperationException($"Failed to open Media Foundation camera at index {deviceIndex}.");
            }

            Width = actualWidth;
            Height = actualHeight;
            Fps = actualFps;
            DeviceName = deviceName;
        }
        catch
        {
            _ = Interlocked.Exchange(ref _disposed, 1);
            CloseNativeCamera();
            throw;
        }
    }

    /// <inheritdoc />
    public string DeviceName { get; }

    /// <inheritdoc />
    public int Width { get; }

    /// <inheritdoc />
    public int Height { get; }

    /// <inheritdoc />
    public double Fps { get; }

    /// <inheritdoc />
    public PixelFormat NativeFormat => PixelFormat.Bgra8888;

    /// <inheritdoc />
    public bool IsOpened => Volatile.Read(ref _disposed) == 0;

    /// <summary>列舉目前系統所有可用之 Media Foundation 視訊擷取裝置。</summary>
    public static CameraDeviceInfo[] EnumerateDevices()
    {
        bool comInit = MediaFoundationNativeInterop.EnsureComInitialized();
        bool mfStarted = false;
        nint attrs = 0;
        nint ppActivates = 0;
        uint count = 0;
        try
        {
            if (MediaFoundationNativeInterop.MFStartup(MediaFoundationNativeInterop.MfVersion, MediaFoundationNativeInterop.MfStartupLite) < 0)
            {
                return [];
            }
            mfStarted = true;

            if (MediaFoundationNativeInterop.MFCreateAttributes(out attrs, 1) < 0 || attrs == 0)
            {
                return [];
            }

            if (MediaFoundationNativeInterop.AttrSetGuid(
                attrs,
                in MediaFoundationNativeInterop.MfDevSourceAttrSourceType,
                in MediaFoundationNativeInterop.MfDevSourceAttrSourceTypeVidCap) < 0)
            {
                return [];
            }

            if (MediaFoundationNativeInterop.MFEnumDeviceSources(attrs, out ppActivates, out count) < 0 ||
                ppActivates == 0 || count == 0)
            {
                return [];
            }

            var result = new CameraDeviceInfo[count];
            nint* arr = (nint*)ppActivates;
            for (uint i = 0; i < count; i++)
            {
                nint activate = arr[i];
                string friendly = MediaFoundationNativeInterop.AttrGetString(activate, in MediaFoundationNativeInterop.MfDevSourceAttrFriendlyName);
                string link = MediaFoundationNativeInterop.AttrGetString(activate, in MediaFoundationNativeInterop.MfDevSourceAttrSymbolicLink);
                result[i] = new CameraDeviceInfo((int)i, friendly, link);
            }
            return result;
        }
        finally
        {
            if (ppActivates != 0)
            {
                nint* arr = (nint*)ppActivates;
                for (uint i = 0; i < count; i++)
                {
                    MediaFoundationNativeInterop.ComRelease(arr[i]);
                }
                MediaFoundationNativeInterop.CoTaskMemFree(ppActivates);
            }
            MediaFoundationNativeInterop.ComRelease(attrs);
            if (mfStarted)
            {
                _ = MediaFoundationNativeInterop.MFShutdown();
            }
            if (comInit)
            {
                MediaFoundationNativeInterop.CoUninitialize();
            }
        }
    }

    /// <inheritdoc />
    public bool TryReadFramePixmapInto(
        Span<byte> destination,
        out PixmapInfo info,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0)
    {
        info = default;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        PixelFormat effectiveTarget = targetFormat ?? _defaultTargetFormat;
        PixmapInfo dstInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, effectiveTarget);
        if (!CameraPixelHelper.TryValidateDestination(in dstInfo, destinationRowBytes, destination.Length, out int dstStride))
        {
            return false;
        }

        if (effectiveTarget == PixelFormat.Bgra8888 && dstStride == dstInfo.MinimumRowBytes)
        {
            if (!ReadNativeBgraFrame(destination[..checked(dstStride * Height)]))
            {
                return false;
            }

            info = dstInfo;
            return true;
        }

        int scratchBytes = checked(Width * Height * 4);
        if (!CameraPixelHelper.TryEnsureBuffer(ref _bgraScratch, scratchBytes))
        {
            return false;
        }

        Span<byte> scratch = _bgraScratch!.AsSpan(0, scratchBytes);
        if (!ReadNativeBgraFrame(scratch))
        {
            return false;
        }

        PixmapInfo srcInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, PixelFormat.Bgra8888);
        CameraPixelHelper.ConvertScratchToDestination(scratch, in srcInfo, destination, in dstInfo, dstStride);
        info = dstInfo;
        return true;
    }

    /// <inheritdoc />
    public bool TryGetProperty(CameraProperty property, out double value)
    {
        value = 0.0;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        return TryGetNativeProperty(property, out value);
    }

    /// <inheritdoc />
    public bool TrySetProperty(CameraProperty property, double value)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(value))
        {
            return false;
        }

        return TrySetNativeProperty(property, value);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Finalizer 備援釋放原生 Media Foundation 物件。</summary>
    ~WindowsMediaFoundationCameraSource() => Dispose(disposing: false);

    /// <summary>釋放託管與非託管資源（遵循標準 Dispose 模式，確保冪等）。</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing)
        {
            _bgraScratch = null;
            CloseNativeCamera();
        }
        else if (!Environment.HasShutdownStarted)
        {
            _inFinalizer = true;
            CloseNativeCamera();
        }
    }

    /// <summary>開啟原生 Media Foundation 攝影機裝置（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool OpenNativeCamera(
        int deviceIndex,
        int desiredWidth,
        int desiredHeight,
        double desiredFps,
        out int actualWidth,
        out int actualHeight,
        out double actualFps,
        out string deviceName)
    {
        actualWidth = 0;
        actualHeight = 0;
        actualFps = 0.0;
        deviceName = string.Empty;

        _comInitialized = MediaFoundationNativeInterop.EnsureComInitialized();
        _comInitThreadId = _comInitialized ? Environment.CurrentManagedThreadId : -1;
        if (MediaFoundationNativeInterop.MFStartup(MediaFoundationNativeInterop.MfVersion, MediaFoundationNativeInterop.MfStartupLite) < 0)
        {
            CloseNativeCamera();
            return false;
        }
        _mfStarted = true;

        nint enumAttrs = 0;
        nint ppActivates = 0;
        uint count = 0;
        nint readerAttrs = 0;
        nint mediaType = 0;
        nint curType = 0;
        try
        {
            if (MediaFoundationNativeInterop.MFCreateAttributes(out enumAttrs, 1) < 0 || enumAttrs == 0) goto Fail;
            if (MediaFoundationNativeInterop.AttrSetGuid(enumAttrs, in MediaFoundationNativeInterop.MfDevSourceAttrSourceType, in MediaFoundationNativeInterop.MfDevSourceAttrSourceTypeVidCap) < 0) goto Fail;
            if (MediaFoundationNativeInterop.MFEnumDeviceSources(enumAttrs, out ppActivates, out count) < 0 || ppActivates == 0 || (uint)deviceIndex >= count) goto Fail;

            nint activate = ((nint*)ppActivates)[deviceIndex];
            deviceName = MediaFoundationNativeInterop.AttrGetString(activate, in MediaFoundationNativeInterop.MfDevSourceAttrFriendlyName);
            if (MediaFoundationNativeInterop.ActivateObject(activate, in MediaFoundationNativeInterop.IidImfMediaSource, out _mediaSource) < 0 || _mediaSource == 0) goto Fail;

            // Optional property control interfaces (failure is non-fatal).
            _ = MediaFoundationNativeInterop.QueryInterface(_mediaSource, in MediaFoundationNativeInterop.IidIamVideoProcAmp, out _videoProcAmp);
            _ = MediaFoundationNativeInterop.QueryInterface(_mediaSource, in MediaFoundationNativeInterop.IidIamCameraControl, out _cameraControl);

            if (MediaFoundationNativeInterop.MFCreateAttributes(out readerAttrs, 1) < 0 || readerAttrs == 0) goto Fail;
            _ = MediaFoundationNativeInterop.AttrSetUInt32(readerAttrs, in MediaFoundationNativeInterop.MfSourceReaderEnableVideoProcessing, 1u);
            if (MediaFoundationNativeInterop.MFCreateSourceReaderFromMediaSource(_mediaSource, readerAttrs, out _sourceReader) < 0 || _sourceReader == 0) goto Fail;

            if (MediaFoundationNativeInterop.MFCreateMediaType(out mediaType) < 0 || mediaType == 0) goto Fail;
            _ = MediaFoundationNativeInterop.AttrSetGuid(mediaType, in MediaFoundationNativeInterop.MfMtMajorType, in MediaFoundationNativeInterop.MfMediaTypeVideo);
            _ = MediaFoundationNativeInterop.AttrSetGuid(mediaType, in MediaFoundationNativeInterop.MfMtSubtype, in MediaFoundationNativeInterop.MfVideoFormatRgb32);
            if (desiredWidth > 0 && desiredHeight > 0)
            {
                ulong size = ((ulong)(uint)desiredWidth << 32) | (uint)desiredHeight;
                _ = MediaFoundationNativeInterop.AttrSetUInt64(mediaType, in MediaFoundationNativeInterop.MfMtFrameSize, size);
            }
            if (double.IsFinite(desiredFps) && desiredFps > 0.0)
            {
                ulong rate = ((ulong)(uint)Math.Clamp(Math.Round(desiredFps), 1.0, uint.MaxValue) << 32) | 1u;
                _ = MediaFoundationNativeInterop.AttrSetUInt64(mediaType, in MediaFoundationNativeInterop.MfMtFrameRate, rate);
            }
            if (MediaFoundationNativeInterop.ReaderSetCurrentMediaType(_sourceReader, MediaFoundationNativeInterop.MfSourceReaderFirstVideoStream, mediaType) < 0) goto Fail;

            if (MediaFoundationNativeInterop.ReaderGetCurrentMediaType(_sourceReader, MediaFoundationNativeInterop.MfSourceReaderFirstVideoStream, out curType) < 0 || curType == 0) goto Fail;
            if (MediaFoundationNativeInterop.AttrGetUInt64(curType, in MediaFoundationNativeInterop.MfMtFrameSize, out ulong actualSize) < 0) goto Fail;
            actualWidth = (int)(actualSize >> 32);
            actualHeight = (int)(actualSize & 0xFFFFFFFFUL);
            if (MediaFoundationNativeInterop.AttrGetUInt64(curType, in MediaFoundationNativeInterop.MfMtFrameRate, out ulong actualRate) >= 0)
            {
                uint num = (uint)(actualRate >> 32);
                uint den = (uint)(actualRate & 0xFFFFFFFFUL);
                actualFps = den > 0 ? (double)num / den : 30.0;
            }
            else
            {
                actualFps = 30.0;
            }

            if (actualWidth <= 0 || actualHeight <= 0) goto Fail;
            return true;
        }
        catch
        {
            goto Fail;
        }
        finally
        {
            MediaFoundationNativeInterop.ComRelease(curType);
            MediaFoundationNativeInterop.ComRelease(mediaType);
            MediaFoundationNativeInterop.ComRelease(readerAttrs);
            if (ppActivates != 0)
            {
                nint* arr = (nint*)ppActivates;
                for (uint i = 0; i < count; i++)
                {
                    MediaFoundationNativeInterop.ComRelease(arr[i]);
                }
                MediaFoundationNativeInterop.CoTaskMemFree(ppActivates);
            }
            MediaFoundationNativeInterop.ComRelease(enumAttrs);
        }

    Fail:
        CloseNativeCamera();
        return false;
    }

    /// <summary>從原生 Media Foundation Reader 讀取一幀 BGRA32 影格（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool ReadNativeBgraFrame(Span<byte> destinationBgra)
    {
        if (_sourceReader == 0)
        {
            return false;
        }

        nint sample = 0;
        nint buffer = 0;
        bool locked = false;
        try
        {
            if (MediaFoundationNativeInterop.ReaderReadSample(_sourceReader, MediaFoundationNativeInterop.MfSourceReaderFirstVideoStream, out _, out _, out sample) < 0 || sample == 0)
            {
                return false;
            }
            if (MediaFoundationNativeInterop.SampleConvertToContiguousBuffer(sample, out buffer) < 0 || buffer == 0)
            {
                return false;
            }
            if (MediaFoundationNativeInterop.BufferLock(buffer, out nint pData, out _, out uint curLen) < 0 || pData == 0)
            {
                return false;
            }
            locked = true;

            long minBytesLong = (long)Width * Height * 4L;
            if (minBytesLong <= 0 || minBytesLong > destinationBgra.Length || curLen < (ulong)minBytesLong)
            {
                return false;
            }

            new ReadOnlySpan<byte>((void*)pData, (int)minBytesLong).CopyTo(destinationBgra);
            return true;
        }
        finally
        {
            if (locked && buffer != 0)
            {
                _ = MediaFoundationNativeInterop.BufferUnlock(buffer);
            }
            MediaFoundationNativeInterop.ComRelease(buffer);
            MediaFoundationNativeInterop.ComRelease(sample);
        }
    }

    /// <summary>透過 IAMVideoProcAmp / IAMCameraControl 讀取攝影機屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TryGetNativeProperty(CameraProperty property, out double value)
    {
        value = 0.0;
        if (!TryMapProperty(property, out bool isCameraControl, out int nativeId, out bool isAutoFlag))
        {
            return false;
        }

        nint control = isCameraControl ? _cameraControl : _videoProcAmp;
        if (control == 0)
        {
            return false;
        }

        if (MediaFoundationNativeInterop.ControlGet(control, nativeId, out int rawVal, out int flags) < 0)
        {
            return false;
        }

        value = isAutoFlag
            ? ((flags & MediaFoundationNativeInterop.ControlFlagAuto) != 0 ? 1.0 : 0.0)
            : rawVal;
        return true;
    }

    /// <summary>透過 IAMVideoProcAmp / IAMCameraControl 設定攝影機屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TrySetNativeProperty(CameraProperty property, double value)
    {
        if (!TryMapProperty(property, out bool isCameraControl, out int nativeId, out bool isAutoFlag))
        {
            return false;
        }

        nint control = isCameraControl ? _cameraControl : _videoProcAmp;
        if (control == 0)
        {
            return false;
        }

        if (isAutoFlag)
        {
            int curVal = 0;
            _ = MediaFoundationNativeInterop.ControlGet(control, nativeId, out curVal, out _);
            int modeFlag = value > 0.5 ? MediaFoundationNativeInterop.ControlFlagAuto : MediaFoundationNativeInterop.ControlFlagManual;
            return MediaFoundationNativeInterop.ControlSet(control, nativeId, curVal, modeFlag) >= 0;
        }

        int clamped = (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);
        return MediaFoundationNativeInterop.ControlSet(control, nativeId, clamped, MediaFoundationNativeInterop.ControlFlagManual) >= 0;
    }

    /// <summary>關閉原生 Media Foundation 物件並平衡 <c>MFShutdown</c> 與 <c>CoUninitialize</c>（Extract-and-Override 測試接縫）。</summary>
    protected virtual void CloseNativeCamera()
    {
        MediaFoundationNativeInterop.ComRelease(_cameraControl);
        _cameraControl = 0;
        MediaFoundationNativeInterop.ComRelease(_videoProcAmp);
        _videoProcAmp = 0;
        MediaFoundationNativeInterop.ComRelease(_sourceReader);
        _sourceReader = 0;
        MediaFoundationNativeInterop.ComRelease(_mediaSource);
        _mediaSource = 0;

        if (_mfStarted)
        {
            _mfStarted = false;
            _ = MediaFoundationNativeInterop.MFShutdown();
        }

        if (_comInitialized)
        {
            bool shouldUninit = ShouldCallCoUninitialize(_comInitialized, _comInitThreadId, Environment.CurrentManagedThreadId, _inFinalizer);
            _comInitialized = false;
            _comInitThreadId = -1;
            if (shouldUninit)
            {
                MediaFoundationNativeInterop.CoUninitialize();
            }
        }
    }

    internal static bool ShouldCallCoUninitialize(bool comInitialized, int comInitThreadId, int currentThreadId, bool inFinalizer) =>
        comInitialized && !inFinalizer && comInitThreadId > 0 && currentThreadId == comInitThreadId;

    private static bool TryMapProperty(CameraProperty property, out bool isCameraControl, out int nativeId, out bool isAutoFlag)
    {
        isAutoFlag = false;
        switch (property)
        {
            case CameraProperty.Brightness:
                isCameraControl = false;
                nativeId = MediaFoundationNativeInterop.VideoProcAmpBrightness;
                return true;
            case CameraProperty.Contrast:
                isCameraControl = false;
                nativeId = MediaFoundationNativeInterop.VideoProcAmpContrast;
                return true;
            case CameraProperty.Saturation:
                isCameraControl = false;
                nativeId = MediaFoundationNativeInterop.VideoProcAmpSaturation;
                return true;
            case CameraProperty.WhiteBalance:
                isCameraControl = false;
                nativeId = MediaFoundationNativeInterop.VideoProcAmpWhiteBalance;
                return true;
            case CameraProperty.Gain:
                isCameraControl = false;
                nativeId = MediaFoundationNativeInterop.VideoProcAmpGain;
                return true;
            case CameraProperty.Exposure:
                isCameraControl = true;
                nativeId = MediaFoundationNativeInterop.CameraControlExposure;
                return true;
            case CameraProperty.AutoExposure:
                isCameraControl = true;
                nativeId = MediaFoundationNativeInterop.CameraControlExposure;
                isAutoFlag = true;
                return true;
            case CameraProperty.Focus:
                isCameraControl = true;
                nativeId = MediaFoundationNativeInterop.CameraControlFocus;
                return true;
            case CameraProperty.AutoFocus:
                isCameraControl = true;
                nativeId = MediaFoundationNativeInterop.CameraControlFocus;
                isAutoFlag = true;
                return true;
            case CameraProperty.Zoom:
                isCameraControl = true;
                nativeId = MediaFoundationNativeInterop.CameraControlZoom;
                return true;
            default:
                isCameraControl = false;
                nativeId = 0;
                return false;
        }
    }
}
