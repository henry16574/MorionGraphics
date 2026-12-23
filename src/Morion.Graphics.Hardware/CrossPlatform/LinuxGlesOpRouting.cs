using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>單一繪圖指令在 Linux GLES 後端中的執行路徑。</summary>
internal enum LinuxGlesOpRoute
{
    /// <summary>由 GLES 著色器直接於 GPU 光柵化。</summary>
    Gpu,

    /// <summary>以純託管軟體光柵器繪製該單一指令至透明全畫面後，作為紋理由 GPU 合成（混合疊加）。</summary>
    Overlay,

    /// <summary>無法逐指令正確轉發（需整張指令緩衝區之軟體狀態），整幀改由軟體光柵器繪製。</summary>
    Unsupported
}

/// <summary>決定每個 <see cref="DrawOp"/> 走 GPU、軟體疊加或整幀軟體回退，並提供軟體疊加所需之資源轉發。</summary>
internal static class LinuxGlesOpRouting
{
    /// <summary>依指令種類與旗標靜態判定執行路徑（不依賴執行期狀態）。</summary>
    internal static LinuxGlesOpRoute Route(in DrawOp op)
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
                return LinuxGlesOpRoute.Gpu;

            case DrawOpKind.FillRect:
            case DrawOpKind.FillEllipse:
                return solid ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.FillRoundRect:
                return solid && op.ShadowColor.A == 0 ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.StrokeRect:
                return !op.FlagA && op.StrokeCap == StrokeCap.Butt && op.StrokeJoin == StrokeJoin.Miter
                    ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.StrokeRoundRect:
                return !op.FlagA && op.StrokeCap == StrokeCap.Butt ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.StrokeEllipse:
            case DrawOpKind.DrawLine:
                return !op.FlagA ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.FillLinearGradient:
                return op.DataLength is >= 1 and <= LinuxGlesShaderSource.MaxGradientStops
                    ? LinuxGlesOpRoute.Gpu : LinuxGlesOpRoute.Overlay;

            case DrawOpKind.FillRadialGradient:
            case DrawOpKind.DrawPolyline:
            case DrawOpKind.FillPolygon:
            case DrawOpKind.DrawSvgPath:
            case DrawOpKind.DrawText:
            case DrawOpKind.DrawQrCode:
            case DrawOpKind.DrawPath:
            case DrawOpKind.DrawTextBlob:
            case DrawOpKind.DrawImageSampling:
                return LinuxGlesOpRoute.Overlay;

            case DrawOpKind.FillGlass:
            default:
                return LinuxGlesOpRoute.Unsupported;
        }
    }

    /// <summary>預掃描整張緩衝區：任一 Unsupported 指令，或非軸對齊／差集之 <c>PushClip</c>，皆需整幀軟體回退。</summary>
    internal static bool RequiresFullSoftwareFrame(CommandBuffer buffer)
    {
        var xfStack = new Stack<Transform2D>();
        Transform2D cur = Transform2D.Identity;
        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            ref readonly DrawOp op = ref ops[i];
            LinuxGlesOpRoute route = Route(in op);
            if (route == LinuxGlesOpRoute.Unsupported) return true;
            switch (op.Kind)
            {
                case DrawOpKind.PushTransform:
                    xfStack.Push(cur);
                    cur = Transform2D.Multiply(op.Transform, in cur);
                    break;
                case DrawOpKind.PopTransform:
                    if (xfStack.Count > 0) cur = xfStack.Pop();
                    break;
                case DrawOpKind.PushClip:
                    if ((ClipOperation)op.IntParamA != ClipOperation.Intersect || !cur.IsScaleTranslationOnly) return true;
                    break;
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

    /// <summary>
    /// 將單一指令（含其資源）複製進新緩衝區，供軟體光柵器獨立繪製；
    /// 無法轉發（資源種類未知）時回傳 false。
    /// </summary>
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
