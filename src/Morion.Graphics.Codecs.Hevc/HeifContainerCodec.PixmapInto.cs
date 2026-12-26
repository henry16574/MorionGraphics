using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Hevc;

public sealed partial class HevcSoftwareImageCodec
{
    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
    {
        if (HeifContainerCodec.TryDecodeHeifPixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error)) return true;
        if (error.StartsWith("DECODE_BUFFER_TOO_SMALL:", StringComparison.Ordinal) || error.StartsWith("INVALID_ROW_STRIDE:", StringComparison.Ordinal)) return false;
        if (!TryDecodePixmap(encodedBytes, targetFormat, out Pixmap? pm, out error) || pm is null) { error ??= "HEIF_DECODE_FAILED"; return false; }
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
        { bool ok0 = TryEncodeRgbaInto(sourcePixels[..(sStr * sourceInfo.Height)], sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error); if (!ok0) error ??= "HEIF_ENCODE_FAILED"; return ok0; }
        int len = checked(sourceInfo.Width * sourceInfo.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var rInfo = new PixmapInfo(sourceInfo.Width, sourceInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(sourcePixels, in sourceInfo, buf.AsSpan(0, len), in rInfo, sStr, sourceInfo.Width * 4);
            bool ok = TryEncodeRgbaInto(buf.AsSpan(0, len), sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error);
            if (!ok) error ??= "HEIF_ENCODE_FAILED";
            return ok;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

internal static partial class HeifContainerCodec
{
    public static bool TryDecodeHeifPixmapInto(
        ReadOnlySpan<byte> heifBytes, Span<byte> dst, PixelFormat? targetFmt,
        int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? err)
    {
        info = default;
        if (IsoBmffFastView.TryParsePrimary(heifBytes, out IsoBmffView fv) &&
            !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty && fv.RotationDegrees == 0 && !fv.HasMirror)
            return TryDecodeFastHeifInto(in fv, dst, targetFmt, dstRowBytes, out info, out err);
        if (!TryDecodeHeifPixmap(heifBytes, targetFmt, out Pixmap? pm) || pm is null)
        { err = "HEIF_DECODE_FAILED"; return false; }
        info = pm.Info;
        if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out err)) return false;
        PixelConverter.Convert(pm.Span, pm.Info, dst, pm.Info, pm.RowBytes, dStr);
        return true;
    }
    private static bool TryDecodeFastHeifInto(
        in IsoBmffView fv, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes,
        out PixmapInfo info, [NotNullWhen(false)] out string? err)
    {
        info = default;
        HevcDecoderSession s = t_pooledSession ?? new HevcDecoderSession();
        t_pooledSession = null;
        s.ResetForStillDecode(fv.CodecConfig);
        try
        {
            if (!s.TryDecodeAccessUnit(fv.PrimaryBitstream, out HevcFrameBuffer? fb, fv.CodecConfig, poolFrame: true) || fb is null)
            { err = "HEIF_DECODE_FAILED"; return false; }
            using (fb)
                return WriteFastHeifFrame(fb, in fv, dst, targetFmt, dstRowBytes, out info, out err);
        }
        finally { s.Reset(); t_pooledSession ??= s; }
    }
    private static bool WriteFastHeifFrame(
        HevcFrameBuffer fb, in IsoBmffView fv, Span<byte> dst, PixelFormat? targetFmt,
        int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? err)
    {
        ResolveFastClapCrop(fb, in fv, out int exX, out int exY, out int w, out int h);
        bool hbd = fb.BitDepthLuma > 8 || fb.BitDepthChroma > 8;
        PixelFormat fmt = targetFmt ?? (hbd ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
        ColorSpace cs = fb.Sps.ColourDescriptionPresent && fb.Sps.ColourPrimaries == 9 ? ColorSpace.Rec2020 : fb.Sps.ColourDescriptionPresent && fb.Sps.ColourPrimaries == 12 ? ColorSpace.DisplayP3 : ColorSpace.Srgb;
        info = new PixmapInfo(w, h, fmt, AlphaType.Opaque, cs);
        if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out err)) return false;
        int mc = fb.Sps.ColourDescriptionPresent ? fb.Sps.MatrixCoefficients : (fv.HasColr ? fv.MatrixCoefficients : 6);
        if (fv.AlphaBitstream.IsEmpty && mc != 0 && fmt is PixelFormat.Gray8 or PixelFormat.Gray16)
            return WriteHevcLuma(fb, in fv, exX, exY, w, h, dst, fmt, dStr);
        if (fmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dStr == w * 4)
        {
            if (!HevcColorConverter.TryWriteRgbaInto(fb, dst, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, out _, out _, exX, exY, w, h))
            { err = "HEIF_DECODE_FAILED"; return false; }
            bool nonOp = false;
            if (!fv.AlphaBitstream.IsEmpty) TryApplyAlphaIntoSpan(dst, w, h, fv.AlphaBitstream, fv.AlphaCodecConfig, out nonOp);
            bool forceOp = fmt == PixelFormat.Rgb888x;
            if (forceOp && nonOp)
            {
                PixelConverter.ForceOpaquePixels32(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(dst), ref System.Runtime.InteropServices.MemoryMarshal.GetReference(dst), w * h);
                nonOp = false;
            }
            info = info with { AlphaType = nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            if (fmt == PixelFormat.Bgra8888) PixelConverter.SwapRgbaBgraInPlace(dst, w, h, dStr);
            return true;
        }
        return WriteHevcRgba16OrConvert(fb, in fv, exX, exY, w, h, dst, fmt, dStr, ref info);
    }
    private static bool WriteHevcLuma(HevcFrameBuffer fb, in IsoBmffView fv, int exX, int exY, int w, int h, Span<byte> dst, PixelFormat fmt, int dStr)
    {
        HevcSps sps = fb.Sps;
        int cx = Math.Clamp(sps.CropOffsetX + exX, 0, Math.Max(0, fb.Width - 1)), cy = Math.Clamp(sps.CropOffsetY + exY, 0, Math.Max(0, fb.Height - 1));
        bool fr = sps.VideoSignalTypePresent ? sps.VideoFullRangeFlag : fv.FullRange;
        int bd = fb.BitDepthLuma, sh = Math.Max(0, bd - 8), yOff = fr ? 0 : (16 << sh);
        double outMax = fmt == PixelFormat.Gray16 ? 65535.0 : 255.0, scale = fr ? (outMax / ((1 << bd) - 1)) : (outMax / (219 << sh));
        for (int y = 0; y < h; y++)
        {
            int yRow = (cy + y) * fb.Width, dRow = y * dStr;
            for (int x = 0; x < w; x++)
            {
                int v = Math.Clamp((int)Math.Round((fb.PlaneY[yRow + cx + x] - yOff) * scale), 0, (int)outMax);
                if (fmt == PixelFormat.Gray16) BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(dRow + (x * 2), 2), (ushort)v);
                else dst[dRow + x] = (byte)v;
            }
        }
        return true;
    }
    private static bool WriteHevcRgba16OrConvert(HevcFrameBuffer fb, in IsoBmffView fv, int exX, int exY, int w, int h, Span<byte> dst, PixelFormat fmt, int dStr, ref PixmapInfo info)
    {
        if (fmt == PixelFormat.Rgba16161616)
        {
            HevcColorConverter.WriteRgba16Into(fb, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, dst, dStr, exX, exY, w, h, out _);
            bool nonOp = false;
            if (!fv.AlphaBitstream.IsEmpty) TryApplyAlpha16IntoSpan(dst, w, h, dStr, fv.AlphaBitstream, fv.AlphaCodecConfig, out nonOp);
            info = info with { AlphaType = nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            return true;
        }
        int len = checked(w * h * 8);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Span<byte> tmp = buf.AsSpan(0, len);
            HevcColorConverter.WriteRgba16Into(fb, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, tmp, w * 8, exX, exY, w, h, out _);
            bool nonOp = false;
            if (!fv.AlphaBitstream.IsEmpty) TryApplyAlpha16IntoSpan(tmp, w, h, w * 8, fv.AlphaBitstream, fv.AlphaCodecConfig, out nonOp);
            AlphaType at = (fmt != PixelFormat.Rgb888x && nonOp) ? AlphaType.Unpremultiplied : AlphaType.Opaque;
            info = info with { AlphaType = at };
            var sInfo = new PixmapInfo(w, h, PixelFormat.Rgba16161616, nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque, info.ColorSpace);
            PixelConverter.Convert(tmp, in sInfo, dst, in info, w * 8, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
    private static void TryApplyAlpha16IntoSpan(Span<byte> dst, int w, int h, int dStr, ReadOnlySpan<byte> alphaBs, ReadOnlySpan<byte> alphaCfg, out bool nonOp)
    {
        nonOp = false;
        using var aSession = new HevcDecoderSession();
        if (aSession.TryDecodeAccessUnit(alphaBs, out HevcFrameBuffer? af, alphaCfg, poolFrame: true) && af is not null)
        {
            using (af) HevcColorConverter.ApplyAlphaToRgba16Span(af, dst, w, h, dStr, true, out nonOp);
        }
    }
}
