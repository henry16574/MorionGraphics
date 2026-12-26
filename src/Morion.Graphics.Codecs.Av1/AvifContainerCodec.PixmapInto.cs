using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

public sealed partial class Av1SoftwareImageCodec
{
    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
    {
        if (AvifContainerCodec.TryDecodeAvifPixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error))
            return true;
        if (error is not null && (error.StartsWith("DECODE_BUFFER_TOO_SMALL:", StringComparison.Ordinal) || error.StartsWith("INVALID_ROW_STRIDE:", StringComparison.Ordinal)))
            return false;
        if (!TryDecodePixmap(encodedBytes, targetFormat, out Pixmap? pm, out error) || pm is null)
        { error ??= "AVIF_DECODE_FAILED"; return false; }
        info = pm.Info;
        if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, isDecode: true, out int dStride, out error)) return false;
        PixelConverter.Convert(pm.Span, pm.Info, destination, pm.Info, pm.RowBytes, dStride);
        return true;
    }
    public bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes,
        in Hardware.CodecOptions options, Span<byte> destination, out int bytesWritten, [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, isDecode: false, out int sStride, out error))
            return false;
        if (sourceInfo.Format == PixelFormat.Rgba8888 &&
            sourceInfo.AlphaType == AlphaType.Unpremultiplied &&
            ReferenceEquals(sourceInfo.EffectiveColorSpace, ColorSpace.Srgb) &&
            sStride == sourceInfo.Width * 4)
        { bool ok0 = TryEncodeRgbaInto(sourcePixels[..(sStride * sourceInfo.Height)], sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error); if (!ok0) error ??= "AVIF_ENCODE_FAILED"; return ok0; }
        int len = checked(sourceInfo.Width * sourceInfo.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var rgbaInfo = new PixmapInfo(sourceInfo.Width, sourceInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(sourcePixels, in sourceInfo, buf.AsSpan(0, len), in rgbaInfo, sStride, sourceInfo.Width * 4);
            bool ok = TryEncodeRgbaInto(buf.AsSpan(0, len), sourceInfo.Width, sourceInfo.Height, in options, destination, out bytesWritten, out error);
            if (!ok) error ??= "AVIF_ENCODE_FAILED";
            return ok;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

internal static partial class AvifContainerCodec
{
    public static bool TryDecodeAvifPixmapInto(
        ReadOnlySpan<byte> avifBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error, bool allowParallel = true)
    {
        info = default;
        if (IsoBmffFastView.TryParsePrimary(avifBytes, out IsoBmffView fv) &&
            !fv.IsGrid && !fv.NeedsFullFallback && !fv.PrimaryBitstream.IsEmpty &&
            !fv.HasClap && fv.RotationDegrees == 0 && !fv.HasMirror)
        {
            return TryDecodeFastViewPixmapInto(in fv, destination, targetFormat, destinationRowBytes, out info, out error, allowParallel);
        }
        if (!TryDecodeAvifPixmap(avifBytes, targetFormat, out Pixmap? pm, allowParallel) || pm is null)
        { error = "AVIF_DECODE_FAILED: Invalid or unsupported AVIF bitstream."; return false; }
        info = pm.Info;
        if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, isDecode: true, out int dStride, out error)) return false;
        PixelConverter.Convert(pm.Span, pm.Info, destination, pm.Info, pm.RowBytes, dStride);
        return true;
    }
    private static bool TryDecodeFastViewPixmapInto(
        in IsoBmffView fv, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes,
        out PixmapInfo info, [NotNullWhen(false)] out string? error, bool allowParallel)
    {
        info = default;
        ReadOnlySpan<byte> cs = fv.CodecConfig.Length > 4 ? fv.CodecConfig[4..] : default;
        Av1DecoderSession s = t_pooledSession ?? new();
        t_pooledSession = null;
        s.Reset();
        s.AllowParallelTiles = allowParallel;
        s.SingleFrameMode = true;
        try
        {
            if (!s.TryDecodeObuStream(fv.PrimaryBitstream, out Av1DecodedFrame? mf, cs) || mf is null)
            { error = "AVIF_DECODE_FAILED: Invalid AV1 primary stream."; return false; }
            using (mf)
                return WriteFrameWithOptionalAlpha(mf, in fv, dst, targetFmt, dstRowBytes, out info, out error, allowParallel);
        }
        finally { s.Reset(); t_pooledSession ??= s; }
    }
    private static bool WriteFrameWithOptionalAlpha(
        Av1DecodedFrame mf, in IsoBmffView fv, Span<byte> dst, PixelFormat? targetFmt,
        int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error, bool allowParallel)
    {
        Av1DecodedFrame? af = null;
        Av1DecoderSession? aSession = null;
        if (!fv.AlphaBitstream.IsEmpty)
        {
            ReadOnlySpan<byte> acs = fv.AlphaCodecConfig.Length > 4 ? fv.AlphaCodecConfig[4..] : default;
            aSession = t_pooledAlphaSession ?? new();
            t_pooledAlphaSession = null;
            aSession.Reset(); aSession.AllowParallelTiles = allowParallel; aSession.SingleFrameMode = true;
            if (!aSession.TryDecodeObuStream(fv.AlphaBitstream, out af, acs) || af is null)
            { aSession.Reset(); t_pooledAlphaSession ??= aSession; info = default; error = "AVIF_DECODE_FAILED: Alpha."; return false; }
        }
        try { return Av1ColorConverter.TryWriteDecodedFrameInto(mf, af, fv.MatrixCoefficients, fv.FullRange, fv.HasColr, dst, targetFmt, dstRowBytes, out info, out error); }
        finally { af?.Dispose(); if (aSession is not null) { aSession.Reset(); t_pooledAlphaSession ??= aSession; } }
    }
}

