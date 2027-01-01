using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 建立真實硬體加速 OpenGL（Win32 WGL）上下文並掛載 <see cref="GRContext"/> 的基準測試輔助器，
/// 用於與 Morion GPU（D2D1 / HLSL）進行同基準硬體效能比較；若偵測到軟體 GDI Generic 回退則立即失敗。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class SkiaGpuContext : IDisposable
{
    private const uint CS_OWNDC = 0x0020;
    private const uint WS_POPUP = 0x80000000;
    private const uint PFD_DOUBLEBUFFER = 0x00000001;
    private const uint PFD_DRAW_TO_WINDOW = 0x00000004;
    private const uint PFD_SUPPORT_OPENGL = 0x00000020;
    private const byte PFD_TYPE_RGBA = 0;
    private const byte PFD_MAIN_PLANE = 0;
    private const uint GL_VENDOR = 0x1F00;
    private const uint GL_RENDERER = 0x1F01;
    private const uint GL_VERSION = 0x1F02;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
    private const string WindowClassName = "MorionSkiaWglBenchHost";

    private static readonly Lock ClassInitLock = new();
    private static bool s_classRegistered;
    private static nint s_opengl32Handle;

    private nint _hwnd;
    private nint _hdc;
    private nint _hglrc;
    private GRGlInterface? _glInterface;
    private GRContext? _grContext;
    private bool _disposed;

    public GRContext Context => _grContext ?? throw new ObjectDisposedException(nameof(SkiaGpuContext));
    public string Vendor { get; }
    public string Renderer { get; }
    public string Version { get; }
    public string Summary => $"OpenGL ({Renderer} · {Version})";

    private SkiaGpuContext(nint hwnd, nint hdc, nint hglrc, GRGlInterface glInterface, GRContext grContext,
        string vendor, string renderer, string version)
    {
        _hwnd = hwnd;
        _hdc = hdc;
        _hglrc = hglrc;
        _glInterface = glInterface;
        _grContext = grContext;
        Vendor = vendor;
        Renderer = renderer;
        Version = version;
    }

    public static SkiaGpuContext Create()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SkiaGpuContext WGL host requires Windows.");
        }

        EnsureWindowClassRegistered();
        nint hInstance = GetModuleHandleW(null);
        nint hwnd = CreateWindowExW(0, WindowClassName, "MorionSkiaGpuHost", WS_POPUP,
            0, 0, 1, 1, 0, 0, hInstance, 0);
        if (hwnd == 0)
        {
            throw new InvalidOperationException($"CreateWindowExW failed (Win32={Marshal.GetLastWin32Error()}).");
        }

        nint hdc = 0;
        nint hglrc = 0;
        GRGlInterface? glInterface = null;
        GRContext? grContext = null;

        try
        {
            hdc = GetDC(hwnd);
            if (hdc == 0)
            {
                throw new InvalidOperationException("GetDC failed for WGL host window.");
            }

            var pfd = new PIXELFORMATDESCRIPTOR
            {
                nSize = (ushort)Marshal.SizeOf<PIXELFORMATDESCRIPTOR>(),
                nVersion = 1,
                dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER,
                iPixelType = PFD_TYPE_RGBA,
                cColorBits = 32,
                cAlphaBits = 8,
                cDepthBits = 24,
                cStencilBits = 8,
                iLayerType = PFD_MAIN_PLANE
            };

            int pixelFormat = ChoosePixelFormat(hdc, ref pfd);
            if (pixelFormat == 0 || !SetPixelFormat(hdc, pixelFormat, ref pfd))
            {
                throw new InvalidOperationException($"WGL pixel format setup failed (Win32={Marshal.GetLastWin32Error()}).");
            }

            hglrc = wglCreateContext(hdc);
            if (hglrc == 0 || !wglMakeCurrent(hdc, hglrc))
            {
                throw new InvalidOperationException($"wglCreateContext/wglMakeCurrent failed (Win32={Marshal.GetLastWin32Error()}).");
            }

            string vendor = Marshal.PtrToStringAnsi(glGetString(GL_VENDOR)) ?? string.Empty;
            string renderer = Marshal.PtrToStringAnsi(glGetString(GL_RENDERER)) ?? string.Empty;
            string version = Marshal.PtrToStringAnsi(glGetString(GL_VERSION)) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(renderer) ||
                renderer.Contains("GDI Generic", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Hardware OpenGL GPU required for SkiaSharp GPU benchmark, but got software renderer '{renderer}' ({version}).");
            }

            glInterface = GRGlInterface.Create() ?? GRGlInterface.CreateOpenGl(ResolveGlProc);
            if (glInterface is null || !glInterface.Validate())
            {
                throw new InvalidOperationException(
                    $"GRGlInterface creation/validation failed on '{renderer}' ({version}).");
            }

            grContext = GRContext.CreateGl(glInterface);
            if (grContext is null)
            {
                throw new InvalidOperationException(
                    $"GRContext.CreateGl failed on '{renderer}' ({version}).");
            }

            return new SkiaGpuContext(hwnd, hdc, hglrc, glInterface, grContext, vendor, renderer, version);
        }
        catch
        {
            grContext?.Dispose();
            glInterface?.Dispose();
            if (hglrc != 0)
            {
                wglMakeCurrent(0, 0);
                wglDeleteContext(hglrc);
            }
            if (hdc != 0) _ = ReleaseDC(hwnd, hdc);
            DestroyWindow(hwnd);
            throw;
        }
    }

    public void EnsureCurrent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (wglGetCurrentContext() != _hglrc)
        {
            if (!wglMakeCurrent(_hdc, _hglrc))
            {
                throw new InvalidOperationException($"wglMakeCurrent failed (Win32={Marshal.GetLastWin32Error()}).");
            }
        }
    }

    public SKSurface CreateSurface(int width, int height)
    {
        EnsureCurrent();
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        SKSurface? surface = SKSurface.Create(Context, budgeted: false, info);
        if (surface is null)
        {
            throw new InvalidOperationException($"SKSurface.Create(GRContext, {width}x{height}) returned null.");
        }
        surface.Canvas.Clear(SKColors.Black);
        surface.Flush(submit: true, synchronous: true);
        return surface;
    }

    public SKImage UploadTextureImage(SKImage cpuImage)
    {
        EnsureCurrent();
        SKImage? gpuImage = cpuImage.ToTextureImage(Context);
        if (gpuImage is null)
        {
            throw new InvalidOperationException("SKImage.ToTextureImage(GRContext) returned null.");
        }
        return gpuImage;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_hglrc != 0 && _hdc != 0 && wglGetCurrentContext() != _hglrc)
            {
                wglMakeCurrent(_hdc, _hglrc);
            }
            _grContext?.Flush(submit: true, synchronous: true);
        }
        catch
        {
            // Ignore flush errors during teardown
        }

        _grContext?.Dispose();
        _grContext = null;
        _glInterface?.Dispose();
        _glInterface = null;

        if (_hglrc != 0)
        {
            wglMakeCurrent(0, 0);
            wglDeleteContext(_hglrc);
            _hglrc = 0;
        }
        if (_hdc != 0 && _hwnd != 0)
        {
            _ = ReleaseDC(_hwnd, _hdc);
            _hdc = 0;
        }
        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }

    private static nint ResolveGlProc(string name)
    {
        nint proc = wglGetProcAddress(name);
        if (proc != 0 && proc != 1 && proc != 2 && proc != 3 && proc != -1)
        {
            return proc;
        }
        if (s_opengl32Handle == 0)
        {
            NativeLibrary.TryLoad("opengl32.dll", out s_opengl32Handle);
        }
        if (s_opengl32Handle != 0 && NativeLibrary.TryGetExport(s_opengl32Handle, name, out nint export))
        {
            return export;
        }
        return 0;
    }

    private static void EnsureWindowClassRegistered()
    {
        lock (ClassInitLock)
        {
            if (s_classRegistered) return;
            nint user32 = NativeLibrary.Load("user32.dll");
            nint defWndProc = NativeLibrary.GetExport(user32, "DefWindowProcW");
            nint hInstance = GetModuleHandleW(null);

            nint classNamePtr = Marshal.StringToHGlobalUni(WindowClassName);
            try
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    style = CS_OWNDC,
                    lpfnWndProc = defWndProc,
                    hInstance = hInstance,
                    lpszClassName = classNamePtr
                };

                ushort atom = RegisterClassExW(ref wc);
                if (atom == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_CLASS_ALREADY_EXISTS)
                    {
                        throw new InvalidOperationException($"RegisterClassExW failed (Win32={err}).");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(classNamePtr);
            }
            s_classRegistered = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize;
        public ushort nVersion;
        public uint dwFlags;
        public byte iPixelType;
        public byte cColorBits;
        public byte cRedBits;
        public byte cRedShift;
        public byte cGreenBits;
        public byte cGreenShift;
        public byte cBlueBits;
        public byte cBlueShift;
        public byte cAlphaBits;
        public byte cAlphaShift;
        public byte cAccumBits;
        public byte cAccumRedBits;
        public byte cAccumGreenBits;
        public byte cAccumBlueBits;
        public byte cAccumAlphaBits;
        public byte cDepthBits;
        public byte cStencilBits;
        public byte cAuxBuffers;
        public byte iLayerType;
        public byte bReserved;
        public uint dwLayerMask;
        public uint dwVisibleMask;
        public uint dwDamageMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetDC(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ReleaseDC(nint hWnd, nint hDC);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ChoosePixelFormat(nint hdc, ref PIXELFORMATDESCRIPTOR ppfd);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPixelFormat(nint hdc, int format, ref PIXELFORMATDESCRIPTOR ppfd);

    [LibraryImport("opengl32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint wglCreateContext(nint hdc);

    [LibraryImport("opengl32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool wglDeleteContext(nint hglrc);

    [LibraryImport("opengl32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool wglMakeCurrent(nint hdc, nint hglrc);

    [LibraryImport("opengl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint wglGetCurrentContext();

    [LibraryImport("opengl32.dll", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint wglGetProcAddress(string lpszProc);

    [LibraryImport("opengl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint glGetString(uint name);
}

/// <summary>
/// 預先釘選之 RGBA8888 讀回緩衝區，確保 <see cref="SKSurface.ReadPixels(SKImageInfo, nint, int, int, int)"/> 在基準迴圈內維持 0 B 託管配置。
/// </summary>
internal sealed class PinnedSkiaReadbackBuffer : IDisposable
{
    private GCHandle _handle;
    private bool _disposed;

    public SKImageInfo Info { get; }
    public int RowBytes { get; }
    public byte[] Bytes { get; }
    public nint Pointer => _handle.AddrOfPinnedObject();

    public PinnedSkiaReadbackBuffer(int width, int height)
    {
        Info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        RowBytes = width * 4;
        Bytes = new byte[checked(RowBytes * height)];
        _handle = GCHandle.Alloc(Bytes, GCHandleType.Pinned);
    }

    public bool ReadFrom(SKSurface surface) =>
        surface.ReadPixels(Info, Pointer, RowBytes, 0, 0);

    public bool HasAnyNonZeroPixel()
    {
        byte[] data = Bytes;
        for (int i = 0; i < data.Length; i += 4)
        {
            if ((data[i] | data[i + 1] | data[i + 2] | data[i + 3]) != 0)
            {
                return true;
            }
        }
        return false;
    }

    public bool VerifyMatchesCpuSurface(SKSurface cpuSurface, out double mae, double maxMae = 2.0)
    {
        byte[] cpuBytes = new byte[Bytes.Length];
        GCHandle h = GCHandle.Alloc(cpuBytes, GCHandleType.Pinned);
        try
        {
            if (!cpuSurface.ReadPixels(Info, h.AddrOfPinnedObject(), RowBytes, 0, 0))
            {
                mae = double.PositiveInfinity;
                return false;
            }
        }
        finally
        {
            h.Free();
        }

        long diffSum = 0;
        long nonZero = 0;
        byte[] gpuBytes = Bytes;
        for (int i = 0; i < gpuBytes.Length; i++)
        {
            diffSum += Math.Abs(gpuBytes[i] - cpuBytes[i]);
            if (gpuBytes[i] != 0) nonZero++;
        }
        mae = (double)diffSum / gpuBytes.Length;
        return nonZero > 0 && mae <= maxMae;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle.IsAllocated)
        {
            _handle.Free();
        }
    }
}
