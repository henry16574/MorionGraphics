using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Native;

public sealed partial class WinUiSwapChainPanelPresenter
{
    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null)
    {
        if (!_isWindowsHost() || !PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, false, out int sStr, out _)) return;
        int w = info.Width, h = info.Height, needed = checked(w * h * 4);
        lock (_sync)
        {
            if (_disposed || !IsSwapChainAttached || _context == 0 || _swapChain1 == 0) return;
            if (w != _swapChainWidth || h != _swapChainHeight)
            {
                int rhr = _bridge.ResizeBuffers(_swapChain1, w, h);
                if (rhr < 0) { LastError = $"IDXGISwapChain::ResizeBuffers failed (0x{rhr:X8})."; return; }
                _swapChainWidth = w; _swapChainHeight = h; _hasPresentedFullFrame = false;
            }
            if (_swapChain2 != 0)
            {
                float logicalW = PixelWidth / CompositionScaleX;
                float logicalH = PixelHeight / CompositionScaleY;
                _ = _bridge.SetMatrixTransform(_swapChain2, logicalW / w, logicalH / h);
                _usingPixmapTransform = true;
            }
            bool rec = _bgraScratch.Length != needed;
            if (rec) _bgraScratch = new byte[needed];
            var dstInfo = new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(pixels, in info, _bgraScratch.AsSpan(0, needed), in dstInfo, sStr, w * 4);
            WinUiDirtyRect? dxDirty = null;
            if (!rec && _hasPresentedFullFrame && dirtyRect.HasValue && !dirtyRect.Value.IsEmpty)
            {
                RectI cl = dirtyRect.Value.Intersect(new RectI(0, 0, w, h));
                if (!cl.IsEmpty) dxDirty = new WinUiDirtyRect(cl.Left, cl.Top, cl.Right, cl.Bottom);
            }
            int phr = _bridge.UploadAndPresent(_context, _swapChain1, _bgraScratch, w, h, _syncInterval, dxDirty);
            if (phr < 0) { LastError = $"IDXGISwapChain1::Present1 failed (0x{phr:X8})."; return; }
            _hasPresentedFullFrame = true; LastError = null;
        }
    }
}
