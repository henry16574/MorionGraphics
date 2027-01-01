using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Native;

/// <summary>原生互動視窗屬性列舉（對標 OpenCV HighGUI <c>WindowPropertyFlags</c>）。</summary>
public enum NativeWindowProperty : byte
{
    Fullscreen = 0,
    AutoSize = 1,
    AspectRatio = 2,
    Topmost = 3,
    Visible = 4,
    WindowWidth = 5,
    WindowHeight = 6,
    WindowX = 7,
    WindowY = 8
}

/// <summary>原生視窗滑鼠事件類型（對標 OpenCV <c>cv::MouseEventTypes</c>）。</summary>
public enum NativeMouseEventKind : byte
{
    MouseMove = 0,
    LeftButtonDown = 1,
    RightButtonDown = 2,
    MiddleButtonDown = 3,
    LeftButtonUp = 4,
    RightButtonUp = 5,
    MiddleButtonUp = 6,
    LeftButtonDoubleClick = 7,
    MouseWheel = 8
}

/// <summary>原生視窗滑鼠按鍵與輔助鍵旗標。</summary>
[Flags]
public enum NativeMouseButtons : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
    Shift = 8,
    Control = 16,
    Alt = 32
}

/// <summary>原生視窗滑鼠事件快照。</summary>
/// <param name="Kind">事件類型。</param>
/// <param name="X">客戶區 X 座標。</param>
/// <param name="Y">客戶區 Y 座標。</param>
/// <param name="WheelDelta">滾輪增量（正值向上、負值向下）。</param>
/// <param name="Buttons">事件當下按下的滑鼠鍵與輔助鍵旗標。</param>
public readonly record struct NativeWindowMouseEvent(
    NativeMouseEventKind Kind,
    int X,
    int Y,
    int WheelDelta,
    NativeMouseButtons Buttons);

/// <summary>原生視窗按鍵事件快照（支援 <c>WaitKeyEx</c> 擴充鍵碼）。</summary>
/// <param name="KeyCode">基本按鍵碼（無按鍵時為 0）。</param>
/// <param name="ExtendedKeyCode">擴充按鍵碼（功能鍵／方向鍵對齊 OpenCV <c>waitKeyEx</c>）。</param>
/// <param name="HasKey">是否帶有有效按鍵。</param>
/// <param name="Shift">是否同時按下 Shift。</param>
/// <param name="Control">是否同時按下 Ctrl。</param>
/// <param name="Alt">是否同時按下 Alt。</param>
public readonly record struct NativeWindowKeyEvent(
    int KeyCode,
    int ExtendedKeyCode,
    bool HasKey,
    bool Shift,
    bool Control,
    bool Alt)
{
    /// <summary>表示無按鍵事件之空值。</summary>
    public static NativeWindowKeyEvent None => default;
}

/// <summary>跨平台原生互動視窗宿主介面（零第三方相依，支援顯示、按鍵輪詢、屬性控制、滑鼠回呼與數值滑桿）。</summary>
public interface INativeWindowHost : IDisposable
{
    /// <summary>建立或更新指定名稱之視窗並呈現像素資料。</summary>
    void Show(string windowName, ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0);

    /// <summary>關閉指定名稱之視窗並釋放關聯資源。</summary>
    void Close(string windowName);

    /// <summary>關閉所有視窗並釋放關聯資源。</summary>
    void CloseAll();

    /// <summary>輪詢原生訊息佇列並回傳按鍵事件。</summary>
    NativeWindowKeyEvent PollKey(int delayMs = 0);

    /// <summary>移動指定視窗至螢幕座標 <c>(x, y)</c>。</summary>
    void MoveWindow(string windowName, int x, int y);

    /// <summary>調整指定視窗尺寸為 <c>(width, height)</c>。</summary>
    void ResizeWindow(string windowName, int width, int height);

    /// <summary>設定指定視窗標題。</summary>
    void SetWindowTitle(string windowName, string title);

    /// <summary>讀取指定視窗屬性值。</summary>
    bool TryGetWindowProperty(string windowName, NativeWindowProperty property, out double value);

    /// <summary>設定指定視窗屬性值。</summary>
    bool TrySetWindowProperty(string windowName, NativeWindowProperty property, double value);

    /// <summary>設定或清除指定視窗的滑鼠事件回呼。</summary>
    void SetMouseCallback(string windowName, Action<NativeWindowMouseEvent>? callback);

    /// <summary>於指定視窗建立數值滑桿（若視窗尚未建立則暫存並於首次 <see cref="Show"/> 時掛載）。</summary>
    void CreateTrackbar(
        string trackbarName,
        string windowName,
        int initialValue,
        int maxValue,
        Action<int>? onChange = null);

    /// <summary>取得指定視窗滑桿目前位置。</summary>
    int GetTrackbarPos(string trackbarName, string windowName);

    /// <summary>設定指定視窗滑桿位置並於數值變更時觸發回呼。</summary>
    void SetTrackbarPos(string trackbarName, string windowName, int value);
}

/// <summary>依目前作業系統建立預設原生互動視窗宿主之工廠類別。</summary>
public static class NativeWindowHostFactory
{
    /// <summary>建立目前平台對應之預設 <see cref="INativeWindowHost"/> 實例。</summary>
    /// <exception cref="PlatformNotSupportedException">於不支援的作業系統上呼叫時拋出。</exception>
    public static INativeWindowHost CreateDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            return new Win32NativeWindowHost();
        }
        if (!OperatingSystem.IsAndroid() && OperatingSystem.IsLinux())
        {
            return new LinuxX11WindowHost();
        }
        if (OperatingSystem.IsMacOS())
        {
            return new MacOsCocoaWindowHost();
        }
        throw new PlatformNotSupportedException("No default native window host is available for the current operating system.");
    }
}
