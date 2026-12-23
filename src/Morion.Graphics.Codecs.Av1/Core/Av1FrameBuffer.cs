using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 單一影像平面緩衝區（四邊保留 <see cref="BorderPad"/> 像素邊界填充區，
/// 供未來 Inter 運動補償、IntraBC、CDEF、Loop Restoration 無越界讀取；以 <see cref="Av1PinnedPool{T}"/> 管理 POH 固定記憶體）。
/// </summary>
internal sealed class Av1PlaneBuffer<TPixel> : IDisposable where TPixel : unmanaged
{
    public const int BorderPad = 64;

    private TPixel[]? _poolArray;

    public Av1PlaneBuffer(int width, int height, int alignedWidth, int alignedHeight, int borderPad = BorderPad, bool clear = true)
    {
        Width = width;
        Height = height;
        Pad = borderPad;
        Stride = alignedWidth + (2 * borderPad);
        TotalHeight = alignedHeight + (2 * borderPad);
        OriginOffset = (borderPad * Stride) + borderPad;
        int total = checked(Stride * TotalHeight);
        _poolArray = Av1PinnedPool<TPixel>.Rent(total);
        if (clear)
            _poolArray.AsSpan(0, total).Clear();
    }

    public int Width { get; }
    public int Height { get; }
    public int Pad { get; }
    public int Stride { get; }
    public int TotalHeight { get; }
    public int OriginOffset { get; }
    public Span<TPixel> Span => (_poolArray ?? throw new ObjectDisposedException(nameof(Av1PlaneBuffer<TPixel>))).AsSpan(0, Stride * TotalHeight);
    public TPixel[] RawArray => _poolArray ?? throw new ObjectDisposedException(nameof(Av1PlaneBuffer<TPixel>));

    /// <summary>將有效影像區域 <c>[0..Width, 0..Height)</c> 的邊緣像素向外夾取複製至四邊 padding 區（raw pointer 零邊界檢查）。</summary>
    public unsafe void ExtendBorders(int validWidth, int validHeight)
    {
        int w = Math.Clamp(validWidth, 1, Width);
        int h = Math.Clamp(validHeight, 1, Height);
        ExtendBorderRows(w, h, 0, h);
        ExtendTopBottomBorders(h);
    }

    /// <summary>向外延伸指定列範圍 <c>[yStart, yEnd)</c> 的左右邊界 padding。</summary>
    public unsafe void ExtendBorderRows(int validWidth, int validHeight, int yStart, int yEnd)
    {
        int w = Math.Clamp(validWidth, 1, Width);
        int h = Math.Clamp(validHeight, 1, Height);
        int ys = Math.Max(0, yStart);
        int ye = Math.Min(h, yEnd);
        int stride = Stride;
        int origin = OriginOffset;
        int pad = Pad;
        int rightPad = Math.Min(pad, stride - (pad + w));
        TPixel[] arr = _poolArray ?? throw new ObjectDisposedException(nameof(Av1PlaneBuffer<TPixel>));

        if (typeof(TPixel) == typeof(byte))
        {
            fixed (TPixel* pRaw = arr)
            {
                byte* p = (byte*)pRaw;
                for (int y = ys; y < ye; y++)
                {
                    byte* row = p + origin + (y * stride);
                    Unsafe.InitBlockUnaligned(row - pad, row[0], (uint)pad);
                    if (rightPad > 0)
                        Unsafe.InitBlockUnaligned(row + w, row[w - 1], (uint)rightPad);
                }
            }
            return;
        }

        Span<TPixel> buf = arr.AsSpan(0, stride * TotalHeight);
        for (int y = ys; y < ye; y++)
        {
            int rowStart = origin + (y * stride);
            buf.Slice(rowStart - pad, pad).Fill(buf[rowStart]);
            if (rightPad > 0) buf.Slice(rowStart + w, rightPad).Fill(buf[rowStart + w - 1]);
        }
    }

    public unsafe void ExtendTopBottomBorders(int validHeight)
    {
        int h = Math.Clamp(validHeight, 1, Height);
        int stride = Stride;
        int origin = OriginOffset;
        int pad = Pad;
        int topPad = Math.Min(pad, TotalHeight - h);
        TPixel[] arr = _poolArray ?? throw new ObjectDisposedException(nameof(Av1PlaneBuffer<TPixel>));
        uint rowBytes = (uint)(stride * sizeof(TPixel));

        fixed (TPixel* pRaw = arr)
        {
            byte* p = (byte*)pRaw;
            nint elemSize = sizeof(TPixel);
            byte* firstRow = p + ((nint)(origin - pad) * elemSize);
            for (int y = 1; y <= topPad; y++)
                Unsafe.CopyBlockUnaligned(firstRow - ((nint)y * rowBytes), firstRow, rowBytes);

            byte* lastRow = p + ((nint)(origin - pad + ((long)(h - 1) * stride)) * elemSize);
            byte* bottomStart = p + ((nint)(origin - pad + ((long)h * stride)) * elemSize);
            long totalBytes = (long)stride * TotalHeight * elemSize;
            for (int y = h; y < TotalHeight - pad; y++)
            {
                byte* dst = bottomStart + ((nint)(y - h) * rowBytes);
                if (dst + rowBytes <= p + totalBytes)
                    Unsafe.CopyBlockUnaligned(dst, lastRow, rowBytes);
            }
        }
    }

