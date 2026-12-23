using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>純託管 WebP 容器與動畫解碼器（支援 <c>VP8X</c>+<c>ANIM</c>+<c>ANMF</c> 多幀與 <c>ALPH</c> 透明通道）。</summary>
internal static class WebPAnimationDecoder
{
    public static bool TryDecodeAnimated(ReadOnlySpan<byte> data, [NotNullWhen(true)] out AnimatedImage? animated)
    {
        animated = null;
        if (!WebPDecoder.IsWebP(data)) return false;

        int canvasW = 0, canvasH = 0, loopCount = 0;
        byte bgB = 0, bgG = 0, bgR = 0, bgA = 0;
        bool hasAnim = false;
        var frames = new List<ImageFrame>();
        byte[]? canvasRgba = null;
        ReadOnlySpan<byte> pendingAlpha = default;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> tag = data.Slice(pos, 4);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int start = pos + 8;
            if ((long)start + len > data.Length) break;
            ReadOnlySpan<byte> chunk = data.Slice(start, (int)len);

            if (tag.SequenceEqual("VP8X"u8) && chunk.Length >= 10)
            {
                canvasW = 1 + (chunk[4] | (chunk[5] << 8) | (chunk[6] << 16));
                canvasH = 1 + (chunk[7] | (chunk[8] << 8) | (chunk[9] << 16));
            }
            else if (tag.SequenceEqual("ANIM"u8) && chunk.Length >= 6)
            {
                hasAnim = true;
                bgB = chunk[0];
                bgG = chunk[1];
                bgR = chunk[2];
                bgA = chunk[3];
                loopCount = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(4, 2));
                if (canvasW > 0 && canvasH > 0)
                {
                    if ((long)canvasW * canvasH > RgbaImage.MaxPixelCount)
                    {
                        return false;
                    }
                    canvasRgba = new byte[checked(canvasW * canvasH * 4)];
                    FillRect(canvasRgba, canvasW, canvasH, 0, 0, canvasW, canvasH, bgR, bgG, bgB, bgA);
                }
            }
            else if (tag.SequenceEqual("ALPH"u8))
            {
                pendingAlpha = chunk;
            }
            else if (tag.SequenceEqual("VP8L"u8) && !hasAnim)
            {
                if (WebPDecoder.TryDecode(data, out RgbaImage? single))
                {
                    animated = new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)]);
                    return true;
                }
                return false;
            }
            else if (tag.SequenceEqual("VP8 "u8) && !hasAnim)
            {
                if (WebPLossyVp8Decoder.TryDecode(chunk, out RgbaImage? lossy))
                {
                    if (!pendingAlpha.IsEmpty && !TryApplyAlphaChunk(lossy, pendingAlpha, out lossy))
                        return false;
                    animated = new AnimatedImage(lossy.Width, lossy.Height, 0, [new ImageFrame(lossy, 0)]);
                    return true;
                }
                return false;
            }
            else if (tag.SequenceEqual("ANMF"u8) && chunk.Length >= 16)
            {
                int fx = (chunk[0] | (chunk[1] << 8) | (chunk[2] << 16)) * 2;
                int fy = (chunk[3] | (chunk[4] << 8) | (chunk[5] << 16)) * 2;
                int fw = 1 + (chunk[6] | (chunk[7] << 8) | (chunk[8] << 16));
                int fh = 1 + (chunk[9] | (chunk[10] << 8) | (chunk[11] << 16));
                int duration = chunk[12] | (chunk[13] << 8) | (chunk[14] << 16);
                byte flags = chunk[15];
                bool noBlend = (flags & 0x02) != 0;
                bool disposeBg = (flags & 0x01) != 0;

                if (canvasW <= 0 || canvasH <= 0)
                {
                    if ((long)fw * fh > RgbaImage.MaxPixelCount)
                    {
                        return false;
                    }
                    canvasW = fw;
                    canvasH = fh;
                    canvasRgba ??= new byte[checked(canvasW * canvasH * 4)];
                }

                if (TryDecodeSubChunks(chunk[16..], out RgbaImage? subImg) && canvasRgba is not null)
                {
                    CompositeFrame(canvasRgba, canvasW, canvasH, subImg, fx, fy, !noBlend);
                    frames.Add(new ImageFrame(
                        new RgbaImage(canvasW, canvasH, (byte[])canvasRgba.Clone(), RgbaImage.HasAnyNonOpaqueAlpha(canvasRgba, canvasW, canvasH)),
                        duration,
                        disposeBg ? FrameDisposalMethod.RestoreBackground : FrameDisposalMethod.DoNotDispose));

                    if (disposeBg)
                    {
                        FillRect(canvasRgba, canvasW, canvasH, fx, fy, fw, fh, bgR, bgG, bgB, bgA);
                    }
                }
            }

            pos = start + (int)(len + (len & 1u));
        }

        if (frames.Count == 0) return false;
        animated = new AnimatedImage(canvasW, canvasH, loopCount, frames);
        return true;
    }

    private static bool TryDecodeSubChunks(ReadOnlySpan<byte> sub, [NotNullWhen(true)] out RgbaImage? img)
    {
        img = null;
        ReadOnlySpan<byte> alphaChunk = default;
        int pos = 0;
        while (pos + 8 <= sub.Length)
        {
            ReadOnlySpan<byte> tag = sub.Slice(pos, 4);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(sub.Slice(pos + 4, 4));
            int start = pos + 8;
            if ((long)start + len > sub.Length) break;
            ReadOnlySpan<byte> payload = sub.Slice(start, (int)len);

            if (tag.SequenceEqual("ALPH"u8)) alphaChunk = payload;
            else if (tag.SequenceEqual("VP8L"u8)) return WebPDecoder.TryDecodeVp8LDirect(payload, out img);
            else if (tag.SequenceEqual("VP8 "u8))
            {
                if (!WebPLossyVp8Decoder.TryDecode(payload, out img)) return false;
                if (!alphaChunk.IsEmpty && !TryApplyAlphaChunk(img, alphaChunk, out img)) return false;
                return true;
            }
            pos = start + (int)(len + (len & 1u));
        }
        return false;
    }

    /// <summary>
    /// 依 RFC 9649 §2.7.2 解析 WebP <c>ALPH</c> 區塊（支援未壓縮與 VP8L 無損壓縮、濾波器 0–3）。
    /// </summary>
    internal static bool TryApplyAlphaChunk(RgbaImage img, ReadOnlySpan<byte> alph, [NotNullWhen(true)] out RgbaImage? result)
    {
        result = null;
        if (alph.Length < 2) return false;
        int w = img.Width;
        int h = img.Height;
        int pixelCount = checked(w * h);
        int compression = alph[0] & 0x03;
        int filter = (alph[0] >> 2) & 0x03;

        byte[] alphaPlane = ArrayPool<byte>.Shared.Rent(pixelCount);
        uint[]? argbRented = null;
        try
        {
            if (compression == 0)
            {
                if (alph.Length < 1 + pixelCount) return false;
                alph.Slice(1, pixelCount).CopyTo(alphaPlane.AsSpan(0, pixelCount));
            }
            else if (compression == 1)
            {
                argbRented = ArrayPool<uint>.Shared.Rent(pixelCount);
                Span<uint> argbSpan = argbRented.AsSpan(0, pixelCount);
                if (!WebPDecoder.TryDecodeVp8LRawImageStream(alph[1..], w, h, argbSpan)) return false;
                for (int i = 0; i < pixelCount; i++)
                {
                    alphaPlane[i] = (byte)((argbSpan[i] >> 8) & 0xFFu);
                }
            }
            else
            {
                return false;
            }

            if (filter != 0)
            {
                UnfilterAlphaPlane(alphaPlane, w, h, filter);
            }

            byte[] rgba = img.RgbaPixels;
            bool anyNonOpaque = false;
            for (int i = 0; i < pixelCount; i++)
            {
                byte a = alphaPlane[i];
                rgba[(i * 4) + 3] = a;
                if (a < 255) anyNonOpaque = true;
            }
            result = new RgbaImage(w, h, rgba, anyNonOpaque);
            return true;
        }
        finally
        {
            if (argbRented is not null) ArrayPool<uint>.Shared.Return(argbRented);
            ArrayPool<byte>.Shared.Return(alphaPlane);
        }
    }

    private static void UnfilterAlphaPlane(byte[] plane, int w, int h, int filter)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int prevRow = (y - 1) * w;
            for (int x = 0; x < w; x++)
            {
                int pred = filter switch
                {
                    1 => x > 0 ? plane[row + x - 1] : (y > 0 ? plane[prevRow] : 0),
                    2 => y > 0 ? plane[prevRow + x] : (x > 0 ? plane[x - 1] : 0),
                    3 => (x == 0 && y == 0) ? 0
                        : (y == 0 ? plane[x - 1]
                        : (x == 0 ? plane[prevRow]
                        : Math.Clamp(plane[row + x - 1] + plane[prevRow + x] - plane[prevRow + x - 1], 0, 255))),
                    _ => 0
                };
                plane[row + x] = (byte)(plane[row + x] + pred);
            }
        }
    }

    private static void CompositeFrame(byte[] dst, int cw, int ch, RgbaImage src, int ox, int oy, bool alphaBlend)
    {
        byte[] s = src.RgbaPixels;
        for (int y = 0; y < src.Height; y++)
        {
            int dy = oy + y;
            if ((uint)dy >= (uint)ch) continue;
            for (int x = 0; x < src.Width; x++)
            {
                int dx = ox + x;
                if ((uint)dx >= (uint)cw) continue;
                int si = ((y * src.Width) + x) * 4;
                int di = ((dy * cw) + dx) * 4;
                if (!alphaBlend)
                {
                    dst[di] = s[si]; dst[di + 1] = s[si + 1]; dst[di + 2] = s[si + 2]; dst[di + 3] = s[si + 3];
                }
                else
                {
                    Surface.SoftwareGraphicsRasterizer.BlendPixel(dst, di, new Color(s[si], s[si + 1], s[si + 2], s[si + 3]));
                }
            }
        }
    }

    private static void FillRect(byte[] buf, int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b, byte a)
    {
        bool zero = (r | g | b | a) == 0;
        for (int y = Math.Max(0, ry); y < Math.Min(h, ry + rh); y++)
        {
            int row = y * w * 4;
            int x0 = Math.Max(0, rx);
            int x1 = Math.Min(w, rx + rw);
            if (x1 <= x0) continue;
            if (zero)
            {
                Array.Clear(buf, row + (x0 * 4), (x1 - x0) * 4);
            }
            else
            {
                for (int x = x0; x < x1; x++)
                {
                    int di = row + (x * 4);
                    buf[di] = r; buf[di + 1] = g; buf[di + 2] = b; buf[di + 3] = a;
                }
            }
        }
    }
}
