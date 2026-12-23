namespace Morion.Graphics;

/// <summary>
/// 控制單張影像／單幀光柵化內部是否啟用多執行緒平行化；預設為 <c>false</c>（單張內單執行緒），
/// 以避免批次平行處理多張影像時之執行緒池爭用、快取抖動與額外配置，並保留顯式開啟之彈性。
/// </summary>
public static class MorionExecutionOptions
{
    /// <summary>單張影像或單幀操作內部是否啟用多執行緒；預設為 <c>false</c>。</summary>
    public static bool EnableIntraImageMultiThreading { get; set; }
}
