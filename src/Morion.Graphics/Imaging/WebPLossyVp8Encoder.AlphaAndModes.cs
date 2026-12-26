using System.Buffers;
using System.Buffers.Binary;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Encoder
{
    // RFC 6386 kf_ymode_tree: [-B_PRED, 1, 2, 3, -DC_PRED, -V_PRED, -H_PRED, -TM_PRED]
    // with probs [145, 156, 163, 128]
    //   DC_PRED (0): 1(145), 0(156), 0(163)
    //   V_PRED  (1): 1(145), 0(156), 1(163)
    //   H_PRED  (2): 1(145), 1(156), 0(128)
    //   TM_PRED (3): 1(145), 1(156), 1(128)
    // RFC 6386 uv_mode_tree: [-DC_PRED, 1, -V_PRED, 2, -H_PRED, -TM_PRED]
    // with probs [142, 114, 183]
    //   DC_PRED (0): 0(142)
    //   V_PRED  (1): 1(142), 0(114)
    //   H_PRED  (2): 1(142), 1(114), 0(183)
    //   TM_PRED (3): 1(142), 1(114), 1(183)

    public static byte[] EncodeWithAlphaAndModes(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 80)
    {
        if (width <= 0 || height <= 0 || width > 16383 || height > 16383)
            throw new ArgumentOutOfRangeException(nameof(width), "VP8 WebP dimensions must be between 1 and 16383.");
        if (rgbaBytes.Length < checked(width * height * 4))
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgbaBytes));

        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgbaBytes, width, height);
        if (!hasAlpha) return EncodeVp8ChunkPayload(rgbaBytes, width, height, quality, wrapRiff: true);
        byte[] vp8Payload = EncodeVp8ChunkPayload(rgbaBytes, width, height, quality);
        byte[] alphPayload = BuildAlphaChunkPayload(rgbaBytes, width, height);
        return WrapVp8XAlphaVp8Riff(width, height, alphPayload, vp8Payload);
    }

    public static bool TryEncodeWithAlphaAndModesInto(
        ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 80)
    {
        if (width <= 0 || height <= 0 || width > 16383 || height > 16383)
            throw new ArgumentOutOfRangeException(nameof(width), "VP8 WebP dimensions must be between 1 and 16383.");
        if (rgbaBytes.Length < checked(width * height * 4))
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgbaBytes));

        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgbaBytes, width, height);
        if (!hasAlpha)
            return TryEncodeVp8ChunkInto(rgbaBytes, width, height, destination, out bytesWritten, quality, wrapRiff: true);

        byte[] vp8Payload = EncodeVp8ChunkPayload(rgbaBytes, width, height, quality);
        byte[] alphPayload = BuildAlphaChunkPayload(rgbaBytes, width, height);
        return TryWrapVp8XAlphaVp8RiffInto(width, height, alphPayload, vp8Payload, destination, out bytesWritten);
    }

    private static bool TryWrapVp8XAlphaVp8RiffInto(
        int width, int height, ReadOnlySpan<byte> alphPayload, ReadOnlySpan<byte> vp8Payload, Span<byte> dst, out int bytesWritten)
    {
        int paddedAlph = alphPayload.Length + (alphPayload.Length & 1);
        int paddedVp8 = vp8Payload.Length + (vp8Payload.Length & 1);
        int totalRiffPayload = 4 + (8 + 10) + (8 + paddedAlph) + (8 + paddedVp8);
        int totalLen = 8 + totalRiffPayload;
        if (dst.Length < totalLen)
        {
            bytesWritten = 0;
            return false;
        }

        int p = 0;
        "RIFF"u8.CopyTo(dst.Slice(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(p, 4), (uint)totalRiffPayload); p += 4;
        "WEBP"u8.CopyTo(dst.Slice(p, 4)); p += 4;
        "VP8X"u8.CopyTo(dst.Slice(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(p, 4), 10); p += 4;
        dst.Slice(p, 4).Clear(); dst[p] = 0x10; p += 4;
        WriteU24LE(dst.Slice(p, 3), width - 1); p += 3;
        WriteU24LE(dst.Slice(p, 3), height - 1); p += 3;
        "ALPH"u8.CopyTo(dst.Slice(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(p, 4), (uint)alphPayload.Length); p += 4;
        alphPayload.CopyTo(dst.Slice(p));
        if ((alphPayload.Length & 1) != 0) dst[p + alphPayload.Length] = 0;
        p += paddedAlph;
        "VP8 "u8.CopyTo(dst.Slice(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(p, 4), (uint)vp8Payload.Length); p += 4;
        vp8Payload.CopyTo(dst.Slice(p));
        if ((vp8Payload.Length & 1) != 0) dst[p + vp8Payload.Length] = 0;
        bytesWritten = totalLen;
        return true;
    }

    internal static byte[] BuildAlphaChunkPayload(ReadOnlySpan<byte> rgbaBytes, int width, int height)
    {
        int count = width * height;
        byte[] rawAlpha = new byte[count];
        byte[] alphaRgba = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            byte a = rgbaBytes[(i * 4) + 3];
            rawAlpha[i] = a;
            int o = i * 4;
            alphaRgba[o] = 0;
            alphaRgba[o + 1] = a; // ALPH compression=1 stores alpha in Green channel
            alphaRgba[o + 2] = 0;
            alphaRgba[o + 3] = 255;
        }

        // Uncompressed ALPH: header byte 0x00 (filter=none, compression=0)
        int bestLen = 1 + rawAlpha.Length;
        byte[]? bestChunk = null;

        // Filtered uncompressed candidates? Check lossless VP8L-compressed ALPH (compression=1, filter=0)
        byte[] compressed = WebPLosslessEncoder.EncodeVp8LPayload(alphaRgba, width, height, includeHeader: false, out _);
        if (1 + compressed.Length < bestLen)
        {
            bestChunk = new byte[1 + compressed.Length];
            bestChunk[0] = 0x01; // preprocessing=0, filtering=0 (none), compression=1 (VP8L)
            compressed.CopyTo(bestChunk.AsSpan(1));
        }

        if (bestChunk is null)
        {
            bestChunk = new byte[1 + rawAlpha.Length];
            bestChunk[0] = 0x00; // uncompressed, no filter
            rawAlpha.CopyTo(bestChunk.AsSpan(1));
        }
        return bestChunk;
    }

    private static byte[] WrapVp8Riff(byte[] vp8Payload)
    {
        int paddedVp8 = vp8Payload.Length + (vp8Payload.Length & 1);
        byte[] riff = new byte[20 + paddedVp8];
        "RIFF"u8.CopyTo(riff.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(4, 4), (uint)(4 + 8 + paddedVp8));
        "WEBP"u8.CopyTo(riff.AsSpan(8, 4));
        "VP8 "u8.CopyTo(riff.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(16, 4), (uint)vp8Payload.Length);
        vp8Payload.CopyTo(riff.AsSpan(20));
        return riff;
    }

    private static byte[] WrapVp8XAlphaVp8Riff(int width, int height, byte[] alphPayload, byte[] vp8Payload)
    {
        int paddedAlph = alphPayload.Length + (alphPayload.Length & 1);
        int paddedVp8 = vp8Payload.Length + (vp8Payload.Length & 1);
        int totalRiffPayload = 4 + (8 + 10) + (8 + paddedAlph) + (8 + paddedVp8);
        byte[] riff = new byte[8 + totalRiffPayload];

        int p = 0;
        "RIFF"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), (uint)totalRiffPayload); p += 4;
        "WEBP"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;

        // VP8X (flags bit 4 = 0x10 Alpha)
        "VP8X"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), 10); p += 4;
        riff[p] = 0x10; p += 4; // flags + 3 reserved bytes
        WriteU24LE(riff.AsSpan(p, 3), width - 1); p += 3;
        WriteU24LE(riff.AsSpan(p, 3), height - 1); p += 3;

        // ALPH
        "ALPH"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), (uint)alphPayload.Length); p += 4;
        alphPayload.CopyTo(riff.AsSpan(p)); p += paddedAlph;

        // VP8
        "VP8 "u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), (uint)vp8Payload.Length); p += 4;
        vp8Payload.CopyTo(riff.AsSpan(p));
        return riff;
    }

    internal static void WriteU24LE(Span<byte> dst, int val)
    {
        dst[0] = (byte)(val & 0xFF);
        dst[1] = (byte)((val >> 8) & 0xFF);
        dst[2] = (byte)((val >> 16) & 0xFF);
    }

    private static int ChooseBestChromaIntraMode(
        byte[] origU, byte[] reconU, byte[] origV, byte[] reconV, int stride, int baseX, int baseY)
    {
        bool hasTop = baseY > 0;
        bool hasLeft = baseX > 0;

        int bestMode = 0; // DC
        long bestSad = ComputeSadForModeSimd(origU, reconU, stride, baseX, baseY, 8, 0, hasTop, hasLeft)
                     + ComputeSadForModeSimd(origV, reconV, stride, baseX, baseY, 8, 0, hasTop, hasLeft);

        if (hasTop)
        {
            long sadV = ComputeSadForModeSimd(origU, reconU, stride, baseX, baseY, 8, 1, hasTop, hasLeft)
                      + ComputeSadForModeSimd(origV, reconV, stride, baseX, baseY, 8, 1, hasTop, hasLeft);
            if (sadV < bestSad) { bestSad = sadV; bestMode = 1; }
        }
        if (hasLeft)
        {
            long sadH = ComputeSadForModeSimd(origU, reconU, stride, baseX, baseY, 8, 2, hasTop, hasLeft)
                      + ComputeSadForModeSimd(origV, reconV, stride, baseX, baseY, 8, 2, hasTop, hasLeft);
            if (sadH < bestSad) { bestSad = sadH; bestMode = 2; }
        }
        if (hasTop && hasLeft)
        {
            long sadTm = ComputeSadForModeSimd(origU, reconU, stride, baseX, baseY, 8, 3, hasTop, hasLeft)
                       + ComputeSadForModeSimd(origV, reconV, stride, baseX, baseY, 8, 3, hasTop, hasLeft);
            if (sadTm < bestSad) { bestMode = 3; }
        }

        ApplyIntraModeSimd(reconU, stride, baseX, baseY, 8, bestMode);
        ApplyIntraModeSimd(reconV, stride, baseX, baseY, 8, bestMode);
        return bestMode;
    }

    private static int ChooseBestIntraMode(byte[] orig, byte[] recon, int stride, int baseX, int baseY, int n)
    {
        bool hasTop = baseY > 0;
        bool hasLeft = baseX > 0;

        int bestMode = 0; // DC
        long bestSad = ComputeSadForModeSimd(orig, recon, stride, baseX, baseY, n, 0, hasTop, hasLeft);

        if (hasTop)
        {
            long sadV = ComputeSadForModeSimd(orig, recon, stride, baseX, baseY, n, 1, hasTop, hasLeft);
            if (sadV < bestSad) { bestSad = sadV; bestMode = 1; }
        }
        if (hasLeft)
        {
            long sadH = ComputeSadForModeSimd(orig, recon, stride, baseX, baseY, n, 2, hasTop, hasLeft);
            if (sadH < bestSad) { bestSad = sadH; bestMode = 2; }
        }
        if (hasTop && hasLeft)
        {
            long sadTm = ComputeSadForModeSimd(orig, recon, stride, baseX, baseY, n, 3, hasTop, hasLeft);
            if (sadTm < bestSad) { bestMode = 3; }
        }

        ApplyIntraModeSimd(recon, stride, baseX, baseY, n, bestMode);
        return bestMode;
    }

    internal static long ComputeSadForMode(
        byte[] orig, byte[] recon, int stride, int baseX, int baseY, int n, int mode, bool hasTop, bool hasLeft)
    {
        long sad = 0;
        int dc = 128;
        int tl = 128;
        if (mode == 0)
        {
            int sum = 0, cnt = 0;
            if (hasTop) { for (int i = 0; i < n; i++) sum += recon[((baseY - 1) * stride) + baseX + i]; cnt += n; }
            if (hasLeft) { for (int i = 0; i < n; i++) sum += recon[((baseY + i) * stride) + baseX - 1]; cnt += n; }
            dc = cnt == 0 ? 128 : (sum + (cnt >> 1)) / cnt;
        }
        else if (mode == 3)
        {
            tl = recon[((baseY - 1) * stride) + baseX - 1];
        }

        for (int r = 0; r < n; r++)
        {
            int row = (baseY + r) * stride;
            int left = hasLeft ? recon[row + baseX - 1] : 128;
            for (int c = 0; c < n; c++)
            {
                int pred = mode switch
                {
                    0 => dc,
                    1 => recon[((baseY - 1) * stride) + baseX + c],
                    2 => left,
                    3 => ClampByte(recon[((baseY - 1) * stride) + baseX + c] + left - tl),
                    _ => dc
                };
                sad += Math.Abs(orig[row + baseX + c] - pred);
            }
        }
        return sad;
    }

    private static void ApplyIntraMode(
        byte[] recon, int stride, int baseX, int baseY, int n, int mode, bool hasTop, bool hasLeft)
    {
        switch (mode)
        {
            case 0:
                PredictDcNxN(recon, stride, baseX, baseY, n);
                break;
            case 1: // V_PRED
                for (int r = 0; r < n; r++)
                {
                    Array.Copy(recon, ((baseY - 1) * stride) + baseX, recon, ((baseY + r) * stride) + baseX, n);
                }
                break;
            case 2: // H_PRED
                for (int r = 0; r < n; r++)
                {
                    int row = (baseY + r) * stride;
                    byte left = recon[row + baseX - 1];
                    Array.Fill(recon, left, row + baseX, n);
                }
                break;
            case 3: // TM_PRED
                int tl = recon[((baseY - 1) * stride) + baseX - 1];
                for (int r = 0; r < n; r++)
                {
                    int row = (baseY + r) * stride;
                    int left = recon[row + baseX - 1];
                    for (int c = 0; c < n; c++)
                    {
                        int top = recon[((baseY - 1) * stride) + baseX + c];
                        recon[row + baseX + c] = ClampByte(top + left - tl);
                    }
                }
                break;
        }
        _ = hasTop;
        _ = hasLeft;
    }

    private static void WriteYMode(ref BoolEncoder part0, int mode)
    {
        switch (mode)
        {
            case 0: // DC_PRED
                part0.WriteBool(1, 145);
                part0.WriteBool(0, 156);
                part0.WriteBool(0, 163);
                break;
            case 1: // V_PRED
                part0.WriteBool(1, 145);
                part0.WriteBool(0, 156);
                part0.WriteBool(1, 163);
                break;
            case 2: // H_PRED
                part0.WriteBool(1, 145);
                part0.WriteBool(1, 156);
                part0.WriteBool(0, 128);
                break;
            default: // TM_PRED
                part0.WriteBool(1, 145);
                part0.WriteBool(1, 156);
                part0.WriteBool(1, 128);
                break;
        }
    }

    private static void WriteUvMode(ref BoolEncoder part0, int mode)
    {
        switch (mode)
        {
            case 0: // DC_PRED
                part0.WriteBool(0, 142);
                break;
            case 1: // V_PRED
                part0.WriteBool(1, 142);
                part0.WriteBool(0, 114);
                break;
            case 2: // H_PRED
                part0.WriteBool(1, 142);
                part0.WriteBool(1, 114);
                part0.WriteBool(0, 183);
                break;
            default: // TM_PRED
                part0.WriteBool(1, 142);
                part0.WriteBool(1, 114);
                part0.WriteBool(1, 183);
                break;
        }
    }
}
