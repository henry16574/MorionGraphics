using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Capture;

/// <summary>Android Camera2 <c>YUV_420_888</c> 三平面影格視圖與跨距資訊（支援平面 I420 與半平面 NV12/NV21）。</summary>
public readonly record struct AndroidYuv420Frame(
    int Width,
    int Height,
    byte[] YPlane,
    int YRowStride,
    byte[] UPlane,
    int URowStride,
    int UPixelStride,
    byte[] VPlane,
    int VRowStride,
    int VPixelStride,
    int YLen,
    int ULen,
    int VLen);

/// <summary>Android Camera2 原生橋接介面，供跨平台單元測試透過 NSubstitute 模擬隔離。</summary>
public interface IAndroidCamera2NativeBridge : IDisposable
{
    /// <summary>列舉目前 Android 裝置可用之 Camera2 攝影機清單。</summary>
    CameraDeviceInfo[] EnumerateDevices();

    /// <summary>嘗試開啟指定索引之 Camera2 裝置並協商解析度與影格率。</summary>
    bool TryOpen(
        int deviceIndex,
        int desiredWidth,
        int desiredHeight,
        double desiredFps,
        out int actualWidth,
        out int actualHeight,
        out double actualFps,
        out string deviceName);

    /// <summary>
    /// 嘗試讀取一幀 <c>YUV_420_888</c> 影像並寫入呼叫端預配之 <paramref name="yBuffer"/>、
    /// <paramref name="uBuffer"/>、<paramref name="vBuffer"/>（穩態零託管配置）。
    /// </summary>
    bool TryReadFrameYuv420(byte[] yBuffer, byte[] uBuffer, byte[] vBuffer, out AndroidYuv420Frame frame);

    /// <summary>嘗試讀取指定攝影機屬性值。</summary>
    bool TryGetProperty(CameraProperty property, out double value);

    /// <summary>嘗試設定指定攝影機屬性值。</summary>
    bool TrySetProperty(CameraProperty property, double value);

    /// <summary>關閉目前開啟之原生 Camera2 裝置與影像讀取器。</summary>
    void Close();
}

/// <summary>
/// 零第三方相依 Android Camera2 NDK 橋接實作（純 <see cref="LibraryImportAttribute"/> 呼叫
/// <c>libcamera2ndk.so</c> 與 <c>libmediandk.so</c>，NativeAOT 相容）。
/// </summary>
[SupportedOSPlatform("android")]
internal sealed unsafe partial class AndroidCamera2NativeBridge : IAndroidCamera2NativeBridge
{
    private const string LibCamera2Ndk = "libcamera2ndk.so";
    private const string LibMediaNdk = "libmediandk.so";
    private const int AcameraOk = 0;
    private const int AmediaOk = 0;
    private const int AimageFormatYuv420888 = 0x23;
    private const int DefaultMaxImages = 2;

    private static readonly Lock LibraryLoadLock = new();
    private static int s_librariesLoaded;
    private static int s_librariesAvailable;

