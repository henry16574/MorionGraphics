using Morion.Graphics.Imaging;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

internal static class PsdLayerCompositor
{
    public static bool TryDecodeSingleLayerInto(
        ReadOnlySpan<byte> psdBytes,
        PsdParsedContainer container,
        int layerIndex,
        bool applyLayerMask,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo outInfo,
        out PsdLayerInfo layerInfo,
        [NotNullWhen(false)] out string? error)
    {
        outInfo = default;
        layerInfo = default;
        if ((uint)layerIndex >= (uint)container.Layers.Length)
        {
            error = $"PSD_LAYER_INDEX_OUT_OF_RANGE: Layer index {layerIndex} out of range (count={container.Layers.Length}).";
            return false;
        }

        PsdParsedLayer layer = container.Layers[layerIndex];
        layerInfo = layer.Info;
        int w = layer.Info.Bounds.Width;
        int h = layer.Info.Bounds.Height;
        if (w <= 0 || h <= 0)
        {
            error = "PSD_LAYER_EMPTY_BOUNDS: Layer has zero width or height (e.g. group marker or empty layer).";
            return false;
        }

        int colorPlanes = container.ColorMode switch
        {
            PsdColorMode.Grayscale or PsdColorMode.Duotone or PsdColorMode.Indexed or PsdColorMode.Bitmap => 1,
            PsdColorMode.Cmyk => 4,
            _ => 3
        };

        bool hasAlpha = layer.Info.HasTransparencyChannel || (applyLayerMask && layer.Info.HasLayerMask);
        int totalPlanes = colorPlanes + (hasAlpha ? 1 : 0);
        int rowBytes = PsdChannelCompression.GetScanlineByteLength(w, container.BitsPerChannel);
        int planeBytes = checked(rowBytes * h);
        int allPlanarBytes = checked(planeBytes * totalPlanes);

        byte[] planarRent = ArrayPool<byte>.Shared.Rent(allPlanarBytes);
        try
        {
            Span<byte> planar = planarRent.AsSpan(0, allPlanarBytes);
            planar.Clear();
            if (hasAlpha)
                FillOpaquePlane(planar.Slice(colorPlanes * planeBytes, planeBytes), container.BitsPerChannel);

            for (int c = 0; c < layer.Channels.Length; c++)
            {
                PsdChannelRecord ch = layer.Channels[c];
                int targetPlane = ch.ChannelId switch
                {
                    0 => 0,
                    1 when colorPlanes >= 2 => 1,
                    2 when colorPlanes >= 3 => 2,
                    3 when colorPlanes >= 4 => 3,
                    -1 when hasAlpha => colorPlanes,
                    _ => -1
                };
                if (targetPlane < 0) continue;

                ReadOnlySpan<byte> payload = psdBytes.Slice((int)ch.DataOffset, (int)ch.DataLength);
                if (!PsdChannelCompression.TryDecodeSingleLayerChannel(
                        payload, container.IsPsb, w, h, container.BitsPerChannel,
                        planar.Slice(targetPlane * planeBytes, planeBytes), out error))
                {
                    return false;
                }
            }

            if (applyLayerMask && layer.Info.HasLayerMask && !layer.MaskDisabled)
            {
                if (!TryApplyLayerMaskToAlphaPlane(
                        psdBytes, container, layer,
                        planar.Slice(colorPlanes * planeBytes, planeBytes), w, h, out error))
                {
                    return false;
                }
            }

            ReadOnlySpan<byte> pal = container.ColorMode == PsdColorMode.Indexed
                ? psdBytes.Slice(container.ColorModeDataOffset, container.ColorModeDataLength)
                : [];

            return PsdPixelAssembly.TryAssembleNativeAndConvert(
                planar, planeBytes, totalPlanes, w, h,
                container.BitsPerChannel, container.ColorMode, container.ColorSpace,
                pal, container.TransparencyPaletteIndex, hasAlpha,
                destination, targetFormat, destinationRowBytes, out outInfo, out error);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planarRent);
        }
    }

    public static bool TryCompositeLayersInto(
        ReadOnlySpan<byte> psdBytes,
        PsdParsedContainer container,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo outInfo,
        [NotNullWhen(false)] out string? error)
    {
        outInfo = default;
        int cw = container.Width, ch = container.Height;
        if ((long)cw * ch > RgbaImage.MaxPixelCount)
        {
            error = $"PSD_DIMENSIONS_TOO_LARGE: {cw}x{ch} exceeds MaxPixelCount.";
            return false;
        }
        int canvasF32Bytes = checked(cw * ch * 16);
        byte[] canvasRent = ArrayPool<byte>.Shared.Rent(canvasF32Bytes);
        byte[]? baseAlphaRent = null;
        try
        {
            Span<byte> canvasSpan = canvasRent.AsSpan(0, canvasF32Bytes);
            canvasSpan.Clear();

            // 預掃描 Photoshop 圖層群組可見性（底部 IsGroupEnd 開啟群組，頂部 IsGroupStart 決定群組可見度）
            bool[] effectiveVis = ComputeEffectiveLayerVisibility(container.Layers);
            bool baseVisible = false;
            bool hasBaseAlpha = false;

            for (int i = 0; i < container.Layers.Length; i++)
            {
                PsdParsedLayer layer = container.Layers[i];
                if (!layer.Info.IsClipping)
                {
                    baseVisible = effectiveVis[i] && !layer.Info.IsGroupStart && !layer.Info.IsGroupEnd && layer.Info.Opacity > 0 && !layer.Info.Bounds.IsEmpty;
                    hasBaseAlpha = false;
                }
                if (!effectiveVis[i] || layer.Info.IsGroupStart || layer.Info.IsGroupEnd) continue;
                if (layer.Info.Opacity == 0 || layer.Info.Bounds.IsEmpty) continue;
                if (layer.Info.IsClipping && !baseVisible) continue;

                RectI clip = layer.Info.Bounds.Intersect(new RectI(0, 0, cw, ch));
                if (clip.IsEmpty) continue;

                int lw = layer.Info.Bounds.Width, lh = layer.Info.Bounds.Height;
                if ((long)lw * lh > RgbaImage.MaxPixelCount)
                {
                    error = $"PSD_LAYER_DIMENSIONS_TOO_LARGE: {lw}x{lh} exceeds MaxPixelCount.";
                    return false;
                }
                int layerF32Bytes = checked(lw * lh * 16);
                byte[] layerRent = ArrayPool<byte>.Shared.Rent(layerF32Bytes);
                try
                {
                    if (!TryDecodeSingleLayerInto(
                            psdBytes, container, i, applyLayerMask: true,
                            layerRent.AsSpan(0, layerF32Bytes), PixelFormat.RgbaF32, lw * 16,
                            out _, out _, out error))
                    {
                        return false;
                    }

                    Span<byte> layerSpan = layerRent.AsSpan(0, layerF32Bytes);
                    if (!layer.Info.IsClipping && i + 1 < container.Layers.Length && container.Layers[i + 1].Info.IsClipping)
                    {
                        baseAlphaRent ??= ArrayPool<byte>.Shared.Rent(checked(cw * ch * 4));
                        Span<byte> bAlpha = baseAlphaRent.AsSpan(0, cw * ch * 4);
                        bAlpha.Clear();
                        for (int cy = clip.Top; cy < clip.Bottom; cy++)
                        {
                            int ly = cy - layer.Info.Bounds.Top;
                            for (int cx = clip.Left; cx < clip.Right; cx++)
                            {
                                int lx = cx - layer.Info.Bounds.Left;
                                float a = BinaryPrimitives.ReadSingleLittleEndian(layerSpan.Slice((((ly * lw) + lx) * 16) + 12, 4));
                                BinaryPrimitives.WriteSingleLittleEndian(bAlpha.Slice(((cy * cw) + cx) * 4, 4), Math.Clamp(a * (layer.Info.Opacity / 255f), 0f, 1f));
                            }
                        }
                        hasBaseAlpha = true;
                    }
                    else if (layer.Info.IsClipping && hasBaseAlpha && baseAlphaRent is not null)
                    {
                        Span<byte> bAlpha = baseAlphaRent.AsSpan(0, cw * ch * 4);
                        for (int cy = clip.Top; cy < clip.Bottom; cy++)
                        {
                            int ly = cy - layer.Info.Bounds.Top;
                            for (int cx = clip.Left; cx < clip.Right; cx++)
                            {
                                int lx = cx - layer.Info.Bounds.Left;
                                int aOff = (((ly * lw) + lx) * 16) + 12;
                                float la = BinaryPrimitives.ReadSingleLittleEndian(layerSpan.Slice(aOff, 4));
                                float ba = BinaryPrimitives.ReadSingleLittleEndian(bAlpha.Slice(((cy * cw) + cx) * 4, 4));
                                BinaryPrimitives.WriteSingleLittleEndian(layerSpan.Slice(aOff, 4), la * ba);
                            }
                        }
                    }

                    BlendLayerF32(
                        layerSpan, layer.Info.Bounds,
                        canvasSpan, cw, clip,
                        layer.Info.Opacity / 255f, layer.Info.BlendMode);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(layerRent);
                }
            }

            PixelFormat finalFmt = targetFormat ?? container.RecommendedFormat;
            var srcInfo = new PixmapInfo(cw, ch, PixelFormat.RgbaF32, AlphaType.Unpremultiplied, container.ColorSpace);
            var dstInfo = new PixmapInfo(
                cw, ch, finalFmt,
                finalFmt is PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.Rgb565 or PixelFormat.Rgb888 or PixelFormat.Rgb888x or PixelFormat.Rgb161616
                    ? AlphaType.Opaque
                    : AlphaType.Unpremultiplied,
                container.ColorSpace);

            return SoftwareCodecSpanFallback.ConvertToSpanChecked(
                canvasSpan, in srcInfo, cw * 16,
                destination, in dstInfo, destinationRowBytes,
                out outInfo, out error);
        }
        finally
        {
            if (baseAlphaRent is not null) ArrayPool<byte>.Shared.Return(baseAlphaRent);
            ArrayPool<byte>.Shared.Return(canvasRent);
        }
    }

    private static bool[] ComputeEffectiveLayerVisibility(PsdParsedLayer[] layers)
    {
        var vis = new bool[layers.Length];
        var groupVisibleStack = new Stack<bool>();
        bool currentGroupVis = true;

        // 由頂層往下掃描：在 PSD 中頂層先遇到 IsGroupStart（攜帶資料夾可見性），往底層遇到 IsGroupEnd 結束該群組
        for (int i = layers.Length - 1; i >= 0; i--)
        {
            PsdLayerInfo info = layers[i].Info;
            if (info.IsGroupStart)
            {
                groupVisibleStack.Push(currentGroupVis);
                currentGroupVis = currentGroupVis && info.IsVisible;
                vis[i] = false;
            }
            else if (info.IsGroupEnd)
            {
                if (groupVisibleStack.Count > 0)
                    currentGroupVis = groupVisibleStack.Pop();
                vis[i] = false;
            }
            else
            {
                vis[i] = currentGroupVis && info.IsVisible;
            }
        }
        return vis;
    }

    private static void BlendLayerF32(
        ReadOnlySpan<byte> srcF32, RectI layerBounds,
        Span<byte> dstF32, int canvasW, RectI clip,
        float opacity, PsdBlendMode mode)
    {
        int lw = layerBounds.Width;
        for (int cy = clip.Top; cy < clip.Bottom; cy++)
        {
            int ly = cy - layerBounds.Top;
            int srcRow = ly * lw * 16;
            int dstRow = cy * canvasW * 16;

            for (int cx = clip.Left; cx < clip.Right; cx++)
            {
                int lx = cx - layerBounds.Left;
                int si = srcRow + (lx * 16);
                float sr = BinaryPrimitives.ReadSingleLittleEndian(srcF32.Slice(si, 4));
                float sg = BinaryPrimitives.ReadSingleLittleEndian(srcF32.Slice(si + 4, 4));
                float sb = BinaryPrimitives.ReadSingleLittleEndian(srcF32.Slice(si + 8, 4));
                float sa = Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(srcF32.Slice(si + 12, 4)) * opacity, 0f, 1f);
                if (sa <= 0f) continue;

                int di = dstRow + (cx * 16);
                float dr = BinaryPrimitives.ReadSingleLittleEndian(dstF32.Slice(di, 4));
                float dg = BinaryPrimitives.ReadSingleLittleEndian(dstF32.Slice(di + 4, 4));
                float db = BinaryPrimitives.ReadSingleLittleEndian(dstF32.Slice(di + 8, 4));
                float da = BinaryPrimitives.ReadSingleLittleEndian(dstF32.Slice(di + 12, 4));

                float br = ApplyBlendChannel(dr, sr, mode);
                float bg = ApplyBlendChannel(dg, sg, mode);
                float bb = ApplyBlendChannel(db, sb, mode);

                // Porter-Duff + W3C/Adobe PDF Blend Formula in Straight Alpha
                float outA = sa + (da * (1f - sa));
                if (outA <= 1e-7f) continue;

                float mr = ((1f - da) * sr) + (da * br);
                float mg = ((1f - da) * sg) + (da * bg);
                float mb = ((1f - da) * sb) + (da * bb);

                float outR = ((sa * mr) + (da * (1f - sa) * dr)) / outA;
                float outG = ((sa * mg) + (da * (1f - sa) * dg)) / outA;
                float outB = ((sa * mb) + (da * (1f - sa) * db)) / outA;

                BinaryPrimitives.WriteSingleLittleEndian(dstF32.Slice(di, 4), outR);
                BinaryPrimitives.WriteSingleLittleEndian(dstF32.Slice(di + 4, 4), outG);
                BinaryPrimitives.WriteSingleLittleEndian(dstF32.Slice(di + 8, 4), outB);
                BinaryPrimitives.WriteSingleLittleEndian(dstF32.Slice(di + 12, 4), outA);
            }
        }
    }

    internal static float ApplyBlendChannel(float b, float s, PsdBlendMode mode) => mode switch
    {
        PsdBlendMode.Darken => MathF.Min(b, s),
        PsdBlendMode.Multiply => b * s,
        PsdBlendMode.ColorBurn => b >= 1f ? 1f : (s <= 1e-5f ? 0f : 1f - MathF.Min(1f, (1f - b) / s)),
        PsdBlendMode.LinearBurn => MathF.Max(0f, b + s - 1f),
        PsdBlendMode.Lighten => MathF.Max(b, s),
        PsdBlendMode.Screen => b + s - (b * s),
        PsdBlendMode.ColorDodge => b <= 0f ? 0f : (s >= 0.99999f ? 1f : MathF.Min(1f, b / (1f - s))),
        PsdBlendMode.LinearDodge => MathF.Min(1f, b + s),
        PsdBlendMode.Overlay => b <= 0.5f ? 2f * b * s : 1f - (2f * (1f - b) * (1f - s)),
        PsdBlendMode.HardLight => s <= 0.5f ? 2f * b * s : 1f - (2f * (1f - b) * (1f - s)),
        PsdBlendMode.SoftLight => s <= 0.5f
            ? b - ((1f - (2f * s)) * b * (1f - b))
            : b + (((2f * s) - 1f) * ((b <= 0.25f ? ((((16f * b) - 12f) * b) + 4f) * b : MathF.Sqrt(MathF.Max(0f, b))) - b)),
        PsdBlendMode.Difference => MathF.Abs(b - s),
        PsdBlendMode.Exclusion => b + s - (2f * b * s),
        _ => s
    };

    private static bool TryApplyLayerMaskToAlphaPlane(
        ReadOnlySpan<byte> psdBytes, PsdParsedContainer container, PsdParsedLayer layer,
        Span<byte> alphaPlane, int lw, int lh, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (container.BitsPerChannel == 1)
            return true;

        byte defVal = layer.MaskInverted ? (byte)(255 - layer.MaskDefaultColor) : layer.MaskDefaultColor;
        int bpp = Math.Max(1, container.BitsPerChannel >> 3);

        // Hide-All / uniform empty mask
        if (layer.MaskBounds.IsEmpty)
        {
            if (defVal == 0)
                alphaPlane.Clear();
            else if (defVal < 255)
                ScaleAlphaPlaneByByte(alphaPlane, lw * lh, container.BitsPerChannel, defVal);
            return true;
        }

        PsdChannelRecord? maskRec = null;
        foreach (PsdChannelRecord rec in layer.Channels)
        {
            if (rec.ChannelId == -2) { maskRec = rec; break; }
        }
        if (maskRec is null) return true;

        int mw = layer.MaskBounds.Width, mh = layer.MaskBounds.Height;
        if ((long)mw * mh > RgbaImage.MaxPixelCount)
        {
            error = "PSD_MASK_DIMENSIONS_TOO_LARGE";
            return false;
        }
        int mRowBytes = PsdChannelCompression.GetScanlineByteLength(mw, container.BitsPerChannel);
        int mTotal = checked(mRowBytes * mh);
        byte[] mRent = ArrayPool<byte>.Shared.Rent(mTotal);
        try
        {
            Span<byte> maskPlane = mRent.AsSpan(0, mTotal);
            ReadOnlySpan<byte> payload = psdBytes.Slice((int)maskRec.Value.DataOffset, (int)maskRec.Value.DataLength);
            if (!PsdChannelCompression.TryDecodeSingleLayerChannel(payload, container.IsPsb, mw, mh, container.BitsPerChannel, maskPlane, out error))
                return false;

            int maskLeft = layer.MaskRelativeToLayer ? layer.Info.Bounds.Left + layer.MaskBounds.Left : layer.MaskBounds.Left;
            int maskTop = layer.MaskRelativeToLayer ? layer.Info.Bounds.Top + layer.MaskBounds.Top : layer.MaskBounds.Top;

            for (int ly = 0; ly < lh; ly++)
            {
                int docY = layer.Info.Bounds.Top + ly;
                int my = docY - maskTop;
                for (int lx = 0; lx < lw; lx++)
                {
                    int docX = layer.Info.Bounds.Left + lx;
                    int mx = docX - maskLeft;
                    int aOff = ((ly * lw) + lx) * bpp;

                    if ((uint)mx >= (uint)mw || (uint)my >= (uint)mh)
                    {
                        if (defVal == 0)
                            alphaPlane.Slice(aOff, bpp).Clear();
                        else if (defVal < 255)
                            ScaleAlphaSampleByByte(alphaPlane.Slice(aOff, bpp), container.BitsPerChannel, defVal);
                        continue;
                    }

                    int mOff = ((my * mw) + mx) * bpp;
                    if (container.BitsPerChannel == 8)
                    {
                        int m8 = layer.MaskInverted ? 255 - maskPlane[mOff] : maskPlane[mOff];
                        alphaPlane[aOff] = (byte)((alphaPlane[aOff] * m8 + 127) / 255);
                    }
                    else if (container.BitsPerChannel == 16)
                    {
                        ulong a16 = BinaryPrimitives.ReadUInt16BigEndian(alphaPlane.Slice(aOff, 2));
                        ulong m16 = BinaryPrimitives.ReadUInt16BigEndian(maskPlane.Slice(mOff, 2));
                        if (layer.MaskInverted) m16 = 65535UL - m16;
                        BinaryPrimitives.WriteUInt16BigEndian(alphaPlane.Slice(aOff, 2), (ushort)((a16 * m16 + 32767UL) / 65535UL));
                    }
                    else if (container.BitsPerChannel == 32)
                    {
                        float af = BinaryPrimitives.ReadSingleBigEndian(alphaPlane.Slice(aOff, 4));
                        float mf = Math.Clamp(BinaryPrimitives.ReadSingleBigEndian(maskPlane.Slice(mOff, 4)), 0f, 1f);
                        if (layer.MaskInverted) mf = 1f - mf;
                        BinaryPrimitives.WriteSingleBigEndian(alphaPlane.Slice(aOff, 4), af * mf);
                    }
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mRent);
        }
    }

    private static void ScaleAlphaPlaneByByte(Span<byte> alphaPlane, int pixelCount, int depth, byte factor)
    {
        int bpp = Math.Max(1, depth >> 3);
        for (int i = 0; i < pixelCount; i++)
            ScaleAlphaSampleByByte(alphaPlane.Slice(i * bpp, bpp), depth, factor);
    }

    private static void ScaleAlphaSampleByByte(Span<byte> sample, int depth, byte factor)
    {
        if (depth == 8)
        {
            sample[0] = (byte)((sample[0] * factor + 127) / 255);
        }
        else if (depth == 16)
        {
            ulong a16 = BinaryPrimitives.ReadUInt16BigEndian(sample);
            BinaryPrimitives.WriteUInt16BigEndian(sample, (ushort)((a16 * factor + 127UL) / 255UL));
        }
        else if (depth == 32)
        {
            float af = BinaryPrimitives.ReadSingleBigEndian(sample);
            BinaryPrimitives.WriteSingleBigEndian(sample, af * (factor / 255f));
        }
    }

    private static void FillOpaquePlane(Span<byte> plane, int depth)
    {
        if (depth <= 8)
        {
            plane.Fill(255);
        }
        else if (depth == 16)
        {
            plane.Fill(255);
        }
        else if (depth == 32)
        {
            for (int i = 0; i + 4 <= plane.Length; i += 4)
                BinaryPrimitives.WriteSingleBigEndian(plane.Slice(i, 4), 1.0f);
        }
    }
}