    /// <summary>建立本平面緩衝區的完整深拷貝（供 Film Grain 於輸出複本上合成，不破壞參考幀）。</summary>
    public Av1PlaneBuffer<TPixel> Clone()
    {
        int alignedW = Stride - (2 * Pad);
        int alignedH = TotalHeight - (2 * Pad);
        var copy = new Av1PlaneBuffer<TPixel>(Width, Height, alignedW, alignedH, Pad, clear: false);
        Span.CopyTo(copy.Span);
        return copy;
    }

    public void Dispose()
    {
        TPixel[]? arr = _poolArray;
        if (arr is not null)
        {
            _poolArray = null;
            Av1PinnedPool<TPixel>.Return(arr);
        }
    }
}

/// <summary>
/// AV1 重建影格緩衝區（Y/U/V 三個帶 padding 之平面）。
/// Film Grain 必須透過 <see cref="Clone"/> 在獨立複本上套用，以確保參考幀恆為 Film Grain 前的重建畫面。
/// </summary>
internal sealed class Av1FrameBuffer<TPixel> : IDisposable where TPixel : unmanaged
{
    public Av1FrameBuffer(
        int width, int upscaledWidth, int height,
        int subX, int subY, int bitDepth, bool isMono,
        int alignedLumaWidth, int alignedLumaHeight)
    {
        Width = width;
        UpscaledWidth = upscaledWidth;
        Height = height;
        SubX = subX;
        SubY = subY;
        BitDepth = bitDepth;
        IsMono = isMono;
        MaxSample = (1 << bitDepth) - 1;

        PlaneY = new Av1PlaneBuffer<TPixel>(width, height, alignedLumaWidth, alignedLumaHeight, clear: false);
        if (!isMono)
        {
            int cw = (width + subX) >> subX;
            int ch = (height + subY) >> subY;
            int alignedCw = (alignedLumaWidth + subX) >> subX;
            int alignedCh = (alignedLumaHeight + subY) >> subY;
            int cPad = Av1PlaneBuffer<TPixel>.BorderPad >> Math.Max(subX, subY);
            PlaneU = new Av1PlaneBuffer<TPixel>(cw, ch, alignedCw, alignedCh, cPad, clear: false);
            PlaneV = new Av1PlaneBuffer<TPixel>(cw, ch, alignedCw, alignedCh, cPad, clear: false);
        }
    }

    private Av1FrameBuffer(
        int width, int upscaledWidth, int height,
        int subX, int subY, int bitDepth, bool isMono,
        Av1PlaneBuffer<TPixel> planeY, Av1PlaneBuffer<TPixel>? planeU, Av1PlaneBuffer<TPixel>? planeV)
    {
        Width = width;
        UpscaledWidth = upscaledWidth;
        Height = height;
        SubX = subX;
        SubY = subY;
        BitDepth = bitDepth;
        IsMono = isMono;
        MaxSample = (1 << bitDepth) - 1;
        PlaneY = planeY;
        PlaneU = planeU;
        PlaneV = planeV;
    }

    public int Width { get; }
    public int UpscaledWidth { get; }
    public int Height { get; }
    public int SubX { get; }
    public int SubY { get; }
    public int BitDepth { get; }
    public bool IsMono { get; }
    public int MaxSample { get; }
    public Av1PlaneBuffer<TPixel> PlaneY { get; }
    public Av1PlaneBuffer<TPixel>? PlaneU { get; }
    public Av1PlaneBuffer<TPixel>? PlaneV { get; }

    /// <summary>將所有平面的有效畫面邊緣向外填充至 padding 區域（大圖自動平行化）。</summary>
    public unsafe void ExtendAllBorders()
    {
        if ((long)Width * Height >= 500_000L)
        {
            Av1WorkerPool.Shared.ParallelFor(IsMono ? 1 : 3, &ExtendPlaneTask, this, 0);
            return;
        }
        PlaneY.ExtendBorders(Width, Height);
        if (!IsMono && PlaneU is not null && PlaneV is not null)
        {
            int cw = (Width + SubX) >> SubX;
            int ch = (Height + SubY) >> SubY;
            PlaneU.ExtendBorders(cw, ch);
            PlaneV.ExtendBorders(cw, ch);
        }
    }

    private static void ExtendPlaneTask(int planeIdx, object? ctx, nint _)
    {
        var fb = (Av1FrameBuffer<TPixel>)ctx!;
        switch (planeIdx)
        {
            case 0: fb.PlaneY.ExtendBorders(fb.Width, fb.Height); break;
            case 1: fb.PlaneU?.ExtendBorders((fb.Width + fb.SubX) >> fb.SubX, (fb.Height + fb.SubY) >> fb.SubY); break;
            case 2: fb.PlaneV?.ExtendBorders((fb.Width + fb.SubX) >> fb.SubX, (fb.Height + fb.SubY) >> fb.SubY); break;
        }
    }

    /// <summary>建立影格緩衝區複本（供 Film Grain 於獨立輸出複本上合成，不覆寫重建平面）。</summary>
    public Av1FrameBuffer<TPixel> Clone() =>
        new(Width, UpscaledWidth, Height, SubX, SubY, BitDepth, IsMono,
            PlaneY.Clone(), PlaneU?.Clone(), PlaneV?.Clone());

    public void Dispose()
    {
        PlaneY.Dispose();
        PlaneU?.Dispose();
        PlaneV?.Dispose();
    }
}
