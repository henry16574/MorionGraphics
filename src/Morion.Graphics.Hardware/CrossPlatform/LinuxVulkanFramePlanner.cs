using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Vulkan 原生可表達的指令種類（皆為傳輸 / 清除類指令，不需 Pipeline 與 SPIR-V）。</summary>
internal enum VulkanNativeCommandKind : byte
{
    /// <summary>整張影像清除（對應 <c>vkCmdClearColorImage</c>）。</summary>
    Clear,

    /// <summary>像素對齊的不透明純色矩形（<c>vkCmdFillBuffer</c> + <c>vkCmdCopyBufferToImage</c>）。</summary>
    FillRect,

    /// <summary>1:1 對齊的不透明影像拷貝（暫存緩衝區上傳 + <c>vkCmdCopyBufferToImage</c>）。</summary>
    CopyImage
}

/// <summary>規劃完成、可直接錄製為 Vulkan 指令的單一原生指令（座標皆為已與裁剪區相交的整數裝置像素）。</summary>
internal readonly record struct VulkanNativeCommand(
    VulkanNativeCommandKind Kind,
    int X,
    int Y,
    int Width,
    int Height,
    Color Color,
    RgbaImage? Image,
    int SourceX,
    int SourceY,
    long UploadOffset);

/// <summary>
/// 將 <see cref="CommandBuffer"/> 逐指令對映為 Vulkan 原生指令序列；語意與 <c>SoftwareGraphicsBackend</c> 完全一致
/// （變換 / 不透明度 / 裁剪堆疊）。只要有任何一個繪圖指令無法被像素精確表達，整幀即回報不可規劃（由呼叫端回退軟體光柵）。
/// </summary>
internal sealed class LinuxVulkanFramePlanner
{
    private const float FullOpacity = 0.999999f;
    private const float AlignTolerance = 1e-3f;
    private const float MaxCoordinate = 1e7f;

    private readonly Stack<RectF> _clipStack = new();
    private readonly Stack<Matrix3x3> _matrixStack = new();
    private readonly Stack<float> _opacityStack = new();

    /// <summary>規劃結果（僅在 <see cref="TryPlan"/> 回傳 true 時有效）。</summary>
    public List<VulkanNativeCommand> Commands { get; } = [];

    /// <summary>影像拷貝指令所需的暫存上傳緩衝區總位元組數。</summary>
    public long UploadBytes { get; private set; }

