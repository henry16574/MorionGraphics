using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// 零第三方相依 macOS Cocoa 原生互動視窗宿主（實作 <see cref="INativeWindowHost"/>）。
/// 可於建構子注入自訂 <see cref="IMacOsWindowNativeBridge"/> 以便在任意平台進行單元測試與模擬。
/// </summary>
public sealed class MacOsCocoaWindowHost : INativeWindowHost
{
    private readonly Lock _sync = new();
    private readonly IMacOsWindowNativeBridge _bridge;
    private readonly Dictionary<string, WindowEntry> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<NativeWindowMouseEvent>> _mouseCallbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackbarEntry> _trackbars = new(StringComparer.Ordinal);
    private int _disposed;

    /// <summary>建立使用預設 Cocoa Objective-C 橋接之視窗宿主（僅支援於 macOS 執行）。</summary>
    /// <exception cref="PlatformNotSupportedException">於非 macOS 平台呼叫時拋出。</exception>
    public MacOsCocoaWindowHost()
        : this(OperatingSystem.IsMacOS()
            ? MacOsCocoaNativeBridge.Instance
            : throw new PlatformNotSupportedException("MacOsCocoaWindowHost default bridge is only supported on macOS."))
    {
    }

    /// <summary>建立使用指定橋接介面之視窗宿主（適用於測試或自訂原生後端）。</summary>
    public MacOsCocoaWindowHost(IMacOsWindowNativeBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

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
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                nint handle = _bridge.CreateWindow(windowName, w, h);
                entry = new WindowEntry(handle, w, h, GC.AllocateUninitializedArray<byte>(bgraLen), windowName);
                _windows[windowName] = entry;
            }
            else
            {
                if (entry.BgraScratch.Length < bgraLen)
                {
                    entry.BgraScratch = GC.AllocateUninitializedArray<byte>(bgraLen);
                }
                if (entry.ImageWidth != w || entry.ImageHeight != h)
                {
                    entry.ImageWidth = w;
                    entry.ImageHeight = h;
                    if (entry.AutoSize)
                    {
                        entry.WindowWidth = w;
                        entry.WindowHeight = h;
                        _bridge.ResizeWindow(entry.Handle, w, h);
                    }
                }
            }

            PixelConverter.Convert(pixels, in info, entry.BgraScratch.AsSpan(0, bgraLen), in dstInfo, srcStride, w * 4);
            _bridge.PresentBgra(entry.Handle, entry.BgraScratch, w, h, w * 4);
        }
    }

    /// <inheritdoc />
    public NativeWindowKeyEvent PollKey(int delayMs = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _bridge.PollKey(delayMs);
    }

    /// <inheritdoc />
    public void MoveWindow(string windowName, int x, int y)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        nint handle;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowX = x;
            entry.WindowY = y;
            handle = entry.Handle;
        }
        _bridge.MoveWindow(handle, x, y);
    }

    /// <inheritdoc />
    public void ResizeWindow(string windowName, int width, int height)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        nint handle;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.WindowWidth = width;
            entry.WindowHeight = height;
            handle = entry.Handle;
        }
        _bridge.ResizeWindow(handle, width, height);
    }

    /// <inheritdoc />
    public void SetWindowTitle(string windowName, string title)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowName);
        ArgumentNullException.ThrowIfNull(title);
        nint handle;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_windows.TryGetValue(windowName, out WindowEntry? entry))
            {
                throw new KeyNotFoundException($"Window '{windowName}' does not exist.");
            }
            entry.Title = title;
            handle = entry.Handle;
        }
        _bridge.SetWindowTitle(handle, title);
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

            if (_bridge.TryGetWindowProperty(entry.Handle, property, out double bridgeVal))
            {
                value = bridgeVal;
                return true;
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
                {
                    bool enable = value >= 0.5;
                    if (!_bridge.TrySetWindowProperty(entry.Handle, property, enable ? 1.0 : 0.0))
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
                    if (!_bridge.TrySetWindowProperty(entry.Handle, property, topmost ? 1.0 : 0.0))
                    {
                        return false;
                    }
                    entry.Topmost = topmost;
                    return true;
                }
                case NativeWindowProperty.Visible:
                {
                    bool visible = value >= 0.5;
                    if (!_bridge.TrySetWindowProperty(entry.Handle, property, visible ? 1.0 : 0.0))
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
                    _bridge.ResizeWindow(entry.Handle, entry.WindowWidth, entry.WindowHeight);
                    return true;
                case NativeWindowProperty.WindowHeight:
                    if (!(value >= 1.0))
                    {
                        return false;
                    }
                    entry.WindowHeight = (int)Math.Round(value);
                    _bridge.ResizeWindow(entry.Handle, entry.WindowWidth, entry.WindowHeight);
                    return true;
                case NativeWindowProperty.WindowX:
                    entry.WindowX = (int)Math.Round(value);
                    _bridge.MoveWindow(entry.Handle, entry.WindowX, entry.WindowY);
                    return true;
                case NativeWindowProperty.WindowY:
                    entry.WindowY = (int)Math.Round(value);
                    _bridge.MoveWindow(entry.Handle, entry.WindowX, entry.WindowY);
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
        nint handleToDestroy = 0;
        lock (_sync)
        {
            if (_windows.Remove(windowName, out WindowEntry? entry))
            {
                handleToDestroy = entry.Handle;
            }
            _mouseCallbacks.Remove(windowName);
            RemoveTrackbarsForWindowLocked(windowName);
        }
        if (handleToDestroy != 0)
        {
            _bridge.DestroyWindow(handleToDestroy);
        }
    }

    /// <inheritdoc />
    public void CloseAll()
    {
        List<nint>? handles = null;
        lock (_sync)
        {
            if (_windows.Count == 0 && _mouseCallbacks.Count == 0 && _trackbars.Count == 0)
            {
                return;
            }
            if (_windows.Count > 0)
            {
                handles = new List<nint>(_windows.Count);
                foreach (WindowEntry entry in _windows.Values)
                {
                    handles.Add(entry.Handle);
                }
                _windows.Clear();
            }
            _mouseCallbacks.Clear();
            _trackbars.Clear();
        }
        if (handles is not null)
        {
            for (int i = 0; i < handles.Count; i++)
            {
                if (handles[i] != 0)
                {
                    _bridge.DestroyWindow(handles[i]);
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        CloseAll();
    }

    internal void DispatchMouseEvent(string windowName, in NativeWindowMouseEvent args)
    {
        Action<NativeWindowMouseEvent>? cb;
        lock (_sync)
        {
            _mouseCallbacks.TryGetValue(windowName, out cb);
        }
        cb?.Invoke(args);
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

    private sealed class WindowEntry(nint handle, int width, int height, byte[] bgraScratch, string windowName)
    {
        public nint Handle { get; } = handle;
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
        public byte[] BgraScratch { get; set; } = bgraScratch;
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
