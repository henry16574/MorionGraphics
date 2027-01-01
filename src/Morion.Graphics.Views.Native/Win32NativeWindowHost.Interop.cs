using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Views.Native;

public partial class Win32NativeWindowHost
{
    private const uint WmHScroll = 0x0114;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMButtonDown = 0x0207;
    private const uint WmMButtonUp = 0x0208;
    private const uint WmMouseWheel = 0x020A;

    private const uint WsChild = 0x40000000;
    private const uint TbsAutoTicks = 0x0001;
    private const uint TbmGetPos = 0x0400;
    private const uint TbmSetPos = 0x0405;
    private const uint TbmSetRangeMin = 0x0407;
    private const uint TbmSetRangeMax = 0x0408;
    private const uint IccBarClasses = 0x00000004;

    private const int MkLButton = 0x0001;
    private const int MkRButton = 0x0002;
    private const int MkShift = 0x0004;
    private const int MkControl = 0x0008;
    private const int MkMButton = 0x0010;

    private static readonly Lock CommonControlsLock = new();
    private static bool s_commonControlsInitialized;

    private static readonly Lock HwndMapLock = new();
    private static readonly Dictionary<nint, (Win32NativeWindowHost Host, string WindowName)> HwndHostMap = [];

    private readonly Dictionary<string, Action<NativeWindowMouseEvent>> _mouseCallbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackbarEntry> _trackbars = new(StringComparer.Ordinal);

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
        Action<int>? cbToInvoke = null;
        nint oldControlHwnd = 0;
        nint staleControlHwnd = 0;
        int ordinal;
        nint parentHwnd;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ordinal = _trackbars.TryGetValue(key, out TrackbarEntry? existing)
                ? existing.Ordinal
                : CountTrackbarsForWindowLocked(windowName);
            parentHwnd = _windows.TryGetValue(windowName, out WindowEntry? win) ? win.Hwnd : 0;
        }

        // CreateWindowExW / SendMessageW must run outside _sync to avoid cross-thread deadlock with WndProc.
        nint controlHwnd = CreateNativeTrackbar(parentHwnd, trackbarName, ordinal, clamped, maxValue);

        bool throwDisposed = false;
        lock (_sync)
        {
            bool disposed = Volatile.Read(ref _disposed) != 0;
            nint currentParent = _windows.TryGetValue(windowName, out WindowEntry? win) ? win.Hwnd : 0;
            if (disposed || (parentHwnd != 0 && currentParent != parentHwnd))
            {
                staleControlHwnd = controlHwnd;
                throwDisposed = disposed;
            }
            else
            {
                if (_trackbars.TryGetValue(key, out TrackbarEntry? existing))
                {
                    oldControlHwnd = existing.ControlHwnd;
                }
                _trackbars[key] = new TrackbarEntry(windowName, trackbarName, controlHwnd, ordinal, clamped, maxValue, onChange);
                cbToInvoke = onChange;
            }
        }

        if (staleControlHwnd != 0)
        {
            DestroyNativeWindow(staleControlHwnd);
        }
        if (throwDisposed)
        {
            ObjectDisposedException.ThrowIf(true, this);
        }
        if (staleControlHwnd != 0)
        {
            return;
        }
        if (oldControlHwnd != 0)
        {
            DestroyNativeWindow(oldControlHwnd);
        }

        cbToInvoke?.Invoke(clamped);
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
        Action<int>? cb = null;
        int clamped;
        nint controlHwnd;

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
            controlHwnd = entry.ControlHwnd;
            cb = entry.OnChange;
        }

        // SendMessageW must run outside _sync to avoid cross-thread deadlock with WM_HSCROLL.
        if (controlHwnd != 0)
        {
            SetNativeTrackbarPos(controlHwnd, clamped);
        }

        cb?.Invoke(clamped);
    }

    /// <summary>派送滑鼠事件至已註冊回呼（供視窗程序與 Extract-and-Override 單元測試使用）。</summary>
    protected void DispatchMouseEvent(string windowName, in NativeWindowMouseEvent args)
    {
        Action<NativeWindowMouseEvent>? cb;
        lock (_sync)
        {
            _mouseCallbacks.TryGetValue(windowName, out cb);
        }
        cb?.Invoke(args);
    }

    /// <summary>建立原生 Win32 Trackbar 子控制項（Extract-and-Override 測試接縫）。</summary>
    protected virtual nint CreateNativeTrackbar(nint parentHwnd, string trackbarName, int ordinal, int initialValue, int maxValue)
    {
        if (parentHwnd == 0)
        {
            return 0;
        }
        EnsureCommonControlsInitialized();
        nint hInstance = GetModuleHandleW(null);
        int y = ordinal * 30;
        nint ctrl = CreateWindowExW(
            0,
            "msctls_trackbar32",
            trackbarName,
            WsChild | WsVisible | TbsAutoTicks,
            8,
            y,
            240,
            26,
            parentHwnd,
            0,
            hInstance,
            0);
        if (ctrl != 0)
        {
            _ = SendMessageW(ctrl, TbmSetRangeMin, 0u, 0);
            _ = SendMessageW(ctrl, TbmSetRangeMax, 1u, maxValue);
            _ = SendMessageW(ctrl, TbmSetPos, 1u, initialValue);
        }
        return ctrl;
    }

    /// <summary>更新原生 Win32 Trackbar 控制項位置（Extract-and-Override 測試接縫）。</summary>
    protected virtual void SetNativeTrackbarPos(nint controlHwnd, int value)
    {
        if (controlHwnd != 0)
        {
            _ = SendMessageW(controlHwnd, TbmSetPos, 1u, value);
        }
    }

    private static unsafe void EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            if (s_classRegistered)
            {
                return;
            }
            nint hInstance = GetModuleHandleW(null);
            fixed (char* pClassName = WindowClassName)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    Style = CsDblClks,
                    LpfnWndProc = &WindowProc,
                    HInstance = hInstance,
                    LpszClassName = pClassName
                };
                ushort atom = RegisterClassExW(in wc);
                if (atom == 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    // ERROR_CLASS_ALREADY_EXISTS = 1410
                    if (err != 1410)
                    {
                        throw new InvalidOperationException($"RegisterClassExW failed with Win32 error {err}.");
                    }
                }
            }
            s_classRegistered = true;
        }
    }

    private static void RegisterHwndHost(nint hwnd, Win32NativeWindowHost host, string windowName)
    {
        if (hwnd == 0)
        {
            return;
        }
        lock (HwndMapLock)
        {
            HwndHostMap[hwnd] = (host, windowName);
        }
    }

    private static void UnregisterHwndHost(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }
        lock (HwndMapLock)
        {
            HwndHostMap.Remove(hwnd);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == WmDestroy)
            {
                HandleNativeWindowDestroyed(hwnd);
                return 0;
            }
            if (TryHandleInteractionMessage(hwnd, msg, wParam, lParam))
            {
                return 0;
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }

    private static void HandleNativeWindowDestroyed(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }
        (Win32NativeWindowHost Host, string WindowName) mapped;
        lock (HwndMapLock)
        {
            if (!HwndHostMap.Remove(hwnd, out mapped))
            {
                return;
            }
        }

        IDisposable? surfaceToDispose = null;
        lock (mapped.Host._sync)
        {
            if (mapped.Host._windows.TryGetValue(mapped.WindowName, out WindowEntry? win) && win.Hwnd == hwnd)
            {
                mapped.Host._windows.Remove(mapped.WindowName);
                surfaceToDispose = win.Surface as IDisposable;
                mapped.Host._mouseCallbacks.Remove(mapped.WindowName);
                mapped.Host.RemoveTrackbarsForWindowLocked(mapped.WindowName);
            }
        }
        surfaceToDispose?.Dispose();
    }

    private static bool TryHandleInteractionMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        (Win32NativeWindowHost Host, string WindowName) entry;
        lock (HwndMapLock)
        {
            if (!HwndHostMap.TryGetValue(hwnd, out entry))
            {
                return false;
            }
        }

        if (msg == WmHScroll && lParam != 0)
        {
            entry.Host.HandleNativeTrackbarScroll(lParam);
            return true;
        }

        NativeMouseEventKind kind;
        int wheelDelta = 0;
        switch (msg)
        {
            case WmMouseMove: kind = NativeMouseEventKind.MouseMove; break;
            case WmLButtonDown: kind = NativeMouseEventKind.LeftButtonDown; break;
            case WmLButtonUp: kind = NativeMouseEventKind.LeftButtonUp; break;
            case WmLButtonDblClk: kind = NativeMouseEventKind.LeftButtonDoubleClick; break;
            case WmRButtonDown: kind = NativeMouseEventKind.RightButtonDown; break;
            case WmRButtonUp: kind = NativeMouseEventKind.RightButtonUp; break;
            case WmMButtonDown: kind = NativeMouseEventKind.MiddleButtonDown; break;
            case WmMButtonUp: kind = NativeMouseEventKind.MiddleButtonUp; break;
            case WmMouseWheel:
                kind = NativeMouseEventKind.MouseWheel;
                wheelDelta = unchecked((short)((wParam >> 16) & 0xFFFF));
                break;
            default:
                return false;
        }

        int x = unchecked((short)(lParam & 0xFFFF));
        int y = unchecked((short)((lParam >> 16) & 0xFFFF));
        if (kind == NativeMouseEventKind.MouseWheel)
        {
            var pt = new NativePoint { X = x, Y = y };
            if (ScreenToClient(hwnd, ref pt) != 0)
            {
                x = pt.X;
                y = pt.Y;
            }
        }

        int mk = unchecked((int)(wParam & 0xFFFF));
        NativeMouseButtons buttons = NativeMouseButtons.None;
        if ((mk & MkLButton) != 0) buttons |= NativeMouseButtons.Left;
        if ((mk & MkRButton) != 0) buttons |= NativeMouseButtons.Right;
        if ((mk & MkMButton) != 0) buttons |= NativeMouseButtons.Middle;
        if ((mk & MkControl) != 0) buttons |= NativeMouseButtons.Control;
        if ((mk & MkShift) != 0) buttons |= NativeMouseButtons.Shift;
        if ((GetKeyState(VkMenu) & 0x8000) != 0) buttons |= NativeMouseButtons.Alt;

        entry.Host.DispatchMouseEvent(entry.WindowName, new NativeWindowMouseEvent(kind, x, y, wheelDelta, buttons));
        return true;
    }

    private void HandleNativeTrackbarScroll(nint controlHwnd)
    {
        // SendMessageW must run outside _sync to avoid cross-thread deadlock.
        int pos = (int)SendMessageW(controlHwnd, TbmGetPos, 0u, 0);
        Action<int>? cb = null;
        int newVal = 0;
        lock (_sync)
        {
            foreach (TrackbarEntry tb in _trackbars.Values)
            {
                if (tb.ControlHwnd == controlHwnd)
                {
                    int clamped = Math.Clamp(pos, 0, tb.MaxValue);
                    if (clamped != tb.Value)
                    {
                        tb.Value = clamped;
                        newVal = clamped;
                        cb = tb.OnChange;
                    }
                    break;
                }
            }
        }
        cb?.Invoke(newVal);
    }

    private void AttachPendingTrackbars(string windowName, nint parentHwnd)
    {
        List<(string Key, string TrackbarName, int Ordinal, int Value, int MaxValue)>? pending = null;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            int ordinal = 0;
            foreach (var pair in _trackbars)
            {
                TrackbarEntry tb = pair.Value;
                if (!string.Equals(tb.WindowName, windowName, StringComparison.Ordinal))
                {
                    continue;
                }
                if (tb.ControlHwnd == 0)
                {
                    pending ??= new List<(string, string, int, int, int)>(2);
                    pending.Add((pair.Key, tb.TrackbarName, ordinal, tb.Value, tb.MaxValue));
                }
                ordinal++;
            }
        }

        if (pending is null)
        {
            return;
        }

        List<nint>? staleControls = null;
        for (int i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            // CreateWindowExW / SendMessageW must run outside _sync to avoid cross-thread deadlock with WndProc.
            nint controlHwnd = CreateNativeTrackbar(parentHwnd, item.TrackbarName, item.Ordinal, item.Value, item.MaxValue);
            if (controlHwnd == 0)
            {
                continue;
            }

            bool attach = false;
            lock (_sync)
            {
                bool stillValid = Volatile.Read(ref _disposed) == 0 &&
                                  _windows.TryGetValue(windowName, out WindowEntry? win) &&
                                  win.Hwnd == parentHwnd &&
                                  _trackbars.TryGetValue(item.Key, out TrackbarEntry? tb) &&
                                  tb.ControlHwnd == 0;
                if (stillValid && _trackbars.TryGetValue(item.Key, out TrackbarEntry? target))
                {
                    target.ControlHwnd = controlHwnd;
                    attach = true;
                }
            }

            if (!attach)
            {
                staleControls ??= new List<nint>(2);
                staleControls.Add(controlHwnd);
            }
        }

        if (staleControls is not null)
        {
            for (int i = 0; i < staleControls.Count; i++)
            {
                DestroyNativeWindow(staleControls[i]);
            }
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

    private static unsafe void EnsureCommonControlsInitialized()
    {
        if (Volatile.Read(ref s_commonControlsInitialized))
        {
            return;
        }
        lock (CommonControlsLock)
        {
            if (s_commonControlsInitialized)
            {
                return;
            }
            var icc = new InitCommonControlsExStruct
            {
                DwSize = (uint)sizeof(InitCommonControlsExStruct),
                DwIcc = IccBarClasses
            };
            _ = InitCommonControlsEx(in icc);
            Volatile.Write(ref s_commonControlsInitialized, true);
        }
    }

    private int CountTrackbarsForWindowLocked(string windowName)
    {
        int count = 0;
        foreach (TrackbarEntry tb in _trackbars.Values)
        {
            if (string.Equals(tb.WindowName, windowName, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static string MakeTrackbarKey(string windowName, string trackbarName) => $"{windowName}\0{trackbarName}";

    private static nint GetWindowStyle(nint hwnd) =>
        nint.Size == 8 ? GetWindowLongPtrW(hwnd, GwlStyle) : GetWindowLongW(hwnd, GwlStyle);

    private static nint SetWindowStyle(nint hwnd, nint style) =>
        nint.Size == 8 ? SetWindowLongPtrW(hwnd, GwlStyle, style) : SetWindowLongW(hwnd, GwlStyle, (int)style);

    private sealed class WindowEntry(nint hwnd, IMorionSurfaceHost surface, int width, int height, byte[] rgbaScratch, string windowName)
    {
        public nint Hwnd { get; } = hwnd;
        public string WindowName { get; } = windowName;
        public string Title { get; set; } = windowName;
        public IMorionSurfaceHost Surface { get; } = surface;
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
        public nint SavedStyle { get; set; }
        public NativeRect SavedRect;
        public byte[] RgbaScratch { get; set; } = rgbaScratch;
    }

    private sealed class TrackbarEntry(string windowName, string trackbarName, nint controlHwnd, int ordinal, int value, int maxValue, Action<int>? onChange)
    {
        public string WindowName { get; } = windowName;
        public string TrackbarName { get; } = trackbarName;
        public nint ControlHwnd { get; set; } = controlHwnd;
        public int Ordinal { get; } = ordinal;
        public int Value { get; set; } = value;
        public int MaxValue { get; } = maxValue;
        public Action<int>? OnChange { get; } = onChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InitCommonControlsExStruct
    {
        public uint DwSize;
        public uint DwIcc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public nint HIconSm;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int InitCommonControlsEx(in InitCommonControlsExStruct picce);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial ushort RegisterClassExW(in WndClassExW lpwcx);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetWindowTextW(nint hWnd, string lpString);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowRect(nint hWnd, out NativeRect lpRect);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int AdjustWindowRect(ref NativeRect lpRect, uint dwStyle, int bMenu);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowLongW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int PeekMessageW(out NativeMsg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int TranslateMessage(in NativeMsg lpMsg);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint DispatchMessageW(in NativeMsg lpMsg);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ScreenToClient(nint hWnd, ref NativePoint lpPoint);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial short GetKeyState(int nVirtKey);
}
