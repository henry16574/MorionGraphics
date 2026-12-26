using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 零第三方相依 Windows Win32 HWND 表面呈現器：透過 GDI <c>StretchDIBits</c> 直接將 RGBA 畫素交換呈現在原生視窗句柄。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Win32HwndSurfacePresenter : IMorionSurfaceHost
{
    private readonly Lock _sync = new();
    private readonly nint _hwnd;
    private byte[] _bgraScratch = [];
    private int _lastWidth;
    private int _lastHeight;
    private bool _hasPresentedFullFrame;
    private int _pixelWidth;
    private int _pixelHeight;
    private float _dpiScale;

    public Win32HwndSurfacePresenter(nint hwnd, int pixelWidth, int pixelHeight, float dpiScale = 1f)
    {
        if (hwnd == 0) throw new ArgumentException("Window handle cannot be zero.", nameof(hwnd));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelHeight, 0);
        _hwnd = hwnd;
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _dpiScale = float.IsFinite(dpiScale) ? MathF.Max(0.25f, dpiScale) : 1f;
    }

    public int PixelWidth { get { lock (_sync) return _pixelWidth; } }
    public int PixelHeight { get { lock (_sync) return _pixelHeight; } }
    public float DpiScale { get { lock (_sync) return _dpiScale; } }

    public void UpdateBounds(int pixelWidth, int pixelHeight, float dpiScale = 1f)
    {
        lock (_sync)
        {
            _pixelWidth = Math.Max(1, pixelWidth);
            _pixelHeight = Math.Max(1, pixelHeight);
            _dpiScale = float.IsFinite(dpiScale) ? MathF.Max(0.25f, dpiScale) : 1f;
        }
    }

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (!OperatingSystem.IsWindows() || rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = checked(width * height * 4);
        if (rgbaPixels.Length < needed) return;

        lock (_sync)
        {
            bool recreated = false;
            if (_bgraScratch.Length != needed)
            {
                _bgraScratch = new byte[needed];
                recreated = true;
            }
            if (width != _lastWidth || height != _lastHeight)
            {
                _lastWidth = width;
                _lastHeight = height;
                _hasPresentedFullFrame = false;
            }

            int rx = 0, ry = 0, rw = width, rh = height;
            if (!recreated && _hasPresentedFullFrame && dirtyRect.HasValue)
            {
                RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
                if (clamped.IsEmpty) return;
                rx = clamped.Left;
                ry = clamped.Top;
                rw = clamped.Width;
                rh = clamped.Height;
            }

            Imaging.PixelConverter.ConvertRgbaToBgraSubRect(rgbaPixels, _bgraScratch, width, height, rx, ry, rw, rh, premultiplyAlpha: false);
            _hasPresentedFullFrame = true;

            nint hdc = GetDC(_hwnd);
            if (hdc == 0) return;
            GCHandle pin = GCHandle.Alloc(_bgraScratch, GCHandleType.Pinned);
            try
            {
                var bmi = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                };
                // Top-down DIB 的 StretchDIBits 來源 Y 仍從左下角計算：以 (height - ry - rh) 對應頂端向下矩形
                if (_pixelWidth == width && _pixelHeight == height)
                {
                    int ySrc = height - ry - rh;
                    _ = StretchDIBits(hdc, rx, ry, rw, rh, rx, ySrc, rw, rh, pin.AddrOfPinnedObject(), in bmi, 0, 0x00CC0020);
                }
                else
                {
                    _ = SetStretchBltMode(hdc, 3); // COLORONCOLOR
                    _ = StretchDIBits(hdc, 0, 0, _pixelWidth, _pixelHeight, 0, 0, width, height, pin.AddrOfPinnedObject(), in bmi, 0, 0x00CC0020);
                }
            }
            finally
            {
                pin.Free();
                _ = ReleaseDC(_hwnd, hdc);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

#pragma warning disable SYSLIB1054
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int StretchDIBits(
        nint hdc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight,
        nint lpBits, in BitmapInfoHeader lpbmi, uint iUsage, uint rop);
#pragma warning restore SYSLIB1054
}