    private nint _manager;
    private nint _device;
    private nint _imageReader;
    private nint _window;
    private int _width;
    private int _height;
    private int _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct ACameraIdList
    {
        public int NumCameras;
        public byte** CameraIds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACameraDeviceStateCallbacks
    {
        public void* Context;
        public delegate* unmanaged[Cdecl]<void*, nint, void> OnDisconnected;
        public delegate* unmanaged[Cdecl]<void*, nint, int, void> OnError;
    }

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraManager_create")]
    private static partial nint ACameraManagerCreate();

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraManager_delete")]
    private static partial void ACameraManagerDelete(nint manager);

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraManager_getCameraIdList")]
    private static partial int ACameraManagerGetCameraIdList(nint manager, out ACameraIdList* cameraIdList);

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraManager_deleteCameraIdList")]
    private static partial void ACameraManagerDeleteCameraIdList(ACameraIdList* cameraIdList);

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraManager_openCamera")]
    private static partial int ACameraManagerOpenCamera(
        nint manager,
        byte* cameraId,
        ACameraDeviceStateCallbacks* callback,
        out nint device);

    [LibraryImport(LibCamera2Ndk, EntryPoint = "ACameraDevice_close")]
    private static partial int ACameraDeviceClose(nint device);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImageReader_new")]
    private static partial int AImageReaderNew(
        int width,
        int height,
        int format,
        int maxImages,
        out nint reader);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImageReader_delete")]
    private static partial void AImageReaderDelete(nint reader);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImageReader_getWindow")]
    private static partial int AImageReaderGetWindow(nint reader, out nint window);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImageReader_acquireLatestImage")]
    private static partial int AImageReaderAcquireLatestImage(nint reader, out nint image);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_delete")]
    private static partial void AImageDelete(nint image);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_getWidth")]
    private static partial int AImageGetWidth(nint image, out int width);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_getHeight")]
    private static partial int AImageGetHeight(nint image, out int height);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_getPlaneData")]
    private static partial int AImageGetPlaneData(nint image, int planeIdx, out byte* data, out int dataLength);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_getPlaneRowStride")]
    private static partial int AImageGetPlaneRowStride(nint image, int planeIdx, out int rowStride);

    [LibraryImport(LibMediaNdk, EntryPoint = "AImage_getPlanePixelStride")]
    private static partial int AImageGetPlanePixelStride(nint image, int planeIdx, out int pixelStride);

    /// <inheritdoc />
    public CameraDeviceInfo[] EnumerateDevices()
    {
        if (!EnsureLibrariesLoaded())
        {
            return [];
        }

        nint manager = ACameraManagerCreate();
        if (manager == 0)
        {
            return [];
        }

        try
        {
            ACameraIdList* idList = null;
            if (ACameraManagerGetCameraIdList(manager, out idList) != AcameraOk || idList is null)
            {
                return [];
            }

            try
            {
                int count = idList->NumCameras;
                if (count <= 0 || idList->CameraIds is null)
                {
                    return [];
                }

                var result = new CameraDeviceInfo[count];
                for (int i = 0; i < count; i++)
                {
                    string id = Marshal.PtrToStringUTF8((nint)idList->CameraIds[i]) ?? i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    result[i] = new CameraDeviceInfo(i, $"Camera {id}", id);
                }

                return result;
            }
            finally
            {
                ACameraManagerDeleteCameraIdList(idList);
            }
        }
        finally
        {
            ACameraManagerDelete(manager);
        }
    }

    /// <inheritdoc />
    public bool TryOpen(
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

        Close();
        if (deviceIndex < 0 || !EnsureLibrariesLoaded())
        {
            return false;
        }

        nint manager = ACameraManagerCreate();
        if (manager == 0)
        {
            return false;
        }

        _manager = manager;
        ACameraIdList* idList = null;
        try
        {
            if (ACameraManagerGetCameraIdList(manager, out idList) != AcameraOk || idList is null)
            {
                Close();
                return false;
            }

            if (deviceIndex >= idList->NumCameras || idList->CameraIds is null)
            {
                Close();
                return false;
            }

            byte* cameraIdPtr = idList->CameraIds[deviceIndex];
            if (cameraIdPtr is null)
            {
                Close();
                return false;
            }

            string id = Marshal.PtrToStringUTF8((nint)cameraIdPtr) ?? deviceIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);

            ACameraDeviceStateCallbacks callbacks = new()
            {
                Context = null,
                OnDisconnected = &OnDeviceDisconnected,
                OnError = &OnDeviceError
            };

            if (ACameraManagerOpenCamera(manager, cameraIdPtr, &callbacks, out nint device) != AcameraOk || device == 0)
            {
                Close();
                return false;
            }

            _device = device;

            int width = desiredWidth > 0 ? desiredWidth : 640;
            int height = desiredHeight > 0 ? desiredHeight : 480;
            if (AImageReaderNew(width, height, AimageFormatYuv420888, DefaultMaxImages, out nint reader) != AmediaOk || reader == 0)
            {
                Close();
                return false;
            }

            _imageReader = reader;
            if (AImageReaderGetWindow(reader, out nint window) != AmediaOk || window == 0)
            {
                Close();
                return false;
            }

            _window = window;
            _width = width;
            _height = height;
            actualWidth = width;
            actualHeight = height;
            actualFps = double.IsFinite(desiredFps) && desiredFps > 0.0 ? desiredFps : 30.0;
            deviceName = $"Camera {id}";
            return true;
        }
        catch
        {
            Close();
            throw;
        }
        finally
        {
            if (idList is not null)
            {
                ACameraManagerDeleteCameraIdList(idList);
            }
        }
    }

