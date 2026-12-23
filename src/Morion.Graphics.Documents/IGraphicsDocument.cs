using Morion.Graphics.Drawing;

namespace Morion.Graphics.Documents;

/// <summary>文件輸出中繼資料（對應 Skia <c>SKDocumentPdfMetadata</c>）。</summary>
public sealed record DocumentMetadata(
    string Title = "Morion Document",
    string Author = "Morion.Graphics",
    string Subject = "",
    string Creator = "Morion.Graphics 10.0");

/// <summary>向量／多頁文件輸出介面（對應 Skia <c>SKDocument</c>，支援 PDF / SVG / XPS）。</summary>
public interface IGraphicsDocument : IDisposable
{
    int PageCount { get; }
    FrameCanvas BeginPage(float width, float height);
    void EndPage();
    void Close();
}

/// <summary><see cref="IGraphicsDocument"/> 便捷擴充方法。</summary>
public static class GraphicsDocumentExtensions
{
    /// <summary>自動建立頁面 <see cref="FrameCanvas"/>、執行 <paramref name="drawAction"/> 並於離開時提交該頁。</summary>
    public static void DrawPage(this IGraphicsDocument document, float width, float height, Action<FrameCanvas> drawAction)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(drawAction);
        using FrameCanvas page = document.BeginPage(width, height);
        drawAction(page);
    }
}
