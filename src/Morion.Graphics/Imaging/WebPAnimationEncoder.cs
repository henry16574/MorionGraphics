using System.Buffers.Binary;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管 RFC 9649 Animated WebP 編碼器（<c>VP8X</c> + <c>ANIM</c> + <c>ANMF</c>，支援最小 dirty sub-rect、無損 VP8L 與有損 VP8+ALPH）。
/// </summary>
internal static class WebPAnimationEncoder
{
    public static byte[] EncodeAnimated(IReadOnlyList<ImageFrame> frames, int loopCount = 0, int quality = 100)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            throw new ArgumentException("At least one frame is required to encode animated WebP.", nameof(frames));

        int canvasW = frames[0].Image.Width;
        int canvasH = frames[0].Image.Height;
        if (canvasW <= 0 || canvasH <= 0 || canvasW > 16384 || canvasH > 16384)
            throw new ArgumentOutOfRangeException(nameof(frames), "WebP dimensions must be between 1 and 16384.");

        bool anyAlpha = false;
        byte[] prev = new byte[canvasW * canvasH * 4];
        var anmfChunks = new List<byte[]>(frames.Count);

        for (int i = 0; i < frames.Count; i++)
        {
            RgbaImage img = frames[i].Image;
            if (img.Width != canvasW || img.Height != canvasH)
                throw new ArgumentException($"Frame {i} dimensions ({img.Width}x{img.Height}) do not match canvas ({canvasW}x{canvasH}).", nameof(frames));

            byte[] cur = img.RgbaPixels;
            if (RgbaImage.HasAnyNonOpaqueAlpha(cur, canvasW, canvasH)) anyAlpha = true;

            int x0 = 0, y0 = 0, rectW = canvasW, rectH = canvasH;
            bool useBlend = false;
            bool disposeToBg = false;

            if (i > 0)
            {
                ComputeDirtyRect(prev, cur, canvasW, canvasH, out int dx, out int dy, out int dw, out int dh);
                if (dw > 0 && dh > 0)
                {
                    // ANMF frame X/Y offsets must be even (stored as X/2, Y/2)
                    dx &= ~1;
                    dy &= ~1;
                    dw = Math.Min(canvasW - dx, ((dx + dw + 1) & ~1) - dx);
                    dh = Math.Min(canvasH - dy, ((dy + dh + 1) & ~1) - dy);
                    x0 = dx; y0 = dy; rectW = dw; rectH = dh;
                    useBlend = false; // overwrite sub-rect cleanly (do not blend with previous frame)
                }
                else
                {
                    // Identical frame: emit 2×2 or 1×1 transparent skip frame with blend=1
                    x0 = 0; y0 = 0; rectW = 1; rectH = 1;
                    useBlend = true;
                }
            }

            byte[] subRgba;
            if (i > 0 && useBlend && rectW == 1 && rectH == 1)
            {
                subRgba = [0, 0, 0, 0];
                anyAlpha = true;
            }
            else if (x0 == 0 && y0 == 0 && rectW == canvasW && rectH == canvasH)
            {
                subRgba = cur;
            }
            else
            {
                subRgba = ExtractSubRect(cur, canvasW, x0, y0, rectW, rectH);
            }

            int durationMs = Math.Clamp(frames[i].DelayMs, 0, 0x00FFFFFF);
            byte[] framePayload = BuildFramePayload(subRgba, rectW, rectH, quality, out bool frameHasAlpha);
            if (frameHasAlpha) anyAlpha = true;

            // ANMF header (16 bytes) + framePayload
            int anmfLen = 16 + framePayload.Length;
            byte[] anmf = new byte[anmfLen];
            WriteU24LE(anmf.AsSpan(0, 3), x0 / 2);
            WriteU24LE(anmf.AsSpan(3, 3), y0 / 2);
            WriteU24LE(anmf.AsSpan(6, 3), rectW - 1);
            WriteU24LE(anmf.AsSpan(9, 3), rectH - 1);
            WriteU24LE(anmf.AsSpan(12, 3), durationMs);
            // flags: bit 1 = blending (1 = no alpha blend, 0 = alpha blend), bit 0 = dispose (1 = bg, 0 = none)
            anmf[15] = (byte)((useBlend ? 0 : 0x02) | (disposeToBg ? 0x01 : 0));
            framePayload.CopyTo(anmf.AsSpan(16));
            anmfChunks.Add(anmf);

            Buffer.BlockCopy(cur, 0, prev, 0, prev.Length);
        }

