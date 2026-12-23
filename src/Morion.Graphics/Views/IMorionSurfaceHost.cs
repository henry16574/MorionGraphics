namespace Morion.Graphics.Views;

/// <summary>
/// 跨平台 UI 畫面呈現宿主介面：負責接收 RGBA 幀緩衝與局部更新矩形並呈現在視窗或控制項上。
/// </summary>
public interface IMorionSurfaceHost
{
    int PixelWidth { get; }
    int PixelHeight { get; }
    float DpiScale { get; }

    void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null);
}
