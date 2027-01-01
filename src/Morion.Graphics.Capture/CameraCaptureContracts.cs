using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>本機視訊擷取裝置中繼資訊。</summary>
public readonly record struct CameraDeviceInfo(int Index, string FriendlyName, string DeviceId);

/// <summary>攝影機開啟組態選項（零值代表使用裝置預設解析度或影格率）。</summary>
public readonly record struct CameraCaptureOptions(
    int Width = 0,
    int Height = 0,
    double Fps = 0.0,
    PixelFormat PreferredFormat = PixelFormat.Bgr888);

/// <summary>跨平台攝影機硬體控制屬性識別碼。</summary>
public enum CameraProperty : byte
{
    Brightness = 0,
    Contrast = 1,
    Saturation = 2,
    Exposure = 3,
    AutoExposure = 4,
    Gain = 5,
    Focus = 6,
    AutoFocus = 7,
    WhiteBalance = 8,
    Zoom = 9
}

/// <summary>跨平台即時攝影機擷取來源契約（支援零配置 <c>*Into</c> 影格輸出）。</summary>
public interface ICameraCaptureSource : IDisposable
{
    /// <summary>已開啟之攝影機裝置名稱。</summary>
    string DeviceName { get; }

    /// <summary>目前協商之影格寬度（像素）。</summary>
    int Width { get; }

    /// <summary>目前協商之影格高度（像素）。</summary>
    int Height { get; }

    /// <summary>目前協商之影格率（FPS）。</summary>
    double Fps { get; }

    /// <summary>原生擷取來源輸出的像素格式。</summary>
    PixelFormat NativeFormat { get; }

    /// <summary>裝置是否仍處於開啟可用狀態。</summary>
    bool IsOpened { get; }

    /// <summary>
    /// 嘗試讀取一幀影像並直接寫入呼叫端提供的 <paramref name="destination"/>（穩態零託管配置）。
    /// </summary>
    bool TryReadFramePixmapInto(
        Span<byte> destination,
        out PixmapInfo info,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0);

    /// <summary>嘗試讀取指定攝影機控制屬性之數值。</summary>
    bool TryGetProperty(CameraProperty property, out double value);

    /// <summary>嘗試設定指定攝影機控制屬性之數值。</summary>
    bool TrySetProperty(CameraProperty property, double value);
}

/// <summary>
/// 跨平台攝影機裝置列舉與開啟門面（支援 Windows MF、Android Camera2、Linux V4L2、macOS AVFoundation、iOS AVFoundation），
/// 並支援工廠覆寫供單元測試或自訂後端使用。
/// </summary>
public static class CameraCapture
{
    private static readonly Lock Sync = new();
    private static Func<int, CameraCaptureOptions, ICameraCaptureSource>? s_factory;
    private static Func<CameraDeviceInfo[]>? s_enumerateDevices;

    /// <summary>註冊自訂攝影機工廠與裝置列舉委派。</summary>
    public static void RegisterFactory(
        Func<int, CameraCaptureOptions, ICameraCaptureSource> factory,
        Func<CameraDeviceInfo[]>? enumerateDevices = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (Sync)
        {
            s_factory = factory;
            s_enumerateDevices = enumerateDevices;
        }
    }

    /// <summary>重設為各作業系統預設之內建攝影機後端。</summary>
    public static void ResetFactory()
    {
        lock (Sync)
        {
            s_factory = null;
            s_enumerateDevices = null;
        }
    }

    /// <summary>列舉目前系統可用的視訊擷取裝置。</summary>
    public static CameraDeviceInfo[] EnumerateDevices()
    {
        Func<CameraDeviceInfo[]>? custom;
        lock (Sync)
        {
            custom = s_enumerateDevices;
        }

        if (custom is not null)
        {
            return custom();
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsMediaFoundationCameraSource.EnumerateDevices();
        }

        if (OperatingSystem.IsAndroid())
        {
            return AndroidCamera2CameraSource.EnumerateDevices();
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxV4l2CameraSource.EnumerateDevices();
        }

        if (OperatingSystem.IsMacOS())
        {
            using var bridge = new MacOsAvFoundationNativeBridge();
            return bridge.EnumerateDevices();
        }

        if (OperatingSystem.IsIOS())
        {
            return IosAvFoundationCameraSource.EnumerateDevices();
        }

        return [];
    }

    /// <summary>開啟指定索引之視訊擷取裝置。</summary>
    public static ICameraCaptureSource Open(int deviceIndex = 0, in CameraCaptureOptions options = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deviceIndex);

        Func<int, CameraCaptureOptions, ICameraCaptureSource>? custom;
        lock (Sync)
        {
            custom = s_factory;
        }

        if (custom is not null)
        {
            return custom(deviceIndex, options);
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsMediaFoundationCameraSource(deviceIndex, in options);
        }

        if (OperatingSystem.IsAndroid())
        {
            return new AndroidCamera2CameraSource(deviceIndex, in options);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxV4l2CameraSource(deviceIndex, in options);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacOsAvFoundationCameraSource(deviceIndex, in options);
        }

        if (OperatingSystem.IsIOS())
        {
            return new IosAvFoundationCameraSource(deviceIndex, in options);
        }