    /// <summary>判斷指令緩衝區是否在任何繪圖前以整幀 <see cref="DrawOpKind.Clear"/> 開頭（此時先前畫面內容無關緊要）。</summary>
    public static bool StartsWithFullClear(CommandBuffer buffer)
    {
        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            DrawOpKind kind = ops[i].Kind;
            if (kind == DrawOpKind.Clear) return true;
            if (!IsStateOp(kind)) return false;
        }
        return false;
    }

    private static bool IsStateOp(DrawOpKind kind) => kind is
        DrawOpKind.PushClip or DrawOpKind.PopClip or DrawOpKind.PushTransform or DrawOpKind.PopTransform
        or DrawOpKind.PushOpacity or DrawOpKind.PopOpacity;

    /// <summary>嘗試規劃整幀；任何無法原生表達的指令都使整幀回傳 false。</summary>
    public bool TryPlan(CommandBuffer buffer, int width, int height)
    {
        Commands.Clear();
        UploadBytes = 0;
        _clipStack.Clear();
        _matrixStack.Clear();
        _opacityStack.Clear();
        _clipStack.Push(new RectF(0f, 0f, width, height));
        _matrixStack.Push(Matrix3x3.Identity);
        _opacityStack.Push(1f);

        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            if (!TryPlanOp(in ops[i], buffer, width, height))
            {
                Commands.Clear();
                UploadBytes = 0;
                return false;
            }
        }
        return true;
    }

    private bool TryPlanOp(in DrawOp op, CommandBuffer buffer, int width, int height)
    {
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                // Clear 無視裁剪與不透明度，覆寫整張影像 → 先前所有指令皆被取代。
                Commands.Clear();
                UploadBytes = 0;
                Commands.Add(new VulkanNativeCommand(VulkanNativeCommandKind.Clear, 0, 0, width, height, op.Color, null, 0, 0, 0));
                return true;

            case DrawOpKind.PushClip:
            {
                Matrix3x3 raw = _matrixStack.Peek();
                if (!raw.TryToTransform2D(out Transform2D rawXf) || !rawXf.IsScaleTranslationOnly ||
                    (ClipOperation)op.IntParamA != ClipOperation.Intersect)
                    return false;
                _clipStack.Push(_clipStack.Peek().Intersect(rawXf.MapRect(op.Bounds)));
                return true;
            }

            case DrawOpKind.PopClip:
                if (_clipStack.Count > 1) _clipStack.Pop();
                return true;

            case DrawOpKind.PushTransform:
                _matrixStack.Push(Matrix3x3.Multiply(_matrixStack.Peek(), Matrix3x3.FromTransform2D(op.Transform)));
                return true;

            case DrawOpKind.PopTransform:
                if (_matrixStack.Count > 1) _matrixStack.Pop();
                return true;

            case DrawOpKind.PushOpacity:
                _opacityStack.Push(_opacityStack.Peek() * Math.Clamp(op.Opacity, 0f, 1f));
                return true;

            case DrawOpKind.PopOpacity:
                if (_opacityStack.Count > 1) _opacityStack.Pop();
                return true;

            case DrawOpKind.FillRect:
                return TryPlanFillRect(in op, width, height);

            case DrawOpKind.DrawImage:
                return TryPlanDrawImage(in op, buffer, width, height);

            default:
                return false;
        }
    }

    private bool TryPlanFillRect(in DrawOp op, int width, int height)
    {
        if (op.BrushKind is not (BrushKind.None or BrushKind.Solid) || op.Color.A != 255) return false;
        if (_opacityStack.Peek() * op.Opacity < FullOpacity) return false;
        if (!_matrixStack.Peek().TryToTransform2D(out Transform2D xf) || !xf.IsScaleTranslationOnly) return false;

        RectF mapped = xf.MapRect(op.Bounds);
        if (mapped.IsEmpty) return true; // 軟體後端同樣直接略過空矩形
        if (!TryAlign(mapped, out RectI dest) || !TryAlign(_clipStack.Peek(), out RectI clip)) return false;

        RectI area = dest.Intersect(clip).Intersect(new RectI(0, 0, width, height));
        if (area.IsEmpty) return true;
        Commands.Add(new VulkanNativeCommand(VulkanNativeCommandKind.FillRect, area.X, area.Y, area.Width, area.Height, op.Color, null, 0, 0, 0));
        return true;
    }

    private bool TryPlanDrawImage(in DrawOp op, CommandBuffer buffer, int width, int height)
    {
        RgbaImage image = buffer.GetImage(op.ResourceIndex);
        if (image.HasNonOpaqueAlpha || op.FlagA || op.FlagB) return false;
        if (_opacityStack.Peek() * op.Opacity < FullOpacity) return false;
        if (!_matrixStack.Peek().TryToTransform2D(out Transform2D xf) || !xf.IsScaleTranslationOnly) return false;

        RectF destF = xf.MapRect(op.Bounds);
        RectF srcF = op.SecondaryBounds;
        if (destF.IsEmpty || srcF.IsEmpty) return true;
        if (MathF.Abs(destF.Width - srcF.Width) >= AlignTolerance || MathF.Abs(destF.Height - srcF.Height) >= AlignTolerance) return false;
        if (!TryAlign(destF, out RectI dest) || !TryAlign(srcF, out RectI src) || !TryAlign(_clipStack.Peek(), out RectI clip)) return false;
        if (dest.Width != src.Width || dest.Height != src.Height) return false;
        if (src.X < 0 || src.Y < 0 || src.Right > image.Width || src.Bottom > image.Height) return false;
        if (image.RgbaPixels.Length < image.Width * image.Height * 4) return false;

        RectI area = dest.Intersect(clip).Intersect(new RectI(0, 0, width, height));
        if (area.IsEmpty) return true;
        Commands.Add(new VulkanNativeCommand(
            VulkanNativeCommandKind.CopyImage, area.X, area.Y, area.Width, area.Height, default, image,
            src.X + (area.X - dest.X), src.Y + (area.Y - dest.Y), UploadBytes));
        UploadBytes += (long)area.Width * area.Height * 4;
        return true;
    }

    /// <summary>四邊皆落在整數像素邊界（容差 1e-3）時轉為整數矩形。</summary>
    private static bool TryAlign(RectF r, out RectI aligned)
    {
        aligned = default;
        if (!TryRound(r.X, out int x0) || !TryRound(r.Y, out int y0) || !TryRound(r.Right, out int x1) || !TryRound(r.Bottom, out int y1))
            return false;
        aligned = new RectI(x0, y0, x1 - x0, y1 - y0);
        return true;
    }

    private static bool TryRound(float v, out int rounded)
    {
        rounded = 0;
        if (!float.IsFinite(v) || MathF.Abs(v) > MaxCoordinate) return false;
        float r = MathF.Round(v);
        if (MathF.Abs(v - r) >= AlignTolerance) return false;
        rounded = (int)r;
        return true;
    }
}
