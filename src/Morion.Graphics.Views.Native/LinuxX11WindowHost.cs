using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 零第三方相依 Linux X11 原生互動視窗宿主（實作 <see cref="INativeWindowHost"/>）。
/// 完全採用 <see cref="LibraryImportAttribute"/>（<c>libX11.so.6</c>）並以 <see cref="NativeMemory"/> 管理像素緩衝，
/// 提供 <c>protected virtual</c> Extract-and-Override 接縫以支援跨平台無頭單元測試。
/// </summary>
[SupportedOSPlatform("linux")]
public class LinuxX11WindowHost : INativeWindowHost
{
    private static long s_activeNativeBlocks;
    public static long ActiveNativePixelBlocks => Interlocked.Read(ref s_activeNativeBlocks);
    private const int XEventSlotCount = 24;
    private const int OffsetEventType = 0;
    private static readonly int OffsetEventWindow = nint.Size == 8 ? 32 : 16;
    private const int OffsetKeyX = 64;
    private const int OffsetKeyY = 68;
    private const int OffsetKeyState = 80;
    private const int OffsetKeyCodeOrButton = 84;
    private const int WheelDeltaStep = 120;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, WindowEntry> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<NativeWindowMouseEvent>> _mouseCallbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackbarEntry> _trackbars = new(StringComparer.Ordinal);
    private nint _display;
    private int _screen;
    private int _disposed;