        throw new PlatformNotSupportedException("No built-in camera capture backend is available for this operating system.");
    }
}

/// <summary>內部零配置目標緩衝區驗證與 YUV 色彩轉換輔助方法。</summary>
internal static class CameraPixelHelper
{
    public static bool TryValidateDestination(
        in PixmapInfo destinationInfo,
        int destinationRowBytes,
        int destinationLength,
        out int stride)
    {
        stride = 0;
        if (destinationInfo.Width <= 0 || destinationInfo.Height <= 0)
        {
            return false;
        }

        int minRow;
        try
        {
            minRow = destinationInfo.MinimumRowBytes;
        }
        catch (OverflowException)
        {
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        stride = destinationRowBytes <= 0 ? minRow : destinationRowBytes;
        if (stride < minRow)
        {
            return false;
        }

        long required = ((long)(destinationInfo.Height - 1) * stride) + minRow;
        return required > 0 && destinationLength >= required;
    }

    public static bool TryEnsureBuffer(ref byte[]? buffer, int requiredLength)
    {
        if (requiredLength <= 0)
        {
            return false;
        }

        if (buffer is null || buffer.Length < requiredLength)
        {
            buffer = GC.AllocateUninitializedArray<byte>(requiredLength);
        }

        return true;
    }

    public static void ConvertScratchToDestination(
        ReadOnlySpan<byte> source,
        in PixmapInfo sourceInfo,
        Span<byte> destination,
        in PixmapInfo destinationInfo,
        int destinationRowBytes)
    {
        if (sourceInfo.Format == destinationInfo.Format &&
            sourceInfo.AlphaType == destinationInfo.AlphaType &&
            ReferenceEquals(sourceInfo.EffectiveColorSpace, destinationInfo.EffectiveColorSpace))
        {
            int rowBytes = sourceInfo.MinimumRowBytes;
            if (destinationRowBytes == rowBytes)
            {
                source[..checked(rowBytes * sourceInfo.Height)].CopyTo(destination);
                return;
            }

            for (int y = 0; y < sourceInfo.Height; y++)
            {
                source.Slice(y * rowBytes, rowBytes).CopyTo(destination.Slice(y * destinationRowBytes, rowBytes));
            }
            return;
        }

        PixelConverter.Convert(source, in sourceInfo, destination, in destinationInfo, sourceInfo.MinimumRowBytes, destinationRowBytes);
    }

    public static bool DecodeYuyvToRgba(ReadOnlySpan<byte> yuyv, int width, int height, Span<byte> rgbaDst)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0)
        {
            return false;
        }

        long srcNeed = (long)width * height * 2L;
        long dstNeed = (long)width * height * 4L;
        if (srcNeed > yuyv.Length || dstNeed > rgbaDst.Length)
        {
            return false;
        }

        int srcIdx = 0;
        int dstIdx = 0;
        int pairs = (width * height) / 2;
        for (int i = 0; i < pairs; i++)
        {
            int y0 = yuyv[srcIdx];
            int u = yuyv[srcIdx + 1] - 128;
            int y1 = yuyv[srcIdx + 2];
            int v = yuyv[srcIdx + 3] - 128;
            srcIdx += 4;

            WriteYuvPixelRgba(rgbaDst, dstIdx, y0, u, v);
            WriteYuvPixelRgba(rgbaDst, dstIdx + 4, y1, u, v);
            dstIdx += 8;
        }

        return true;
    }

    public static bool DecodeNv12ToRgba(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> rgbaDst)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
        {
            return false;
        }

        long yPlaneLen = (long)width * height;
        long srcNeed = yPlaneLen + (yPlaneLen / 2L);
        long dstNeed = yPlaneLen * 4L;
        if (srcNeed > nv12.Length || dstNeed > rgbaDst.Length)
        {
            return false;
        }

        int uvBase = (int)yPlaneLen;
        for (int y = 0; y < height; y++)
        {
            int yRow = y * width;
            int uvRow = uvBase + ((y >> 1) * width);
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int lum = nv12[yRow + x];
                int uvIdx = uvRow + (x & ~1);
                int u = nv12[uvIdx] - 128;
                int v = nv12[uvIdx + 1] - 128;
                WriteYuvPixelRgba(rgbaDst, dstRow + (x * 4), lum, u, v);
            }
        }

        return true;
    }

    private static void WriteYuvPixelRgba(Span<byte> dst, int offset, int y, int u, int v)
    {
        int c = y - 16;
        if (c < 0)
        {
            c = 0;
        }

        int r = (298 * c + 409 * v + 128) >> 8;
        int g = (298 * c - 100 * u - 208 * v + 128) >> 8;
        int b = (298 * c + 516 * u + 128) >> 8;

        dst[offset] = (byte)Math.Clamp(r, 0, 255);
        dst[offset + 1] = (byte)Math.Clamp(g, 0, 255);
        dst[offset + 2] = (byte)Math.Clamp(b, 0, 255);
        dst[offset + 3] = 255;
    }

    public static PixmapInfo CreateOpaqueInfo(int width, int height, PixelFormat format) =>
        new(width, height, format, AlphaType.Opaque, ColorSpace.Srgb);
}
