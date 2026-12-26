using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Morion.Graphics.Hardware.CrossPlatform.LinuxGlesNative;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// 行程共用之 EGL Display（僅初始化一次、不主動 <c>eglTerminate</c>，避免終止其他使用者之 Context）
/// 與單一 OpenGL ES 3.0 Context + 小型 Pbuffer 的擁有者；並辨識驅動回報之 <c>GL_RENDERER</c> 是否為 CPU 軟體光柵器（llvmpipe 等）。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal sealed unsafe class LinuxEglContext : IDisposable
{
    private static readonly Lock DisplayGate = new();
    private static nint s_display;
    private static bool s_displayTried;

    private readonly nint _display;
    private nint _surface;
    private nint _context;
    private nint _prevDisplay;
    private nint _prevDraw;
    private nint _prevRead;
    private nint _prevContext;
    private int _disposedFlag;

    private LinuxEglContext(nint display) => _display = display;

    internal string Renderer { get; private set; } = string.Empty;
    internal string Vendor { get; private set; } = string.Empty;
    internal string Version { get; private set; } = string.Empty;

    /// <summary>驅動回報為 CPU 軟體光柵器（llvmpipe / softpipe / swrast / lavapipe / SwiftShader）時為 true。</summary>
    internal bool IsSoftwareRenderer { get; private set; }

    /// <summary>取得（必要時初始化）行程共用 EGL Display；失敗回傳 false。</summary>
    internal static bool TryGetDisplay(out nint display)
    {
        lock (DisplayGate)
        {
            if (!s_displayTried)
            {
                s_displayTried = true;
                try
                {
                    bool loaded;
                    if (HardwareFeatureSwitches.EnableAndroid)
                    {
                        AndroidNativeLibraryResolver.EnsureRegistered();
                        loaded = AndroidNativeLibraryResolver.TryLoadEgl(out _) && AndroidNativeLibraryResolver.TryLoadGles(out _);
                    }
                    else
                    {
                        loaded = NativeLibrary.TryLoad(EglLib, out _) && NativeLibrary.TryLoad(GlesLib, out _);
                    }
                    if (loaded)
                    {
                        nint dpy = eglGetDisplay(0);
                        if (dpy != 0 && eglInitialize(dpy, out _, out _) != 0) s_display = dpy;
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    s_display = 0;
                }
            }
            display = s_display;
            return display != 0;
        }
    }

    /// <summary>建立 GLES 3.0 Context（優先 ES3 設定、其次 ES2 設定 + 版本 3 Context），並讀取 <c>GL_RENDERER</c>。</summary>
    internal static LinuxEglContext Create()
    {
        if (!TryGetDisplay(out nint dpy))
            throw new InvalidOperationException("Failed to initialize EGL display (libEGL.so.1 / libGLESv2.so.2 unavailable?).");
        _ = eglBindAPI(EGL_OPENGL_ES_API);

        var ctx = new LinuxEglContext(dpy);
        try
        {
            nint cfg = 0;
            if (!ChooseConfig(dpy, EGL_OPENGL_ES3_BIT, out cfg) && !ChooseConfig(dpy, EGL_OPENGL_ES2_BIT, out cfg))
                throw new InvalidOperationException("No EGL config with PBUFFER + OpenGL ES support.");

            int* pbufAttr = stackalloc int[5] { EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE };
            ctx._surface = eglCreatePbufferSurface(dpy, cfg, pbufAttr);
            int* ctxAttr = stackalloc int[3] { EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE };
            ctx._context = eglCreateContext(dpy, cfg, 0, ctxAttr);
            if (ctx._surface == 0 || ctx._context == 0)
                throw new InvalidOperationException($"EGL surface/context creation failed (eglGetError=0x{eglGetError():X}).");

            ctx.MakeCurrent();
            try
            {
                ctx.Renderer = GetGlString(GL_RENDERER);
                ctx.Vendor = GetGlString(GL_VENDOR);
                ctx.Version = GetGlString(GL_VERSION);
            }
            finally
            {
                ctx.ReleaseCurrent();
            }
            ctx.IsSoftwareRenderer = IsSoftwareRendererName(ctx.Renderer);
            return ctx;
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

    /// <summary>判斷 <c>GL_RENDERER</c> 字串是否代表 CPU 軟體光柵器。</summary>
    internal static bool IsSoftwareRendererName(string renderer)
    {
        if (string.IsNullOrWhiteSpace(renderer)) return false;
        return renderer.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            || renderer.Contains("softpipe", StringComparison.OrdinalIgnoreCase)
            || renderer.Contains("swrast", StringComparison.OrdinalIgnoreCase)
            || renderer.Contains("lavapipe", StringComparison.OrdinalIgnoreCase)
            || renderer.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
            || renderer.Contains("software rasterizer", StringComparison.OrdinalIgnoreCase);
    }

    internal void MakeCurrent()
    {
        ObjectDisposedException.ThrowIf(_disposedFlag != 0 || _display == 0 || _context == 0, this);
        _prevDisplay = eglGetCurrentDisplay();
        _prevDraw = eglGetCurrentSurface(EGL_DRAW);
        _prevRead = eglGetCurrentSurface(EGL_READ);
        _prevContext = eglGetCurrentContext();
        if (eglMakeCurrent(_display, _surface, _surface, _context) == 0)
        {
            _prevDisplay = _prevDraw = _prevRead = _prevContext = 0;
            throw new InvalidOperationException($"eglMakeCurrent failed (eglGetError=0x{eglGetError():X}).");
        }
    }

    internal void ReleaseCurrent()
    {
        if (_prevDisplay != 0 && _prevContext != 0)
        {
            _ = eglMakeCurrent(_prevDisplay, _prevDraw, _prevRead, _prevContext);
        }
        else
        {
            _ = eglMakeCurrent(_display, 0, 0, 0);
        }
        _prevDisplay = _prevDraw = _prevRead = _prevContext = 0;
    }

    private static bool ChooseConfig(nint dpy, int renderableBit, out nint cfg)
    {
        int* attrRgba8 = stackalloc int[13]
        {
            EGL_SURFACE_TYPE, EGL_PBUFFER_BIT,
            EGL_RENDERABLE_TYPE, renderableBit,
            EGL_RED_SIZE, 8,
            EGL_GREEN_SIZE, 8,
            EGL_BLUE_SIZE, 8,
            EGL_ALPHA_SIZE, 8,
            EGL_NONE
        };
        nint c = 0;
        if (eglChooseConfig(dpy, attrRgba8, &c, 1, out int num) != 0 && num > 0 && c != 0)
        {
            cfg = c;
            return true;
        }
        int* attr = stackalloc int[5] { EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, renderableBit, EGL_NONE };
        bool ok = eglChooseConfig(dpy, attr, &c, 1, out num) != 0 && num > 0 && c != 0;
        cfg = c;
        return ok;
    }

    ~LinuxEglContext() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        nint ctx = Interlocked.Exchange(ref _context, 0);
        nint surf = Interlocked.Exchange(ref _surface, 0);
        try
        {
            if (_display != 0)
            {
                if (ctx != 0 && eglGetCurrentContext() == ctx)
                    _ = eglMakeCurrent(_display, 0, 0, 0);
                if (ctx != 0) _ = eglDestroyContext(_display, ctx);
                if (surf != 0) _ = eglDestroySurface(_display, surf);
            }
        }
        catch when (!disposing)
        {
            // Finalizer 路徑不可拋出未處理例外。
        }
    }
}
