using System.Text;
using Morion.Graphics.Charts.Rendering;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Charts.Core;

public sealed partial class PlotModel
{
    /// <summary>將此圖表直接繪製至 <see cref="FrameCanvas"/>（零外部相依、WASM/NativeAOT 相容）。</summary>
    public void Render(ref FrameCanvas canvas, RectF bounds, PlotStyleColors? style = null)
        => PlotCanvasRenderer.Render(ref canvas, this, bounds, style);

    /// <summary>將此圖表繪製至獨立軟體畫布並回傳 <see cref="RgbaImage"/>。</summary>
    public RgbaImage RenderToImage(int width, int height, PlotStyleColors? style = null)
    {
        int w = Math.Max(64, width);
        int h = Math.Max(64, height);
        using var commandBuffer = new CommandBuffer(512);
        var canvas = new FrameCanvas(commandBuffer);
        Render(ref canvas, new RectF(0f, 0f, w, h), style);
        canvas.Commit();

        using var backend = new SoftwareGraphicsBackend(w, h);
        backend.Submit(commandBuffer);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
        backend.TryCopyRgba(rgba);
        return new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
    }

    public byte[] GetPngBytes(int width, int height, PlotStyleColors? style = null)
    {
        RgbaImage img = RenderToImage(width, height, style);
        return ImageCodec.EncodePng(img.Pixels, img.Width, img.Height);
    }

    public byte[] GetJpegBytes(int width, int height, int quality = 90, PlotStyleColors? style = null)
    {
        RgbaImage img = RenderToImage(width, height, style);
        return ImageCodec.EncodeJpeg(img.Pixels, img.Width, img.Height, Math.Clamp(quality, 1, 100));
    }

    public string GetSvgText(int width, int height, PlotStyleColors? style = null)
        => PlotSvgExporter.ExportSvg(this, width, height, style);

    public string GetCsvText(bool includeHidden = false)
        => PlotCsvExporter.ExportCsv(this, includeHidden);

    public void SavePng(string path, int width, int height, PlotStyleColors? style = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllBytes(path, GetPngBytes(width, height, style));
    }

    public void SaveJpeg(string path, int width, int height, int quality = 90, PlotStyleColors? style = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllBytes(path, GetJpegBytes(width, height, quality, style));
    }

    public void SaveSvg(string path, int width, int height, PlotStyleColors? style = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllText(path, GetSvgText(width, height, style), new UTF8Encoding(false));
    }

    public void SaveCsv(string path, bool includeHidden = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllText(path, GetCsvText(includeHidden), new UTF8Encoding(false));
    }
}
