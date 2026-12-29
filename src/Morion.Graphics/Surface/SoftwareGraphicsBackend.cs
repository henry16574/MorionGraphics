using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

/// <summary>純託管 CPU Software SIMD 實作 <see cref="IGraphicsBackend"/>（支援全指令、SaveLayer 區域離屏合成、解析式圓角與路徑裁切、透視變換與零 LOH 讀取）。</summary>
public sealed partial class SoftwareGraphicsBackend : IGraphicsBackend
{
    private readonly record struct AnalyticRoundRectClip(RectF Bounds, float Radius, bool Antialias);
    private readonly record struct ClipState(RectF Rect, byte[]? Mask, AnalyticRoundRectClip? AnalyticRRect, int LayerDepth);
    private readonly record struct TransformFrame(Transform2D Affine, Matrix3x3 PerspectiveMatrix, bool HasPerspective);
    private readonly record struct LayerFrame(
        byte[] TargetBuffer,
        byte[] ParentBuffer,
        int OriginX,
        int OriginY,
        int LayerW,
        int LayerH,
        int ParentOriginX,
        int ParentOriginY,
        int ParentW,
        int ParentH,
        LayerPaint? Paint,
        RectF SurfaceBounds,
        bool DeferOuterClip);

    private ClipState[] _clipArr = new ClipState[16];
    private int _clipCount;
    private TransformFrame[] _xfArr = new TransformFrame[16];
    private int _xfCount;
    private float[] _opacityArr = new float[16];
    private int _opacityCount;
    private readonly Stack<LayerFrame> _layerStack = new();
    private readonly List<List<PointF>> _svgContourScratch = [];
    private byte[] _rgbaBuffer = [];
    private byte[] _activeBuffer = [];
    private int _bufW;
    private int _bufH;
    private int _bufOriginX;
    private int _bufOriginY;
    private bool _disposed;

    public SoftwareGraphicsBackend(int width, int height)
    {
        Resize(width, height);
    }

    public string BackendName => "Morion.Graphics.Software";
    public int Width { get; private set; }
    public int Height { get; private set; }
    public GraphicsFrameStats LastStats { get; private set; } = new("Morion.Graphics.Software", 0, 0, false);

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        int needed = Width * Height * 4;
        if (_rgbaBuffer.Length != needed)
        {
            _rgbaBuffer = new byte[needed];
        }
        _activeBuffer = _rgbaBuffer;
        _bufW = Width;
        _bufH = Height;
        _bufOriginX = 0;
        _bufOriginY = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Submit(CommandBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ObjectDisposedException.ThrowIf(_disposed, this);

        long t0 = Stopwatch.GetTimestamp();
        ClearStacks();
        _activeBuffer = _rgbaBuffer;
        _bufW = Width;
        _bufH = Height;
        _bufOriginX = 0;
        _bufOriginY = 0;
        _clipArr[0] = new ClipState(new RectF(0f, 0f, Width, Height), null, null, 0);
        _clipCount = 1;
        _xfArr[0] = new TransformFrame(Transform2D.Identity, default, HasPerspective: false);
        _xfCount = 1;
        _opacityArr[0] = 1f;
        _opacityCount = 1;

        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            ExecuteOp(in ops[i], buffer);
        }

        // 自動結清任何未關閉的圖層
        while (_layerStack.Count > 0) PopAndCompositeLayer();
        ClearClipMasks();

