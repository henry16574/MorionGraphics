using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    public static void BlurRegion(
        byte[] buffer, int w, int h, RectF bounds, float radius, float blurRadiusPx, RectF clip)
    {
        int rPx = (int)MathF.Round(Math.Clamp(blurRadiusPx, 1f, 12f));
        if (bounds.IsEmpty || rPx <= 0) return;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom)));
        int rw = x1 - x0, rh = y1 - y0;
        if (rw <= 1 || rh <= 1) return;

        int tmpY0 = Math.Max(0, y0 - rPx);
        int tmpY1 = Math.Min(h, y1 + rPx);
        int tmpH = tmpY1 - tmpY0;
        int needed = rw * tmpH * 4;
        int[] tmp = ArrayPool<int>.Shared.Rent(needed);
        try
        {
            // 水平通道（預乘 Alpha 加權並延伸上下 rPx 列以維持對稱模糊邊界）
            for (int ty = 0; ty < tmpH; ty++)
            {
                int sy = tmpY0 + ty;
                int rowSrc = sy * w * 4;
                int rowTmp = ty * rw * 4;
                int initX0 = Math.Max(0, x0 - rPx);
                int initX1 = Math.Min(w - 1, x0 + rPx);
                int sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                for (int kx = initX0; kx <= initX1; kx++)
                {
                    int si = rowSrc + (kx * 4);
                    int sa = buffer[si + 3];
                    sumR += buffer[si] * sa;
                    sumG += buffer[si + 1] * sa;
                    sumB += buffer[si + 2] * sa;
                    sumA += sa;
                }
                int kx0 = initX0;
                int kx1 = initX1;
                for (int rx = 0; rx < rw; rx++)
                {
                    int x = x0 + rx;
                    int nextX0 = Math.Max(0, x - rPx);
                    int nextX1 = Math.Min(w - 1, x + rPx);
                    while (kx0 < nextX0)
                    {
                        int si = rowSrc + (kx0 * 4);
                        int sa = buffer[si + 3];
                        sumR -= buffer[si] * sa; sumG -= buffer[si + 1] * sa; sumB -= buffer[si + 2] * sa; sumA -= sa;
                        kx0++;
                    }
                    while (kx1 < nextX1)
                    {
                        kx1++;
                        int si = rowSrc + (kx1 * 4);
                        int sa = buffer[si + 3];
                        sumR += buffer[si] * sa; sumG += buffer[si + 1] * sa; sumB += buffer[si + 2] * sa; sumA += sa;
                    }
                    int count = kx1 - kx0 + 1;
                    int ti = rowTmp + (rx * 4);
                    tmp[ti] = sumR / count;
                    tmp[ti + 1] = sumG / count;
                    tmp[ti + 2] = sumB / count;
                    tmp[ti + 3] = sumA / count;
                }
            }

            float cornerR = Math.Clamp(radius, 0f, MathF.Min(bounds.Width, bounds.Height) * 0.5f);
            float halfW = bounds.Width * 0.5f, halfH = bounds.Height * 0.5f;
            float cx = bounds.MidX, cy = bounds.MidY;

            int stride4 = rw * 4;
            int yOff = y0 - tmpY0;
            for (int rx = 0; rx < rw; rx++)
            {
                float pxCenter = (x0 + rx + 0.5f) - cx;
                int colOff4 = rx * 4;
                int initY0 = Math.Max(0, yOff - rPx);
                int initY1 = Math.Min(tmpH - 1, yOff + rPx);
                long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                for (int ky = initY0; ky <= initY1; ky++)
                {
                    int ti = (ky * stride4) + colOff4;
                    sumR += tmp[ti]; sumG += tmp[ti + 1]; sumB += tmp[ti + 2]; sumA += tmp[ti + 3];
                }
                int ky0 = initY0;
                int ky1 = initY1;
                int dstX4 = (x0 + rx) * 4;
                for (int ry = 0; ry < rh; ry++)
                {
                    int centerTy = yOff + ry;
                    int nextY0 = Math.Max(0, centerTy - rPx);
                    int nextY1 = Math.Min(tmpH - 1, centerTy + rPx);
                    while (ky0 < nextY0)
                    {
                        int ti = (ky0 * stride4) + colOff4;
                        sumR -= tmp[ti]; sumG -= tmp[ti + 1]; sumB -= tmp[ti + 2]; sumA -= tmp[ti + 3];
                        ky0++;
                    }
                    while (ky1 < nextY1)
                    {
                        ky1++;
                        int ti = (ky1 * stride4) + colOff4;
                        sumR += tmp[ti]; sumG += tmp[ti + 1]; sumB += tmp[ti + 2]; sumA += tmp[ti + 3];
                    }

                    float d = SdfRoundRect(pxCenter, (y0 + ry + 0.5f) - cy, halfW, halfH, cornerR);
                    if (d > 0.5f) continue;

                    int oi = ((y0 + ry) * w * 4) + dstX4;
                    if (sumA > 0)
                    {
                        buffer[oi] = (byte)Math.Clamp(sumR / sumA, 0L, 255L);
                        buffer[oi + 1] = (byte)Math.Clamp(sumG / sumA, 0L, 255L);
                        buffer[oi + 2] = (byte)Math.Clamp(sumB / sumA, 0L, 255L);
                    }
                    else
                    {
                        buffer[oi] = 0; buffer[oi + 1] = 0; buffer[oi + 2] = 0;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(tmp);
        }
    }
    private static void BlendRadialPixelInline(byte[] buffer, int di, Color c)
    {
        int sa = c.A;
        if (sa == 0) return;
        if (sa == 255)
        {
            buffer[di] = c.R;
            buffer[di + 1] = c.G;
            buffer[di + 2] = c.B;
            buffer[di + 3] = 255;
            return;
        }
        if (buffer[di + 3] == 255)
        {
            int inv = 255 - sa;
            int rr = (c.R * sa) + (buffer[di] * inv) + 128;
            int gg = (c.G * sa) + (buffer[di + 1] * inv) + 128;
            int bb = (c.B * sa) + (buffer[di + 2] * inv) + 128;
            buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
            buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
            buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
            return;
        }
        BlendPixel(buffer, di, c);
    }

    public static void DrawImage(
        byte[] buffer, int w, int h, RgbaImage image, RectF dest, RectF src,
        float opacity, bool flipH, bool flipV, RectF clip)
    {
        if (opacity <= 0.001f || dest.IsEmpty || src.IsEmpty) return;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, dest.X)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, dest.Y)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, dest.Right)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, dest.Bottom)));
        if (x1 <= x0 || y1 <= y0) return;

        byte[] pxData = image.RgbaPixels;
        int iw = image.Width, ih = image.Height;

        // 1:1 unscaled integer-aligned opaque fast blit path (Span.CopyTo per scanline)
        bool isOneToOne = opacity >= 0.999f && !flipH && !flipV && !image.HasNonOpaqueAlpha &&
                          MathF.Abs(dest.Width - src.Width) < 1e-3f &&
                          MathF.Abs(dest.Height - src.Height) < 1e-3f &&
                          MathF.Abs(dest.X - MathF.Round(dest.X)) < 1e-3f &&
                          MathF.Abs(dest.Y - MathF.Round(dest.Y)) < 1e-3f &&
                          MathF.Abs(src.X - MathF.Round(src.X)) < 1e-3f &&
                          MathF.Abs(src.Y - MathF.Round(src.Y)) < 1e-3f;
        if (isOneToOne)
        {
            int dstOriginX = (int)MathF.Round(dest.X);
            int dstOriginY = (int)MathF.Round(dest.Y);
            int srcOriginX = (int)MathF.Round(src.X);
            int srcOriginY = (int)MathF.Round(src.Y);
            int spanBytes = (x1 - x0) * 4;
            for (int py = y0; py < y1; py++)
            {
                int sy = srcOriginY + (py - dstOriginY);
                int sx = srcOriginX + (x0 - dstOriginX);
                if ((uint)sy < (uint)ih && sx >= 0 && sx + (x1 - x0) <= iw)
                {
                    pxData.AsSpan(((sy * iw) + sx) * 4, spanBytes).CopyTo(buffer.AsSpan(((py * w) + x0) * 4, spanBytes));
                }
            }
            return;
        }

        // Fixed-point 16.16 bilinear scaling fast path for all opaque source sprites (guard against 16.16 overflow)
        if (!image.HasNonOpaqueAlpha && iw <= 32700 && ih <= 32700 &&
            MathF.Abs(src.X) <= 32700f && MathF.Abs(src.Right) <= 32700f &&
            MathF.Abs(src.Width / MathF.Max(1e-4f, dest.Width)) <= 16000f)
        {
            int opA = Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);
            if (opA == 0) return;
            int invOpA = 255 - opA;
            bool isOpaqueSprite = opA == 255;

            float du = src.Width / dest.Width;
            float startU = (x0 + 0.5f - dest.X) / dest.Width;
            float fxStartF = (src.X + ((flipH ? 1f - startU : startU) * src.Width)) - 0.5f;
            int fxStart16 = (int)MathF.Round(fxStartF * 65536f);
            int fxStep16 = (int)MathF.Round((flipH ? -du : du) * 65536f);
            int maxFx16 = (iw - 1) << 16;

            if (TryDrawOpaqueScaledImageSimd(
                buffer, w, x0, x1, y0, y1, pxData, iw, ih, dest, src, flipV, fxStart16, fxStep16, maxFx16, opA, isOpaqueSprite))
            {
                return;
            }

            for (int py = y0; py < y1; py++)
            {
                float v = (py + 0.5f - dest.Y) / dest.Height;
                if (flipV) v = 1f - v;
                float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
                int sy0 = (int)fy;
                int sy1 = sy0 + 1 < ih ? sy0 + 1 : sy0;
                int wy = (int)(((fy - sy0) * 256f) + 0.5f), wy0 = 256 - wy;
                int row0 = sy0 * iw * 4, row1 = sy1 * iw * 4, dstRow = py * w * 4;
                if (TryDrawOpaqueScaledRowSimd(
                    buffer, dstRow, x0, x1, pxData, iw, ih, row0, row1, wy, fxStart16, fxStep16, maxFx16, opA, isOpaqueSprite))
                {
                    continue;
                }

                int fx16 = fxStart16;
                int di = dstRow + (x0 * 4);
                for (int px = x0; px < x1; px++, fx16 += fxStep16, di += 4)
                {
                    int fc = fx16 < 0 ? 0 : (fx16 > maxFx16 ? maxFx16 : fx16);
                    int sx0 = fc >> 16;
                    int sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
                    int wx = (fc >> 8) & 0xFF;
                    int wx0 = 256 - wx;
                    int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
                    int o00 = row0 + (sx0 * 4), o10 = row0 + (sx1 * 4), o01 = row1 + (sx0 * 4), o11 = row1 + (sx1 * 4);

                    byte r = (byte)(((pxData[o00] * w00) + (pxData[o10] * w10) + (pxData[o01] * w01) + (pxData[o11] * w11) + 32768) >> 16);
                    byte g = (byte)(((pxData[o00 + 1] * w00) + (pxData[o10 + 1] * w10) + (pxData[o01 + 1] * w01) + (pxData[o11 + 1] * w11) + 32768) >> 16);
                    byte b = (byte)(((pxData[o00 + 2] * w00) + (pxData[o10 + 2] * w10) + (pxData[o01 + 2] * w01) + (pxData[o11 + 2] * w11) + 32768) >> 16);

                    if (isOpaqueSprite)
                    {
                        buffer[di] = r;
                        buffer[di + 1] = g;
                        buffer[di + 2] = b;
                        buffer[di + 3] = 255;
                    }
                    else if (buffer[di + 3] == 255)
                    {
                        int rr = (r * opA) + (buffer[di] * invOpA) + 128;
                        int gg = (g * opA) + (buffer[di + 1] * invOpA) + 128;
                        int bb = (b * opA) + (buffer[di + 2] * invOpA) + 128;
                        buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
                        buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
                        buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
                    }
                    else
                    {
                        BlendPixel(buffer, di, new Color(r, g, b, (byte)opA));
                    }
                }
            }
            return;
        }

        // Translucent source sprites with 16.16 fixed-point horizontal stepping
        float duT = src.Width / dest.Width;
        float startUT = (x0 + 0.5f - dest.X) / dest.Width;
        int fxStartT16 = (int)MathF.Round(((src.X + ((flipH ? 1f - startUT : startUT) * src.Width)) - 0.5f) * 65536f);
        int fxStepT16 = (int)MathF.Round((flipH ? -duT : duT) * 65536f);
        int maxFxT16 = (iw - 1) << 16;

        if (TryDrawTranslucentScaledImageSimd(
            buffer, w, x0, x1, y0, y1, pxData, iw, ih, dest, src, flipV, opacity, fxStartT16, fxStepT16, maxFxT16))
        {
            return;
        }

        for (int py = y0; py < y1; py++)
        {
            float v = (py + 0.5f - dest.Y) / dest.Height;
            if (flipV) v = 1f - v;
            float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
            int sy0 = (int)fy, sy1 = Math.Min(sy0 + 1, ih - 1);
            float wy = fy - sy0, wy0 = 1f - wy;
            int fx16 = fxStartT16;
            int rowByte = py * w * 4;
            int row0T = sy0 * iw * 4, row1T = sy1 * iw * 4;
            if (TryDrawTranslucentScaledRowSimd(
                buffer, rowByte, x0, x1, pxData, iw, ih, row0T, row1T, wy, opacity, fxStartT16, fxStepT16, maxFxT16))
            {
                continue;
            }

            for (int px = x0; px < x1; px++, fx16 += fxStepT16)
            {
                int fc = fx16 < 0 ? 0 : (fx16 > maxFxT16 ? maxFxT16 : fx16);
                int sx0 = fc >> 16, sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
                float wx = ((fc >> 8) & 0xFF) / 256f, wx0 = 1f - wx;

                int i00 = ((sy0 * iw) + sx0) * 4, i10 = ((sy0 * iw) + sx1) * 4;
                int i01 = ((sy1 * iw) + sx0) * 4, i11 = ((sy1 * iw) + sx1) * 4;
                float w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;

                float a00 = pxData[i00 + 3], a10 = pxData[i10 + 3], a01 = pxData[i01 + 3], a11 = pxData[i11 + 3];
                float aSum = (a00 * w00) + (a10 * w10) + (a01 * w01) + (a11 * w11);
                byte outA = (byte)Math.Clamp(MathF.Round(aSum * opacity), 0f, 255f);
                if (outA == 0 || aSum <= 1e-4f) continue;

                byte r = (byte)Math.Clamp(MathF.Round(((pxData[i00] * a00 * w00) + (pxData[i10] * a10 * w10) + (pxData[i01] * a01 * w01) + (pxData[i11] * a11 * w11)) / aSum), 0f, 255f);
                byte g = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 1] * a00 * w00) + (pxData[i10 + 1] * a10 * w10) + (pxData[i01 + 1] * a01 * w01) + (pxData[i11 + 1] * a11 * w11)) / aSum), 0f, 255f);
                byte b = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 2] * a00 * w00) + (pxData[i10 + 2] * a10 * w10) + (pxData[i01 + 2] * a01 * w01) + (pxData[i11 + 2] * a11 * w11)) / aSum), 0f, 255f);
                BlendPixel(buffer, rowByte + (px * 4), new Color(r, g, b, outA));
            }
        }
    }

    public static void DrawQrCode(
        byte[] buffer, int w, int h, QrCodeMatrix matrix, RectF bounds,
        Color darkColor, Color lightColor, int quietZone, float opacity, RectF clip, byte[]? clipMask = null)
    {
        if (bounds.IsEmpty || opacity <= 0.001f) return;
        FillRoundRect(buffer, w, h, bounds, 0f, lightColor, lightColor, opacity, clip, clipMask);
        int totalMods = matrix.Size + (quietZone * 2);
        float modW = bounds.Width / totalMods, modH = bounds.Height / totalMods;
        Color dark = darkColor.ScaleAlpha(opacity);

        for (int r = 0; r < matrix.Size; r++)
        {
            for (int c = 0; c < matrix.Size; c++)
            {
                if (!matrix.GetModule(r, c)) continue;
                var cell = new RectF(bounds.X + ((c + quietZone) * modW), bounds.Y + ((r + quietZone) * modH), modW, modH);
                FillRoundRect(buffer, w, h, cell, 0f, dark, dark, 1f, clip, clipMask);
            }
        }
    }

    private static void BakeGradientLut(ReadOnlySpan<GradientStop> stops, float opacity, Span<Color> lut)
    {
        for (int i = 0; i < 256; i++)
        {
            lut[i] = SampleStops(stops, i / 255f).ScaleAlpha(opacity);
        }
    }
}