        // Calculate total RIFF size
        int totalPayload = 4 + (8 + 10) + (8 + 6); // "WEBP" + VP8X + ANIM
        foreach (byte[] c in anmfChunks)
            totalPayload += 8 + c.Length + (c.Length & 1);

        byte[] riff = new byte[8 + totalPayload];
        int p = 0;
        "RIFF"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), (uint)totalPayload); p += 4;
        "WEBP"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;

        // VP8X: flags bit 1 (0x02) = Animation, bit 4 (0x10) = Alpha
        "VP8X"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), 10); p += 4;
        riff[p] = (byte)(0x02 | (anyAlpha ? 0x10 : 0x00)); p += 4;
        WriteU24LE(riff.AsSpan(p, 3), canvasW - 1); p += 3;
        WriteU24LE(riff.AsSpan(p, 3), canvasH - 1); p += 3;

        // ANIM: 4-byte BGRA background (0) + 2-byte loop count (0 = infinite)
        "ANIM"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), 6); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), 0u); p += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(riff.AsSpan(p, 2), (ushort)Math.Clamp(loopCount, 0, ushort.MaxValue)); p += 2;

        foreach (byte[] c in anmfChunks)
        {
            "ANMF"u8.CopyTo(riff.AsSpan(p, 4)); p += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(p, 4), (uint)c.Length); p += 4;
            c.CopyTo(riff.AsSpan(p)); p += c.Length + (c.Length & 1);
        }

        return riff;
    }

    private static byte[] BuildFramePayload(byte[] rgba, int width, int height, int quality, out bool hasAlpha)
    {
        if (quality >= 100)
        {
            byte[] vp8l = WebPLosslessEncoder.EncodeVp8LPayload(rgba, width, height, includeHeader: true, out hasAlpha);
            int padded = vp8l.Length + (vp8l.Length & 1);
            byte[] chunk = new byte[8 + padded];
            "VP8L"u8.CopyTo(chunk.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4, 4), (uint)vp8l.Length);
            vp8l.CopyTo(chunk.AsSpan(8));
            return chunk;
        }

        hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        byte[] vp8 = WebPLossyVp8Encoder.EncodeVp8ChunkPayload(rgba, width, height, quality);
        int paddedVp8 = vp8.Length + (vp8.Length & 1);
        if (!hasAlpha)
        {
            byte[] chunk = new byte[8 + paddedVp8];
            "VP8 "u8.CopyTo(chunk.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4, 4), (uint)vp8.Length);
            vp8.CopyTo(chunk.AsSpan(8));
            return chunk;
        }

        byte[] alph = WebPLossyVp8Encoder.BuildAlphaChunkPayload(rgba, width, height);
        int paddedAlph = alph.Length + (alph.Length & 1);
        byte[] both = new byte[(8 + paddedAlph) + (8 + paddedVp8)];
        "ALPH"u8.CopyTo(both.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(both.AsSpan(4, 4), (uint)alph.Length);
        alph.CopyTo(both.AsSpan(8));
        int off = 8 + paddedAlph;
        "VP8 "u8.CopyTo(both.AsSpan(off, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(both.AsSpan(off + 4, 4), (uint)vp8.Length);
        vp8.CopyTo(both.AsSpan(off + 8));
        return both;
    }

    private static void ComputeDirtyRect(byte[] prev, byte[] cur, int width, int height, out int minX, out int minY, out int w, out int h)
    {
        minX = width; minY = height;
        int maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int o = row + (x * 4);
                if (prev[o] != cur[o] || prev[o + 1] != cur[o + 1] || prev[o + 2] != cur[o + 2] || prev[o + 3] != cur[o + 3])
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX) { minX = 0; minY = 0; w = 0; h = 0; return; }
        w = maxX - minX + 1;
        h = maxY - minY + 1;
    }

    private static byte[] ExtractSubRect(byte[] src, int srcW, int x0, int y0, int w, int h)
    {
        byte[] dst = new byte[w * h * 4];
        int rowBytes = w * 4;
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(src, (((y0 + y) * srcW) + x0) * 4, dst, y * rowBytes, rowBytes);
        }
        return dst;
    }

    private static void WriteU24LE(Span<byte> dst, int val) => WebPLossyVp8Encoder.WriteU24LE(dst, val);
}
