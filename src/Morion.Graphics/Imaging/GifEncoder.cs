using System.Buffers.Binary;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 GIF89a 編碼器（中位切分 256 色調色盤量化 + 變長 LZW 壓縮，支援單幀與多幀動畫）。</summary>
public static class GifEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535) throw new ArgumentOutOfRangeException(nameof(width));
        if ((long)width * height > RgbaImage.MaxPixelCount) throw new ArgumentOutOfRangeException(nameof(width), "GIF dimensions exceed MaxPixelCount.");
        long byteLenLong = (long)width * height * 4L;
        if (rgba.Length < byteLenLong) throw new ArgumentException("RGBA buffer too small.", nameof(rgba));
        int byteLen = checked((int)byteLenLong);
        var img = new RgbaImage(width, height, rgba[..byteLen].ToArray(), RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
        return EncodeAnimated([new ImageFrame(img, 0)], loopCount: 0);
    }

    public static byte[] EncodeAnimated(IReadOnlyList<ImageFrame> frames, int loopCount = 0)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0) throw new ArgumentException("At least one frame is required.", nameof(frames));

        int w = frames[0].Image.Width;
        int h = frames[0].Image.Height;
        if (w <= 0 || h <= 0 || w > 65535 || h > 65535 || (long)w * h > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(frames), "GIF frame dimensions must be in 1..65535 and within MaxPixelCount.");
        using var ms = new MemoryStream(Math.Min(1_048_576, checked(w * h)));

        ms.Write("GIF89a"u8);
        WriteU16(ms, (ushort)w);
        WriteU16(ms, (ushort)h);
        ms.Write([0x80, 0x00, 0x00]); // 2-entry minimal GCT (frames use LCT)
        ms.Write([0, 0, 0, 255, 255, 255]);

        if (frames.Count > 1)
        {
            ms.Write([0x21, 0xFF, 0x0B]);
            ms.Write("NETSCAPE2.0"u8);
            ms.Write([0x03, 0x01]);
            WriteU16(ms, (ushort)Math.Clamp(loopCount, 0, 65535));
            ms.WriteByte(0x00);
        }

        foreach (ImageFrame f in frames)
        {
            RgbaImage img = f.Image;
            if (img.Width <= 0 || img.Height <= 0 || img.Width > 65535 || img.Height > 65535 || (long)img.Width * img.Height > RgbaImage.MaxPixelCount)
                throw new ArgumentOutOfRangeException(nameof(frames), "GIF frame dimensions must be in 1..65535 and within MaxPixelCount.");
            (byte[] palette256, byte[] indices, int transparentIdx) = QuantizeAndMap(img.RgbaPixels, img.Width, img.Height);

            if (frames.Count > 1 || transparentIdx >= 0)
            {
                byte flags = (byte)(((int)MapDisposal(f.Disposal) << 2) | (transparentIdx >= 0 ? 1 : 0));
                ms.Write([0x21, 0xF9, 0x04, flags]);
                WriteU16(ms, (ushort)Math.Clamp(f.DelayMs / 10, 0, 65535));
                ms.WriteByte((byte)Math.Max(0, transparentIdx));
                ms.WriteByte(0x00);
            }

            ms.WriteByte(0x2C);
            WriteU16(ms, 0);
            WriteU16(ms, 0);
            WriteU16(ms, (ushort)img.Width);
            WriteU16(ms, (ushort)img.Height);
            ms.WriteByte(0x87); // LCT present, 256 entries
            ms.Write(palette256);

            const int minCodeSize = 8;
            ms.WriteByte(minCodeSize);
            byte[] lzw = EncodeLzw(indices, minCodeSize);
            int offset = 0;
            while (offset < lzw.Length)
            {
                int chunk = Math.Min(255, lzw.Length - offset);
                ms.WriteByte((byte)chunk);
                ms.Write(lzw, offset, chunk);
                offset += chunk;
            }
            ms.WriteByte(0x00);
        }

        ms.WriteByte(0x3B);
        return ms.ToArray();
    }

    private static byte MapDisposal(FrameDisposalMethod d) => d switch
    {
        FrameDisposalMethod.DoNotDispose => 1,
        FrameDisposalMethod.RestoreBackground => 2,
        FrameDisposalMethod.RestorePrevious => 3,
        _ => 0
    };

    private static (byte[] Palette, byte[] Indices, int TransparentIdx) QuantizeAndMap(byte[] rgba, int w, int h)
    {
        int n = w * h;
        var opaqueColors = new List<Color>(n);
        bool hasTransparent = false;

        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            if (rgba[o + 3] < 128) hasTransparent = true;
            else opaqueColors.Add(new Color(rgba[o], rgba[o + 1], rgba[o + 2], 255));
        }

        int maxColors = hasTransparent ? 255 : 256;
        List<Color> paletteList = MedianCut(opaqueColors, maxColors);
        byte[] palette = new byte[256 * 3];
        for (int i = 0; i < paletteList.Count && i < maxColors; i++)
        {
            palette[i * 3] = paletteList[i].R;
            palette[(i * 3) + 1] = paletteList[i].G;
            palette[(i * 3) + 2] = paletteList[i].B;
        }
        int transIdx = hasTransparent ? 255 : -1;

        byte[] indices = new byte[n];
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            if (rgba[o + 3] < 128)
            {
                indices[i] = (byte)transIdx;
                continue;
            }
            byte r = rgba[o], g = rgba[o + 1], b = rgba[o + 2];
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int p = 0; p < paletteList.Count; p++)
            {
                int dr = r - paletteList[p].R;
                int dg = g - paletteList[p].G;
                int db = b - paletteList[p].B;
                int dist = (dr * dr) + (dg * dg) + (db * db);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = p;
                    if (dist == 0) break;
                }
            }
            indices[i] = (byte)bestIdx;
        }

        return (palette, indices, transIdx);
    }

    private static List<Color> MedianCut(List<Color> pixels, int maxColors)
    {
        if (pixels.Count == 0) return [Color.Black];
        var buckets = new List<List<Color>> { pixels };
        while (buckets.Count < maxColors)
        {
            int bestIdx = -1, bestRange = -1, bestAxis = 0;
            for (int i = 0; i < buckets.Count; i++)
            {
                List<Color> b = buckets[i];
                if (b.Count < 2) continue;
                byte rMin = 255, rMax = 0, gMin = 255, gMax = 0, bMin = 255, bMax = 0;
                foreach (Color c in b)
                {
                    if (c.R < rMin) rMin = c.R; if (c.R > rMax) rMax = c.R;
                    if (c.G < gMin) gMin = c.G; if (c.G > gMax) gMax = c.G;
                    if (c.B < bMin) bMin = c.B; if (c.B > bMax) bMax = c.B;
                }
                int rr = rMax - rMin, gr = gMax - gMin, br = bMax - bMin;
                int maxR = Math.Max(rr, Math.Max(gr, br));
                if (maxR > bestRange && maxR > 0)
                {
                    bestRange = maxR;
                    bestIdx = i;
                    bestAxis = maxR == rr ? 0 : (maxR == gr ? 1 : 2);
                }
            }
            if (bestIdx < 0) break;

            List<Color> splitTarget = buckets[bestIdx];
            splitTarget.Sort((a, b) => bestAxis switch
            {
                0 => a.R.CompareTo(b.R),
                1 => a.G.CompareTo(b.G),
                _ => a.B.CompareTo(b.B)
            });
            int mid = splitTarget.Count / 2;
            buckets[bestIdx] = splitTarget.GetRange(0, mid);
            buckets.Add(splitTarget.GetRange(mid, splitTarget.Count - mid));
        }

        var result = new List<Color>(buckets.Count);
        foreach (List<Color> b in buckets)
        {
            long sr = 0, sg = 0, sb = 0;
            foreach (Color c in b) { sr += c.R; sg += c.G; sb += c.B; }
            int cnt = Math.Max(1, b.Count);
            result.Add(Color.Rgb((byte)(sr / cnt), (byte)(sg / cnt), (byte)(sb / cnt)));
        }
        return result;
    }

    private static byte[] EncodeLzw(byte[] indices, int minCodeSize)
    {
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int codeSize = minCodeSize + 1;
        int nextCode = eoiCode + 1;
        var dict = new Dictionary<long, int>(4096);

        var bytes = new List<byte>(indices.Length / 2);
        int bitBuf = 0, bitCnt = 0;

        void Emit(int code)
        {
            bitBuf |= code << bitCnt;
            bitCnt += codeSize;
            while (bitCnt >= 8)
            {
                bytes.Add((byte)(bitBuf & 0xFF));
                bitBuf >>= 8;
                bitCnt -= 8;
            }
        }

        Emit(clearCode);
        if (indices.Length > 0)
        {
            int cur = indices[0];
            for (int i = 1; i < indices.Length; i++)
            {
                byte k = indices[i];
                long key = ((long)cur << 8) | k;
                if (dict.TryGetValue(key, out int existing))
                {
                    cur = existing;
                }
                else
                {
                    Emit(cur);
                    if (nextCode < 4096)
                    {
                        dict[key] = nextCode++;
                        if (nextCode > (1 << codeSize) && codeSize < 12) codeSize++;
                    }
                    else
                    {
                        Emit(clearCode);
                        dict.Clear();
                        codeSize = minCodeSize + 1;
                        nextCode = eoiCode + 1;
                    }
                    cur = k;
                }
            }
            Emit(cur);
        }

        Emit(eoiCode);
        if (bitCnt > 0) bytes.Add((byte)(bitBuf & 0xFF));
        return [.. bytes];
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }
}
