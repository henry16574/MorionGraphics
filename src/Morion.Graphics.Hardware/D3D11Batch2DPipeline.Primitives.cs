using System.Runtime.CompilerServices;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.D3D11Batch2DShaders;

namespace Morion.Graphics.Hardware;

internal sealed unsafe partial class D3D11Batch2DPipeline
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnqueueFillRoundRect(in Transform2D xf, RectF bounds, float radius, Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || color.A == 0 || alpha <= 0.0001f) return;
        EnqueueShape(KindFillRoundRect, in xf, bounds, radius, 0f, color, alpha, 0u, 0u,
            0f, 0f, 0f, 0f, clipRect, hasClipRect, in clipRR);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnqueueStrokeRoundRect(in Transform2D xf, RectF bounds, float radius, float strokeWidth, Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || strokeWidth <= 0f || color.A == 0 || alpha <= 0.0001f) return;
        EnqueueShape(KindStrokeRoundRect, in xf, bounds, radius, strokeWidth * 0.5f, color, alpha, 0u, 0u,
            0f, 0f, 0f, 0f, clipRect, hasClipRect, in clipRR);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnqueueFillEllipse(in Transform2D xf, RectF bounds, Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || color.A == 0 || alpha <= 0.0001f) return;
        EnqueueShape(KindFillEllipse, in xf, bounds, 0f, 0f, color, alpha, 0u, 0u,
            0f, 0f, 0f, 0f, clipRect, hasClipRect, in clipRR);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnqueueStrokeEllipse(in Transform2D xf, RectF bounds, float strokeWidth, Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || strokeWidth <= 0f || color.A == 0 || alpha <= 0.0001f) return;
        EnqueueShape(KindStrokeEllipse, in xf, bounds, 0f, strokeWidth * 0.5f, color, alpha, 0u, 0u,
            0f, 0f, 0f, 0f, clipRect, hasClipRect, in clipRR);
    }

    internal void EnqueueLine(in Transform2D xf, PointF a, PointF b, float strokeWidth, StrokeCap cap, Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (strokeWidth <= 0f || color.A == 0 || alpha <= 0.0001f) return;
        float hs = strokeWidth * 0.5f;
        float minX = MathF.Min(a.X, b.X) - hs;
        float minY = MathF.Min(a.Y, b.Y) - hs;
        float maxX = MathF.Max(a.X, b.X) + hs;
        float maxY = MathF.Max(a.Y, b.Y) + hs;
        var localBox = new RectF(minX, minY, maxX - minX, maxY - minY);
        uint extraFlags = ((uint)cap & 3u) << 8;

        float extraMargin = cap == StrokeCap.Square ? hs * 0.5f : 0f;
        if (!TryComputeDevBox(in xf, localBox, margin: extraMargin, clipRect, out float bx0, out float by0, out float bx1, out float by1, out Transform2D inv, out float aaScale))
            return;

        ref DrawInstance inst = ref AllocateInstance();
        FillInstanceCommon(ref inst, bx0, by0, bx1, by1, in inv, aaScale, KindLine | extraFlags, 0u,
            0f, hs, color, alpha, clipRect, hasClipRect, in clipRR);
        inst.Rect0 = a.X;
        inst.Rect1 = a.Y;
        inst.Rect2 = b.X;
        inst.Rect3 = b.Y;
    }

    internal void EnqueueLinearGradient(in Transform2D xf, RectF bounds, float radius, float angleDeg,
        ReadOnlySpan<GradientStop> stops, float alpha, RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || stops.IsEmpty || alpha <= 0.0001f) return;
        uint stopRange = AppendGradientStops(stops);
        float rad = angleDeg * (MathF.PI / 180f);
        float gx = MathF.Cos(rad) / MathF.Max(1f, bounds.Width);
        float gy = MathF.Sin(rad) / MathF.Max(1f, bounds.Height);
        EnqueueShape(KindLinearGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0u, stopRange,
            gx, gy, 0f, 0f, clipRect, hasClipRect, in clipRR);
    }

    internal void EnqueueRadialGradient(in Transform2D xf, RectF bounds, float radius,
        float centerNormX, float centerNormY, float radiusNorm,
        ReadOnlySpan<GradientStop> stops, float alpha, RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (bounds.IsEmpty || stops.IsEmpty || alpha <= 0.0001f) return;
        uint stopRange = AppendGradientStops(stops);
        float gcx = bounds.X + (bounds.Width * centerNormX);
        float gcy = bounds.Y + (bounds.Height * centerNormY);
        float invGr = 1f / MathF.Max(1f, MathF.Max(bounds.Width, bounds.Height) * radiusNorm);
        EnqueueShape(KindRadialGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0u, stopRange,
            gcx, gcy, invGr, 0f, clipRect, hasClipRect, in clipRR);
    }

    internal void EnqueueImage(in Transform2D xf, RgbaImage img, RectF dst, RectF src, bool flipH, bool flipV, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (dst.IsEmpty || src.IsEmpty || alpha <= 0.0001f) return;
        if (!TryGetOrUploadTexture(img, out nint srv, out bool isPremul)) return;

        float iw = img.Width;
        float ih = img.Height;
        float u0 = src.X / iw;
        float v0 = src.Y / ih;
        float du = src.Width / iw;
        float dv = src.Height / ih;
        if (flipH) { u0 += du; du = -du; }
        if (flipV) { v0 += dv; dv = -dv; }

        EnqueueTexturedQuad(in xf, dst, u0, v0, du, dv, srv, isPremul, alpha, clipRect, hasClipRect, in clipRR);
    }

    private void EnqueueTexturedQuad(in Transform2D xf, RectF dst, float u0, float v0, float du, float dv,
        nint srv, bool isPremul, float alpha, RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (_pendingTexSrv != 0 && _pendingTexSrv != srv)
        {
            Flush();
        }
        _pendingTexSrv = srv;
        uint extraFlags = isPremul ? FlagPremulTex : 0u;
        EnqueueShape(KindImage, in xf, dst, 0f, 0f, Color.White, alpha, extraFlags, 0u,
            u0, v0, du, dv, clipRect, hasClipRect, in clipRR);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnqueueAlphaMaskQuad(
        int dstX, int dstY, int width, int height,
        int atlasX, int atlasY, float invAtlasSize, nint atlasSrv,
        Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (width <= 0 || height <= 0 || color.A == 0 || alpha <= 0.0001f || atlasSrv == 0) return;

        float limL = MathF.Max(0f, clipRect.Left);
        float limT = MathF.Max(0f, clipRect.Top);
        float limR = MathF.Min(_targetW, clipRect.Right);
        float limB = MathF.Min(_targetH, clipRect.Bottom);

        float bx0 = MathF.Max(limL, dstX);
        float by0 = MathF.Max(limT, dstY);
        float bx1 = MathF.Min(limR, dstX + width);
        float by1 = MathF.Min(limB, dstY + height);
        if (bx1 <= bx0 || by1 <= by0) return;

        if (_pendingTexSrv != 0 && _pendingTexSrv != atlasSrv)
        {
            Flush();
        }
        _pendingTexSrv = atlasSrv;

        Transform2D id = Transform2D.Identity;
        ref DrawInstance inst = ref AllocateInstance();
        FillInstanceCommon(ref inst, bx0, by0, bx1, by1, in id, 1f, KindAlphaMask, 0u,
            0f, 0f, color, alpha, clipRect, hasClipRect, in clipRR);
        inst.Rect0 = dstX;
        inst.Rect1 = dstY;
        inst.Rect2 = dstX + width;
        inst.Rect3 = dstY + height;
        inst.Aux0 = (atlasX + 1f) * invAtlasSize;
        inst.Aux1 = (atlasY + 1f) * invAtlasSize;
        inst.Aux2 = invAtlasSize;
        inst.Aux3 = invAtlasSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnqueueShape(
        uint kind, in Transform2D xf, RectF bounds, float radius, float halfStroke,
        Color color, float alpha, uint extraFlags, uint stopRange,
        float aux0, float aux1, float aux2, float aux3,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (!TryComputeDevBox(in xf, bounds, halfStroke, clipRect, out float bx0, out float by0, out float bx1, out float by1, out Transform2D inv, out float aaScale))
            return;

        float hx = bounds.Width * 0.5f;
        float hy = bounds.Height * 0.5f;
        float r = radius > 0f ? Math.Clamp(radius, 0f, MathF.Min(hx, hy)) : 0f;

        ref DrawInstance inst = ref AllocateInstance();
        FillInstanceCommon(ref inst, bx0, by0, bx1, by1, in inv, aaScale, kind | extraFlags, stopRange,
            r, halfStroke, color, alpha, clipRect, hasClipRect, in clipRR);
        inst.Rect0 = bounds.X + hx;
        inst.Rect1 = bounds.Y + hy;
        inst.Rect2 = hx;
        inst.Rect3 = hy;
        inst.Aux0 = aux0;
        inst.Aux1 = aux1;
        inst.Aux2 = aux2;
        inst.Aux3 = aux3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillInstanceCommon(
        ref DrawInstance inst,
        float bx0, float by0, float bx1, float by1,
        in Transform2D inv, float aaScale,
        uint kindAndFlags, uint stopRange,
        float cornerRadius, float halfStroke,
        Color color, float alpha,
        RectF clipRect, bool hasClipRect, in AnalyticClipRoundRect? clipRR)
    {
        if (hasClipRect) kindAndFlags |= FlagHasClipRect;

        float clipR = 0f;
        if (clipRR.HasValue)
        {
            AnalyticClipRoundRect arc = clipRR.Value;
            kindAndFlags |= FlagHasClipRR;
            if (arc.Antialias) kindAndFlags |= FlagClipRRAntialias;
            float chw = arc.Bounds.Width * 0.5f;
            float chh = arc.Bounds.Height * 0.5f;
            clipR = Math.Clamp(arc.Radius, 0f, MathF.Min(chw, chh));
            inst.ClipRRCx = arc.Bounds.X + chw;
            inst.ClipRRCy = arc.Bounds.Y + chh;
            inst.ClipRRHalfW = chw;
            inst.ClipRRHalfH = chh;
        }
        else
        {
            inst.ClipRRCx = 0f; inst.ClipRRCy = 0f; inst.ClipRRHalfW = 0f; inst.ClipRRHalfH = 0f;
        }

        inst.Bx0 = bx0; inst.By0 = by0; inst.Bx1 = bx1; inst.By1 = by1;
        inst.InvM11 = inv.M11; inst.InvM12 = inv.M12; inst.InvM21 = inv.M21; inst.InvM22 = inv.M22;
        inst.InvTx = inv.Tx; inst.InvTy = inv.Ty; inst.AaScale = aaScale; inst.ClipRadius = clipR;
        inst.ColorR = color.R * (1f / 255f);
        inst.ColorG = color.G * (1f / 255f);
        inst.ColorB = color.B * (1f / 255f);
        inst.ColorA = (color.A * (1f / 255f)) * alpha;
        inst.CornerRadius = cornerRadius;
        inst.HalfStroke = halfStroke;
        inst.KindAndFlags = kindAndFlags;
        inst.StopRange = stopRange;
        inst.ClipLeft = clipRect.Left;
        inst.ClipTop = clipRect.Top;
        inst.ClipRight = clipRect.Right;
        inst.ClipBottom = clipRect.Bottom;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryComputeDevBox(
        in Transform2D xf, RectF localBounds, float margin, RectF clipRect,
        out float bx0, out float by0, out float bx1, out float by1,
        out Transform2D inv, out float aaScale)
    {
        float limL = MathF.Max(0f, clipRect.Left);
        float limT = MathF.Max(0f, clipRect.Top);
        float limR = MathF.Min(_targetW, clipRect.Right);
        float limB = MathF.Min(_targetH, clipRect.Bottom);

        if (xf.M11 == 1f && xf.M22 == 1f && xf.M12 == 0f && xf.M21 == 0f && xf.Tx == 0f && xf.Ty == 0f)
        {
            inv = Transform2D.Identity;
            aaScale = 1f;
            float pad = margin + 1.5f;
            bx0 = MathF.Max(limL, MathF.Floor(localBounds.Left - pad));
            by0 = MathF.Max(limT, MathF.Floor(localBounds.Top - pad));
            bx1 = MathF.Min(limR, MathF.Ceiling(localBounds.Right + pad));
            by1 = MathF.Min(limB, MathF.Ceiling(localBounds.Bottom + pad));
            return bx1 > bx0 && by1 > by0;
        }

        if (!ResolveInverseTransform(in xf, out inv, out aaScale))
        {
            bx0 = by0 = bx1 = by1 = 0f;
            return false;
        }

        float localPad = margin + (1.5f / MathF.Max(1e-3f, aaScale));
        float x0 = localBounds.Left - localPad;
        float y0 = localBounds.Top - localPad;
        float x1 = localBounds.Right + localPad;
        float y1 = localBounds.Bottom + localPad;

        float c0x = (x0 * xf.M11) + (y0 * xf.M21) + xf.Tx;
        float c0y = (x0 * xf.M12) + (y0 * xf.M22) + xf.Ty;
        float c1x = (x1 * xf.M11) + (y0 * xf.M21) + xf.Tx;
        float c1y = (x1 * xf.M12) + (y0 * xf.M22) + xf.Ty;
        float c2x = (x1 * xf.M11) + (y1 * xf.M21) + xf.Tx;
        float c2y = (x1 * xf.M12) + (y1 * xf.M22) + xf.Ty;
        float c3x = (x0 * xf.M11) + (y1 * xf.M21) + xf.Tx;
        float c3y = (x0 * xf.M12) + (y1 * xf.M22) + xf.Ty;

        bx0 = MathF.Max(limL, MathF.Floor(MathF.Min(MathF.Min(c0x, c1x), MathF.Min(c2x, c3x))));
        by0 = MathF.Max(limT, MathF.Floor(MathF.Min(MathF.Min(c0y, c1y), MathF.Min(c2y, c3y))));
        bx1 = MathF.Min(limR, MathF.Ceiling(MathF.Max(MathF.Max(c0x, c1x), MathF.Max(c2x, c3x))));
        by1 = MathF.Min(limB, MathF.Ceiling(MathF.Max(MathF.Max(c0y, c1y), MathF.Max(c2y, c3y))));
        return bx1 > bx0 && by1 > by0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ResolveInverseTransform(in Transform2D xf, out Transform2D inv, out float aaScale)
    {
        if (xf == _cachedXf)
        {
            inv = _cachedInv;
            aaScale = _cachedAaScale;
            return _cachedXfValid;
        }

        _cachedXf = xf;
        if (!xf.TryInvert(out inv))
        {
            _cachedXfValid = false;
            _cachedInv = default;
            _cachedAaScale = 1f;
            aaScale = 1f;
            return false;
        }

        float invNormSq = 0.5f * ((inv.M11 * inv.M11) + (inv.M12 * inv.M12) + (inv.M21 * inv.M21) + (inv.M22 * inv.M22));
        aaScale = invNormSq > 1e-12f ? (1f / MathF.Sqrt(invNormSq)) : 1f;
        _cachedInv = inv;
        _cachedAaScale = aaScale;
        _cachedXfValid = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref DrawInstance AllocateInstance()
    {
        if (_instanceCount == _instances.Length)
        {
            Array.Resize(ref _instances, _instances.Length * 2);
        }
        return ref _instances[_instanceCount++];
    }

    private uint AppendGradientStops(ReadOnlySpan<GradientStop> stops)
    {
        int count = Math.Min(stops.Length, 65535);
        if (_stopCount + count > 65535)
        {
            Flush();
        }
        int needed = _stopCount + count;
        if (needed > _stops.Length)
        {
            int next = _stops.Length;
            while (next < needed) next *= 2;
            Array.Resize(ref _stops, next);
        }
        int start = _stopCount;
        for (int i = 0; i < count; i++)
        {
            Color c = stops[i].Color;
            _stops[start + i] = new GradientStopGpu
            {
                R = c.R * (1f / 255f),
                G = c.G * (1f / 255f),
                B = c.B * (1f / 255f),
                A = c.A * (1f / 255f),
                Offset = stops[i].Offset
            };
        }
        _stopCount += count;
        return (uint)(start | (count << 16));
    }
}