    /// <inheritdoc />
    public void Show(string windowName, ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out int srcStride, out string? error))
        {
            throw new ArgumentException(error, nameof(pixels));
        }

        int w = info.Width;
        int h = info.Height;
        int bgraLen = checked(w * h * 4);
        var dstInfo = new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Opaque, ColorSpace.Srgb);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureDisplayOpenLocked();

            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                nuint window = CreateNativeWindow(_display, _screen, windowName, w, h);
                entry = new WindowEntry(window, w, h, windowName);
                _windows[windowName] = entry;
            }
            else if (entry.ImageWidth != w || entry.ImageHeight != h)
            {
                entry.ImageWidth = w;
                entry.ImageHeight = h;
                if (entry.AutoSize)
                {
                    entry.WindowWidth = w;
                    entry.WindowHeight = h;
                    if (entry.Window != 0)
                    {
                        ResizeNativeWindow(_display, entry.Window, w, h);
                    }
                }
            }

            EnsureNativePixelBuffer(entry, bgraLen);
            WriteConvertedBgra(pixels, in info, in dstInfo, srcStride, w, bgraLen, entry.PixelBuffer);
            PresentNativeFrame(_display, _screen, entry.Window, entry.PixelBuffer, w, h);
        }
    }

    /// <inheritdoc />
    public NativeWindowKeyEvent PollKey(int delayMs = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        nint display;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            display = _display;
        }
        return PollNativeKey(display, delayMs);
    }

    /// <inheritdoc />
    public void MoveWindow(string windowName, int x, int y)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        nint display;
        nuint window;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowX = x;
            entry.WindowY = y;
            display = _display;
            window = entry.Window;
        }
        if (window != 0)
        {
            MoveNativeWindow(display, window, x, y);
        }
    }

    /// <inheritdoc />
    public void ResizeWindow(string windowName, int width, int height)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        nint display;
        nuint window;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowWidth = width;
            entry.WindowHeight = height;
            display = _display;
            window = entry.Window;
        }
        if (window != 0)
        {
            ResizeNativeWindow(display, window, width, height);
        }
    }

    /// <inheritdoc />
    public void SetWindowTitle(string windowName, string title)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentNullException.ThrowIfNull(title);
        nint display;
        nuint window;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.Title = title;
            display = _display;
            window = entry.Window;
        }
        if (window != 0)
        {
            SetNativeWindowTitle(display, window, title);
        }
    }

    /// <inheritdoc />
    public bool TryGetWindowProperty(string windowName, NativeWindowProperty property, out double value)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        value = 0;
        if (string.IsNullOrWhiteSpace(windowName))
        {
            return false;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return false;
            }
            switch (property)
            {
                case NativeWindowProperty.Fullscreen: value = entry.Fullscreen ? 1.0 : 0.0; return true;
                case NativeWindowProperty.AutoSize: value = entry.AutoSize ? 1.0 : 0.0; return true;
                case NativeWindowProperty.AspectRatio: value = entry.AspectRatio; return true;
                case NativeWindowProperty.Topmost: value = entry.Topmost ? 1.0 : 0.0; return true;
                case NativeWindowProperty.Visible: value = entry.Visible ? 1.0 : 0.0; return true;
                case NativeWindowProperty.WindowWidth: value = entry.WindowWidth; return true;
                case NativeWindowProperty.WindowHeight: value = entry.WindowHeight; return true;
                case NativeWindowProperty.WindowX: value = entry.WindowX; return true;
                case NativeWindowProperty.WindowY: value = entry.WindowY; return true;
                default: return false;
            }
        }
    }

    /// <inheritdoc />
    public bool TrySetWindowProperty(string windowName, NativeWindowProperty property, double value)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(windowName) || !double.IsFinite(value))
        {
            return false;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return false;
            }
            switch (property)
            {
                case NativeWindowProperty.Fullscreen:
                    entry.Fullscreen = value >= 0.5;
                    return true;
                case NativeWindowProperty.AutoSize:
                    entry.AutoSize = value >= 0.5;
                    return true;
                case NativeWindowProperty.AspectRatio:
                    if (value < 0.0)
                    {
                        return false;
                    }
                    entry.AspectRatio = value;
                    return true;
                case NativeWindowProperty.Topmost:
                    entry.Topmost = value >= 0.5;
                    return true;
                case NativeWindowProperty.Visible:
                {
                    bool visible = value >= 0.5;
                    entry.Visible = visible;
                    if (entry.Window != 0)
                    {
                        SetNativeWindowVisible(_display, entry.Window, visible);
                    }
                    return true;
                }
                case NativeWindowProperty.WindowWidth:
                    if (!(value >= 1.0))
                    {
                        return false;
                    }
                    entry.WindowWidth = (int)Math.Round(value);
                    if (entry.Window != 0)
                    {
                        ResizeNativeWindow(_display, entry.Window, entry.WindowWidth, entry.WindowHeight);
                    }
                    return true;
                case NativeWindowProperty.WindowHeight:
                    if (!(value >= 1.0))
                    {
                        return false;
                    }
                    entry.WindowHeight = (int)Math.Round(value);
                    if (entry.Window != 0)
                    {
                        ResizeNativeWindow(_display, entry.Window, entry.WindowWidth, entry.WindowHeight);
                    }
                    return true;
                case NativeWindowProperty.WindowX:
                    entry.WindowX = (int)Math.Round(value);
                    if (entry.Window != 0)
                    {
                        MoveNativeWindow(_display, entry.Window, entry.WindowX, entry.WindowY);
                    }
                    return true;
                case NativeWindowProperty.WindowY:
                    entry.WindowY = (int)Math.Round(value);
                    if (entry.Window != 0)
                    {
                        MoveNativeWindow(_display, entry.Window, entry.WindowX, entry.WindowY);
                    }
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <inheritdoc />
    public void SetMouseCallback(string windowName, Action<NativeWindowMouseEvent>? callback)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (callback is null)
            {
                _mouseCallbacks.Remove(windowName);
            }
            else
            {
                _mouseCallbacks[windowName] = callback;
            }
        }
    }

    /// <inheritdoc />
    public void CreateTrackbar(
        string trackbarName,
        string windowName,
        int initialValue,
        int maxValue,
        Action<int>? onChange = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(trackbarName);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValue, 0);

        int clamped = Math.Clamp(initialValue, 0, maxValue);
        string key = MakeTrackbarKey(windowName, trackbarName);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _trackbars[key] = new TrackbarEntry(windowName, trackbarName, clamped, maxValue, onChange);
        }
        onChange?.Invoke(clamped);
    }

    /// <inheritdoc />
    public int GetTrackbarPos(string trackbarName, string windowName)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(trackbarName);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        string key = MakeTrackbarKey(windowName, trackbarName);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_trackbars.TryGetValue(key, out TrackbarEntry? entry))
            {
                throw new KeyNotFoundException($"Trackbar '{trackbarName}' not found on window '{windowName}'.");
            }
            return entry.Value;
        }
    }

    /// <inheritdoc />
    public void SetTrackbarPos(string trackbarName, string windowName, int value)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(trackbarName);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        string key = MakeTrackbarKey(windowName, trackbarName);
        Action<int>? cb;
        int clamped;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_trackbars.TryGetValue(key, out TrackbarEntry? entry))
            {
                throw new KeyNotFoundException($"Trackbar '{trackbarName}' not found on window '{windowName}'.");
            }
            clamped = Math.Clamp(value, 0, entry.MaxValue);
            if (clamped == entry.Value)
            {
                return;
            }
            entry.Value = clamped;
            cb = entry.OnChange;
        }
        cb?.Invoke(clamped);
    }

    /// <inheritdoc />
    public void Close(string windowName)
    {
        if (string.IsNullOrEmpty(windowName))
        {
            return;
        }
        nint display;
        nuint windowToDestroy = 0;
        nint bufferToFree = 0; int lenToFree = 0;
        lock (_sync)
        {
            display = _display;
            if (_windows.Remove(windowName, out WindowEntry? entry))
            {
                windowToDestroy = entry.Window;
                bufferToFree = entry.PixelBuffer; lenToFree = entry.PixelBufferLength;
                entry.PixelBuffer = 0; entry.PixelBufferLength = 0;
            }
            _mouseCallbacks.Remove(windowName);
            RemoveTrackbarsForWindowLocked(windowName);
        }
        if (windowToDestroy != 0)
        {
            DestroyNativeWindow(display, windowToDestroy);
        }
        FreeNativePixelBuffer(bufferToFree, lenToFree);
    }

    /// <inheritdoc />
    public void CloseAll()
    {
        nint display = 0;
        List<(nuint Window, nint Buffer, int Length)>? entries = null;
        lock (_sync)
        {
            if (_windows.Count == 0 && _mouseCallbacks.Count == 0 && _trackbars.Count == 0 && _display == 0)
            {
                return;
            }
            display = _display;
            _display = 0;
            if (_windows.Count > 0)
            {
                entries = new List<(nuint, nint, int)>(_windows.Count);
                foreach (WindowEntry entry in _windows.Values)
                {
                    entries.Add((entry.Window, entry.PixelBuffer, entry.PixelBufferLength)); entry.PixelBufferLength = 0;
                    entry.PixelBuffer = 0;
                }
                _windows.Clear();
            }
            _mouseCallbacks.Clear();
            _trackbars.Clear();
        }

        if (entries is not null)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Window != 0)
                {
                    DestroyNativeWindow(display, entries[i].Window);
                }
                FreeNativePixelBuffer(entries[i].Buffer, entries[i].Length);
            }
        }
        if (display != 0)
        {
            CloseNativeDisplay(display);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>釋放 X11 顯示連線與視窗資源（標準 Dispose 模式，支援子類覆寫）。</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (disposing)
        {
            CloseAll();
        }
    }

    /// <summary>派送滑鼠事件至已註冊回呼（供事件迴圈與 Extract-and-Override 單元測試使用）。</summary>
    protected void DispatchMouseEvent(string windowName, in NativeWindowMouseEvent args)
    {
        Action<NativeWindowMouseEvent>? cb;
        lock (_sync)
        {
            _mouseCallbacks.TryGetValue(windowName, out cb);
        }
        cb?.Invoke(args);
    }

    /// <summary>開啟 X11 Display 連線（Extract-and-Override 測試接縫）。</summary>
    protected virtual nint OpenNativeDisplay(out int screen)
    {
        nint display = X11NativeInterop.XOpenDisplay(null);
        if (display == 0)
        {
            throw new InvalidOperationException("Failed to open X11 display (XOpenDisplay returned NULL).");
        }
        screen = X11NativeInterop.XDefaultScreen(display);
        return display;
    }

    /// <summary>關閉 X11 Display 連線（Extract-and-Override 測試接縫）。</summary>
    protected virtual void CloseNativeDisplay(nint display)
    {
        if (display != 0)
        {
            _ = X11NativeInterop.XCloseDisplay(display);
        }
    }

    /// <summary>建立 X11 原生視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual nuint CreateNativeWindow(nint display, int screen, string windowName, int width, int height)
    {
        nuint root = X11NativeInterop.XRootWindow(display, screen);
        nuint window = X11NativeInterop.XCreateSimpleWindow(
            display,
            root,
            0,
            0,
            (uint)Math.Max(1, width),
            (uint)Math.Max(1, height),
            0,
            0,
            0);
        if (window == 0)
        {
            throw new InvalidOperationException($"Failed to create X11 window '{windowName}'.");
        }
        _ = X11NativeInterop.XStoreName(display, window, windowName);
        nint mask = X11NativeInterop.KeyPressMask |
                    X11NativeInterop.ButtonPressMask |
                    X11NativeInterop.ButtonReleaseMask |
                    X11NativeInterop.PointerMotionMask |
                    X11NativeInterop.ExposureMask |
                    X11NativeInterop.StructureNotifyMask;
        _ = X11NativeInterop.XSelectInput(display, window, mask);
        _ = X11NativeInterop.XMapWindow(display, window);
        return window;
    }

    /// <summary>銷毀 X11 原生視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual void DestroyNativeWindow(nint display, nuint window)
    {
        if (display != 0 && window != 0)
        {
            _ = X11NativeInterop.XDestroyWindow(display, window);
        }
    }

    /// <summary>移動 X11 原生視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual void MoveNativeWindow(nint display, nuint window, int x, int y)
    {
        if (display != 0 && window != 0)
        {
            _ = X11NativeInterop.XMoveWindow(display, window, x, y);
        }
    }

    /// <summary>調整 X11 原生視窗尺寸（Extract-and-Override 測試接縫）。</summary>
    protected virtual void ResizeNativeWindow(nint display, nuint window, int width, int height)
    {
        if (display != 0 && window != 0)
        {
            _ = X11NativeInterop.XResizeWindow(display, window, (uint)Math.Max(1, width), (uint)Math.Max(1, height));
        }
    }

    /// <summary>設定 X11 原生視窗標題（Extract-and-Override 測試接縫）。</summary>
    protected virtual void SetNativeWindowTitle(nint display, nuint window, string title)
    {
        if (display != 0 && window != 0)
        {
            _ = X11NativeInterop.XStoreName(display, window, title);
        }
    }

    /// <summary>顯示或隱藏 X11 原生視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual void SetNativeWindowVisible(nint display, nuint window, bool visible)
    {
        if (display == 0 || window == 0)
        {
            return;
        }
        _ = visible
            ? X11NativeInterop.XMapWindow(display, window)
            : X11NativeInterop.XUnmapWindow(display, window);
    }

    /// <summary>將原生 BGRA 像素緩衝區呈現至 X11 視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual unsafe void PresentNativeFrame(nint display, int screen, nuint window, nint bgraBuffer, int width, int height)
    {
        if (display == 0 || window == 0 || bgraBuffer == 0)
        {
            return;
        }
        nint visual = X11NativeInterop.XDefaultVisual(display, screen);
        int depth = X11NativeInterop.XDefaultDepth(display, screen);
        nint gc = X11NativeInterop.XDefaultGC(display, screen);
        int bytesPerLine = checked(width * 4);
        nint xImage = X11NativeInterop.XCreateImage(
            display,
            visual,
            (uint)depth,
            X11NativeInterop.ZPixmap,
            0,
            bgraBuffer,
            (uint)width,
            (uint)height,
            32,
            bytesPerLine);
        if (xImage == 0)
        {
            return;
        }
        try
        {
            _ = X11NativeInterop.XPutImage(display, window, gc, xImage, 0, 0, 0, 0, (uint)width, (uint)height);
        }
        finally
        {
            // Clear data pointer before XFree so libX11 never frees our NativeMemory pixel buffer.
            ((X11NativeInterop.XImage*)xImage)->Data = 0;
            _ = X11NativeInterop.XFree(xImage);
        }
    }

    /// <summary>輪詢 X11 事件佇列並回傳按鍵事件（Extract-and-Override 測試接縫）。</summary>
    protected virtual unsafe NativeWindowKeyEvent PollNativeKey(nint display, int delayMs)
    {
        if (display == 0)
        {
            return NativeWindowKeyEvent.None;
        }

        long deadline = delayMs > 0 ? Environment.TickCount64 + delayMs : long.MaxValue;
        nint* eventSlots = stackalloc nint[XEventSlotCount];
        while (true)
        {
            while (X11NativeInterop.XPending(display) > 0)
            {
                _ = X11NativeInterop.XNextEvent(display, (nint)eventSlots);
                byte* evBytes = (byte*)eventSlots;
                int eventType = *(int*)(evBytes + OffsetEventType);
                if (eventType == X11NativeInterop.KeyPress)
                {
                    uint state = *(uint*)(evBytes + OffsetKeyState);
                    int keyCode = (int)*(uint*)(evBytes + OffsetKeyCodeOrButton);
                    bool shift = (state & X11NativeInterop.ShiftMask) != 0;
                    bool ctrl = (state & X11NativeInterop.ControlMask) != 0;
                    bool alt = (state & X11NativeInterop.Mod1Mask) != 0;
                    return new NativeWindowKeyEvent(keyCode, keyCode, HasKey: true, shift, ctrl, alt);
                }

                if (eventType is X11NativeInterop.MotionNotify or X11NativeInterop.ButtonPress or X11NativeInterop.ButtonRelease)
                {
                    nuint eventWindow = *(nuint*)(evBytes + OffsetEventWindow);
                    int x = *(int*)(evBytes + OffsetKeyX);
                    int y = *(int*)(evBytes + OffsetKeyY);
                    uint state = *(uint*)(evBytes + OffsetKeyState);
                    int button = eventType == X11NativeInterop.MotionNotify ? 0 : (int)*(uint*)(evBytes + OffsetKeyCodeOrButton);
                    TryDispatchX11MouseEvent(eventWindow, eventType, x, y, state, button);
                }
            }

            if (delayMs > 0 && Environment.TickCount64 >= deadline)
            {
                return NativeWindowKeyEvent.None;
            }
            if (delayMs <= 0)
            {
                return NativeWindowKeyEvent.None;
            }
            Thread.Sleep(1);
        }
    }

    internal void TryDispatchX11MouseEvent(nuint eventWindow, int eventType, int x, int y, uint state, int button)
    {
        if (eventWindow == 0)
        {
            return;
        }

        string? targetWindow = null;
        lock (_sync)
        {
            foreach (WindowEntry entry in _windows.Values)
            {
                if (entry.Window == eventWindow)
                {
                    targetWindow = entry.WindowName;
                    break;
                }
            }
        }
        if (targetWindow is null)
        {
            return;
        }

        NativeMouseEventKind kind;
        int wheelDelta = 0;
        if (eventType == X11NativeInterop.MotionNotify)
        {
            kind = NativeMouseEventKind.MouseMove;
        }
        else if (eventType == X11NativeInterop.ButtonPress && button == X11NativeInterop.ButtonWheelUp)
        {
            kind = NativeMouseEventKind.MouseWheel;
            wheelDelta = WheelDeltaStep;
        }
        else if (eventType == X11NativeInterop.ButtonPress && button == X11NativeInterop.ButtonWheelDown)
        {
            kind = NativeMouseEventKind.MouseWheel;
            wheelDelta = -WheelDeltaStep;
        }
        else if (eventType == X11NativeInterop.ButtonPress)
        {
            kind = button switch
            {
                X11NativeInterop.ButtonLeft => NativeMouseEventKind.LeftButtonDown,
                X11NativeInterop.ButtonMiddle => NativeMouseEventKind.MiddleButtonDown,
                X11NativeInterop.ButtonRight => NativeMouseEventKind.RightButtonDown,
                _ => NativeMouseEventKind.MouseMove
            };
        }
        else
        {
            kind = button switch
            {
                X11NativeInterop.ButtonLeft => NativeMouseEventKind.LeftButtonUp,
                X11NativeInterop.ButtonMiddle => NativeMouseEventKind.MiddleButtonUp,
                X11NativeInterop.ButtonRight => NativeMouseEventKind.RightButtonUp,
                _ => NativeMouseEventKind.MouseMove
            };
        }

        NativeMouseButtons buttons = NativeMouseButtons.None;
        if ((state & X11NativeInterop.ShiftMask) != 0) buttons |= NativeMouseButtons.Shift;
        if ((state & X11NativeInterop.ControlMask) != 0) buttons |= NativeMouseButtons.Control;
        if ((state & X11NativeInterop.Mod1Mask) != 0) buttons |= NativeMouseButtons.Alt;

        var args = new NativeWindowMouseEvent(kind, x, y, wheelDelta, buttons);
        DispatchMouseEvent(targetWindow, in args);
    }

    private void EnsureDisplayOpenLocked()
    {
        if (_display == 0)
        {
            _display = OpenNativeDisplay(out _screen);
        }
    }

    private static unsafe void EnsureNativePixelBuffer(WindowEntry entry, int requiredBytes)
    {
        if (entry.PixelBuffer != 0 && entry.PixelBufferLength >= requiredBytes)
        {
            return;
        }
        FreeNativePixelBuffer(entry.PixelBuffer, entry.PixelBufferLength);
        entry.PixelBuffer = 0;
        entry.PixelBufferLength = 0;
        entry.PixelBuffer = (nint)NativeMemory.AlignedAlloc((nuint)requiredBytes, 64);
        Interlocked.Increment(ref s_activeNativeBlocks);
        GC.AddMemoryPressure(requiredBytes);
        entry.PixelBufferLength = requiredBytes;
    }

    private static unsafe void WriteConvertedBgra(
        ReadOnlySpan<byte> src,
        in PixmapInfo srcInfo,
        in PixmapInfo dstInfo,
        int srcStride,
        int width,
        int bgraLen,
        nint dstPtr)
    {
        var dstSpan = new Span<byte>((void*)dstPtr, bgraLen);
        PixelConverter.Convert(src, in srcInfo, dstSpan, in dstInfo, srcStride, width * 4);
    }

    private static unsafe void FreeNativePixelBuffer(nint ptr, int byteLength)
    {
        if (ptr != 0)
        {
            NativeMemory.AlignedFree((void*)ptr);
            if (byteLength > 0) GC.RemoveMemoryPressure(byteLength);
            Interlocked.Decrement(ref s_activeNativeBlocks);
        }
    }

    private void RemoveTrackbarsForWindowLocked(string windowName)
    {
        List<string>? keysToRemove = null;
        foreach (var pair in _trackbars)
        {
            if (string.Equals(pair.Value.WindowName, windowName, StringComparison.Ordinal))
            {
                keysToRemove ??= new List<string>(2);
                keysToRemove.Add(pair.Key);
            }
        }
        if (keysToRemove is null)
        {
            return;
        }
        for (int i = 0; i < keysToRemove.Count; i++)
        {
            _trackbars.Remove(keysToRemove[i]);
        }
    }

    private static string MakeTrackbarKey(string windowName, string trackbarName) => $"{windowName}\0{trackbarName}";

    private sealed class WindowEntry(nuint window, int width, int height, string windowName)
    {
        public nuint Window { get; } = window;
        public string WindowName { get; } = windowName;
        public string Title { get; set; } = windowName;
        public int ImageWidth { get; set; } = width;
        public int ImageHeight { get; set; } = height;
        public int WindowWidth { get; set; } = width;
        public int WindowHeight { get; set; } = height;
        public int WindowX { get; set; }
        public int WindowY { get; set; }
        public bool AutoSize { get; set; } = true;
        public bool Fullscreen { get; set; }
        public bool Topmost { get; set; }
        public bool Visible { get; set; } = true;
        public double AspectRatio { get; set; }
        public nint PixelBuffer { get; set; }
        public int PixelBufferLength { get; set; }
    }

    private sealed class TrackbarEntry(string windowName, string trackbarName, int value, int maxValue, Action<int>? onChange)
    {
        public string WindowName { get; } = windowName;
        public string TrackbarName { get; } = trackbarName;
        public int Value { get; set; } = value;
        public int MaxValue { get; } = maxValue;
        public Action<int>? OnChange { get; } = onChange;
    }
}
