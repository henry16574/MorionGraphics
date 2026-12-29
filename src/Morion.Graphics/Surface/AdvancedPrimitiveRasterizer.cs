using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Surface;

/// <summary>進階點陣圖變換取樣（含旋轉/透視/Mipmap/Bicubic）與網格圖元光柵化器（Vertices / Coons Patch / 9-Patch Lattice / Atlas）。</summary>
internal static class AdvancedPrimitiveRasterizer
{
    public static void DrawImageTransformed(
        byte[] buffer,
        int bufW,
        int bufH,
        RgbaImage image,
        RectF dest,
        RectF src,
        in Matrix3x3 ctm,
        in SamplingOptions sampling,
        Paint? paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (opacity <= 0.001f || dest.IsEmpty || src.IsEmpty) return;

        RectF mappedBounds = ctm.MapRect(dest).Intersect(clipRect);
        int x0 = Math.Max(0, (int)MathF.Floor(mappedBounds.Left));
        int y0 = Math.Max(0, (int)MathF.Floor(mappedBounds.Top));
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(mappedBounds.Right));
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(mappedBounds.Bottom));
        if (x1 <= x0 || y1 <= y0) return;

        if (!ctm.TryInvert(out Matrix3x3 inv)) return;

        MipmapChain? mipmaps = null;
        RgbaImage activeImg = image;
        RgbaImage? activeImgNext = null;
        float mipFrac = 0f;
        if (sampling.Mipmap != MipmapMode.None && !ctm.HasPerspective)
        {
            ctm.TryToTransform2D(out Transform2D xf2d);
            float ctmScaleX = MathF.Sqrt((xf2d.M11 * xf2d.M11) + (xf2d.M12 * xf2d.M12));
            float ctmScaleY = MathF.Sqrt((xf2d.M21 * xf2d.M21) + (xf2d.M22 * xf2d.M22));
            float sx = (dest.Width * ctmScaleX) / MathF.Max(1f, src.Width);
            float sy = (dest.Height * ctmScaleY) / MathF.Max(1f, src.Height);
            float scale = MathF.Min(sx, sy);
            if (scale < 0.75f)
            {
                mipmaps = new MipmapChain(image);
                float lod = Math.Clamp(MathF.Log2(1f / MathF.Max(0.01f, scale)), 0f, mipmaps.LevelCount - 1);
                int lvl = (int)MathF.Floor(lod);
                activeImg = mipmaps.GetLevel(lvl);
                if (sampling.Mipmap == MipmapMode.Linear && lvl + 1 < mipmaps.LevelCount)
                {
                    mipFrac = lod - lvl;
                    activeImgNext = mipmaps.GetLevel(lvl + 1);
                }
            }
        }

        float levelScaleX = (float)activeImg.Width / image.Width;
        float levelScaleY = (float)activeImg.Height / image.Height;
        float nextScaleX = activeImgNext is not null ? (float)activeImgNext.Width / image.Width : levelScaleX;
        float nextScaleY = activeImgNext is not null ? (float)activeImgNext.Height / image.Height : levelScaleY;
        BlendMode mode = paint?.BlendMode ?? BlendMode.SrcOver;
        IBlender? blender = paint?.Blender;

        for (int py = y0; py < y1; py++)
        {
            for (int px = x0; px < x1; px++)
            {
                float maskA = clipMask is not null ? clipMask[(py * bufW) + px] / 255f : 1f;
                if (maskA <= 0.002f) continue;

                PointF local = inv.TransformPoint(new PointF(px + 0.5f, py + 0.5f));
                if (!dest.Contains(local)) continue;

                float u = (local.X - dest.X) / dest.Width;
                float v = (local.Y - dest.Y) / dest.Height;
                float srcBaseX = src.X + (u * src.Width);
                float srcBaseY = src.Y + (v * src.Height);

                Color c = ImageResizer.SampleRgba(activeImg, srcBaseX * levelScaleX, srcBaseY * levelScaleY, in sampling);
                if (activeImgNext is not null && mipFrac > 1e-4f)
                {
                    Color cNext = ImageResizer.SampleRgba(activeImgNext, srcBaseX * nextScaleX, srcBaseY * nextScaleY, in sampling);
                    c = Color.Lerp(c, cNext, mipFrac);
                }
                if (paint?.ColorFilter is not null)
                {
                    c = paint.ColorFilter.Apply(ColorF.FromColor(c)).ToColor();
                }

                c = c.ScaleAlpha(opacity * maskA);
                if (c.A == 0 && mode == BlendMode.SrcOver) continue;
                PixelBlender.BlendRgba8888(buffer, ((py * bufW) + px) * 4, c, mode, blender);
            }
        }
    }

    public static void DrawVertices(
        byte[] buffer,
        int bufW,
        int bufH,
        VertexMode mode,
        ReadOnlySpan<PointF> positions,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<PointF> texCoords,
        ReadOnlySpan<ushort> indices,
        Paint paint,
        in Transform2D ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask) =>
        DrawVertices(buffer, bufW, bufH, mode, positions, colors, texCoords, indices, paint, Matrix3x3.FromTransform2D(ctm), opacity, clipRect, clipMask);

    public static void DrawVertices(
        byte[] buffer,
        int bufW,
        int bufH,
        VertexMode mode,
        ReadOnlySpan<PointF> positions,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<PointF> texCoords,
        ReadOnlySpan<ushort> indices,
        Paint paint,
        in Matrix3x3 ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (positions.Length < 3 || opacity <= 0.001f) return;

        int stepCount = indices.IsEmpty ? positions.Length : indices.Length;

        if (mode == VertexMode.Triangles)
        {
            for (int i = 0; i + 2 < stepCount; i += 3)
            {
                int idx0 = indices.IsEmpty ? i : indices[i];
                int idx1 = indices.IsEmpty ? i + 1 : indices[i + 1];
                int idx2 = indices.IsEmpty ? i + 2 : indices[i + 2];
                RasterizeTriangle(buffer, bufW, bufH, positions, colors, texCoords,
                    idx0, idx1, idx2, paint, in ctm, opacity, clipRect, clipMask);
            }
        }
        else if (mode == VertexMode.TriangleStrip)
        {
            for (int i = 0; i + 2 < stepCount; i++)
            {
                bool even = (i & 1) == 0;
                int i0 = indices.IsEmpty ? i : indices[i];
                int i1 = indices.IsEmpty ? (even ? i + 1 : i + 2) : indices[even ? i + 1 : i + 2];
                int i2 = indices.IsEmpty ? (even ? i + 2 : i + 1) : indices[even ? i + 2 : i + 1];
                RasterizeTriangle(buffer, bufW, bufH, positions, colors, texCoords,
                    i0, i1, i2, paint, in ctm, opacity, clipRect, clipMask);
            }
        }
        else if (mode == VertexMode.TriangleFan)
        {
            int root = indices.IsEmpty ? 0 : indices[0];
            for (int i = 1; i + 1 < stepCount; i++)
            {
                int i1 = indices.IsEmpty ? i : indices[i];
                int i2 = indices.IsEmpty ? i + 1 : indices[i + 1];
                RasterizeTriangle(buffer, bufW, bufH, positions, colors, texCoords,
                    root, i1, i2, paint, in ctm, opacity, clipRect, clipMask);
            }
        }
    }

    public static void DrawPatch(
        byte[] buffer,
        int bufW,
        int bufH,
        ReadOnlySpan<PointF> cubics12,
        ReadOnlySpan<Color> cornerColors4,
        ReadOnlySpan<PointF> texCoords4,
        Paint paint,
        in Transform2D ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask) =>
        DrawPatch(buffer, bufW, bufH, cubics12, cornerColors4, texCoords4, paint, Matrix3x3.FromTransform2D(ctm), opacity, clipRect, clipMask);

    public static void DrawPatch(
        byte[] buffer,
        int bufW,
        int bufH,
        ReadOnlySpan<PointF> cubics12,
        ReadOnlySpan<Color> cornerColors4,
        ReadOnlySpan<PointF> texCoords4,
        Paint paint,
        in Matrix3x3 ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (cubics12.Length < 12) return;
        const int grid = 12;
        var pts = new PointF[(grid + 1) * (grid + 1)];
        var clrs = new Color[(grid + 1) * (grid + 1)];
        bool hasTexCoords = texCoords4.Length >= 4;
        PointF[] uvs = hasTexCoords ? new PointF[(grid + 1) * (grid + 1)] : [];

        Color fallbackColor = paint.ColorF?.ToColor() ?? paint.Color;
        Color c00 = cornerColors4.Length >= 4 ? cornerColors4[0] : fallbackColor;
        Color c10 = cornerColors4.Length >= 4 ? cornerColors4[1] : fallbackColor;
        Color c11 = cornerColors4.Length >= 4 ? cornerColors4[2] : fallbackColor;
        Color c01 = cornerColors4.Length >= 4 ? cornerColors4[3] : fallbackColor;

        for (int iv = 0; iv <= grid; iv++)
        {
            float v = (float)iv / grid;
            for (int iu = 0; iu <= grid; iu++)
            {
                float u = (float)iu / grid;
                PointF top = EvalCubic(cubics12[0], cubics12[1], cubics12[2], cubics12[3], u);
                PointF right = EvalCubic(cubics12[3], cubics12[4], cubics12[5], cubics12[6], v);
                PointF bottom = EvalCubic(cubics12[9], cubics12[8], cubics12[7], cubics12[6], u);
                PointF left = EvalCubic(cubics12[0], cubics12[11], cubics12[10], cubics12[9], v);

                PointF bilerp = new(
                    ((1f - u) * (1f - v) * cubics12[0].X) + (u * (1f - v) * cubics12[3].X) + (u * v * cubics12[6].X) + ((1f - u) * v * cubics12[9].X),
                    ((1f - u) * (1f - v) * cubics12[0].Y) + (u * (1f - v) * cubics12[3].Y) + (u * v * cubics12[6].Y) + ((1f - u) * v * cubics12[9].Y));

                PointF p = new(
                    ((1f - v) * top.X) + (v * bottom.X) + ((1f - u) * left.X) + (u * right.X) - bilerp.X,
                    ((1f - v) * top.Y) + (v * bottom.Y) + ((1f - u) * left.Y) + (u * right.Y) - bilerp.Y);

                int idx = (iv * (grid + 1)) + iu;
                pts[idx] = p;
                Color topC = Color.Lerp(c00, c10, u);
                Color botC = Color.Lerp(c01, c11, u);
                clrs[idx] = Color.Lerp(topC, botC, v);
                if (hasTexCoords)
                {
                    float tx = ((1f - u) * (1f - v) * texCoords4[0].X) + (u * (1f - v) * texCoords4[1].X) + (u * v * texCoords4[2].X) + ((1f - u) * v * texCoords4[3].X);
                    float ty = ((1f - u) * (1f - v) * texCoords4[0].Y) + (u * (1f - v) * texCoords4[1].Y) + (u * v * texCoords4[2].Y) + ((1f - u) * v * texCoords4[3].Y);
                    uvs[idx] = new PointF(tx, ty);
                }
            }
        }

        for (int iv = 0; iv < grid; iv++)
        {
            for (int iu = 0; iu < grid; iu++)
            {
                int i00 = (iv * (grid + 1)) + iu;
                int i10 = i00 + 1;
                int i01 = i00 + grid + 1;
                int i11 = i01 + 1;
                RasterizeTriangle(buffer, bufW, bufH, pts, clrs, uvs, i00, i10, i11, paint, in ctm, opacity, clipRect, clipMask);
                RasterizeTriangle(buffer, bufW, bufH, pts, clrs, uvs, i00, i11, i01, paint, in ctm, opacity, clipRect, clipMask);
            }
        }
    }

    public static void DrawImageLattice(
        byte[] buffer,
        int bufW,
        int bufH,
        RgbaImage image,
        in ImageLattice lattice,
        RectF dst,
        in Matrix3x3 ctm,
        in SamplingOptions sampling,
        Paint? paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (lattice.XDivs.Length == 0 || lattice.YDivs.Length == 0)
        {
            DrawImageTransformed(buffer, bufW, bufH, image, dst, new RectF(0f, 0f, image.Width, image.Height), in ctm, in sampling, paint, opacity, clipRect, clipMask);
            return;
        }

        int[] xs = BuildDivCoords(lattice.XDivs, image.Width);
        int[] ys = BuildDivCoords(lattice.YDivs, image.Height);
        float[] dstXs = ComputeScaledDivs(xs, dst.X, dst.Width);
        float[] dstYs = ComputeScaledDivs(ys, dst.Y, dst.Height);

        for (int ry = 0; ry + 1 < ys.Length; ry++)
        {
            for (int rx = 0; rx + 1 < xs.Length; rx++)
            {
                var srcCell = new RectF(xs[rx], ys[ry], xs[rx + 1] - xs[rx], ys[ry + 1] - ys[ry]);
                var dstCell = new RectF(dstXs[rx], dstYs[ry], dstXs[rx + 1] - dstXs[rx], dstYs[ry + 1] - dstYs[ry]);
                if (!srcCell.IsEmpty && !dstCell.IsEmpty)
                {
                    DrawImageTransformed(buffer, bufW, bufH, image, dstCell, srcCell, in ctm, in sampling, paint, opacity, clipRect, clipMask);
                }
            }
        }
    }

    private static void RasterizeTriangle(
        byte[] buffer, int bufW, int bufH,
        ReadOnlySpan<PointF> positions, ReadOnlySpan<Color> colors, ReadOnlySpan<PointF> texCoords,
        int i0, int i1, int i2, Paint paint, in Matrix3x3 ctm, float opacity, RectF clipRect, byte[]? clipMask)
    {
        if ((uint)i0 >= (uint)positions.Length || (uint)i1 >= (uint)positions.Length || (uint)i2 >= (uint)positions.Length) return;

        PointF p0 = ctm.TransformPoint(positions[i0]);
        PointF p1 = ctm.TransformPoint(positions[i1]);
        PointF p2 = ctm.TransformPoint(positions[i2]);

        float area = EdgeFunc(p0, p1, p2);
        if (MathF.Abs(area) < 1e-4f) return;
        float invArea = 1f / area;

        bool hasColors = colors.Length == positions.Length;
        bool hasTex = texCoords.Length == positions.Length && paint.Shader is not null;
        if (hasColors && paint.ColorF is null && paint.Shader is null && paint.ColorFilter is null && paint.Blender is null &&
            paint.BlendMode == BlendMode.SrcOver && clipMask is null &&
            MathF.Abs((p2.Y - p1.Y) * invArea) < 16f && MathF.Abs((p0.Y - p2.Y) * invArea) < 16f && MathF.Abs((p1.Y - p0.Y) * invArea) < 16f)
        {
            RasterizeGouraudTriangleFast(
                buffer, bufW, bufH, p0, p1, p2,
                colors[i0], colors[i1], colors[i2],
                invArea, opacity, clipRect);
            return;
        }

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clipRect.Left, MathF.Min(p0.X, MathF.Min(p1.X, p2.X)))));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clipRect.Top, MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)))));
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(MathF.Min(clipRect.Right, MathF.Max(p0.X, MathF.Max(p1.X, p2.X)))));
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(MathF.Min(clipRect.Bottom, MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y)))));

        for (int py = y0; py < y1; py++)
        {
            for (int px = x0; px < x1; px++)
            {
                float maskA = clipMask is not null ? clipMask[(py * bufW) + px] / 255f : 1f;
                if (maskA <= 0.002f) continue;

                var p = new PointF(px + 0.5f, py + 0.5f);
                float w0 = EdgeFunc(p1, p2, p) * invArea;
                float w1 = EdgeFunc(p2, p0, p) * invArea;
                float w2 = EdgeFunc(p0, p1, p) * invArea;
                if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) continue;

                ColorF shade;
                if (hasTex)
                {
                    float tx = (texCoords[i0].X * w0) + (texCoords[i1].X * w1) + (texCoords[i2].X * w2);
                    float ty = (texCoords[i0].Y * w0) + (texCoords[i1].Y * w1) + (texCoords[i2].Y * w2);
                    shade = paint.Shader!.Sample(tx, ty);
                }
                else if (paint.Shader is not null)
                {
                    shade = paint.Shader.Sample(p.X, p.Y);
                }
                else
                {
                    shade = paint.ColorF ?? ColorF.FromColor(paint.Color);
                }

                if (hasColors)
                {
                    ColorF vc = new(
                        ((colors[i0].R * w0) + (colors[i1].R * w1) + (colors[i2].R * w2)) / 255f,
                        ((colors[i0].G * w0) + (colors[i1].G * w1) + (colors[i2].G * w2)) / 255f,
                        ((colors[i0].B * w0) + (colors[i1].B * w1) + (colors[i2].B * w2)) / 255f,
                        ((colors[i0].A * w0) + (colors[i1].A * w1) + (colors[i2].A * w2)) / 255f);
                    shade = paint.Shader is not null
                        ? new ColorF(shade.R * vc.R, shade.G * vc.G, shade.B * vc.B, shade.A * vc.A)
                        : vc;
                }

                if (paint.ColorFilter is not null) shade = paint.ColorFilter.Apply(shade);
                shade = shade with { A = Math.Clamp(shade.A * opacity * maskA, 0f, 1f) };
                PixelBlender.BlendRgba8888(buffer, ((py * bufW) + px) * 4, shade.ToColor(), paint.BlendMode, paint.Blender);
            }
        }
    }

    private static void RasterizeGouraudTriangleFast(
        byte[] buffer, int bufW, int bufH,
        PointF p0, PointF p1, PointF p2,
        Color c0, Color c1, Color c2,
        float invArea, float opacity, RectF clipRect)
    {
        float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
        float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
        int y0 = Math.Max(0, Math.Max((int)MathF.Floor(clipRect.Top), (int)MathF.Ceiling(minY - 0.5f)));
        int y1 = Math.Min(bufH, Math.Min((int)MathF.Ceiling(clipRect.Bottom), (int)MathF.Floor(maxY - 0.5f) + 1));
        int clipX0 = Math.Max(0, (int)MathF.Floor(clipRect.Left));
        int clipX1 = Math.Min(bufW, (int)MathF.Ceiling(clipRect.Right));
        if (y1 <= y0 || clipX1 <= clipX0) return;

        float dW0x = (p2.Y - p1.Y) * invArea;
        float dW1x = (p0.Y - p2.Y) * invArea;
        float dW2x = (p1.Y - p0.Y) * invArea;

        int dRdxFix = (int)MathF.Round(((c0.R * dW0x) + (c1.R * dW1x) + (c2.R * dW2x)) * 65536f);
        int dGdxFix = (int)MathF.Round(((c0.G * dW0x) + (c1.G * dW1x) + (c2.G * dW2x)) * 65536f);
        int dBdxFix = (int)MathF.Round(((c0.B * dW0x) + (c1.B * dW1x) + (c2.B * dW2x)) * 65536f);
        int dAdxFix = (int)MathF.Round(((c0.A * dW0x) + (c1.A * dW1x) + (c2.A * dW2x)) * opacity * 65536f);

        bool allOpaque = opacity >= 0.999f && c0.A == 255 && c1.A == 255 && c2.A == 255;

        // 預先計算邊斜率倒數，避免掃描列迴圈內重複浮點除法
        float dy01 = p1.Y - p0.Y;
        float dy12 = p2.Y - p1.Y;
        float dy20 = p0.Y - p2.Y;
        float slope01 = dy01 != 0f ? (p1.X - p0.X) / dy01 : 0f;
        float slope12 = dy12 != 0f ? (p2.X - p1.X) / dy12 : 0f;
        float slope20 = dy20 != 0f ? (p0.X - p2.X) / dy20 : 0f;

        Vector256<int> vStep8 = Avx2.IsSupported ? Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) : default;
        Vector256<int> vZero = Vector256<int>.Zero;
        Vector256<int> v255 = Avx2.IsSupported ? Vector256.Create(255) : default;
        Vector256<int> vOpaqueA = Avx2.IsSupported ? Vector256.Create(unchecked((int)0xFF000000u)) : default;
        Vector256<int> vRInc8 = Avx2.IsSupported ? Vector256.Create(dRdxFix * 8) : default;
        Vector256<int> vGInc8 = Avx2.IsSupported ? Vector256.Create(dGdxFix * 8) : default;
        Vector256<int> vBInc8 = Avx2.IsSupported ? Vector256.Create(dBdxFix * 8) : default;
        Vector256<int> vDRInit = Avx2.IsSupported ? Avx2.MultiplyLow(vStep8, Vector256.Create(dRdxFix)) : default;
        Vector256<int> vDGInit = Avx2.IsSupported ? Avx2.MultiplyLow(vStep8, Vector256.Create(dGdxFix)) : default;
        Vector256<int> vDBInit = Avx2.IsSupported ? Avx2.MultiplyLow(vStep8, Vector256.Create(dBdxFix)) : default;
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = y0; py < y1; py++)
        {
            float sy = py + 0.5f;
            float spanMinX = float.MaxValue;
            float spanMaxX = float.MinValue;

            if ((p0.Y <= sy) != (p1.Y <= sy))
            {
                float ix = p0.X + ((sy - p0.Y) * slope01);
                if (ix < spanMinX) spanMinX = ix;
                if (ix > spanMaxX) spanMaxX = ix;
            }
            if ((p1.Y <= sy) != (p2.Y <= sy))
            {
                float ix = p1.X + ((sy - p1.Y) * slope12);
                if (ix < spanMinX) spanMinX = ix;
                if (ix > spanMaxX) spanMaxX = ix;
            }
            if ((p2.Y <= sy) != (p0.Y <= sy))
            {
                float ix = p2.X + ((sy - p2.Y) * slope20);
                if (ix < spanMinX) spanMinX = ix;
                if (ix > spanMaxX) spanMaxX = ix;
            }

            if (spanMaxX < spanMinX) continue;
            int sx0 = Math.Max(clipX0, (int)MathF.Ceiling(spanMinX - 0.5f));
            int sx1 = Math.Min(clipX1, (int)MathF.Floor(spanMaxX - 0.5f) + 1);
            if (sx1 <= sx0) continue;

            var startPt = new PointF(sx0 + 0.5f, sy);
            float w0 = EdgeFunc(p1, p2, startPt) * invArea;
            float w1 = EdgeFunc(p2, p0, startPt) * invArea;
            float w2 = EdgeFunc(p0, p1, startPt) * invArea;

            int rFix = (int)MathF.Round(((c0.R * w0) + (c1.R * w1) + (c2.R * w2)) * 65536f);
            int gFix = (int)MathF.Round(((c0.G * w0) + (c1.G * w1) + (c2.G * w2)) * 65536f);
            int bFix = (int)MathF.Round(((c0.B * w0) + (c1.B * w1) + (c2.B * w2)) * 65536f);
            int di = ((py * bufW) + sx0) * 4;

            if (allOpaque)
            {
                int px = sx0;
                if (Avx2.IsSupported && sx1 - sx0 >= 8)
                {
                    Vector256<int> vr = Avx2.Add(Vector256.Create(rFix), vDRInit);
                    Vector256<int> vg = Avx2.Add(Vector256.Create(gFix), vDGInit);
                    Vector256<int> vb = Avx2.Add(Vector256.Create(bFix), vDBInit);
                    int simdEnd = sx1 - 7;
                    for (; px < simdEnd; px += 8, di += 32)
                    {
                        Vector256<int> r8 = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(vr, 16), vZero), v255);
                        Vector256<int> g8 = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(vg, 16), vZero), v255);
                        Vector256<int> b8 = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(vb, 16), vZero), v255);
                        Vector256<int> packed = Avx2.Or(
                            Avx2.Or(r8, Avx2.ShiftLeftLogical(g8, 8)),
                            Avx2.Or(Avx2.ShiftLeftLogical(b8, 16), vOpaqueA));
                        packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref bufBase, di));
                        vr = Avx2.Add(vr, vRInc8);
                        vg = Avx2.Add(vg, vGInc8);
                        vb = Avx2.Add(vb, vBInc8);
                    }
                    int done = px - sx0;
                    rFix += dRdxFix * done;
                    gFix += dGdxFix * done;
                    bFix += dBdxFix * done;
                }
                else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && sx1 - px >= 4)
                {
                    int done = FillGouraudOpaqueSpanVector128(buffer, di, sx1 - px, rFix, gFix, bFix, dRdxFix, dGdxFix, dBdxFix);
                    px += done;
                    di += done << 2;
                    rFix += dRdxFix * done;
                    gFix += dGdxFix * done;
                    bFix += dBdxFix * done;
                }
                for (; px < sx1; px++, di += 4)
                {
                    int rv = rFix >> 16;
                    int gv = gFix >> 16;
                    int bv = bFix >> 16;
                    uint pr = (uint)(rv < 0 ? 0 : (rv > 255 ? 255 : rv));
                    uint pg = (uint)(gv < 0 ? 0 : (gv > 255 ? 255 : gv));
                    uint pb = (uint)(bv < 0 ? 0 : (bv > 255 ? 255 : bv));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bufBase, di), pr | (pg << 8) | (pb << 16) | 0xFF000000u);
                    rFix += dRdxFix;
                    gFix += dGdxFix;
                    bFix += dBdxFix;
                }
            }
            else
            {
                int aFix = (int)MathF.Round(((c0.A * w0) + (c1.A * w1) + (c2.A * w2)) * opacity * 65536f);
                for (int px = sx0; px < sx1; px++, di += 4)
                {
                    int rv = rFix >> 16;
                    int gv = gFix >> 16;
                    int bv = bFix >> 16;
                    int av = aFix >> 16;
                    byte sr = (byte)(rv < 0 ? 0 : (rv > 255 ? 255 : rv));
                    byte sg = (byte)(gv < 0 ? 0 : (gv > 255 ? 255 : gv));
                    byte sb = (byte)(bv < 0 ? 0 : (bv > 255 ? 255 : bv));
                    byte sa = (byte)(av < 0 ? 0 : (av > 255 ? 255 : av));
                    SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(sr, sg, sb, sa));
                    rFix += dRdxFix;
                    gFix += dGdxFix;
                    bFix += dBdxFix;
                    aFix += dAdxFix;
                }
            }
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 不透明 Gouraud 三角形 16.16 定點掃描段插值（4 像素／次）。
    /// 回傳實際以 SIMD 寫入之像素數（4 的倍數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int FillGouraudOpaqueSpanVector128(
        byte[] buffer,
        int di,
        int count,
        int rFix,
        int gFix,
        int bFix,
        int dRdxFix,
        int dGdxFix,
        int dBdxFix)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || count < 4) return 0;
        if (di < 0 || (uint)di + ((ulong)(uint)count << 2) > (uint)buffer.Length) return 0;

        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        Vector128<int> vStep4 = Vector128.Create(0, 1, 2, 3);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        Vector128<int> vOpaqueA = Vector128.Create(unchecked((int)0xFF000000u));
        Vector128<int> vRInc4 = Vector128.Create(dRdxFix * 4);
        Vector128<int> vGInc4 = Vector128.Create(dGdxFix * 4);
        Vector128<int> vBInc4 = Vector128.Create(dBdxFix * 4);
        Vector128<int> vr = Vector128.Create(rFix) + (vStep4 * Vector128.Create(dRdxFix));
        Vector128<int> vg = Vector128.Create(gFix) + (vStep4 * Vector128.Create(dGdxFix));
        Vector128<int> vb = Vector128.Create(bFix) + (vStep4 * Vector128.Create(dBdxFix));

        int done = 0;
        int simdEnd = count - 3;
        for (; done < simdEnd; done += 4, di += 16)
        {
            Vector128<int> r4 = Vector128.Min(Vector128.Max(vr >> 16, vZero), v255);
            Vector128<int> g4 = Vector128.Min(Vector128.Max(vg >> 16, vZero), v255);
            Vector128<int> b4 = Vector128.Min(Vector128.Max(vb >> 16, vZero), v255);
            (r4 | (g4 << 8) | (b4 << 16) | vOpaqueA).AsByte().StoreUnsafe(ref Unsafe.Add(ref bufBase, di));
            vr += vRInc4;
            vg += vGInc4;
            vb += vBInc4;
        }

        return done;
    }

    private static float EdgeFunc(PointF a, PointF b, PointF c) =>
        ((c.X - a.X) * (b.Y - a.Y)) - ((c.Y - a.Y) * (b.X - a.X));

    private static PointF EvalCubic(PointF p0, PointF p1, PointF p2, PointF p3, float t)
    {
        float u = 1f - t;
        return new PointF(
            (u * u * u * p0.X) + (3f * u * u * t * p1.X) + (3f * u * t * t * p2.X) + (t * t * t * p3.X),
            (u * u * u * p0.Y) + (3f * u * u * t * p1.Y) + (3f * u * t * t * p2.Y) + (t * t * t * p3.Y));
    }

    private static int[] BuildDivCoords(int[] divs, int total)
    {
        var list = new List<int>(divs.Length + 2) { 0 };
        for (int i = 0; i < divs.Length; i++)
        {
            int d = Math.Clamp(divs[i], 0, total);
            if (d > list[^1]) list.Add(d);
        }
        if (list[^1] < total) list.Add(total);
        return [.. list];
    }

    private static float[] ComputeScaledDivs(int[] srcCoords, float dstOrigin, float dstTotal)
    {
        int segs = srcCoords.Length - 1;
        float[] res = new float[srcCoords.Length];
        float fixedSum = 0f, stretchSum = 0f;
        for (int i = 0; i < segs; i++)
        {
            float segLen = srcCoords[i + 1] - srcCoords[i];
            if ((i & 1) == 0) fixedSum += segLen;
            else stretchSum += segLen;
        }
        float stretchScale = stretchSum > 1e-4f ? MathF.Max(0f, dstTotal - fixedSum) / stretchSum : 1f;
        float fixedScale = dstTotal < fixedSum && fixedSum > 1e-4f ? dstTotal / fixedSum : 1f;

        res[0] = dstOrigin;
        float acc = 0f;
        for (int i = 0; i < segs; i++)
        {
            float segLen = srcCoords[i + 1] - srcCoords[i];
            acc += (i & 1) == 0 ? segLen * fixedScale : segLen * stretchScale;
            res[i + 1] = dstOrigin + acc;
        }
        return res;
    }
}
