using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

/// <summary>Android NDK <c>ARect</c> 對應結構（左／上／右／下，單位：裝置像素）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AndroidRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

/// <summary>Android NDK <c>ANativeWindow_Buffer</c> 對應結構（不含 <c>unsafe</c>）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AndroidNativeWindowBuffer
{
    public int Width;
    public int Height;
    public int Stride;
    public int Format;
    public nint Bits;
    public uint Reserved0;
    public uint Reserved1;
    public uint Reserved2;
    public uint Reserved3;
    public uint Reserved4;
    public uint Reserved5;
}

/// <summary>Android <c>libandroid.so</c> 原生視窗操作介面（供單元測試隔離原生呼叫）。</summary>
internal interface IAndroidNativeWindowBridge
{
    int SetBuffersGeometry(nint window, int width, int height, int format);
    int Lock(nint window, out AndroidNativeWindowBuffer buffer, ref AndroidRect dirtyBounds, bool hasDirtyBounds);
    int UnlockAndPost(nint window);
    void CopyRow(byte[] source, int sourceOffset, nint destinationRow, int byteCount);
}

/// <summary>
/// 零第三方相依 Android NDK <c>ANativeWindow</c> 表面呈現器：
/// 直接透過 <c>libandroid.so</c> 的 <c>ANativeWindow_lock</c> / <c>ANativeWindow_unlockAndPost</c>
/// 將 RGBA 幀緩衝呈現在原生視窗句柄（支援髒矩形夾限與 <c>Stride &gt;= Width</c> 逐列複製，零 <c>unsafe</c> 區塊）。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
public sealed class AndroidNativeWindowSurfacePresenter : IMorionSurfaceHost
{
    internal const int WindowFormatRgba8888 = 1;

    private readonly nint _nativeWindow;
    private readonly IAndroidNativeWindowBridge _bridge;
    private readonly Func<bool> _isAndroidHost;
    private int _configuredWidth;
    private int _configuredHeight;

    public AndroidNativeWindowSurfacePresenter(nint nativeWindowHandle, int pixelWidth, int pixelHeight, float dpiScale = 1f)
        : this(nativeWindowHandle, pixelWidth, pixelHeight, dpiScale, LibAndroidNativeWindowBridge.Instance, AndroidHostEnvironment.IsAndroidRuntime)
    {
    }

    internal AndroidNativeWindowSurfacePresenter(
        nint nativeWindowHandle,
        int pixelWidth,
        int pixelHeight,
        float dpiScale,
        IAndroidNativeWindowBridge bridge,
        Func<bool> isAndroidHost)
    {
        if (nativeWindowHandle == 0)
            throw new ArgumentException("Native window handle cannot be zero.", nameof(nativeWindowHandle));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelHeight, 0);
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(isAndroidHost);

