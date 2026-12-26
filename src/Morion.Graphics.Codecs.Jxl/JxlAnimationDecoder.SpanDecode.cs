using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

public sealed partial class JxlAnimationDecoder
{
    /// <summary>
    /// Fast single-frame static JPEG XL decode writing directly into <paramref name="dstRgba"/> without allocating
    /// <see cref="JxlAnimationDecoder"/>, <see cref="RgbaImage"/>, or intermediate output pixel arrays.
    /// </summary>
    internal static bool TryDecodeSingleFrameSpanInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> dstRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        out bool fallbackRequired,
        out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        fallbackRequired = false;
        error = null;

        if (!JxlContainerHelper.TryExtractCodestream(encodedBytes, out ReadOnlySpan<byte> csSpan, out byte[]? joined))
        {
            error = "JXL_DECODE_FAILED: Invalid JPEG XL codestream or container signature.";
            return false;
        }
        if (joined is not null)
            csSpan = joined;

        var br = new JxlBitReader(csSpan[2..]);
        if (!JxlSizeHeader.TryRead(ref br, out JxlSizeHeader size))
        {
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL SizeHeader.";
            return false;
        }
        if (!JxlImageMetadata.TryRead(ref br, out JxlImageMetadata meta))
        {
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL ImageMetadata.";
            return false;
        }

        if (meta.HaveAnimation || meta.ColourEncoding.WantIcc || meta.HavePreview)
        {
            fallbackRequired = true;
            return false;
        }

        br.ZeroPadToByte();
        int frameOffset = 2 + br.BytePosition;
        if (frameOffset >= csSpan.Length)
        {
            error = "JXL_DECODE_FAILED: Truncated JPEG XL codestream before frame header.";
            return false;
        }

