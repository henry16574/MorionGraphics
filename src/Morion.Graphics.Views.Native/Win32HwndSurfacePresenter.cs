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
    private readonly nint _hwnd;
    private byte[] _bgraScratch = [];

    public Win32HwndSurfacePresenter(nint hwnd, int pixelWidth, int pixelHeight, float dpiScale = 1f)
    {
        if (hwnd == 0) throw new ArgumentException("Window handle cannot be zero.", nameof(hwnd));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelHeight, 0);
        _hwnd = hwnd;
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
        if (!OperatingSystem.IsWindows() || rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = width * height * 4;
        if (rgbaPixels.Length < needed) return;
        if (_bgraScratch.Length != needed) _bgraScratch = new byte[needed];

        int rx = 0, ry = 0, rw = width, rh = height;
        if (dirtyRect.HasValue && !dirtyRect.Value.IsEmpty)
        {
            rx = Math.Clamp(dirtyRect.Value.Left, 0, width - 1);
            ry = Math.Clamp(dirtyRect.Value.Top, 0, height - 1);
            rw = Math.Clamp(dirtyRect.Value.Width, 1, width - rx);
            rh = Math.Clamp(dirtyRect.Value.Height, 1, height - ry);
        }

        int rowBytes = width * 4;
        for (int y = ry; y < ry + rh; y++)
        {
            int rowOff = y * rowBytes;
            int endOff = rowOff + ((rx + rw) * 4);
            for (int i = rowOff + (rx * 4); i < endOff; i += 4)
            {
                _bgraScratch[i] = rgbaPixels[i + 2];     // B
                _bgraScratch[i + 1] = rgbaPixels[i + 1]; // G
                _bgraScratch[i + 2] = rgbaPixels[i];     // R
                _bgraScratch[i + 3] = rgbaPixels[i + 3]; // A
            }
        }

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
            int ySrc = height - ry - rh;
            _ = StretchDIBits(hdc, rx, ry, rw, rh, rx, ySrc, rw, rh, pin.AddrOfPinnedObject(), in bmi, 0, 0x00CC0020);
        }
        finally
        {
            pin.Free();
            _ = ReleaseDC(_hwnd, hdc);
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
    private static extern int StretchDIBits(
        nint hdc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight,
        nint lpBits, in BitmapInfoHeader lpbmi, uint iUsage, uint rop);
#pragma warning restore SYSLIB1054
}