        _nativeWindow = nativeWindowHandle;
        _bridge = bridge;
        _isAndroidHost = isAndroidHost;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        DpiScale = MathF.Max(0.25f, dpiScale);
    }

    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public float DpiScale { get; private set; }

    public void UpdateBounds(int pixelWidth, int pixelHeight, float dpiScale = 1f)
    {
        PixelWidth = Math.Max(1, pixelWidth);
        PixelHeight = Math.Max(1, pixelHeight);
        DpiScale = MathF.Max(0.25f, dpiScale);
    }

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (!_isAndroidHost() || rgbaPixels is null || width <= 0 || height <= 0) return;

        int srcStride = checked(width * 4);
        int needed = checked(srcStride * height);
        if (rgbaPixels.Length < needed) return;

        if (_configuredWidth != width || _configuredHeight != height)
        {
            if (_bridge.SetBuffersGeometry(_nativeWindow, width, height, WindowFormatRgba8888) != 0)
            {
                return;
            }
            _configuredWidth = width;
            _configuredHeight = height;
        }

        AndroidRect dirty = default;
        bool hasDirty = false;
        if (dirtyRect.HasValue && !dirtyRect.Value.IsEmpty)
        {
            RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
            if (!clamped.IsEmpty)
            {
                dirty = new AndroidRect
                {
                    Left = clamped.Left,
                    Top = clamped.Top,
                    Right = clamped.Right,
                    Bottom = clamped.Bottom
                };
                hasDirty = true;
            }
        }

        if (_bridge.Lock(_nativeWindow, out AndroidNativeWindowBuffer buffer, ref dirty, hasDirty) != 0)
        {
            return;
        }

        try
        {
            if (buffer.Bits == 0 || buffer.Width <= 0 || buffer.Height <= 0 || buffer.Stride <= 0)
            {
                return;
            }
            if (buffer.Format != 0 && buffer.Format != WindowFormatRgba8888)
            {
                return;
            }

            int copyX0 = hasDirty ? Math.Clamp(dirty.Left, 0, Math.Min(width, buffer.Width)) : 0;
            int copyY0 = hasDirty ? Math.Clamp(dirty.Top, 0, Math.Min(height, buffer.Height)) : 0;
            int copyX1 = hasDirty ? Math.Clamp(dirty.Right, copyX0, Math.Min(width, buffer.Width)) : Math.Min(width, buffer.Width);
            int copyY1 = hasDirty ? Math.Clamp(dirty.Bottom, copyY0, Math.Min(height, buffer.Height)) : Math.Min(height, buffer.Height);
            int copyBytes = (copyX1 - copyX0) * 4;
            if (copyBytes <= 0 || copyY1 <= copyY0)
            {
                return;
            }
            int dstStrideBytes = checked(buffer.Stride * 4);
            int xOffsetBytes = copyX0 * 4;
            for (int y = copyY0; y < copyY1; y++)
            {
                _bridge.CopyRow(rgbaPixels, (y * srcStride) + xOffsetBytes, buffer.Bits + (y * dstStrideBytes) + xOffsetBytes, copyBytes);
            }
        }
        finally
        {
            _ = _bridge.UnlockAndPost(_nativeWindow);
        }
    }

    private sealed class LibAndroidNativeWindowBridge : IAndroidNativeWindowBridge
    {
        private const string LibAndroid = "libandroid.so";

        internal static LibAndroidNativeWindowBridge Instance { get; } = new();

        public int SetBuffersGeometry(nint window, int width, int height, int format) =>
            ANativeWindow_setBuffersGeometry(window, width, height, format);

        public int Lock(nint window, out AndroidNativeWindowBuffer buffer, ref AndroidRect dirtyBounds, bool hasDirtyBounds)
        {
            if (!hasDirtyBounds)
            {
                return ANativeWindow_lock(window, out buffer, 0);
            }

            AndroidRect[] box = [dirtyBounds];
            GCHandle pin = GCHandle.Alloc(box, GCHandleType.Pinned);
            try
            {
                int rc = ANativeWindow_lock(window, out buffer, pin.AddrOfPinnedObject());
                dirtyBounds = box[0];
                return rc;
            }
            finally
            {
                pin.Free();
            }
        }

        public int UnlockAndPost(nint window) => ANativeWindow_unlockAndPost(window);

        public void CopyRow(byte[] source, int sourceOffset, nint destinationRow, int byteCount) =>
            Marshal.Copy(source, sourceOffset, destinationRow, byteCount);

#pragma warning disable SYSLIB1054
        [DllImport(LibAndroid)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern int ANativeWindow_setBuffersGeometry(nint window, int width, int height, int format);

        [DllImport(LibAndroid)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern int ANativeWindow_lock(nint window, out AndroidNativeWindowBuffer outBuffer, nint inOutDirtyBounds);

        [DllImport(LibAndroid)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern int ANativeWindow_unlockAndPost(nint window);
#pragma warning restore SYSLIB1054
    }
}
