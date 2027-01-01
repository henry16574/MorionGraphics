using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 零第三方相依 Windows Win32 原生互動視窗宿主（實作 <see cref="INativeWindowHost"/>）。
/// 透過 <see cref="Win32HwndSurfacePresenter"/> 呈現影格，完全採用 <see cref="LibraryImportAttribute"/> 與
/// <see cref="UnmanagedCallersOnlyAttribute"/> 確保 NativeAOT 相容。
/// </summary>
[SupportedOSPlatform("windows")]
public partial class Win32NativeWindowHost : INativeWindowHost
{
    private const string WindowClassName = "MorionNativeWindowClass";
    private const uint CsDblClks = 0x0008;
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WmDestroy = 0x0002;
    private const uint WmQuit = 0x0012;
    private const uint WmKeyDown = 0x0100;
    private const uint PmRemove = 0x0001;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlStyle = -16;
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int CwUseDefault = unchecked((int)0x80000000);
    private const nint HwndTopMost = -1;
    private const nint HwndNoTopMost = -2;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;

    private static readonly Lock ClassLock = new();
    private static bool s_classRegistered;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, WindowEntry> _windows = new(StringComparer.Ordinal);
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
        int rgbaLen = checked(w * h * 4);
        var dstInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        bool needsCreate;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            needsCreate = !_windows.ContainsKey(windowName);
        }

        nint discardHwnd = 0;
        IDisposable? discardSurface = null;
        nint pendingParentHwnd = 0;
        bool createdNewEntry = false;
        bool throwDisposedAfterCleanup = false;

        if (needsCreate)
        {
            // CreateWindowExW / ShowWindow must run outside _sync to avoid cross-thread deadlock with WndProc.
            IMorionSurfaceHost createdSurface = CreateWindowSurface(windowName, w, h, out nint createdHwnd);
            lock (_sync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    discardHwnd = createdHwnd;
                    discardSurface = createdSurface as IDisposable;
                    throwDisposedAfterCleanup = true;
                }
                else if (_windows.ContainsKey(windowName))
                {
                    discardHwnd = createdHwnd;
                    discardSurface = createdSurface as IDisposable;
                }
                else
                {
                    var newEntry = new WindowEntry(createdHwnd, createdSurface, w, h, GC.AllocateUninitializedArray<byte>(rgbaLen), windowName);
                    _windows[windowName] = newEntry;
                    RegisterHwndHost(createdHwnd, this, windowName);
                    pendingParentHwnd = createdHwnd;
                    createdNewEntry = true;
                }
            }
        }

        if (discardHwnd != 0)
        {
            DestroyNativeWindow(discardHwnd);
        }
        discardSurface?.Dispose();
        if (throwDisposedAfterCleanup)
        {
            ObjectDisposedException.ThrowIf(true, this);
        }

        if (createdNewEntry && pendingParentHwnd != 0)
        {
            AttachPendingTrackbars(windowName, pendingParentHwnd);
        }

        nint resizeHwnd = 0;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return;
            }
            if (entry.RgbaScratch.Length < rgbaLen)
            {
                entry.RgbaScratch = GC.AllocateUninitializedArray<byte>(rgbaLen);
            }
            if (entry.ImageWidth != w || entry.ImageHeight != h)
            {
                entry.ImageWidth = w;
                entry.ImageHeight = h;
                if (entry.AutoSize)
                {
                    entry.WindowWidth = w;
                    entry.WindowHeight = h;
                    if (entry.Surface is Win32HwndSurfacePresenter presenter)
                    {
                        presenter.UpdateBounds(w, h);
                    }
                    resizeHwnd = entry.Hwnd;
                }
            }
        }

        // SetWindowPos must run outside _sync to avoid cross-thread deadlock with WndProc.
        if (resizeHwnd != 0)
        {
            ResizeNativeWindow(resizeHwnd, w, h);
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return;
            }
            if (entry.RgbaScratch.Length < rgbaLen)
            {
                entry.RgbaScratch = GC.AllocateUninitializedArray<byte>(rgbaLen);
            }
            PixelConverter.Convert(pixels, in info, entry.RgbaScratch.AsSpan(0, rgbaLen), in dstInfo, srcStride, w * 4);
            entry.Surface.Present(entry.RgbaScratch, w, h);
        }
    }

    /// <inheritdoc />
    public NativeWindowKeyEvent PollKey(int delayMs = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return PollNativeMessage(delayMs);
    }

    /// <inheritdoc />
    public void MoveWindow(string windowName, int x, int y)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        nint hwnd;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowX = x;
            entry.WindowY = y;
            hwnd = entry.Hwnd;
        }
        if (hwnd != 0)
        {
            MoveNativeWindow(hwnd, x, y);
        }
    }

    /// <inheritdoc />
    public void ResizeWindow(string windowName, int width, int height)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        nint hwnd;
        IMorionSurfaceHost surface;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowWidth = width;
            entry.WindowHeight = height;
            hwnd = entry.Hwnd;
            surface = entry.Surface;
        }
        if (surface is Win32HwndSurfacePresenter presenter)
        {
            presenter.UpdateBounds(width, height);
        }
        if (hwnd != 0)
        {
            ResizeNativeWindow(hwnd, width, height);
        }
    }

    /// <inheritdoc />
    public void SetWindowTitle(string windowName, string title)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentNullException.ThrowIfNull(title);
        nint hwnd;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.Title = title;
            hwnd = entry.Hwnd;
        }
        if (hwnd != 0)
        {
            SetNativeWindowTitle(hwnd, title);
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

        nint hwnd;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return false;
            }
            hwnd = entry.Hwnd;
            switch (property)
            {
                case NativeWindowProperty.Fullscreen:
                    value = entry.Fullscreen ? 1.0 : 0.0;
                    return true;
                case NativeWindowProperty.AutoSize:
                    value = entry.AutoSize ? 1.0 : 0.0;
                    return true;
                case NativeWindowProperty.AspectRatio:
                    value = entry.AspectRatio;
                    return true;
                case NativeWindowProperty.Topmost:
                    value = entry.Topmost ? 1.0 : 0.0;
                    return true;
                case NativeWindowProperty.Visible:
                    if (hwnd != 0 && TryGetNativeWindowProperty(hwnd, property, out double visibleVal))
                    {
                        entry.Visible = visibleVal >= 0.5;
                        value = visibleVal;
                        return true;
                    }
                    value = entry.Visible ? 1.0 : 0.0;
                    return true;
                case NativeWindowProperty.WindowWidth:
                    if (hwnd != 0 && TryGetNativeWindowProperty(hwnd, property, out double widthVal))
                    {
                        entry.WindowWidth = (int)Math.Round(widthVal);
                        value = widthVal;
                        return true;
                    }
                    value = entry.WindowWidth;
                    return true;
                case NativeWindowProperty.WindowHeight:
                    if (hwnd != 0 && TryGetNativeWindowProperty(hwnd, property, out double heightVal))
                    {
                        entry.WindowHeight = (int)Math.Round(heightVal);
                        value = heightVal;
                        return true;
                    }
                    value = entry.WindowHeight;
                    return true;
                case NativeWindowProperty.WindowX:
                    if (hwnd != 0 && TryGetNativeWindowProperty(hwnd, property, out double xVal))
                    {
                        entry.WindowX = (int)Math.Round(xVal);
                        value = xVal;
                        return true;
                    }
                    value = entry.WindowX;
                    return true;
                case NativeWindowProperty.WindowY:
                    if (hwnd != 0 && TryGetNativeWindowProperty(hwnd, property, out double yVal))
                    {
                        entry.WindowY = (int)Math.Round(yVal);
                        value = yVal;
                        return true;
                    }
                    value = entry.WindowY;
                    return true;
                default:
                    return false;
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

        nint hwnd;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                return false;
            }
            hwnd = entry.Hwnd;

            switch (property)
            {
                case NativeWindowProperty.Fullscreen:
                {
                    bool enable = value >= 0.5;
                    if (hwnd != 0 && !TrySetNativeWindowProperty(hwnd, property, enable ? 1.0 : 0.0))
                    {
                        return false;
                    }
                    entry.Fullscreen = enable;
                    return true;
                }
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
                {
                    bool topmost = value >= 0.5;
                    if (hwnd != 0 && !TrySetNativeWindowProperty(hwnd, property, topmost ? 1.0 : 0.0))
                    {
                        return false;
                    }
                    entry.Topmost = topmost;
                    return true;
                }
                case NativeWindowProperty.Visible:
                {
                    bool visible = value >= 0.5;
                    if (hwnd != 0 && !TrySetNativeWindowProperty(hwnd, property, visible ? 1.0 : 0.0))
                    {
                        return false;
                    }
                    entry.Visible = visible;
                    return true;
                }
                case NativeWindowProperty.WindowWidth:
                    if (!(value >= 1.0))
                    {
                        return false;
                    }
                    entry.WindowWidth = (int)Math.Round(value);
                    return hwnd == 0 || TrySetNativeWindowProperty(hwnd, property, entry.WindowWidth);
                case NativeWindowProperty.WindowHeight:
                    if (!(value >= 1.0))
                    {
                        return false;
                    }
                    entry.WindowHeight = (int)Math.Round(value);
                    return hwnd == 0 || TrySetNativeWindowProperty(hwnd, property, entry.WindowHeight);
                case NativeWindowProperty.WindowX:
                    entry.WindowX = (int)Math.Round(value);
                    return hwnd == 0 || TrySetNativeWindowProperty(hwnd, property, entry.WindowX);
                case NativeWindowProperty.WindowY:
                    entry.WindowY = (int)Math.Round(value);
                    return hwnd == 0 || TrySetNativeWindowProperty(hwnd, property, entry.WindowY);
                default:
                    return false;
            }
        }
    }

    /// <inheritdoc />
    public void Close(string windowName)
    {
        if (string.IsNullOrEmpty(windowName))
        {
            return;
        }
        nint hwndToDestroy = 0;
        IDisposable? surfaceToDispose = null;
        lock (_sync)
        {
            if (_windows.Remove(windowName, out WindowEntry? entry))
            {
                hwndToDestroy = entry.Hwnd;
                surfaceToDispose = entry.Surface as IDisposable;
            }
            _mouseCallbacks.Remove(windowName);
            RemoveTrackbarsForWindowLocked(windowName);
        }
        if (hwndToDestroy != 0)
        {
            UnregisterHwndHost(hwndToDestroy);
            DestroyNativeWindow(hwndToDestroy);
        }
        surfaceToDispose?.Dispose();
    }

    /// <inheritdoc />
    public void CloseAll()
    {
        List<(nint Hwnd, IDisposable? Surface)>? entries = null;
        lock (_sync)
        {
            if (_windows.Count == 0 && _mouseCallbacks.Count == 0 && _trackbars.Count == 0)
            {
                return;
            }
            entries = new List<(nint, IDisposable?)>(_windows.Count);
            foreach (WindowEntry entry in _windows.Values)
            {
                entries.Add((entry.Hwnd, entry.Surface as IDisposable));
            }
            _windows.Clear();
            _mouseCallbacks.Clear();
            _trackbars.Clear();
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Hwnd != 0)
            {
                UnregisterHwndHost(entries[i].Hwnd);
                DestroyNativeWindow(entries[i].Hwnd);
            }
            entries[i].Surface?.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>釋放視窗宿主資源（標準 Dispose 模式，支援子類覆寫）。</summary>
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

    /// <summary>建立原生視窗與對應呈現表面（Extract-and-Override 測試接縫）。</summary>
    protected virtual IMorionSurfaceHost CreateWindowSurface(string windowName, int width, int height, out nint hwnd)
    {
        EnsureWindowClassRegistered();
        var rect = new NativeRect { Left = 0, Top = 0, Right = width, Bottom = height };
        _ = AdjustWindowRect(ref rect, WsOverlappedWindow, 0);
        int winW = Math.Max(1, rect.Right - rect.Left);
        int winH = Math.Max(1, rect.Bottom - rect.Top);

        nint hInstance = GetModuleHandleW(null);
        hwnd = CreateWindowExW(
            0,
            WindowClassName,
            windowName,
            WsOverlappedWindow | WsVisible,
            CwUseDefault,
            CwUseDefault,
            winW,
            winH,
            0,
            0,
            hInstance,
            0);

        if (hwnd == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"Failed to create Win32 native window '{windowName}' (Win32 error {err}).");
        }

        _ = ShowWindow(hwnd, SwShow);
        try
        {
            return new Win32HwndSurfacePresenter(hwnd, width, height);
        }
        catch
        {
            _ = DestroyWindow(hwnd);
            hwnd = 0;
            throw;
        }
    }

    /// <summary>銷毀原生視窗句柄（Extract-and-Override 測試接縫）。</summary>
    protected virtual void DestroyNativeWindow(nint hwnd)
    {
        if (hwnd != 0)
        {
            _ = DestroyWindow(hwnd);
        }
    }

    /// <summary>移動原生視窗位置（Extract-and-Override 測試接縫）。</summary>
    protected virtual void MoveNativeWindow(nint hwnd, int x, int y)
    {
        if (hwnd != 0)
        {
            _ = SetWindowPos(hwnd, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
    }

    /// <summary>調整原生視窗客戶區大小（Extract-and-Override 測試接縫）。</summary>
    protected virtual void ResizeNativeWindow(nint hwnd, int width, int height)
    {
        var rect = new NativeRect { Left = 0, Top = 0, Right = width, Bottom = height };
        _ = AdjustWindowRect(ref rect, WsOverlappedWindow, 0);
        _ = SetWindowPos(hwnd, 0, 0, 0, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top), SwpNoMove | SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>設定原生視窗標題文字（Extract-and-Override 測試接縫）。</summary>
    protected virtual void SetNativeWindowTitle(nint hwnd, string title)
    {
        if (hwnd != 0)
        {
            _ = SetWindowTextW(hwnd, title);
        }
    }

    /// <summary>讀取原生視窗屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TryGetNativeWindowProperty(nint hwnd, NativeWindowProperty property, out double value)
    {
        value = 0;
        if (hwnd == 0)
        {
            return false;
        }

        if (property == NativeWindowProperty.Visible)
        {
            value = IsWindowVisible(hwnd) != 0 ? 1.0 : 0.0;
            return true;
        }

        if (GetWindowRect(hwnd, out NativeRect rect) == 0)
        {
            return false;
        }

        switch (property)
        {
            case NativeWindowProperty.WindowWidth:
                value = Math.Max(0, rect.Right - rect.Left);
                return true;
            case NativeWindowProperty.WindowHeight:
                value = Math.Max(0, rect.Bottom - rect.Top);
                return true;
            case NativeWindowProperty.WindowX:
                value = rect.Left;
                return true;
            case NativeWindowProperty.WindowY:
                value = rect.Top;
                return true;
            default:
                return false;
        }
    }

    /// <summary>設定原生視窗屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TrySetNativeWindowProperty(nint hwnd, NativeWindowProperty property, double value)
    {
        if (hwnd == 0)
        {
            return false;
        }

        switch (property)
        {
            case NativeWindowProperty.Fullscreen:
                return ApplyFullscreen(hwnd, value >= 0.5);
            case NativeWindowProperty.Topmost:
                return SetWindowPos(hwnd, value >= 0.5 ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate) != 0;
            case NativeWindowProperty.Visible:
                _ = ShowWindow(hwnd, value >= 0.5 ? SwShow : SwHide);
                return true;
            case NativeWindowProperty.WindowWidth:
            {
                if (GetWindowRect(hwnd, out NativeRect r) == 0)
                {
                    return false;
                }
                return SetWindowPos(hwnd, 0, 0, 0, Math.Max(1, (int)Math.Round(value)), Math.Max(1, r.Bottom - r.Top), SwpNoMove | SwpNoZOrder | SwpNoActivate) != 0;
            }
            case NativeWindowProperty.WindowHeight:
            {
                if (GetWindowRect(hwnd, out NativeRect r) == 0)
                {
                    return false;
                }
                return SetWindowPos(hwnd, 0, 0, 0, Math.Max(1, r.Right - r.Left), Math.Max(1, (int)Math.Round(value)), SwpNoMove | SwpNoZOrder | SwpNoActivate) != 0;
            }
            case NativeWindowProperty.WindowX:
            {
                if (GetWindowRect(hwnd, out NativeRect r) == 0)
                {
                    return false;
                }
                return SetWindowPos(hwnd, 0, (int)Math.Round(value), r.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate) != 0;
            }
            case NativeWindowProperty.WindowY:
            {
                if (GetWindowRect(hwnd, out NativeRect r) == 0)
                {
                    return false;
                }
                return SetWindowPos(hwnd, 0, r.Left, (int)Math.Round(value), 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate) != 0;
            }
            default:
                return false;
        }
    }

    /// <summary>查詢目前是否尚有開啟中之視窗（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool HasOpenWindows()
    {
        lock (_sync)
        {
            return _windows.Count > 0;
        }
    }

    /// <summary>輪詢 Win32 訊息佇列並回傳按鍵事件（Extract-and-Override 測試接縫）。</summary>
    protected virtual NativeWindowKeyEvent PollNativeMessage(int delayMs)
    {
        long deadline = delayMs > 0 ? Environment.TickCount64 + delayMs : long.MaxValue;
        while (true)
        {
            while (PeekMessageW(out NativeMsg msg, 0, 0, 0, PmRemove) != 0)
            {
                if (msg.Message == WmQuit)
                {
                    return NativeWindowKeyEvent.None;
                }
                _ = TranslateMessage(in msg);
                _ = DispatchMessageW(in msg);
                if (msg.Message == WmKeyDown)
                {
                    int vk = (int)(msg.WParam & 0xFFFF);
                    int extKey = MapExtendedKeyCode(vk);
                    bool shift = (GetKeyState(VkShift) & 0x8000) != 0;
                    bool ctrl = (GetKeyState(VkControl) & 0x8000) != 0;
                    bool alt = (GetKeyState(VkMenu) & 0x8000) != 0;
                    return new NativeWindowKeyEvent(vk, extKey, HasKey: true, shift, ctrl, alt);
                }
            }

            if (delayMs > 0 && Environment.TickCount64 >= deadline)
            {
                return NativeWindowKeyEvent.None;
            }
            if (delayMs <= 0 && !HasOpenWindows())
            {
                return NativeWindowKeyEvent.None;
            }
            Thread.Sleep(1);
        }
    }

    private static int MapExtendedKeyCode(int vk) => vk switch
    {
        >= 0x21 and <= 0x28 => vk << 16,
        0x2D or 0x2E => vk << 16,
        >= 0x70 and <= 0x7B => vk << 16,
        _ => vk
    };

    private bool ApplyFullscreen(nint hwnd, bool enable)
    {
        WindowEntry? entry = FindWindowByHwndLocked(hwnd);
        if (entry is null)
        {
            return false;
        }

        if (enable)
        {
            if (!entry.Fullscreen)
            {
                entry.SavedStyle = GetWindowStyle(hwnd);
                _ = GetWindowRect(hwnd, out entry.SavedRect);
            }
            nint monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (monitor == 0 || GetMonitorInfoW(monitor, ref mi) == 0)
            {
                return false;
            }
            nint newStyle = (entry.SavedStyle & ~(nint)WsOverlappedWindow) | unchecked((nint)WsPopup) | (nint)WsVisible;
            _ = SetWindowStyle(hwnd, newStyle);
            int w = Math.Max(1, mi.RcMonitor.Right - mi.RcMonitor.Left);
            int h = Math.Max(1, mi.RcMonitor.Bottom - mi.RcMonitor.Top);
            return SetWindowPos(hwnd, 0, mi.RcMonitor.Left, mi.RcMonitor.Top, w, h, SwpNoZOrder | SwpFrameChanged | SwpNoActivate) != 0;
        }

        nint restoreStyle = entry.SavedStyle != 0 ? entry.SavedStyle : (nint)(WsOverlappedWindow | WsVisible);
        _ = SetWindowStyle(hwnd, restoreStyle);
        NativeRect r = entry.SavedRect;
        int rw = Math.Max(1, r.Right - r.Left);
        int rh = Math.Max(1, r.Bottom - r.Top);
        return SetWindowPos(hwnd, 0, r.Left, r.Top, rw, rh, SwpNoZOrder | SwpFrameChanged | SwpNoActivate) != 0;
    }

    private WindowEntry? FindWindowByHwndLocked(nint hwnd)
    {
        foreach (WindowEntry entry in _windows.Values)
        {
            if (entry.Hwnd == hwnd)
            {
                return entry;
            }
        }
        return null;
    }
}