        long elapsedUs = ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
        LastStats = new GraphicsFrameStats(BackendName, ops.Length, elapsedUs, UsedGpu: false);
    }

    internal void LoadRgba(ReadOnlySpan<byte> rgba)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = Width * Height * 4;
        if (rgba.Length < needed || _rgbaBuffer.Length < needed) return;
        rgba.Slice(0, needed).CopyTo(_rgbaBuffer);
    }

    public bool TryCopyRgba(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = Width * Height * 4;
        if (destination.Length < needed || _rgbaBuffer.Length < needed) return false;
        _rgbaBuffer.AsSpan(0, needed).CopyTo(destination);
        return true;
    }

    public void EncodePng(IBufferWriter<byte> writer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PngCodec.Encode(_rgbaBuffer.AsSpan(0, Width * Height * 4), Width, Height, writer);
    }

    private void PushClipState(in ClipState state)
    {
        if (_clipCount == _clipArr.Length) Array.Resize(ref _clipArr, _clipArr.Length * 2);
        _clipArr[_clipCount++] = state;
    }

    private void PushTransformFrame(in TransformFrame frame)
    {
        if (_xfCount == _xfArr.Length) Array.Resize(ref _xfArr, _xfArr.Length * 2);
        _xfArr[_xfCount++] = frame;
    }

    private void PushOpacityValue(float value)
    {
        if (_opacityCount == _opacityArr.Length) Array.Resize(ref _opacityArr, _opacityArr.Length * 2);
        _opacityArr[_opacityCount++] = value;
    }

    private void ClearStacks()
    {
        while (_layerStack.Count > 0)
        {
            LayerFrame f = _layerStack.Pop();
            ArrayPool<byte>.Shared.Return(f.TargetBuffer);
        }
        ClearClipMasks();
        _xfCount = 0;
        _opacityCount = 0;
    }

    private void ClearClipMasks()
    {
        for (int i = _clipCount - 1; i >= 0; i--)
        {
            byte[]? m = _clipArr[i].Mask;
            if (m is not null)
            {
                ArrayPool<byte>.Shared.Return(m);
                _clipArr[i] = default;
            }
        }
        _clipCount = 0;
    }

    private byte[] CloneOrCreateClipMask(byte[]? existing, RectF rectLimit, int maskW, int maskH, int originX, int originY)
    {
        int n = maskW * maskH;
        byte[] mask = ArrayPool<byte>.Shared.Rent(n);
        if (existing is not null)
        {
            existing.AsSpan(0, n).CopyTo(mask);
        }
        else
        {
            Array.Clear(mask, 0, n);
            int x0 = Math.Max(0, (int)MathF.Floor(rectLimit.Left - originX));
            int y0 = Math.Max(0, (int)MathF.Floor(rectLimit.Top - originY));
            int x1 = Math.Min(maskW, (int)MathF.Ceiling(rectLimit.Right - originX));
            int y1 = Math.Min(maskH, (int)MathF.Ceiling(rectLimit.Bottom - originY));
            for (int y = y0; y < y1; y++)
            {
                mask.AsSpan((y * maskW) + x0, Math.Max(0, x1 - x0)).Fill(255);
            }
        }
        return mask;
    }

    private byte[] MaterializeAnalyticRoundRectMask(in AnalyticRoundRectClip rrect, RectF clipSurface, int maskW, int maskH, int originX, int originY)
    {
        int n = maskW * maskH;
        byte[] mask = ArrayPool<byte>.Shared.Rent(n);
        Array.Clear(mask, 0, n);

        int x0 = Math.Max(0, (int)MathF.Floor(clipSurface.Left - originX));
        int y0 = Math.Max(0, (int)MathF.Floor(clipSurface.Top - originY));
        int x1 = Math.Min(maskW, (int)MathF.Ceiling(clipSurface.Right - originX));
        int y1 = Math.Min(maskH, (int)MathF.Ceiling(clipSurface.Bottom - originY));
        if (x1 <= x0 || y1 <= y0) return mask;

        float r = Math.Clamp(rrect.Radius, 0f, MathF.Min(rrect.Bounds.Width, rrect.Bounds.Height) * 0.5f);
        float halfW = rrect.Bounds.Width * 0.5f;
        float halfH = rrect.Bounds.Height * 0.5f;
        float cx = rrect.Bounds.MidX - originX;
        float cy = rrect.Bounds.MidY - originY;

        for (int py = y0; py < y1; py++)
        {
            float dy = (py + 0.5f) - cy;
            float dyCorner = MathF.Abs(dy) - (halfH - r);
            if (dyCorner > r + 0.5f) continue;

            float chord = dyCorner <= 0f ? halfW : (halfW - r) + MathF.Sqrt(MathF.Max(0f, (r * r) - (dyCorner * dyCorner)));
            int rowX0 = Math.Max(x0, (int)MathF.Floor(cx - chord - 1f));
            int rowX1 = Math.Min(x1, (int)MathF.Ceiling(cx + chord + 1f));
            if (rowX1 <= rowX0) continue;

            int rowOff = py * maskW;
            if (MathF.Abs(dy) <= halfH - 0.5f)
            {
                int inX0 = Math.Clamp((int)MathF.Ceiling(cx - chord + 0.5f), rowX0, rowX1);
                int inX1 = Math.Clamp((int)MathF.Floor(cx + chord - 0.5f), inX0, rowX1);
                for (int px = rowX0; px < inX0; px++)
                {
                    float d = SoftwareGraphicsRasterizer.SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r);
                    float cov = rrect.Antialias ? Math.Clamp(0.5f - d, 0f, 1f) : (d <= 0f ? 1f : 0f);
                    if (cov > 0f) mask[rowOff + px] = (byte)MathF.Round(cov * 255f);
                }
                if (inX1 > inX0) mask.AsSpan(rowOff + inX0, inX1 - inX0).Fill(255);
                for (int px = inX1; px < rowX1; px++)
                {
                    float d = SoftwareGraphicsRasterizer.SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r);
                    float cov = rrect.Antialias ? Math.Clamp(0.5f - d, 0f, 1f) : (d <= 0f ? 1f : 0f);
                    if (cov > 0f) mask[rowOff + px] = (byte)MathF.Round(cov * 255f);
                }
            }
            else
            {
                for (int px = rowX0; px < rowX1; px++)
                {
                    float d = SoftwareGraphicsRasterizer.SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r);
                    float cov = rrect.Antialias ? Math.Clamp(0.5f - d, 0f, 1f) : (d <= 0f ? 1f : 0f);
                    if (cov > 0f) mask[rowOff + px] = (byte)MathF.Round(cov * 255f);
                }
            }
        }
        return mask;
    }

    private void PushLayer(in DrawOp op, CommandBuffer buffer)
    {
        LayerPaint? paint = buffer.GetLayerPaint(op.ResourceIndex);
        ClipState topClip = _clipArr[_clipCount - 1];
        RectF clip = topClip.Rect;
        ref readonly TransformFrame topXf = ref _xfArr[_xfCount - 1];
        RectF mappedBounds = op.FlagA
            ? (topXf.HasPerspective ? op.Bounds : topXf.Affine.MapRect(op.Bounds))
            : clip;
        RectF surfaceBounds = op.FlagA ? mappedBounds.Intersect(clip) : clip;

        bool canUseSubRect = paint?.ImageFilter is null && paint?.BackdropFilter is null &&
                             paint?.Mask is null && !(paint?.ClipToDestinationAlpha ?? false) && _layerStack.Count == 0;
        if (canUseSubRect)
        {
            int lx0 = Math.Clamp((int)MathF.Floor(surfaceBounds.Left), 0, Width);
            int ly0 = Math.Clamp((int)MathF.Floor(surfaceBounds.Top), 0, Height);
            int lx1 = Math.Clamp((int)MathF.Ceiling(surfaceBounds.Right), lx0, Width);
            int ly1 = Math.Clamp((int)MathF.Ceiling(surfaceBounds.Bottom), ly0, Height);
            int lw = Math.Max(1, lx1 - lx0);
            int lh = Math.Max(1, ly1 - ly0);
            int subBytes = lw * lh * 4;
            byte[] subBuf = ArrayPool<byte>.Shared.Rent(subBytes);
            Array.Clear(subBuf, 0, subBytes);

            _layerStack.Push(new LayerFrame(subBuf, _activeBuffer, lx0, ly0, lw, lh, _bufOriginX, _bufOriginY, _bufW, _bufH, paint, surfaceBounds, DeferOuterClip: true));
            _activeBuffer = subBuf;
            _bufW = lw;
            _bufH = lh;
            _bufOriginX = lx0;
            _bufOriginY = ly0;
            return;
        }

        int byteLen = Width * Height * 4;
        byte[] layerBuf = ArrayPool<byte>.Shared.Rent(byteLen);
        Array.Clear(layerBuf, 0, byteLen);

        if (paint?.BackdropFilter is not null)
        {
            byte[] snap = new byte[byteLen];
            if (_bufW == Width && _bufH == Height && _bufOriginX == 0 && _bufOriginY == 0)
            {
                _activeBuffer.AsSpan(0, byteLen).CopyTo(snap);
            }
            else
            {
                // 當外層為局部子矩形圖層時，安全拷貝至全尺寸快照以避免 Span 越界
                int copyW = Math.Clamp(_bufW, 0, Math.Max(0, Width - _bufOriginX));
                int copyH = Math.Clamp(_bufH, 0, Math.Max(0, Height - _bufOriginY));
                for (int sy = 0; sy < copyH; sy++)
                {
                    int srcOff = sy * _bufW * 4;
                    int dstOff = (((_bufOriginY + sy) * Width) + _bufOriginX) * 4;
                    _activeBuffer.AsSpan(srcOff, copyW * 4).CopyTo(snap.AsSpan(dstOff, copyW * 4));
                }
            }
            RgbaImage backdrop = paint.BackdropFilter.Process(new RgbaImage(Width, Height, snap, true));
            backdrop.RgbaPixels.AsSpan(0, Math.Min(byteLen, backdrop.RgbaPixels.Length)).CopyTo(layerBuf);
        }

        _layerStack.Push(new LayerFrame(layerBuf, _activeBuffer, 0, 0, Width, Height, _bufOriginX, _bufOriginY, _bufW, _bufH, paint, surfaceBounds, DeferOuterClip: false));
        _activeBuffer = layerBuf;
        _bufW = Width;
        _bufH = Height;
        _bufOriginX = 0;
        _bufOriginY = 0;
    }

    private void PopAndCompositeLayer()
    {
        if (_layerStack.Count == 0) return;
        LayerFrame frame = _layerStack.Pop();
        byte[] layerBuf = frame.TargetBuffer;
        byte[] dstBuf = frame.ParentBuffer;
        _activeBuffer = dstBuf;
        _bufW = frame.ParentW;
        _bufH = frame.ParentH;
        _bufOriginX = frame.ParentOriginX;
        _bufOriginY = frame.ParentOriginY;

        try
        {
            int lw = frame.LayerW;
            int lh = frame.LayerH;
            int layerByteLen = lw * lh * 4;
            if (frame.Paint?.ImageFilter is not null)
            {
                byte[] copy = new byte[layerByteLen];
                layerBuf.AsSpan(0, layerByteLen).CopyTo(copy);
                RgbaImage processed = frame.Paint.ImageFilter.Process(new RgbaImage(lw, lh, copy, true));
                processed.RgbaPixels.AsSpan(0, Math.Min(layerByteLen, processed.RgbaPixels.Length)).CopyTo(layerBuf);
            }

            float opAlpha = frame.Paint is not null ? Math.Clamp(frame.Paint.Opacity, 0f, 1f) : 1f;
            BlendMode mode = frame.Paint?.BlendMode ?? BlendMode.SrcOver;
            IBlender? blender = frame.Paint?.Blender;
            ClipState clipState = _clipCount > 0 ? _clipArr[_clipCount - 1] : new ClipState(new RectF(0f, 0f, Width, Height), null, null, 0);
            RectF clip = clipState.Rect;
            byte[]? clipMask = clipState.Mask;
            AnalyticRoundRectClip? analyticClip = clipState.AnalyticRRect;

            int x0 = Math.Max(frame.OriginX, Math.Max(frame.ParentOriginX, (int)MathF.Floor(MathF.Max(clip.Left, frame.SurfaceBounds.Left))));
            int y0 = Math.Max(frame.OriginY, Math.Max(frame.ParentOriginY, (int)MathF.Floor(MathF.Max(clip.Top, frame.SurfaceBounds.Top))));
            int x1 = Math.Min(frame.OriginX + lw, Math.Min(frame.ParentOriginX + frame.ParentW, (int)MathF.Ceiling(MathF.Min(clip.Right, frame.SurfaceBounds.Right))));
            int y1 = Math.Min(frame.OriginY + lh, Math.Min(frame.ParentOriginY + frame.ParentH, (int)MathF.Ceiling(MathF.Min(clip.Bottom, frame.SurfaceBounds.Bottom))));
            if (x1 <= x0 || y1 <= y0) return;

            bool hasMaskOrClipAlpha = frame.Paint?.Mask is not null || (frame.Paint?.ClipToDestinationAlpha ?? false);
            if (!hasMaskOrClipAlpha && frame.Paint?.ColorFilter is null && blender is null && mode == BlendMode.SrcOver)
            {
                int opFixed = (int)MathF.Round(opAlpha * 256f);
                if (clipMask is null && analyticClip is { } arc)
                {
                    CompositeWithAnalyticRoundRectClip(layerBuf, lw, frame.OriginX, frame.OriginY, dstBuf, frame.ParentW, frame.ParentOriginX, frame.ParentOriginY, x0, y0, x1, y1, opFixed, in arc);
                    return;
                }

                if (clipMask is null)
                {
                    for (int py = y0; py < y1; py++)
                    {
                        int srcOff = (((py - frame.OriginY) * lw) + (x0 - frame.OriginX)) * 4;
                        int dstOff = (((py - frame.ParentOriginY) * frame.ParentW) + (x0 - frame.ParentOriginX)) * 4;
                        CompositeLayerSpanSrcOver(layerBuf, srcOff, dstBuf, dstOff, x1 - x0, opFixed);
                    }
                    return;
                }

                for (int py = y0; py < y1; py++)
                {
                    int maskRow = py * Width;
                    int srcRow = ((py - frame.OriginY) * lw) - frame.OriginX;
                    int dstRow = ((py - frame.ParentOriginY) * frame.ParentW) - frame.ParentOriginX;
                    for (int px = x0; px < x1; px++)
                    {
                        int si = (srcRow + px) * 4;
                        byte la = layerBuf[si + 3];
                        if (la == 0) continue;
                        int effA = (la * opFixed * clipMask[maskRow + px] + 32640) / 65280;
                        if (effA <= 0) continue;
                        SoftwareGraphicsRasterizer.BlendPixel(dstBuf, (dstRow + px) * 4, new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)Math.Clamp(effA, 0, 255)));
                    }
                }
                return;
            }

            if (clipMask is null && analyticClip is { } arcGeneral)
            {
                clipMask = MaterializeAnalyticRoundRectMask(in arcGeneral, clip, Width, Height, 0, 0);
                if (_clipCount > 0)
                {
                    _clipArr[_clipCount - 1] = clipState with { Mask = clipMask, AnalyticRRect = null };
                }
            }

            if (hasMaskOrClipAlpha)
            {
                CompositeLayerWithMaskOrClipAlpha(layerBuf, lw, frame.OriginX, frame.OriginY, dstBuf, frame.ParentW, frame.ParentOriginX, frame.ParentOriginY, x0, y0, x1, y1, opAlpha, mode, blender, clipMask, frame.Paint!);
                return;
            }

            for (int py = y0; py < y1; py++)
            {
                int srcRow = ((py - frame.OriginY) * lw) - frame.OriginX;
                int dstRow = ((py - frame.ParentOriginY) * frame.ParentW) - frame.ParentOriginX;
                for (int px = x0; px < x1; px++)
                {
                    int si = (srcRow + px) * 4;
                    float ma = clipMask is not null ? clipMask[(py * Width) + px] / 255f : 1f;
                    float effA = (layerBuf[si + 3] / 255f) * opAlpha * ma;
                    if (effA <= 0.002f && mode == BlendMode.SrcOver) continue;

                    var cf = new ColorF(layerBuf[si] / 255f, layerBuf[si + 1] / 255f, layerBuf[si + 2] / 255f, effA);
                    if (frame.Paint?.ColorFilter is not null) cf = frame.Paint.ColorFilter.Apply(cf);
                    PixelBlender.BlendRgba8888(dstBuf, (dstRow + px) * 4, cf.ToColor(), mode, blender);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(layerBuf);
        }
    }

    private static void CompositeWithAnalyticRoundRectClip(
        byte[] layerBuf, int lw, int originX, int originY,
        byte[] dstBuf, int dstW, int dstOriginX, int dstOriginY, int x0, int y0, int x1, int y1,
        int opFixed, in AnalyticRoundRectClip arc)
    {
        float r = Math.Clamp(arc.Radius, 0f, MathF.Min(arc.Bounds.Width, arc.Bounds.Height) * 0.5f);
        float halfW = arc.Bounds.Width * 0.5f;
        float halfH = arc.Bounds.Height * 0.5f;
        float cx = arc.Bounds.MidX;
        float cy = arc.Bounds.MidY;
        bool aa = arc.Antialias;

        for (int py = y0; py < y1; py++)
        {
            float dy = (py + 0.5f) - cy;
            float dyCorner = MathF.Abs(dy) - (halfH - r);
            if (dyCorner > r + 0.5f) continue;

            float chord = dyCorner <= 0f ? halfW : (halfW - r) + MathF.Sqrt(MathF.Max(0f, (r * r) - (dyCorner * dyCorner)));
            int rowX0 = Math.Max(x0, (int)MathF.Floor(cx - chord - 1f));
            int rowX1 = Math.Min(x1, (int)MathF.Ceiling(cx + chord + 1f));
            if (rowX1 <= rowX0) continue;

            int srcRowPx = ((py - originY) * lw) - originX;
            int dstRowPx = ((py - dstOriginY) * dstW) - dstOriginX;

            if (MathF.Abs(dy) <= halfH - 0.5f)
            {
                int inX0 = Math.Clamp((int)MathF.Ceiling(cx - chord + 0.5f), rowX0, rowX1);
                int inX1 = Math.Clamp((int)MathF.Floor(cx + chord - 0.5f), inX0, rowX1);

                CompositeCornerPixels(layerBuf, srcRowPx, dstBuf, dstRowPx, rowX0, inX0, dy, cx, halfW, halfH, r, opFixed, aa);
                if (inX1 > inX0)
                {
                    CompositeLayerSpanSrcOver(layerBuf, (srcRowPx + inX0) * 4, dstBuf, (dstRowPx + inX0) * 4, inX1 - inX0, opFixed);
                }
                CompositeCornerPixels(layerBuf, srcRowPx, dstBuf, dstRowPx, inX1, rowX1, dy, cx, halfW, halfH, r, opFixed, aa);
            }
            else
            {
                CompositeCornerPixels(layerBuf, srcRowPx, dstBuf, dstRowPx, rowX0, rowX1, dy, cx, halfW, halfH, r, opFixed, aa);
            }
        }
    }

    private static void CompositeCornerPixels(
        byte[] layerBuf, int srcRowPx, byte[] dstBuf, int dstRowPx,
        int xStart, int xEnd, float dy, float cx, float halfW, float halfH, float r, int opFixed, bool aa)
    {
        for (int px = xStart; px < xEnd; px++)
        {
            int si = (srcRowPx + px) * 4;
            byte la = layerBuf[si + 3];
            if (la == 0) continue;

            float d = SoftwareGraphicsRasterizer.SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r);
            float cov = aa ? 0.5f - d : (d <= 0f ? 1f : 0f);
            if (cov <= 0f) continue;

            int effA = cov >= 1f
                ? ((la * opFixed + 128) >> 8)
                : (int)((((la * opFixed) >> 8) * cov) + 0.5f);
            if (effA <= 0) continue;
            if (effA > 255) effA = 255;

            int di = (dstRowPx + px) * 4;
            if (effA == 255)
            {
                dstBuf[di] = layerBuf[si];
                dstBuf[di + 1] = layerBuf[si + 1];
                dstBuf[di + 2] = layerBuf[si + 2];
                dstBuf[di + 3] = 255;
            }
            else if (dstBuf[di + 3] == 255)
            {
                int inv = 255 - effA;
                dstBuf[di]     = (byte)((((layerBuf[si] * effA) + (dstBuf[di] * inv) + 128) * 257) >> 16);
                dstBuf[di + 1] = (byte)((((layerBuf[si + 1] * effA) + (dstBuf[di + 1] * inv) + 128) * 257) >> 16);
                dstBuf[di + 2] = (byte)((((layerBuf[si + 2] * effA) + (dstBuf[di + 2] * inv) + 128) * 257) >> 16);
            }
            else
            {
                SoftwareGraphicsRasterizer.BlendPixel(dstBuf, di, new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)effA));
            }
        }
    }

    private static readonly System.Runtime.Intrinsics.Vector128<byte> AlphaBroadcastMask128 =
        System.Runtime.Intrinsics.Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
    private static readonly System.Runtime.Intrinsics.Vector128<uint> AlphaMask128U32 =
        System.Runtime.Intrinsics.Vector128.Create(0xFF000000u);

    internal static void CompositeLayerSpanSrcOver(
        byte[] layerBuf, int srcOffsetBytes, byte[] dstBuf, int dstOffsetBytes, int pixelCount, int opFixed)
    {
        int i = 0;
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported && pixelCount >= 4)
        {
            ReadOnlySpan<byte> srcSpan = layerBuf.AsSpan(srcOffsetBytes, pixelCount * 4);
            Span<byte> dstSpan = dstBuf.AsSpan(dstOffsetBytes, pixelCount * 4);
            System.Runtime.Intrinsics.Vector128<byte> alphaBroadcast = AlphaBroadcastMask128;
            System.Runtime.Intrinsics.Vector128<uint> alphaMaskU32 = AlphaMask128U32;
            System.Runtime.Intrinsics.Vector128<byte> opaqueAlpha = alphaMaskU32.AsByte();
            var v128 = System.Runtime.Intrinsics.Vector256.Create((ushort)128);
            var v255 = System.Runtime.Intrinsics.Vector256.Create((ushort)255);
            var vOp = System.Runtime.Intrinsics.Vector256.Create((short)opFixed);

            while (i + 4 <= pixelCount)
            {
                int bOff = i * 4;
                var sBytes = MemoryMarshal.Read<System.Runtime.Intrinsics.Vector128<byte>>(srcSpan.Slice(bOff, 16));
                if (System.Runtime.Intrinsics.X86.Sse41.TestZ(sBytes.AsUInt32(), alphaMaskU32))
                {
                    i += 4;
                    continue;
                }

                var dBytes = MemoryMarshal.Read<System.Runtime.Intrinsics.Vector128<byte>>(dstSpan.Slice(bOff, 16));
                if (System.Runtime.Intrinsics.X86.Sse41.TestC(dBytes.AsUInt32(), alphaMaskU32))
                {
                    System.Runtime.Intrinsics.Vector128<byte> saBytes = System.Runtime.Intrinsics.X86.Ssse3.Shuffle(sBytes, alphaBroadcast);
                    var s16 = System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int16(sBytes).AsUInt16();
                    var d16 = System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int16(dBytes).AsUInt16();
                    var sa16 = System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int16(saBytes).AsUInt16();
                    if (opFixed < 256)
                    {
                        sa16 = System.Runtime.Intrinsics.X86.Avx2.ShiftRightLogical(
                            (System.Runtime.Intrinsics.X86.Avx2.MultiplyLow(sa16.AsInt16(), vOp).AsUInt16() + v128), 8);
                    }
                    System.Runtime.Intrinsics.Vector256<ushort> inv16 = v255 - sa16;
                    var prodS = System.Runtime.Intrinsics.X86.Avx2.MultiplyLow(s16.AsInt16(), sa16.AsInt16()).AsUInt16();
                    var prodD = System.Runtime.Intrinsics.X86.Avx2.MultiplyLow(d16.AsInt16(), inv16.AsInt16()).AsUInt16();
                    System.Runtime.Intrinsics.Vector256<ushort> sum = prodS + prodD + v128;
                    System.Runtime.Intrinsics.Vector256<ushort> res16 = System.Runtime.Intrinsics.X86.Avx2.ShiftRightLogical(
                        sum + System.Runtime.Intrinsics.X86.Avx2.ShiftRightLogical(sum, 8), 8);
                    System.Runtime.Intrinsics.Vector128<byte> packed =
                        System.Runtime.Intrinsics.X86.Sse2.PackUnsignedSaturate(res16.GetLower().AsInt16(), res16.GetUpper().AsInt16()) | opaqueAlpha;
                    MemoryMarshal.Write(dstSpan.Slice(bOff, 16), in packed);
                    i += 4;
                    continue;
                }

                for (int k = 0; k < 4; k++, i++)
                {
                    int si = srcOffsetBytes + (i * 4);
                    byte la = layerBuf[si + 3];
                    if (la == 0) continue;
                    int effA = (la * opFixed + 128) >> 8;
                    if (effA <= 0) continue;
                    SoftwareGraphicsRasterizer.BlendPixel(dstBuf, dstOffsetBytes + (i * 4), new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)Math.Clamp(effA, 0, 255)));
                }
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            i = CompositeLayerSpanSrcOverVector128(layerBuf, srcOffsetBytes, dstBuf, dstOffsetBytes, pixelCount, opFixed);
        }

        for (; i < pixelCount; i++)
        {
            int si = srcOffsetBytes + (i * 4);
            byte la = layerBuf[si + 3];
            if (la == 0) continue;
            int effA = (la * opFixed + 128) >> 8;
            if (effA <= 0) continue;
            int di = dstOffsetBytes + (i * 4);
            if (effA >= 255)
            {
                dstBuf[di] = layerBuf[si];
                dstBuf[di + 1] = layerBuf[si + 1];
                dstBuf[di + 2] = layerBuf[si + 2];
                dstBuf[di + 3] = 255;
            }
            else if (dstBuf[di + 3] == 255)
            {
                int inv = 255 - effA;
                dstBuf[di]     = (byte)((((layerBuf[si] * effA) + (dstBuf[di] * inv) + 128) * 257) >> 16);
                dstBuf[di + 1] = (byte)((((layerBuf[si + 1] * effA) + (dstBuf[di + 1] * inv) + 128) * 257) >> 16);
                dstBuf[di + 2] = (byte)((((layerBuf[si + 2] * effA) + (dstBuf[di + 2] * inv) + 128) * 257) >> 16);
            }
            else
            {
                SoftwareGraphicsRasterizer.BlendPixel(dstBuf, di, new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)effA));
            }
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 圖層 SrcOver 掃描段合成（4 像素／次，於 x64 SSE2/SSSE3 採用無冗餘指令之微路徑，
    /// 於 ARM64/WASM/其他平台採用可攜式 <see cref="Vector128{T}"/>）。回傳已處理之像素數（4 的倍數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int CompositeLayerSpanSrcOverVector128(
        byte[] layerBuf, int srcOffsetBytes, byte[] dstBuf, int dstOffsetBytes, int pixelCount, int opFixed)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || pixelCount < 4 || (uint)opFixed > 256u)
            return 0;
        if (srcOffsetBytes < 0 || dstOffsetBytes < 0 ||
            (uint)srcOffsetBytes + ((ulong)(uint)pixelCount << 2) > (uint)layerBuf.Length ||
            (uint)dstOffsetBytes + ((ulong)(uint)pixelCount << 2) > (uint)dstBuf.Length)
        {
            return 0;
        }

        ref byte srcRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(layerBuf), srcOffsetBytes);
        ref byte dstRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstBuf), dstOffsetBytes);

        Vector128<byte> alphaBroadcast = AlphaBroadcastMask128;
        Vector128<uint> alphaMaskU32 = AlphaMask128U32;
        Vector128<byte> opaqueAlpha = alphaMaskU32.AsByte();
        Vector128<byte> vZeroB = Vector128<byte>.Zero;
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Vector128<ushort> v255 = Vector128.Create((ushort)255);
        Vector128<ushort> vOp = Vector128.Create((ushort)opFixed);

        int i = 0;
        int simdEnd = pixelCount - 3;
        while (i < simdEnd)
        {
            int bOff = i << 2;
            Vector128<byte> sBytes = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, bOff));
            if (Vector128.EqualsAll(sBytes.AsUInt32() & alphaMaskU32, Vector128<uint>.Zero))
            {
                i += 4;
                continue;
            }

            ref byte dstPtr = ref Unsafe.Add(ref dstRef, bOff);
            Vector128<byte> dBytes = Vector128.LoadUnsafe(ref dstPtr);
            if (Vector128.EqualsAll(dBytes.AsUInt32() & alphaMaskU32, alphaMaskU32))
            {
                Vector128<byte> packed;
                if (System.Runtime.Intrinsics.X86.Sse2.IsSupported && System.Runtime.Intrinsics.X86.Ssse3.IsSupported)
                {
                    Vector128<byte> saBytes = System.Runtime.Intrinsics.X86.Ssse3.Shuffle(sBytes, alphaBroadcast);
                    Vector128<ushort> sLo = System.Runtime.Intrinsics.X86.Sse2.UnpackLow(sBytes, vZeroB).AsUInt16();
                    Vector128<ushort> sHi = System.Runtime.Intrinsics.X86.Sse2.UnpackHigh(sBytes, vZeroB).AsUInt16();
                    Vector128<ushort> dLo = System.Runtime.Intrinsics.X86.Sse2.UnpackLow(dBytes, vZeroB).AsUInt16();
                    Vector128<ushort> dHi = System.Runtime.Intrinsics.X86.Sse2.UnpackHigh(dBytes, vZeroB).AsUInt16();
                    Vector128<ushort> saLo = System.Runtime.Intrinsics.X86.Sse2.UnpackLow(saBytes, vZeroB).AsUInt16();
                    Vector128<ushort> saHi = System.Runtime.Intrinsics.X86.Sse2.UnpackHigh(saBytes, vZeroB).AsUInt16();
                    if (opFixed < 256)
                    {
                        saLo = System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(System.Runtime.Intrinsics.X86.Sse2.Add(System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(saLo, vOp), v128), 8);
                        saHi = System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(System.Runtime.Intrinsics.X86.Sse2.Add(System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(saHi, vOp), v128), 8);
                    }
                    Vector128<ushort> sumLo = System.Runtime.Intrinsics.X86.Sse2.Add(
                        System.Runtime.Intrinsics.X86.Sse2.Add(
                            System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(sLo, saLo),
                            System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(dLo, System.Runtime.Intrinsics.X86.Sse2.Subtract(v255, saLo))),
                        v128);
                    Vector128<ushort> sumHi = System.Runtime.Intrinsics.X86.Sse2.Add(
                        System.Runtime.Intrinsics.X86.Sse2.Add(
                            System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(sHi, saHi),
                            System.Runtime.Intrinsics.X86.Sse2.MultiplyLow(dHi, System.Runtime.Intrinsics.X86.Sse2.Subtract(v255, saHi))),
                        v128);
                    Vector128<ushort> resLo = System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(
                        System.Runtime.Intrinsics.X86.Sse2.Add(sumLo, System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(sumLo, 8)), 8);
                    Vector128<ushort> resHi = System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(
                        System.Runtime.Intrinsics.X86.Sse2.Add(sumHi, System.Runtime.Intrinsics.X86.Sse2.ShiftRightLogical(sumHi, 8)), 8);
                    packed = System.Runtime.Intrinsics.X86.Sse2.PackUnsignedSaturate(resLo.AsInt16(), resHi.AsInt16()) | opaqueAlpha;
                }
                else
                {
                    Vector128<byte> saBytes = Vector128.ShuffleNative(sBytes, alphaBroadcast);
                    Vector128<ushort> saLo = Vector128.WidenLower(saBytes);
                    Vector128<ushort> saHi = Vector128.WidenUpper(saBytes);
                    if (opFixed < 256)
                    {
                        saLo = ((saLo * vOp) + v128) >>> 8;
                        saHi = ((saHi * vOp) + v128) >>> 8;
                    }
                    Vector128<ushort> sumLo = (Vector128.WidenLower(sBytes) * saLo) + (Vector128.WidenLower(dBytes) * (v255 - saLo)) + v128;
                    Vector128<ushort> sumHi = (Vector128.WidenUpper(sBytes) * saHi) + (Vector128.WidenUpper(dBytes) * (v255 - saHi)) + v128;
                    Vector128<ushort> resLo = (sumLo + (sumLo >>> 8)) >>> 8;
                    Vector128<ushort> resHi = (sumHi + (sumHi >>> 8)) >>> 8;
                    // Guaranteed [0..255]: max = 255*255 + 128 = 65153 -> (65153 + 254) >> 8 = 255.
                    packed = Vector128.Narrow(resLo, resHi) | opaqueAlpha;
                }

                packed.StoreUnsafe(ref dstPtr);
                i += 4;
                continue;
            }

            for (int k = 0; k < 4; k++, i++)
            {
                int si = srcOffsetBytes + (i << 2);
                byte la = layerBuf[si + 3];
                if (la == 0) continue;
                int effA = (la * opFixed + 128) >> 8;
                if (effA <= 0) continue;
                SoftwareGraphicsRasterizer.BlendPixel(dstBuf, dstOffsetBytes + (i << 2), new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)Math.Clamp(effA, 0, 255)));
            }
        }

        return i;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearStacks();
        _rgbaBuffer = [];
        _activeBuffer = [];
    }
}