        var fbr = new JxlBitReader(csSpan[frameOffset..]);
        if (!JxlFrameHeader.TryRead(size, meta, ref fbr, out JxlFrameHeader fh))
        {
            fh.ReleasePooled();
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL FrameHeader.";
            return false;
        }
        JxlToc toc = default;
        try
        {

        if (!fh.IsLast ||
            fh.FrameType != JxlFrameType.RegularFrame ||
            fh.BlendingInfo.Mode != JxlBlendMode.Replace ||
            fh.HaveCrop ||
            fh.FrameWidth != size.Width ||
            fh.FrameHeight != size.Height ||
            fh.CropX0 != 0 ||
            fh.CropY0 != 0)
        {
            fallbackRequired = true;
            return false;
        }

        long needBytes = (long)size.Width * size.Height * 4L;
        if (needBytes <= 0 || needBytes > int.MaxValue || dstRgba.Length < needBytes)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needBytes} bytes, got {dstRgba.Length}.";
            return false;
        }

        if (!JxlToc.TryRead(fh.TotalSectionCount, ref fbr, out toc, pooled: true))
        {
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL TOC.";
            return false;
        }

        int dataStart = frameOffset + toc.DataStartOffset;
        if (dataStart + toc.TotalSize > csSpan.Length)
        {
            error = "JXL_DECODE_FAILED: Truncated JPEG XL frame section payload.";
            return false;
        }

        ReadOnlySpan<byte> sectionSpan = csSpan.Slice(dataStart, toc.TotalSize);
        if (!TryDecodeFramePixelsInto(fh, meta, sectionSpan, toc, dstRgba, out bool nonOpaque, out error))
            return false;

        width = size.Width;
        height = size.Height;
        hasNonOpaqueAlpha = meta.AlphaChannelIndex >= 0 && nonOpaque;
        return true;
        }
        finally
        {
            toc.ReleasePooled();
            fh.ReleasePooled();
        }
    }

    private static bool TryDecodeFramePixelsInto(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        ReadOnlySpan<byte> sectionSpan,
        JxlToc toc,
        Span<byte> dstRgba,
        out bool hasNonOpaqueAlpha,
        out string? error)
    {
        hasNonOpaqueAlpha = false;
        error = null;

        if (fh.Encoding == JxlFrameEncoding.Modular)
            return TryDecodeModularFrameInto(fh, meta, sectionSpan, toc, dstRgba, out hasNonOpaqueAlpha, out error);

        byte[] rentedSec = ArrayPool<byte>.Shared.Rent(Math.Max(1, sectionSpan.Length));
        float[][] xyb;
        float[]? alpha;
        float[] sigmaMap;
        try
        {
            sectionSpan.CopyTo(rentedSec);
            if (!JxlVarDctFrameDecoder.TryDecodeVarDctFrame(
                fh, meta, rentedSec.AsMemory(0, sectionSpan.Length), toc, out xyb, out alpha, out sigmaMap, out error))
                return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedSec);
        }

        float[] r0 = xyb[0], r1 = xyb[1], r2 = xyb[2], rSigma = sigmaMap;
        float[]? rAlpha = alpha;
        try
        {
            int ew = fh.EncodedWidth;
            int eh = fh.EncodedHeight;
            int xBlocks = JxlMath.DivCeil(ew, 8);
            JxlRestorationAndColor.ApplyGaborish(xyb, ew, eh, fh.RestorationFilter);
            JxlRestorationAndColor.ApplyEpf(xyb, ew, eh, fh.RestorationFilter, sigmaMap, xBlocks);

            int fw = fh.FrameWidth;
            int fhH = fh.FrameHeight;
            if (fh.Upsampling > 1)
            {
                for (int c = 0; c < 3; c++)
                    xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
                if (alpha is not null)
                    alpha = CropPlane(JxlRestorationAndColor.Upsample(alpha, ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
            }

            int alphaIdx = meta.AlphaChannelIndex;
            bool assoc = alphaIdx >= 0 && meta.ExtraChannels[alphaIdx].AlphaAssociated;
            if (meta.XybEncoded)
                JxlRestorationAndColor.OpsinToRgba8Into(xyb, alpha, fw, fhH, meta.OpsinInverseMatrix, meta.ColourEncoding, assoc, dstRgba, out hasNonOpaqueAlpha);
            else
                JxlRestorationAndColor.LinearToRgba8Into(xyb, alpha, fw, fhH, meta.ColourEncoding, assoc, dstRgba, out hasNonOpaqueAlpha);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(r0);
            ArrayPool<float>.Shared.Return(r1);
            ArrayPool<float>.Shared.Return(r2);
            ArrayPool<float>.Shared.Return(rSigma);
            if (rAlpha is not null)
                ArrayPool<float>.Shared.Return(rAlpha);
        }
    }

    private static bool TryDecodeModularFrameInto(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        ReadOnlySpan<byte> sectionData,
        JxlToc toc,
        Span<byte> rgba,
        out bool hasNonOpaqueAlpha,
        out string? error)
    {
        hasNonOpaqueAlpha = false;
        error = null;

        int w = fh.EncodedWidth;
        int h = fh.EncodedHeight;
        int colorCh = meta.ColorChannelCount;
        int totalCh = colorCh + meta.ExtraChannels.Count;
        var img = JxlModularImage.Create(w, h, meta.BitsPerSample, totalCh, pooled: true);
        JxlMaTree? globalTree = null;
        try
        {
            var lfGlobalBr = new JxlBitReader(sectionData.Slice(toc.Offsets[0], toc.Sizes[0]));
            if (!JxlRestorationAndColor.SkipOptionalLfGlobal(ref lfGlobalBr, fh))
            {
                error = "JXL_MODULAR_LFGLOBAL_FAILED: Unsupported optional LfGlobal feature.";
                return false;
            }
            if (!JxlLfChannelDequant.TryRead(ref lfGlobalBr, out JxlLfChannelDequant lfDequant))
            {
                error = "JXL_MODULAR_LFGLOBAL_FAILED: Invalid LfChannelDequant.";
                return false;
            }

            if (lfGlobalBr.ReadBool() && !JxlMaTree.TryDecode(ref lfGlobalBr, out globalTree))
            {
                error = "JXL_MODULAR_TREE_FAILED: Failed to decode GlobalModular MA tree.";
                return false;
            }

            if (!JxlModularDecoder.TryDecodeStream(
                ref lfGlobalBr, img, 0, globalTree,
                decodeGroupHeader: true, decodeGlobalOnly: true, maxPixelsPerGroup: fh.GroupDim))
            {
                error = "JXL_MODULAR_STREAM_FAILED: Failed to decode GlobalModular stream.";
                return false;
            }

            bool singleSection = fh.NumPasses == 1 && fh.NumGroups == 1;
            if (!singleSection)
            {
                for (int gIdx = 0; gIdx < fh.NumGroups; gIdx++)
                {
                    int gx = gIdx % fh.NumGroupsX, gy = gIdx / fh.NumGroupsX;
                    int x0 = gx * fh.GroupDim, y0 = gy * fh.GroupDim;
                    var (gw, gh) = fh.GroupDimensions(gx, gy);
                    if (gw <= 0 || gh <= 0) continue;
                    int secIdx = fh.PassGroupSection(0, gIdx);
                    if (secIdx >= toc.Sizes.Length || toc.Sizes[secIdx] == 0) continue;

                    var subImg = JxlModularImage.Create(gw, gh, meta.BitsPerSample, totalCh, pooled: true);
                    try
                    {
                        subImg.WpParams = img.WpParams;
                        var gBr = new JxlBitReader(sectionData.Slice(toc.Offsets[secIdx], toc.Sizes[secIdx]));
                        if (!JxlModularDecoder.TryDecodeStream(ref gBr, subImg, 1 + fh.NumLfGroups + gIdx, globalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
                        {
                            error = $"JXL_MODULAR_GROUP_FAILED: Failed to decode Modular group {gIdx}.";
                            return false;
                        }
                        JxlModularDecoder.ApplyInverseTransforms(subImg);
                        for (int c = 0; c < totalCh && c < subImg.Channels.Count; c++)
                            for (int y = 0; y < gh; y++)
                                for (int x = 0; x < gw; x++)
                                    img.Channels[c].Set(x0 + x, y0 + y, subImg.Channels[c].Get(x, y));
                    }
                    finally { subImg.ReleasePooledBuffers(); }
                }
            }

            JxlModularDecoder.ApplyInverseTransforms(img);

            int alphaIdx = meta.AlphaChannelIndex;
            int alphaChIdx = alphaIdx >= 0 ? colorCh + alphaIdx : -1;
            bool hasAlphaCh = alphaChIdx >= 0 && alphaChIdx < img.Channels.Count;

            if (meta.XybEncoded && colorCh >= 3)
            {
                int n = w * h;
                float[] p0 = ArrayPool<float>.Shared.Rent(n);
                float[] p1 = ArrayPool<float>.Shared.Rent(n);
                float[] p2 = ArrayPool<float>.Shared.Rent(n);
                float[]? aPlane = hasAlphaCh ? ArrayPool<float>.Shared.Rent(n) : null;
                try
                {
                    float sy = lfDequant.DcQuant[1], sx = lfDequant.DcQuant[0], sb = lfDequant.DcQuant[2];
                    int[] ch0 = img.Channels[0].Plane, ch1 = img.Channels[1].Plane, ch2 = img.Channels[2].Plane;
                    for (int i = 0; i < n; i++)
                    {
                        float yv = ch0[i] * sy;
                        p1[i] = yv;
                        p0[i] = ch1[i] * sx;
                        p2[i] = (ch2[i] * sb) + yv;
                    }
                    if (aPlane is not null)
                    {
                        float aMax = meta.ExtraChannels[alphaIdx].BitsPerSample >= 32 ? (float)uint.MaxValue : Math.Max(1u, (1u << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1u);
                        int[] cha = img.Channels[alphaChIdx].Plane;
                        for (int i = 0; i < n; i++) aPlane[i] = cha[i] / aMax;
                    }
                    float[][] xyb = [p0, p1, p2];
                    JxlRestorationAndColor.ApplyGaborish(xyb, w, h, fh.RestorationFilter);
                    float[]? rentedAlpha = aPlane;
                    if (fh.Upsampling > 1)
                    {
                        for (int c = 0; c < 3; c++)
                            xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], w, h, fh.Upsampling), w * fh.Upsampling, h * fh.Upsampling, fh.FrameWidth, fh.FrameHeight);
                        if (aPlane is not null)
                            aPlane = CropPlane(JxlRestorationAndColor.Upsample(aPlane, w, h, fh.Upsampling), w * fh.Upsampling, h * fh.Upsampling, fh.FrameWidth, fh.FrameHeight);
                    }
                    bool assoc = alphaIdx >= 0 && meta.ExtraChannels[alphaIdx].AlphaAssociated;
                    JxlRestorationAndColor.OpsinToRgba8Into(xyb, aPlane, fh.FrameWidth, fh.FrameHeight, meta.OpsinInverseMatrix, meta.ColourEncoding, assoc, rgba, out hasNonOpaqueAlpha);
                    aPlane = rentedAlpha;
                    return true;
                }
                finally
                {
                    if (aPlane is not null) ArrayPool<float>.Shared.Return(aPlane);
                    ArrayPool<float>.Shared.Return(p2);
                    ArrayPool<float>.Shared.Return(p1);
                    ArrayPool<float>.Shared.Return(p0);
                }
            }

            // Fast 8-bit 1:1 direct integer packing path (zero float multiply/MathF.Round per pixel!)
            if (meta.BitsPerSample == 8 && fh.Upsampling <= 1 && fh.FrameWidth == w && fh.FrameHeight == h &&
                (!hasAlphaCh || meta.ExtraChannels[alphaIdx].BitsPerSample == 8))
            {
                int n = w * h;
                bool nonOpaque = false;
                if (colorCh == 1)
                {
                    int[] c0 = img.Channels[0].Plane;
                    int[]? ca = hasAlphaCh ? img.Channels[alphaChIdx].Plane : null;
                    for (int i = 0; i < n; i++)
                    {
                        byte g = (byte)Math.Clamp(c0[i], 0, 255);
                        byte a = ca is not null ? (byte)Math.Clamp(ca[i], 0, 255) : (byte)255;
                        if (a != 255) nonOpaque = true;
                        int o = i * 4;
                        rgba[o] = g; rgba[o + 1] = g; rgba[o + 2] = g; rgba[o + 3] = a;
                    }
                }
                else
                {
                    int[] c0 = img.Channels[0].Plane, c1 = img.Channels[1].Plane, c2 = img.Channels[2].Plane;
                    int[]? ca = hasAlphaCh ? img.Channels[alphaChIdx].Plane : null;
                    for (int i = 0; i < n; i++)
                    {
                        byte a = ca is not null ? (byte)Math.Clamp(ca[i], 0, 255) : (byte)255;
                        if (a != 255) nonOpaque = true;
                        int o = i * 4;
                        rgba[o] = (byte)Math.Clamp(c0[i], 0, 255);
                        rgba[o + 1] = (byte)Math.Clamp(c1[i], 0, 255);
                        rgba[o + 2] = (byte)Math.Clamp(c2[i], 0, 255);
                        rgba[o + 3] = a;
                    }
                }
                hasNonOpaqueAlpha = nonOpaque;
                return true;
            }

            int maxSample = Math.Max(1, (1 << meta.BitsPerSample) - 1);
            float invMax = 255f / maxSample;
            float aScale = hasAlphaCh ? (255f / Math.Max(1, (1 << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1)) : 1f;
            bool nonOp = false;
            for (int y = 0; y < fh.FrameHeight; y++)
            {
                int sy = Math.Min(h - 1, y / Math.Max(1, fh.Upsampling));
                for (int x = 0; x < fh.FrameWidth; x++)
                {
                    int sx = Math.Min(w - 1, x / Math.Max(1, fh.Upsampling));
                    int o = ((y * fh.FrameWidth) + x) * 4;
                    if (colorCh == 1)
                    {
                        byte g = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[0].Get(sx, sy) * invMax), 0, 255);
                        rgba[o] = g; rgba[o + 1] = g; rgba[o + 2] = g;
                    }
                    else
                    {
                        rgba[o] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[0].Get(sx, sy) * invMax), 0, 255);
                        rgba[o + 1] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[1].Get(sx, sy) * invMax), 0, 255);
                        rgba[o + 2] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[2].Get(sx, sy) * invMax), 0, 255);
                    }
                    byte ab = hasAlphaCh ? (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[alphaChIdx].Get(sx, sy) * aScale), 0, 255) : (byte)255;
                    if (ab != 255) nonOp = true;
                    rgba[o + 3] = ab;
                }
            }
            hasNonOpaqueAlpha = nonOp;
            return true;
        }
        finally
        {
            globalTree?.ReleasePooled();
            img.ReleasePooledBuffers();
        }
    }
}