internal static partial class Av1ColorConverter
{
    public static bool TryWriteDecodedFrameInto(
        Av1DecodedFrame mf, Av1DecodedFrame? af, int fbMc, bool fbFr, bool hasColr,
        Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? err)
    {
        Av1SequenceHeader seq = mf.SequenceHeader;
        int w = mf.Width, h = mf.Height, bd = seq.BitDepth;
        PixelFormat fmt = targetFmt ?? (bd > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
        ColorSpace cs = ResolveColorSpace(seq.ColorPrimaries);
        info = new PixmapInfo(w, h, fmt, (af is null || fmt == PixelFormat.Rgb888x) ? AlphaType.Opaque : AlphaType.Unpremultiplied, cs);
        if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out err)) return false;
        int mc = seq.ColorDescriptionPresent || !hasColr ? seq.MatrixCoefficients : fbMc;
        bool fr = seq.MatrixCoefficients == 0 || (seq.ColorDescriptionPresent || !hasColr ? seq.FullRange : fbFr);
        bool ok = (af is null && mc != 0 && fmt is PixelFormat.Gray8 or PixelFormat.Gray16)
            ? WriteLumaDirect(mf, fr, dst, fmt, dStr)
            : bd <= 8
                ? Write8BitFrameInto(mf, af, fbMc, fbFr, hasColr, dst, fmt, dStr, ref info)
                : WriteHbdFrameInto(mf, af, mc, fr, dst, fmt, dStr, ref info);
        if (!ok) err = "AVIF_DECODE_FAILED";
        return ok;
    }
    private static bool WriteLumaDirect(Av1DecodedFrame mf, bool fr, Span<byte> dst, PixelFormat fmt, int dStr) =>
        mf.DisplayBuffer switch
        {
            Av1FrameBuffer<byte> b8 => WriteLumaPlane(b8, mf.Width, mf.Height, fr, dst, fmt, dStr),
            Av1FrameBuffer<ushort> b16 => WriteLumaPlane(b16, mf.Width, mf.Height, fr, dst, fmt, dStr),
            _ => false
        };
    private static bool WriteLumaPlane<T>(Av1FrameBuffer<T> fb, int w, int h, bool fr, Span<byte> dst, PixelFormat fmt, int dStr) where T : unmanaged
    {
        Span<T> ys = fb.PlaneY.Span;
        int yStr = fb.PlaneY.Stride, yOrg = fb.PlaneY.OriginOffset, bd = fb.BitDepth;
        if (typeof(T) == typeof(byte) && bd == 8 && fr && fmt == PixelFormat.Gray8)
        {
            Span<byte> yb = MemoryMarshal.AsBytes(ys);
            for (int y = 0; y < h; y++) yb.Slice(yOrg + (y * yStr), w).CopyTo(dst.Slice(y * dStr, w));
            return true;
        }
        int maxV = (1 << bd) - 1, sh = Math.Max(0, bd - 8);
        double bias = fr ? 0.0 : (16 << sh), outMax = fmt == PixelFormat.Gray16 ? 65535.0 : 255.0;
        double scale = fr ? (outMax / maxV) : (outMax / (219 << sh));
        for (int y = 0; y < h; y++)
        {
            int yRow = yOrg + (y * yStr), dRow = y * dStr;
            for (int x = 0; x < w; x++)
            {
                int v = Math.Clamp((int)Math.Round((ReadPx(ys, yRow + x) - bias) * scale), 0, (int)outMax);
                if (fmt == PixelFormat.Gray16) BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(dRow + (x * 2), 2), (ushort)v);
                else dst[dRow + x] = (byte)v;
            }
        }
        return true;
    }
    private static bool Write8BitFrameInto(
        Av1DecodedFrame mf, Av1DecodedFrame? af, int fbMc, bool fbFr, bool hasColr,
        Span<byte> dst, PixelFormat fmt, int dStr, ref PixmapInfo info)
    {
        int w = mf.Width, h = mf.Height, len = checked(w * h * 4);
        if (fmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 && dStr == w * 4)
        {
            if (!mf.TryWriteRgbaInto(dst, fbMc, fbFr, hasColr)) return false;
            bool nonOp = false;
            if (af is not null) af.ApplyAsAlphaToSpan(dst, w, h, out nonOp, true);
            info = info with { AlphaType = nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            if (fmt == PixelFormat.Bgra8888) PixelConverter.SwapRgbaBgraInPlace(dst, w, h, dStr);
            return true;
        }
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Span<byte> tmp = buf.AsSpan(0, len);
            if (!mf.TryWriteRgbaInto(tmp, fbMc, fbFr, hasColr)) return false;
            bool nonOp = false;
            if (af is not null) af.ApplyAsAlphaToSpan(tmp, w, h, out nonOp, true);
            AlphaType at = (fmt != PixelFormat.Rgb888x && nonOp) ? AlphaType.Unpremultiplied : AlphaType.Opaque;
            info = info with { AlphaType = at };
            var srcInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque, info.ColorSpace);
            PixelConverter.Convert(tmp, in srcInfo, dst, in info, w * 4, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
    private static bool WriteHbdFrameInto(
        Av1DecodedFrame mf, Av1DecodedFrame? af, int mc, bool fr,
        Span<byte> dst, PixelFormat fmt, int dStr, ref PixmapInfo info)
    {
        int w = mf.Width, h = mf.Height;
        if (fmt == PixelFormat.Rgba16161616)
        {
            if (!DispatchRgba16(mf, af, mc, fr, dst, dStr, out bool nonOp)) return false;
            info = info with { AlphaType = nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            return true;
        }
        int len = checked(w * h * 8);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Span<byte> tmp = buf.AsSpan(0, len);
            if (!DispatchRgba16(mf, af, mc, fr, tmp, w * 8, out bool nonOp)) return false;
            AlphaType at = (fmt != PixelFormat.Rgb888x && nonOp) ? AlphaType.Unpremultiplied : AlphaType.Opaque;
            info = info with { AlphaType = at };
            var srcInfo = new PixmapInfo(w, h, PixelFormat.Rgba16161616, nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque, info.ColorSpace);
            PixelConverter.Convert(tmp, in srcInfo, dst, in info, w * 8, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
    private static bool DispatchRgba16(Av1DecodedFrame mf, Av1DecodedFrame? af, int mc, bool fr, Span<byte> dst, int dStr, out bool nonOp)
    {
        nonOp = false;
        Av1SequenceHeader s = mf.SequenceHeader;
        if (mf.DisplayBuffer is Av1FrameBuffer<ushort> b16)
            WriteRgba16Into(b16, 0, 0, mf.Width, mf.Height, s.ColorPrimaries, s.TransferCharacteristics, mc, fr, s.ChromaSamplePosition, dst, dStr);
        else if (mf.DisplayBuffer is Av1FrameBuffer<byte> b8)
            WriteRgba16Into(b8, 0, 0, mf.Width, mf.Height, s.ColorPrimaries, s.TransferCharacteristics, mc, fr, s.ChromaSamplePosition, dst, dStr);
        else return false;
        if (af?.DisplayBuffer is Av1FrameBuffer<ushort> a16) ApplyAlphaPlaneToRgba16Span(dst, mf.Width, mf.Height, dStr, a16, 0, 0, true, out nonOp);
        else if (af?.DisplayBuffer is Av1FrameBuffer<byte> a8) ApplyAlphaPlaneToRgba16Span(dst, mf.Width, mf.Height, dStr, a8, 0, 0, true, out nonOp);
        return true;
    }
}
