using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>單一繪圖指令在 Linux Vulkan 後端中的執行路徑。</summary>
internal enum LinuxVulkanOpRoute
{
    /// <summary>由 Vulkan SDF 圖形管線直接光柵化。</summary>
    Gpu,

    /// <summary>以純託管軟體光柵器繪製該單一指令至透明全畫面後，作為紋理由 Vulkan 合成。</summary>
    Overlay,

    /// <summary>無法逐指令轉發（需整張指令緩衝區之軟體狀態），整幀回退軟體光柵器。</summary>
    Unsupported
}

/// <summary>決定每個 <see cref="DrawOp"/> 在 Vulkan 管線中走原生 GPU、軟體疊加或整幀軟體回退，並提供資源轉發。</summary>
internal static class LinuxVulkanOpRouting
{
    /// <summary>依指令種類與旗標靜態判定執行路徑。</summary>
    internal static LinuxVulkanOpRoute Route(in DrawOp op)
    {
        bool solid = op.BrushKind is BrushKind.None or BrushKind.Solid;
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
            case DrawOpKind.PushClip:
            case DrawOpKind.PopClip:
            case DrawOpKind.PushTransform:
            case DrawOpKind.PopTransform:
            case DrawOpKind.PushOpacity:
            case DrawOpKind.PopOpacity:
            case DrawOpKind.DrawImage:
                return LinuxVulkanOpRoute.Gpu;

            case DrawOpKind.FillRect:
            case DrawOpKind.FillEllipse:
                return solid ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.FillRoundRect:
                return solid && op.ShadowColor.A == 0 ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.StrokeRect:
                return !op.FlagA && op.StrokeCap == StrokeCap.Butt && op.StrokeJoin == StrokeJoin.Miter
                    ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.StrokeRoundRect:
                return !op.FlagA && op.StrokeCap == StrokeCap.Butt ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.StrokeEllipse:
            case DrawOpKind.DrawLine:
                return !op.FlagA ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.FillLinearGradient:
            case DrawOpKind.FillRadialGradient:
                return op.DataLength is >= 1 and <= LinuxVulkanSpirvShaders.MaxGradientStops
                    ? LinuxVulkanOpRoute.Gpu : LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.DrawPolyline:
            case DrawOpKind.FillPolygon:
            case DrawOpKind.DrawSvgPath:
            case DrawOpKind.DrawText:
            case DrawOpKind.DrawQrCode:
            case DrawOpKind.DrawPath:
            case DrawOpKind.DrawTextBlob:
            case DrawOpKind.DrawImageSampling:
                return LinuxVulkanOpRoute.Overlay;

            case DrawOpKind.FillGlass:
            default:
                return LinuxVulkanOpRoute.Unsupported;
        }
    }

    /// <summary>預掃描整張緩衝區：任一 Unsupported 指令或非軸對齊／非 Intersect 之 <c>PushClip</c> 皆需整幀軟體回退。</summary>
    internal static bool RequiresFullSoftwareFrame(CommandBuffer buffer)
    {
        var matrixStack = new Stack<Matrix3x3>();
        matrixStack.Push(Matrix3x3.Identity);
        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            ref readonly DrawOp op = ref ops[i];
            if (Route(in op) == LinuxVulkanOpRoute.Unsupported) return true;
            switch (op.Kind)
            {
                case DrawOpKind.PushTransform:
                    matrixStack.Push(Matrix3x3.Multiply(matrixStack.Peek(), Matrix3x3.FromTransform2D(op.Transform)));
                    break;
                case DrawOpKind.PopTransform:
                    if (matrixStack.Count > 1) matrixStack.Pop();
                    break;
                case DrawOpKind.PushClip:
                {
                    Matrix3x3 cur = matrixStack.Peek();
                    if ((ClipOperation)op.IntParamA != ClipOperation.Intersect ||
                        cur.HasPerspective || !cur.TryToTransform2D(out Transform2D xf) || !xf.IsScaleTranslationOnly)
                        return true;
                    break;
                }
                case DrawOpKind.DrawPath:
                case DrawOpKind.DrawTextBlob:
                {
                    Paint p = buffer.GetPaint(op.SecondaryResourceIndex);
                    if (p.BlendMode != BlendMode.SrcOver || p.Blender is not null)
                        return true;
                    break;
                }
                case DrawOpKind.DrawImageSampling:
                    if (op.SecondaryResourceIndex >= 0)
                    {
                        Paint p = buffer.GetPaint(op.SecondaryResourceIndex);
                        if (p.BlendMode != BlendMode.SrcOver || p.Blender is not null)
                            return true;
                    }
                    break;
            }
        }
        return false;
    }

    /// <summary>將單一指令（含其資源）複製進新緩衝區供軟體光柵器繪製為透明疊加層。</summary>
    internal static bool TryForward(in DrawOp op, CommandBuffer src, CommandBuffer dst)
    {
        int res = op.ResourceIndex, sec = op.SecondaryResourceIndex, intA = op.IntParamA;
        int dOff = op.DataOffset, dLen = op.DataLength, tOff = op.TextOffset, tLen = op.TextLength;
        switch (op.Kind)
        {
            case DrawOpKind.DrawText:
            case DrawOpKind.DrawSvgPath:
                (tOff, tLen) = dst.AppendChars(src.GetChars(op.TextOffset, op.TextLength));
                break;
            case DrawOpKind.DrawPolyline:
            case DrawOpKind.FillPolygon:
                (dOff, dLen) = dst.AppendPoints(src.GetPoints(op.DataOffset, op.DataLength));
                break;
            case DrawOpKind.FillLinearGradient:
            case DrawOpKind.FillRadialGradient:
                (dOff, dLen) = dst.AppendStops(src.GetStops(op.DataOffset, op.DataLength));
                break;
            case DrawOpKind.DrawQrCode:
                res = dst.RegisterQrCode(src.GetQrCode(op.ResourceIndex));
                break;
            case DrawOpKind.DrawPath:
                res = dst.RegisterPath(src.GetPath(op.ResourceIndex));
                sec = dst.RegisterPaint(src.GetPaint(op.SecondaryResourceIndex));
                break;
            case DrawOpKind.DrawTextBlob:
                res = dst.RegisterTextBlob(src.GetTextBlob(op.ResourceIndex));
                sec = dst.RegisterPaint(src.GetPaint(op.SecondaryResourceIndex));
                break;
            case DrawOpKind.DrawImageSampling:
                res = dst.RegisterImage(src.GetImage(op.ResourceIndex));
                if (op.SecondaryResourceIndex >= 0) sec = dst.RegisterPaint(src.GetPaint(op.SecondaryResourceIndex));
                if (op.IntParamA >= 0) intA = dst.RegisterSampling(src.GetSampling(op.IntParamA));
                break;
            case DrawOpKind.DrawImage:
                res = dst.RegisterImage(src.GetImage(op.ResourceIndex));
                break;
            case DrawOpKind.FillRect:
            case DrawOpKind.StrokeRect:
            case DrawOpKind.FillRoundRect:
            case DrawOpKind.StrokeRoundRect:
            case DrawOpKind.FillEllipse:
            case DrawOpKind.StrokeEllipse:
            case DrawOpKind.DrawLine:
            case DrawOpKind.FillGlass:
                break;
            default:
                return false;
        }

        dst.AddOp(new DrawOp
        {
            Kind = op.Kind, Bounds = op.Bounds, SecondaryBounds = op.SecondaryBounds, Transform = op.Transform,
            Color = op.Color, SecondaryColor = op.SecondaryColor, BorderOuter = op.BorderOuter, BorderInner = op.BorderInner,
            ShadowColor = op.ShadowColor, CornerRadius = op.CornerRadius, StrokeWidth = op.StrokeWidth,
            ScalarA = op.ScalarA, ScalarB = op.ScalarB, ScalarC = op.ScalarC, ScalarD = op.ScalarD, Opacity = op.Opacity,
            StrokeCap = op.StrokeCap, StrokeJoin = op.StrokeJoin, BrushKind = op.BrushKind, TextAlign = op.TextAlign,
            FlagA = op.FlagA, FlagB = op.FlagB, IntParamA = intA, IntParamB = op.IntParamB,
            DataOffset = dOff, DataLength = dLen, TextOffset = tOff, TextLength = tLen,
            ResourceIndex = res, SecondaryResourceIndex = sec, FontFamily = op.FontFamily
        });
        return true;
    }
}
