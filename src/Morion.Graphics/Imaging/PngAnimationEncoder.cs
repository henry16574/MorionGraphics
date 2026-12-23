using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    /// <summary>將多幀 RGBA 影像序列編碼為標準 APNG 動畫位元組。</summary>
    public static byte[] EncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        int loopCount = 0,
        bool adaptiveFilter = true,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentNullException.ThrowIfNull(frames);
        using var writer = new PooledBufferWriter(Math.Max(1024, frames.Count * 1024));
        EncodeAnimated(frames, writer, loopCount, adaptiveFilter, compressionLevel);
        return writer.ToArray();
    }

    /// <summary>將多幀 RGBA 影像序列編碼為標準 APNG 動畫並寫入 <see cref="Stream"/>。</summary>
    public static void EncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        Stream destination,
        int loopCount = 0,
        bool adaptiveFilter = true,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = EncodeAnimated(frames, loopCount, adaptiveFilter, compressionLevel);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>將多幀 RGBA 影像序列編碼為標準 APNG 動畫並寫入 <see cref="IBufferWriter{Byte}"/>。</summary>
    public static void EncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        IBufferWriter<byte> writer,
        int loopCount = 0,
        bool adaptiveFilter = true,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(writer);
        if (frames.Count == 0)
            throw new ArgumentException("At least one frame is required.", nameof(frames));

        int w = frames[0].Image.Width;
        int h = frames[0].Image.Height;
        if (w <= 0 || h <= 0)
            throw new ArgumentOutOfRangeException(nameof(frames), "Frame dimensions must be positive.");

        for (int i = 1; i < frames.Count; i++)
        {
            if (frames[i].Image.Width != w || frames[i].Image.Height != h)
                throw new ArgumentException($"All APNG frames must share dimensions {w}x{h}.", nameof(frames));
        }

        writer.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), h);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(writer, "IHDR"u8, ihdr);

        Span<byte> actl = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(actl[..4], frames.Count);
        BinaryPrimitives.WriteInt32BigEndian(actl.Slice(4, 4), Math.Max(0, loopCount));
        WriteChunk(writer, "acTL"u8, actl);

        uint seq = 0;
        Span<byte> fctl = stackalloc byte[26];
        for (int i = 0; i < frames.Count; i++)
        {
            ImageFrame frame = frames[i];
            byte disposeOp = frame.Disposal switch
            {
                FrameDisposalMethod.RestoreBackground => 1,
                FrameDisposalMethod.RestorePrevious => 2,
                _ => 0
            };

            int fx = 0, fy = 0, fw = w, fh = h;
            byte[] frameRgba = frame.Image.RgbaPixels;

            // 可安全使用最小髒矩形時才裁切，確保多數播放器與 TryDecodeAnimated 皆 100% 像素一致
            if (i > 0 && frames[i - 1].Disposal is FrameDisposalMethod.DoNotDispose or FrameDisposalMethod.None &&
                TryFindDirtyRect(frames[i - 1].Image.RgbaPixels, frameRgba, w, h, out RectI dirty))
            {
                fx = dirty.Left;
                fy = dirty.Top;
                fw = dirty.Width;
                fh = dirty.Height;
                frameRgba = ExtractSubRect(frameRgba, w, fx, fy, fw, fh);
            }

            ushort delayNum = (ushort)Math.Clamp(frame.DelayMs > 0 ? frame.DelayMs : 0, 0, 65535);
            ushort delayDen = 1000;

            BinaryPrimitives.WriteUInt32BigEndian(fctl[..4], seq++);
            BinaryPrimitives.WriteInt32BigEndian(fctl.Slice(4, 4), fw);
            BinaryPrimitives.WriteInt32BigEndian(fctl.Slice(8, 4), fh);
            BinaryPrimitives.WriteInt32BigEndian(fctl.Slice(12, 4), fx);
            BinaryPrimitives.WriteInt32BigEndian(fctl.Slice(16, 4), fy);
            BinaryPrimitives.WriteUInt16BigEndian(fctl.Slice(20, 2), delayNum);
            BinaryPrimitives.WriteUInt16BigEndian(fctl.Slice(22, 2), delayDen);
            fctl[24] = disposeOp;
            fctl[25] = 0; // APNG_BLEND_OP_SOURCE
            WriteChunk(writer, "fcTL"u8, fctl);

            byte[] compressed = CompressScanlines(frameRgba, fh, fw * 4, 4, adaptiveFilter, compressionLevel);
            if (i == 0)
            {
                WriteChunk(writer, "IDAT"u8, compressed);
            }
            else
            {
                byte[] fdat = new byte[4 + compressed.Length];
                BinaryPrimitives.WriteUInt32BigEndian(fdat.AsSpan(0, 4), seq++);
                compressed.CopyTo(fdat.AsSpan(4));
                WriteChunk(writer, "fdAT"u8, fdat);
            }
        }

        WriteChunk(writer, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static bool TryFindDirtyRect(byte[] prev, byte[] curr, int w, int h, out RectI dirty)
    {
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int o = row + (x * 4);
                if (prev[o] != curr[o] || prev[o + 1] != curr[o + 1] || prev[o + 2] != curr[o + 2] || prev[o + 3] != curr[o + 3])
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            dirty = new RectI(0, 0, 1, 1);
            return true;
        }
        int dw = maxX - minX + 1, dh = maxY - minY + 1;
        if (dw == w && dh == h)
        {
            dirty = default;
            return false;
        }
        dirty = new RectI(minX, minY, dw, dh);
        return true;
    }

    private static byte[] ExtractSubRect(byte[] src, int srcW, int x0, int y0, int rw, int rh)
    {
        byte[] dst = new byte[rw * rh * 4];
        for (int y = 0; y < rh; y++)
            src.AsSpan((((y0 + y) * srcW) + x0) * 4, rw * 4).CopyTo(dst.AsSpan(y * rw * 4, rw * 4));
        return dst;
    }
}