    /// <inheritdoc />
    public bool TryReadFrameYuv420(byte[] yBuffer, byte[] uBuffer, byte[] vBuffer, out AndroidYuv420Frame frame)
    {
        frame = default;
        if (_imageReader == 0 || yBuffer is null || uBuffer is null || vBuffer is null)
        {
            return false;
        }

        if (AImageReaderAcquireLatestImage(_imageReader, out nint image) != AmediaOk || image == 0)
        {
            return false;
        }

        try
        {
            if (AImageGetWidth(image, out int width) != AmediaOk ||
                AImageGetHeight(image, out int height) != AmediaOk ||
                width <= 0 || height <= 0)
            {
                return false;
            }

            if (AImageGetPlaneData(image, 0, out byte* yPtr, out int yNativeLen) != AmediaOk ||
                AImageGetPlaneRowStride(image, 0, out int yRowStride) != AmediaOk ||
                AImageGetPlaneData(image, 1, out byte* uPtr, out int uNativeLen) != AmediaOk ||
                AImageGetPlaneRowStride(image, 1, out int uRowStride) != AmediaOk ||
                AImageGetPlanePixelStride(image, 1, out int uPixelStride) != AmediaOk ||
                AImageGetPlaneData(image, 2, out byte* vPtr, out int vNativeLen) != AmediaOk ||
                AImageGetPlaneRowStride(image, 2, out int vRowStride) != AmediaOk ||
                AImageGetPlanePixelStride(image, 2, out int vPixelStride) != AmediaOk)
            {
                return false;
            }

            if (yPtr is null || uPtr is null || vPtr is null ||
                yRowStride <= 0 || uRowStride <= 0 || vRowStride <= 0 ||
                uPixelStride <= 0 || vPixelStride <= 0)
            {
                return false;
            }

            int chromaW = (width + 1) >> 1;
            int chromaH = (height + 1) >> 1;

            if (!CopyPlaneCompact(yPtr, yNativeLen, yRowStride, 1, width, height, yBuffer, out int yOutStride, out int yOutLen) ||
                !CopyPlaneCompact(uPtr, uNativeLen, uRowStride, uPixelStride, chromaW, chromaH, uBuffer, out int uOutStride, out int uOutLen) ||
                !CopyPlaneCompact(vPtr, vNativeLen, vRowStride, vPixelStride, chromaW, chromaH, vBuffer, out int vOutStride, out int vOutLen))
            {
                return false;
            }

            _width = width;
            _height = height;
            frame = new AndroidYuv420Frame(
                width,
                height,
                yBuffer,
                yOutStride,
                uBuffer,
                uOutStride,
                1,
                vBuffer,
                vOutStride,
                1,
                yOutLen,
                uOutLen,
                vOutLen);
            return true;
        }
        finally
        {
            AImageDelete(image);
        }
    }

    /// <inheritdoc />
    public bool TryGetProperty(CameraProperty property, out double value)
    {
        // Active ACaptureRequest / ACameraCaptureSession metadata inspection requires
        // a running capture session configured via a Java/Kotlin Surface or native request loop.
        value = 0.0;
        return false;
    }

    /// <inheritdoc />
    public bool TrySetProperty(CameraProperty property, double value)
    {
        // Active capture request updates require an established ACameraCaptureSession.
        if (_device == 0 || !double.IsFinite(value))
        {
            return false;
        }

        return false;
    }

    /// <inheritdoc />
    public void Close()
    {
        nint reader = Interlocked.Exchange(ref _imageReader, 0);
        _window = 0;
        if (reader != 0)
        {
            AImageReaderDelete(reader);
        }

        nint device = Interlocked.Exchange(ref _device, 0);
        if (device != 0)
        {
            _ = ACameraDeviceClose(device);
        }

        nint manager = Interlocked.Exchange(ref _manager, 0);
        if (manager != 0)
        {
            ACameraManagerDelete(manager);
        }

        _width = 0;
        _height = 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Close();
    }

    private static bool CopyPlaneCompact(
        byte* src,
        int srcLen,
        int srcRowStride,
        int srcPixelStride,
        int cols,
        int rows,
        byte[] dst,
        out int dstRowStride,
        out int dstLen)
    {
        dstRowStride = cols;
        long totalNeeded = (long)cols * rows;
        dstLen = (int)totalNeeded;
        if (cols <= 0 || rows <= 0 || totalNeeded <= 0 || totalNeeded > dst.Length)
        {
            dstLen = 0;
            return false;
        }

        long minSrcNeeded = ((long)(rows - 1) * srcRowStride) + ((long)(cols - 1) * srcPixelStride) + 1L;
        if (srcLen < minSrcNeeded)
        {
            dstLen = 0;
            return false;
        }

        if (srcPixelStride == 1 && srcRowStride == cols)
        {
            new ReadOnlySpan<byte>(src, dstLen).CopyTo(dst);
            return true;
        }

        for (int r = 0; r < rows; r++)
        {
            byte* srcRow = src + ((nint)r * srcRowStride);
            int dstRow = r * cols;
            if (srcPixelStride == 1)
            {
                new ReadOnlySpan<byte>(srcRow, cols).CopyTo(dst.AsSpan(dstRow, cols));
            }
            else
            {
                for (int c = 0; c < cols; c++)
                {
                    dst[dstRow + c] = srcRow[c * srcPixelStride];
                }
            }
        }

        return true;
    }

    private static bool EnsureLibrariesLoaded()
    {
        if (Volatile.Read(ref s_librariesLoaded) != 0)
        {
            return Volatile.Read(ref s_librariesAvailable) != 0;
        }

        lock (LibraryLoadLock)
        {
            if (s_librariesLoaded != 0)
            {
                return s_librariesAvailable != 0;
            }

            bool camOk = NativeLibrary.TryLoad(LibCamera2Ndk, out _);
            bool mediaOk = NativeLibrary.TryLoad(LibMediaNdk, out _);
            s_librariesAvailable = camOk && mediaOk ? 1 : 0;
            Volatile.Write(ref s_librariesLoaded, 1);
            return s_librariesAvailable != 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceDisconnected(void* context, nint device)
    {
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceError(void* context, nint device, int error)
    {
    }
}
