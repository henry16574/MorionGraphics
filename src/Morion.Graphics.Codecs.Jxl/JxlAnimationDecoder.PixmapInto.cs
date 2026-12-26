using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

public sealed partial class JxlSoftwareImageCodec
{
    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
    {
        if (JxlAnimationDecoder.TryDecodeSingleFramePixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out bool fb, out error))
            return true;
        if (!fb) return false;
        if (!TryDecodePixmap(encodedBytes, targetFormat, out Pixmap? pm, out error) || pm is null) { error ??= "JXL_DECODE_FAILED"; return false; }
        info = pm.Info;
        if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, true, out int dStr, out error)) return false;
        PixelConverter.Convert(pm.Span, pm.Info, destination, pm.Info, pm.RowBytes, dStr);
        return true;
    }
    public bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes,
        in Hardware.CodecOptions options, Span<byte> destination, out int bytesWritten, [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, false, out int sStr, out error)) return false;
        if (sourceInfo.Format == PixelFormat.Rgba8888 &&
            sourceInfo.AlphaType == AlphaType.Unpremultiplied &&
            ReferenceEquals(sourceInfo.EffectiveColorSpace, ColorSpace.Srgb) &&
            sStr == sourceInfo.Width * 4)
        { bool ok0 = TryEncodeRgbaInto(sourcePixels[..(sStr * sourceInfo.Height)], sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error); if (!ok0) error ??= "JXL_ENCODE_FAILED"; return ok0; }
        int len = checked(sourceInfo.Width * sourceInfo.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var rInfo = new PixmapInfo(sourceInfo.Width, sourceInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(sourcePixels, in sourceInfo, buf.AsSpan(0, len), in rInfo, sStr, sourceInfo.Width * 4);
            bool ok = TryEncodeRgbaInto(buf.AsSpan(0, len), sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error);
            if (!ok) error ??= "JXL_ENCODE_FAILED";
            return ok;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

public sealed partial class JxlAnimationDecoder
{
    internal static bool TryDecodeSingleFramePixmapInto(
        ReadOnlySpan<byte> enc, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes,
        out PixmapInfo info, out bool fbReq, [NotNullWhen(false)] out string? err)
    {
        info = default; fbReq = false;
        if (!JxlContainerHelper.TryExtractCodestream(enc, out ReadOnlySpan<byte> cs, out byte[]? joined))
        { err = "JXL_DECODE_FAILED: Invalid signature."; return false; }
        if (joined is not null) cs = joined;
        var br = new JxlBitReader(cs[2..]);
        if (!JxlSizeHeader.TryRead(ref br, out JxlSizeHeader size) || !JxlImageMetadata.TryRead(ref br, out JxlImageMetadata meta))
        { err = "JXL_DECODE_FAILED: Header."; return false; }
        if (meta.HaveAnimation || meta.ColourEncoding.WantIcc || meta.HavePreview) { fbReq = true; err = "FALLBACK"; return false; }
        br.ZeroPadToByte();
        int fOff = 2 + br.BytePosition;
        if (fOff >= cs.Length) { err = "JXL_DECODE_FAILED: Truncated."; return false; }
        var fbr = new JxlBitReader(cs[fOff..]);
        if (!JxlFrameHeader.TryRead(size, meta, ref fbr, out JxlFrameHeader fh))
        { fh.ReleasePooled(); err = "JXL_DECODE_FAILED: FrameHeader."; return false; }
        JxlToc toc = default;
        try
        {
            if (!fh.IsLast || fh.FrameType != JxlFrameType.RegularFrame || fh.BlendingInfo.Mode != JxlBlendMode.Replace ||
                fh.HaveCrop || fh.FrameWidth != size.Width || fh.FrameHeight != size.Height || fh.CropX0 != 0 || fh.CropY0 != 0)
            { fbReq = true; err = "FALLBACK"; return false; }
            PixelFormat fmt = targetFmt ?? (fh.Encoding == JxlFrameEncoding.VarDct ? PixelFormat.RgbaF16 : meta.BitsPerSample > 8 ? (meta.ColorChannelCount == 1 && meta.AlphaChannelIndex < 0 ? PixelFormat.Gray16 : PixelFormat.Rgba16161616) : PixelFormat.Rgba8888);
            ColorSpace outCs = fh.Encoding == JxlFrameEncoding.VarDct && fmt is PixelFormat.RgbaF16 or PixelFormat.RgbaF32 ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
            info = new PixmapInfo(size.Width, size.Height, fmt, meta.AlphaChannelIndex >= 0 ? AlphaType.Unpremultiplied : AlphaType.Opaque, outCs);
            if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out err)) return false;
            if (!JxlToc.TryRead(fh.TotalSectionCount, ref fbr, out toc, pooled: true) || fOff + toc.DataStartOffset + toc.TotalSize > cs.Length)
            { err = "JXL_DECODE_FAILED: TOC."; return false; }
            ReadOnlySpan<byte> sec = cs.Slice(fOff + toc.DataStartOffset, toc.TotalSize);
            return WriteJxlFrameToSpan(fh, meta, sec, toc, dst, fmt, dStr, ref info, out fbReq, out err);
        }
        finally { toc.ReleasePooled(); fh.ReleasePooled(); }
    }
    private static bool WriteJxlFrameToSpan(
        JxlFrameHeader fh, JxlImageMetadata meta, ReadOnlySpan<byte> sec, JxlToc toc,
        Span<byte> dst, PixelFormat fmt, int dStr, ref PixmapInfo info, out bool fbReq, [NotNullWhen(false)] out string? err)
    {
        fbReq = false;
        int w = fh.FrameWidth, h = fh.FrameHeight;
        bool can8 = fh.Encoding == JxlFrameEncoding.VarDct || meta.BitsPerSample <= 8;
        if (can8 && fmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 && dStr == w * 4)
        {
            if (!TryDecodeFramePixelsInto(fh, meta, sec, toc, dst, out bool nonOp, out err)) { err ??= "JXL_DECODE_FAILED"; return false; }
            info = info with { AlphaType = fmt != PixelFormat.Rgb888x && meta.AlphaChannelIndex >= 0 && nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            if (fmt == PixelFormat.Bgra8888) PixelConverter.SwapRgbaBgraInPlace(dst, w, h, dStr);
            return true;
        }
        if (fh.Encoding == JxlFrameEncoding.VarDct)
            return DecodeVarDctFloatInto(fh, meta, sec, toc, dst, fmt, dStr, out err);
        if (meta.BitsPerSample > 8)
            return DecodeModularHbdInto(fh, meta, sec, toc, dst, fmt, dStr, out fbReq, out err);
        int len = checked(w * h * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (!TryDecodeModularFrameInto(fh, meta, sec, toc, buf.AsSpan(0, len), out bool nonOp, out err)) { err ??= "JXL_DECODE_FAILED"; return false; }
            AlphaType at = fmt != PixelFormat.Rgb888x && meta.AlphaChannelIndex >= 0 && nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque;
            info = info with { AlphaType = at };
            var sInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, meta.AlphaChannelIndex >= 0 && nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
            PixelConverter.Convert(buf.AsSpan(0, len), in sInfo, dst, in info, w * 4, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
    private static bool DecodeVarDctFloatInto(JxlFrameHeader fh, JxlImageMetadata meta, ReadOnlySpan<byte> sec, JxlToc toc, Span<byte> dst, PixelFormat fmt, int dStr, [NotNullWhen(false)] out string? err)
    {
        byte[] rSec = ArrayPool<byte>.Shared.Rent(Math.Max(1, sec.Length));
        float[][] xyb; float[]? alpha; float[] sigma;
        try { sec.CopyTo(rSec); if (!JxlVarDctFrameDecoder.TryDecodeVarDctFrame(fh, meta, rSec.AsMemory(0, sec.Length), toc, out xyb, out alpha, out sigma, out err)) { err ??= "JXL_DECODE_FAILED"; return false; } }
        finally { ArrayPool<byte>.Shared.Return(rSec); }
        float[] r0 = xyb[0], r1 = xyb[1], r2 = xyb[2], rs = sigma; float[]? ra = alpha;
        try
        {
            int ew = fh.EncodedWidth, eh = fh.EncodedHeight, fw = fh.FrameWidth, fhH = fh.FrameHeight;
            JxlRestorationAndColor.ApplyGaborish(xyb, ew, eh, fh.RestorationFilter);
            JxlRestorationAndColor.ApplyEpf(xyb, ew, eh, fh.RestorationFilter, sigma, JxlMath.DivCeil(ew, 8));
            if (fh.Upsampling > 1) { for (int c = 0; c < 3; c++) xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH); if (alpha is not null) alpha = CropPlane(JxlRestorationAndColor.Upsample(alpha, ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH); }
            if (meta.XybEncoded) JxlRestorationAndColor.OpsinToLinearRgb(xyb, fw, fhH, meta.OpsinInverseMatrix, meta.IntensityTarget);
            bool assoc = meta.AlphaChannelIndex >= 0 && meta.ExtraChannels[meta.AlphaChannelIndex].AlphaAssociated;
            JxlRestorationAndColor.LinearToSpanInto(xyb, alpha, fw, fhH, meta.ColourEncoding, assoc, fmt, dst, dStr);
            err = null; return true;
        }
        finally { ArrayPool<float>.Shared.Return(r0); ArrayPool<float>.Shared.Return(r1); ArrayPool<float>.Shared.Return(r2); ArrayPool<float>.Shared.Return(rs); if (ra is not null) ArrayPool<float>.Shared.Return(ra); }
    }
    private static bool DecodeModularHbdInto(JxlFrameHeader fh, JxlImageMetadata meta, ReadOnlySpan<byte> sec, JxlToc toc, Span<byte> dst, PixelFormat fmt, int dStr, out bool fbReq, [NotNullWhen(false)] out string? err)
    {
        fbReq = false; err = "JXL_MODULAR_FAILED";
        int w = fh.EncodedWidth, h = fh.EncodedHeight, cCh = meta.ColorChannelCount, tCh = cCh + meta.ExtraChannels.Count;
        var img = JxlModularImage.Create(w, h, meta.BitsPerSample, tCh, pooled: true);
        JxlMaTree? gt = null;
        try
        {
            if (!(fh.NumPasses == 1 && fh.NumGroups == 1) || meta.XybEncoded) { fbReq = true; return false; }
            var lbr = new JxlBitReader(sec.Slice(toc.Offsets[0], toc.Sizes[0]));
            if (!JxlRestorationAndColor.SkipOptionalLfGlobal(ref lbr, fh) || !JxlLfChannelDequant.TryRead(ref lbr, out _)) return false;
            if (lbr.ReadBool() && !JxlMaTree.TryDecode(ref lbr, out gt)) return false;
            if (!JxlModularDecoder.TryDecodeStream(ref lbr, img, 0, gt, true, true, fh.GroupDim)) return false;
            JxlModularDecoder.ApplyInverseTransforms(img);
            int aIdx = meta.AlphaChannelIndex, aCh = aIdx >= 0 ? cCh + aIdx : -1, bpp = new PixmapInfo(1, 1, fmt).BytesPerPixel;
            float invM = 1f / (meta.BitsPerSample >= 32 ? (float)uint.MaxValue : Math.Max(1u, (1u << meta.BitsPerSample) - 1u));
            float invA = aIdx >= 0 ? 1f / (meta.ExtraChannels[aIdx].BitsPerSample >= 32 ? (float)uint.MaxValue : Math.Max(1u, (1u << meta.ExtraChannels[aIdx].BitsPerSample) - 1u)) : 1f;
            int up = Math.Max(1, fh.Upsampling);
            for (int y = 0; y < fh.FrameHeight; y++)
            {
                int sy = Math.Min(h - 1, y / up), dRow = y * dStr;
                for (int x = 0; x < fh.FrameWidth; x++)
                {
                    int sx = Math.Min(w - 1, x / up);
                    float r = Math.Clamp(img.Channels[0].Get(sx, sy) * invM, 0f, 1f);
                    float g = cCh == 1 ? r : Math.Clamp(img.Channels[1].Get(sx, sy) * invM, 0f, 1f);
                    float b = cCh == 1 ? r : Math.Clamp(img.Channels[2].Get(sx, sy) * invM, 0f, 1f);
                    float a = (aCh >= 0 && aCh < img.Channels.Count) ? Math.Clamp(img.Channels[aCh].Get(sx, sy) * invA, 0f, 1f) : 1f;
                    PixelConverter.WritePixel(dst.Slice(dRow + (x * bpp), bpp), fmt, new ColorF(r, g, b, a));
                }
            }
            err = null; return true;
        }
        finally { gt?.ReleasePooled(); img.ReleasePooledBuffers(); }
    }
}
