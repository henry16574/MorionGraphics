using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Dng
{
    public sealed partial class DngSoftwareImageCodec
    {
        public bool TryDecodePixmapInto(
            ReadOnlySpan<byte> encodedBytes, Span<byte> destination, PixelFormat? targetFormat,
            int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error) =>
            DngPixelDecoder.TryDecodeDngPixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error);
        public bool TryEncodePixmapInto(
            ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes,
            in Hardware.CodecOptions options, Span<byte> destination, out int bytesWritten, [NotNullWhen(false)] out string? error)
        {
            _ = options;
            if (!PixelConverter.TryValidateSpan(in sourceInfo, sourceRowBytes, sourcePixels.Length, false, out _, out error)) { bytesWritten = 0; return false; }
            if (TryEncodeDngPixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, destination, out bytesWritten)) { error = null; return true; }
            error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for Adobe DNG output."; return false;
        }
        public bool TryEncodeDngPixmapInto(
            ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes, Span<byte> destination, out int bytesWritten,
            bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1) =>
            DngSpecEncoder.TryEncodePixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, destination, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
    }
}

namespace Morion.Graphics.Codecs.Dng.Core
{
    internal static partial class DngPixelDecoder
    {
        public static bool TryDecodeDngPixmapInto(
            ReadOnlySpan<byte> data, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes,
            out PixmapInfo info, [NotNullWhen(false)] out string? err)
        {
            info = default;
            if (!DngContainerParser.TrySelectPrimaryIfd(data, out bool be, out DngIfdMetadata? meta) || !IsSupportedSampleLayout(meta) || meta.Width <= 0 || meta.Height <= 0 || (long)meta.Width * meta.Height > RgbaImage.MaxPixelCount)
            { err = "DNG_DECODE_FAILED: Invalid DNG IFD."; return false; }
            DngContainerParser.ResolveCropRect(meta.Width, meta.Height, meta, out _, out _, out int cw, out int ch);
            bool swap = meta.Orientation is >= 5 and <= 8;
            PixelFormat fmt = targetFmt ?? (meta.BitsPerSample > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
            info = new PixmapInfo(swap ? ch : cw, swap ? cw : ch, fmt, AlphaType.Opaque, fmt is PixelFormat.RgbaF16 or PixelFormat.RgbaF32 ? ColorSpace.LinearSrgb : ColorSpace.Srgb);
            if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out err)) return false;
            int spp = meta.SamplesPerPixel == 0 ? 1 : meta.SamplesPerPixel;
            if (spp is < 1 or > 4 || (long)meta.Width * meta.Height * spp > int.MaxValue / 4) { err = "DNG_DECODE_FAILED: Invalid spp."; return false; }
            float[] samples = ArrayPool<float>.Shared.Rent(checked(meta.Width * meta.Height * spp));
            try
            {
                bool ok = meta.TileOffsets.Length > 0 && meta.TileWidth > 0 && meta.TileLength > 0 ? DecodeTiled(data, be, meta, samples) : DecodeStriped(data, be, meta, samples);
                if (!ok) { err = "DNG_DECODE_FAILED: Block."; return false; }
                DngDemosaicAndColor.ConvertRawToPixmapSpan(samples, meta, fmt, dst, dStr);
                return true;
            }
            finally { ArrayPool<float>.Shared.Return(samples); }
        }
    }
    internal static partial class DngDemosaicAndColor
    {
        public static void ConvertRawToPixmapSpan(float[] samples, DngIfdMetadata meta, PixelFormat outFmt, Span<byte> dst, int dstRowBytes)
        {
            int rawW = meta.Width, rawH = meta.Height, spp = Math.Max(1, meta.SamplesPerPixel), rgbLen = rawW * rawH * 3;
            NormalizeSamplesInPlace(samples, meta, spp);
            float[]? rentedRgb = null; float[] rgbLin;
            if (meta.PhotometricInterpretation == 32803) { rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen); rgbLin = rentedRgb; DemosaicMalvar5x5Fast(samples, rawW, rawH, meta.CfaPattern, rgbLin); }
            else if (spp == 3) rgbLin = samples;
            else if (spp >= 3) { rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen); rgbLin = rentedRgb; for (int i = 0; i < rawW * rawH; i++) { int si = i * spp; int di = i * 3; rgbLin[di] = samples[si]; rgbLin[di + 1] = samples[si + 1]; rgbLin[di + 2] = samples[si + 2]; } }
            else { rentedRgb = ArrayPool<float>.Shared.Rent(rgbLen); rgbLin = rentedRgb; bool wz = meta.PhotometricInterpretation == 0; for (int i = 0; i < rawW * rawH; i++) { float g = wz ? (1f - samples[Math.Min(samples.Length - 1, i * spp)]) : samples[Math.Min(samples.Length - 1, i * spp)]; rgbLin[i * 3] = g; rgbLin[(i * 3) + 1] = g; rgbLin[(i * 3) + 2] = g; } }
            try
            {
                ResolveColorParams(meta, out float wbR, out float wbG, out float wbB, out bool cam, out float m0, out float m1, out float m2, out float m3, out float m4, out float m5, out float m6, out float m7, out float m8, out float ev);
                DngContainerParser.ResolveCropRect(rawW, rawH, meta, out int cx, out int cy, out int cw, out int ch);
                bool lin = outFmt is PixelFormat.RgbaF16 or PixelFormat.RgbaF32; int bpp = new PixmapInfo(1, 1, outFmt).BytesPerPixel;
                if (meta.Orientation is < 2 or > 8) { WritePixmapRowsRange(rgbLin, dst, rawW, cx, cy, cw, dstRowBytes, 0, ch, outFmt, lin, bpp, wbR, wbG, wbB, cam, m0, m1, m2, m3, m4, m5, m6, m7, m8, ev); return; }
                byte[] tmp = new byte[checked(cw * ch * bpp)];
                WritePixmapRowsRange(rgbLin, tmp, rawW, cx, cy, cw, cw * bpp, 0, ch, outFmt, lin, bpp, wbR, wbG, wbB, cam, m0, m1, m2, m3, m4, m5, m6, m7, m8, ev);
                byte[] rot = ApplyExifOrientationBpp(tmp, ref cw, ref ch, bpp, meta.Orientation);
                for (int y = 0; y < ch; y++) rot.AsSpan(y * cw * bpp, cw * bpp).CopyTo(dst.Slice(y * dstRowBytes, cw * bpp));
            }
            finally { if (rentedRgb is not null) ArrayPool<float>.Shared.Return(rentedRgb); }
        }
    }
    public static partial class DngSpecEncoder
    {
        public static bool TryEncodePixmapInto(
            ReadOnlySpan<byte> src, in PixmapInfo info, int srcRowBytes, Span<byte> dst, out int written,
            bool bayer = true, bool deflate = false, bool be = false, int ori = 1)
        {
            written = 0;
            if (!PixelConverter.TryValidateSpan(in info, srcRowBytes, src.Length, false, out int sStr, out _)) return false;
            int w = info.Width, h = info.Height;
        if (info.Format == PixelFormat.Rgba8888 &&
            info.AlphaType == AlphaType.Unpremultiplied &&
            sStr == w * 4 &&
            ReferenceEquals(info.EffectiveColorSpace, ColorSpace.Srgb))
                return TryEncodeInto(src[..(sStr * h)], w, h, dst, out written, bayer, deflate, be, ori);
            int spp = bayer ? 1 : 3, rawLen = checked(w * h * spp * 2);
            byte[] raw = ArrayPool<byte>.Shared.Rent(rawLen);
            try
            {
                PackPixmapToRaw16(src, in info, sStr, raw, bayer, be);
                if (!deflate) return TryBuildTiffDngContainer(w, h, spp, 1, bayer, be, ori, raw.AsSpan(0, rawLen), dst, false, out _, out written);
                MemoryStream ms = t_deflateStream ?? new MemoryStream(Math.Max(1024, rawLen / 2));
                t_deflateStream = null;
                try
                {
                    ms.SetLength(0);
                    using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw, 0, rawLen);
                    ReadOnlySpan<byte> def = ms.TryGetBuffer(out ArraySegment<byte> seg) ? seg.AsSpan() : ms.ToArray();
                    return TryBuildTiffDngContainer(w, h, spp, 8, bayer, be, ori, def, dst, false, out _, out written);
                }
                finally
                {
                    if (ms.Capacity <= 1_048_576) { ms.SetLength(0); t_deflateStream ??= ms; }
                    else ms.Dispose();
                }
            }
            finally { ArrayPool<byte>.Shared.Return(raw); }
        }
        private static void PackPixmapToRaw16(ReadOnlySpan<byte> src, in PixmapInfo info, int sStr, byte[] raw, bool bayer, bool be)
        {
            int w = info.Width, h = info.Height, bpp = info.BytesPerPixel;
            bool isLin = ReferenceEquals(info.EffectiveColorSpace, ColorSpace.LinearSrgb);
            Span<byte> dst = raw;
            for (int y = 0; y < h; y++)
            {
                int sRow = y * sStr; bool ey = (y & 1) == 0;
                for (int x = 0; x < w; x++)
                {
                    ColorF c = PixelConverter.ReadPixel(src.Slice(sRow + (x * bpp), bpp), info.Format);
                    WriteDngSample16(dst, (y * w) + x, c, isLin, bayer, ey, (x & 1) == 0, be);
                }
            }
        }
        private static void WriteDngSample16(Span<byte> dst, int px, ColorF c, bool isLin, bool bayer, bool ey, bool ex, bool be)
        {
            if (bayer) { float v = ey ? (ex ? c.R : c.G) : (ex ? c.G : c.B); WriteU16(dst.Slice(px * 2, 2), ToLinU16(v, isLin), be); return; }
            int o = px * 6;
            WriteU16(dst.Slice(o, 2), ToLinU16(c.R, isLin), be); WriteU16(dst.Slice(o + 2, 2), ToLinU16(c.G, isLin), be); WriteU16(dst.Slice(o + 4, 2), ToLinU16(c.B, isLin), be);
        }
        private static ushort ToLinU16(float v, bool isLin) { float c = Math.Clamp(v, 0f, 1f); float l = isLin ? c : (c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f)); return (ushort)Math.Clamp((int)((l * 65535f) + 0.5f), 0, 65535); }
    }
}
