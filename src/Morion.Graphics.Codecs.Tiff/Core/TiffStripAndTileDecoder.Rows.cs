using System.Buffers.Binary;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Tiff.Core;

internal static partial class TiffStripAndTileDecoder
{
    private static void ConvertChunkyRowToNative(ReadOnlySpan<byte> srcRow, in DecodeContext ctx, int pixelCount, Span<byte> dst)
    {
        int spp = ctx.SamplesPerPixel;
        int bps = ctx.BitsPerSample;
        bool be = ctx.BigEndian;

        if (ctx.Photometric == 3)
        {
            ushort[] map = ctx.ColorMap!;
            int n = 1 << bps;
            int mask = n - 1;
            int dstBpp = ctx.HasAlpha ? 4 : 3;
            for (int x = 0; x < pixelCount; x++)
            {
                int idx = ReadSubByteSample(srcRow, x * spp, bps, mask);
                int d = x * dstBpp;
                dst[d] = ScaleU16ToByte(map[idx]);
                dst[d + 1] = ScaleU16ToByte(map[n + idx]);
                dst[d + 2] = ScaleU16ToByte(map[(2 * n) + idx]);
                if (ctx.HasAlpha)
                    dst[d + 3] = bps == 8 ? srcRow[(x * spp) + ctx.AlphaSampleIndex] : (byte)255;
            }
            return;
        }

        if (bps == 1)
        {
            bool invert = ctx.Photometric == 0;
            for (int x = 0; x < pixelCount; x++)
            {
                int bit = (srcRow[x >> 3] >> (7 - (x & 7))) & 1;
                byte v = (invert ? bit == 0 : bit != 0) ? (byte)255 : (byte)0;
                if (ctx.NativeFormat == PixelFormat.Gray8)
                    dst[x] = v;
                else if (ctx.NativeFormat == PixelFormat.Rgb888)
                {
                    int d = x * 3;
                    dst[d] = v; dst[d + 1] = v; dst[d + 2] = v;
                }
                else
                {
                    int d = x * 4;
                    dst[d] = v; dst[d + 1] = v; dst[d + 2] = v; dst[d + 3] = 255;
                }
            }
            return;
        }

        if (bps == 8)
        {
            bool invert = ctx.Photometric == 0;
            if (ctx.Photometric == 2 && !ctx.HasAlpha && spp == 3 && ctx.NativeFormat == PixelFormat.Rgb888)
            {
                srcRow[..(pixelCount * 3)].CopyTo(dst);
                return;
            }
            if (ctx.Photometric == 2 && ctx.HasAlpha && spp == 4 && ctx.NativeFormat == PixelFormat.Rgba8888)
            {
                srcRow[..(pixelCount * 4)].CopyTo(dst);
                return;
            }
            if (ctx.Photometric == 1 && !ctx.HasAlpha && spp == 1 && ctx.NativeFormat == PixelFormat.Gray8)
            {
                srcRow[..pixelCount].CopyTo(dst);
                return;
            }

            for (int x = 0; x < pixelCount; x++)
            {
                int s = x * spp;
                if (ctx.Photometric is 0 or 1)
                {
                    byte g = invert ? (byte)(255 - srcRow[s]) : srcRow[s];
                    if (ctx.HasAlpha)
                    {
                        int d = x * 4;
                        dst[d] = g; dst[d + 1] = g; dst[d + 2] = g; dst[d + 3] = srcRow[s + ctx.AlphaSampleIndex];
                    }
                    else
                    {
                        dst[x] = g;
                    }
                }
                else if (ctx.Photometric == 2)
                {
                    int d = x * (ctx.HasAlpha ? 4 : 3);
                    dst[d] = srcRow[s];
                    dst[d + 1] = srcRow[s + 1];
                    dst[d + 2] = srcRow[s + 2];
                    if (ctx.HasAlpha)
                        dst[d + 3] = srcRow[s + ctx.AlphaSampleIndex];
                }
                else // CMYK
                {
                    float invK = 1f - (srcRow[s + 3] / 255f);
                    int d = x * (ctx.HasAlpha ? 4 : 3);
                    dst[d] = ToByte((1f - (srcRow[s] / 255f)) * invK);
                    dst[d + 1] = ToByte((1f - (srcRow[s + 1] / 255f)) * invK);
                    dst[d + 2] = ToByte((1f - (srcRow[s + 2] / 255f)) * invK);
                    if (ctx.HasAlpha)
                        dst[d + 3] = srcRow[s + ctx.AlphaSampleIndex];
                }
            }
            return;
        }

        if (bps == 16)
        {
            bool invert = ctx.Photometric == 0;
            if (!be && ((ctx.Photometric == 1 && spp == 1 && ctx.NativeFormat == PixelFormat.Gray16) ||
                        (ctx.Photometric == 2 && spp == 3 && ctx.NativeFormat == PixelFormat.Rgb161616) ||
                        (ctx.Photometric == 2 && ctx.HasAlpha && spp == 4 && ctx.NativeFormat == PixelFormat.Rgba16161616)))
            {
                srcRow[..(pixelCount * spp * 2)].CopyTo(dst);
                return;
            }

            for (int x = 0; x < pixelCount; x++)
            {
                int s = x * spp * 2;
                if (ctx.Photometric is 0 or 1)
                {
                    ushort g = ReadU16(srcRow, s, be);
                    if (invert) g = (ushort)(65535 - g);
                    if (ctx.HasAlpha)
                    {
                        int d = x * 8;
                        ushort a = ReadU16(srcRow, s + (ctx.AlphaSampleIndex * 2), be);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), a);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(x * 2, 2), g);
                    }
                }
                else if (ctx.Photometric == 2)
                {
                    int d = x * (ctx.HasAlpha ? 8 : 6);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), ReadU16(srcRow, s, be));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), ReadU16(srcRow, s + 2, be));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), ReadU16(srcRow, s + 4, be));
                    if (ctx.HasAlpha)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), ReadU16(srcRow, s + (ctx.AlphaSampleIndex * 2), be));
                }
                else // CMYK 16-bit
                {
                    float invK = 1f - (ReadU16(srcRow, s + 6, be) / 65535f);
                    int d = x * (ctx.HasAlpha ? 8 : 6);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), ToUInt16((1f - (ReadU16(srcRow, s, be) / 65535f)) * invK));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), ToUInt16((1f - (ReadU16(srcRow, s + 2, be) / 65535f)) * invK));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), ToUInt16((1f - (ReadU16(srcRow, s + 4, be) / 65535f)) * invK));
                    if (ctx.HasAlpha)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), ReadU16(srcRow, s + (ctx.AlphaSampleIndex * 2), be));
                }
            }
            return;
        }

        // 32-bit Float or UInt32
        bool isFloat = ctx.IsFloat;
        bool invF = ctx.Photometric == 0;
        if (!be && isFloat && ((ctx.Photometric == 1 && spp == 1 && ctx.NativeFormat == PixelFormat.GrayF32) ||
                               (ctx.Photometric == 2 && spp == 3 && ctx.NativeFormat == PixelFormat.RgbF32) ||
                               (ctx.Photometric == 2 && ctx.HasAlpha && spp == 4 && ctx.NativeFormat == PixelFormat.RgbaF32)))
        {
            srcRow[..(pixelCount * spp * 4)].CopyTo(dst);
            return;
        }

        for (int x = 0; x < pixelCount; x++)
        {
            int s = x * spp * 4;
            if (ctx.Photometric is 0 or 1)
            {
                float g = ReadSample32AsFloat(srcRow, s, be, isFloat);
                if (invF) g = 1f - g;
                if (ctx.HasAlpha)
                {
                    int d = x * 16;
                    float a = ReadSample32AsFloat(srcRow, s + (ctx.AlphaSampleIndex * 4), be, isFloat);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), a);
                }
                else
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(x * 4, 4), g);
                }
            }
            else if (ctx.Photometric == 2)
            {
                int d = x * (ctx.HasAlpha ? 16 : 12);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), ReadSample32AsFloat(srcRow, s, be, isFloat));
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), ReadSample32AsFloat(srcRow, s + 4, be, isFloat));
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), ReadSample32AsFloat(srcRow, s + 8, be, isFloat));
                if (ctx.HasAlpha)
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), ReadSample32AsFloat(srcRow, s + (ctx.AlphaSampleIndex * 4), be, isFloat));
            }
            else // CMYK 32-bit
            {
                float invK = 1f - ReadSample32AsFloat(srcRow, s + 12, be, isFloat);
                int d = x * (ctx.HasAlpha ? 16 : 12);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), (1f - ReadSample32AsFloat(srcRow, s, be, isFloat)) * invK);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), (1f - ReadSample32AsFloat(srcRow, s + 4, be, isFloat)) * invK);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), (1f - ReadSample32AsFloat(srcRow, s + 8, be, isFloat)) * invK);
                if (ctx.HasAlpha)
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), ReadSample32AsFloat(srcRow, s + (ctx.AlphaSampleIndex * 4), be, isFloat));
            }
        }
    }

    private static void ConvertPlanarRowToNative(byte[][] planeBufs, int rowOff, in DecodeContext ctx, int pixelCount, Span<byte> dst)
    {
        int bps = ctx.BitsPerSample;
        bool be = ctx.BigEndian;

        if (ctx.Photometric == 3)
        {
            ushort[] map = ctx.ColorMap!;
            int n = 1 << bps;
            int mask = n - 1;
            int dstBpp = ctx.HasAlpha ? 4 : 3;
            ReadOnlySpan<byte> idxPlane = planeBufs[0].AsSpan(rowOff);
            for (int x = 0; x < pixelCount; x++)
            {
                int idx = ReadSubByteSample(idxPlane, x, bps, mask);
                int d = x * dstBpp;
                dst[d] = ScaleU16ToByte(map[idx]);
                dst[d + 1] = ScaleU16ToByte(map[n + idx]);
                dst[d + 2] = ScaleU16ToByte(map[(2 * n) + idx]);
                if (ctx.HasAlpha)
                    dst[d + 3] = bps == 8 ? planeBufs[ctx.AlphaSampleIndex][rowOff + x] : (byte)255;
            }
            return;
        }

        if (bps == 1)
        {
            bool invert = ctx.Photometric == 0;
            bool isRgb = ctx.Photometric == 2 && ctx.SamplesPerPixel >= 3;
            ReadOnlySpan<byte> p0 = planeBufs[0].AsSpan(rowOff);
            ReadOnlySpan<byte> p1 = isRgb ? planeBufs[1].AsSpan(rowOff) : p0;
            ReadOnlySpan<byte> p2 = isRgb ? planeBufs[2].AsSpan(rowOff) : p0;
            ReadOnlySpan<byte> pA = ctx.HasAlpha ? planeBufs[ctx.AlphaSampleIndex].AsSpan(rowOff) : default;
            for (int x = 0; x < pixelCount; x++)
            {
                int byteIdx = x >> 3;
                int shift = 7 - (x & 7);
                int b0 = (p0[byteIdx] >> shift) & 1;
                byte v0 = (invert ? b0 == 0 : b0 != 0) ? (byte)255 : (byte)0;
                if (ctx.NativeFormat == PixelFormat.Gray8)
                {
                    dst[x] = v0;
                }
                else if (ctx.NativeFormat == PixelFormat.Rgb888)
                {
                    int d = x * 3;
                    dst[d] = v0;
                    dst[d + 1] = isRgb ? ((((p1[byteIdx] >> shift) & 1) != 0) ? (byte)255 : (byte)0) : v0;
                    dst[d + 2] = isRgb ? ((((p2[byteIdx] >> shift) & 1) != 0) ? (byte)255 : (byte)0) : v0;
                }
                else
                {
                    int d = x * 4;
                    dst[d] = v0;
                    dst[d + 1] = isRgb ? ((((p1[byteIdx] >> shift) & 1) != 0) ? (byte)255 : (byte)0) : v0;
                    dst[d + 2] = isRgb ? ((((p2[byteIdx] >> shift) & 1) != 0) ? (byte)255 : (byte)0) : v0;
                    dst[d + 3] = ctx.HasAlpha ? ((((pA[byteIdx] >> shift) & 1) != 0) ? (byte)255 : (byte)0) : (byte)255;
                }
            }
            return;
        }

        if (bps == 8)
        {
            bool invert = ctx.Photometric == 0;
            for (int x = 0; x < pixelCount; x++)
            {
                if (ctx.Photometric is 0 or 1)
                {
                    byte g = invert ? (byte)(255 - planeBufs[0][rowOff + x]) : planeBufs[0][rowOff + x];
                    if (ctx.HasAlpha)
                    {
                        int d = x * 4;
                        dst[d] = g; dst[d + 1] = g; dst[d + 2] = g; dst[d + 3] = planeBufs[ctx.AlphaSampleIndex][rowOff + x];
                    }
                    else
                    {
                        dst[x] = g;
                    }
                }
                else if (ctx.Photometric == 2)
                {
                    int d = x * (ctx.HasAlpha ? 4 : 3);
                    dst[d] = planeBufs[0][rowOff + x];
                    dst[d + 1] = planeBufs[1][rowOff + x];
                    dst[d + 2] = planeBufs[2][rowOff + x];
                    if (ctx.HasAlpha)
                        dst[d + 3] = planeBufs[ctx.AlphaSampleIndex][rowOff + x];
                }
                else // CMYK
                {
                    float invK = 1f - (planeBufs[3][rowOff + x] / 255f);
                    int d = x * (ctx.HasAlpha ? 4 : 3);
                    dst[d] = ToByte((1f - (planeBufs[0][rowOff + x] / 255f)) * invK);
                    dst[d + 1] = ToByte((1f - (planeBufs[1][rowOff + x] / 255f)) * invK);
                    dst[d + 2] = ToByte((1f - (planeBufs[2][rowOff + x] / 255f)) * invK);
                    if (ctx.HasAlpha)
                        dst[d + 3] = planeBufs[ctx.AlphaSampleIndex][rowOff + x];
                }
            }
            return;
        }

        if (bps == 16)
        {
            bool invert = ctx.Photometric == 0;
            for (int x = 0; x < pixelCount; x++)
            {
                int off = rowOff + (x * 2);
                if (ctx.Photometric is 0 or 1)
                {
                    ushort g = ReadU16(planeBufs[0], off, be);
                    if (invert) g = (ushort)(65535 - g);
                    if (ctx.HasAlpha)
                    {
                        int d = x * 8;
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), g);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), ReadU16(planeBufs[ctx.AlphaSampleIndex], off, be));
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(x * 2, 2), g);
                    }
                }
                else if (ctx.Photometric == 2)
                {
                    int d = x * (ctx.HasAlpha ? 8 : 6);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), ReadU16(planeBufs[0], off, be));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), ReadU16(planeBufs[1], off, be));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), ReadU16(planeBufs[2], off, be));
                    if (ctx.HasAlpha)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), ReadU16(planeBufs[ctx.AlphaSampleIndex], off, be));
                }
                else // CMYK
                {
                    float invK = 1f - (ReadU16(planeBufs[3], off, be) / 65535f);
                    int d = x * (ctx.HasAlpha ? 8 : 6);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d, 2), ToUInt16((1f - (ReadU16(planeBufs[0], off, be) / 65535f)) * invK));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 2, 2), ToUInt16((1f - (ReadU16(planeBufs[1], off, be) / 65535f)) * invK));
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 4, 2), ToUInt16((1f - (ReadU16(planeBufs[2], off, be) / 65535f)) * invK));
                    if (ctx.HasAlpha)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(d + 6, 2), ReadU16(planeBufs[ctx.AlphaSampleIndex], off, be));
                }
            }
            return;
        }

        // 32-bit
        bool isFloat = ctx.IsFloat;
        bool invF = ctx.Photometric == 0;
        for (int x = 0; x < pixelCount; x++)
        {
            int off = rowOff + (x * 4);
            if (ctx.Photometric is 0 or 1)
            {
                float g = ReadSample32AsFloat(planeBufs[0], off, be, isFloat);
                if (invF) g = 1f - g;
                if (ctx.HasAlpha)
                {
                    int d = x * 16;
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), ReadSample32AsFloat(planeBufs[ctx.AlphaSampleIndex], off, be, isFloat));
                }
                else
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(x * 4, 4), g);
                }
            }
            else if (ctx.Photometric == 2)
            {
                int d = x * (ctx.HasAlpha ? 16 : 12);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), ReadSample32AsFloat(planeBufs[0], off, be, isFloat));
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), ReadSample32AsFloat(planeBufs[1], off, be, isFloat));
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), ReadSample32AsFloat(planeBufs[2], off, be, isFloat));
                if (ctx.HasAlpha)
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), ReadSample32AsFloat(planeBufs[ctx.AlphaSampleIndex], off, be, isFloat));
            }
            else // CMYK
            {
                float invK = 1f - ReadSample32AsFloat(planeBufs[3], off, be, isFloat);
                int d = x * (ctx.HasAlpha ? 16 : 12);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d, 4), (1f - ReadSample32AsFloat(planeBufs[0], off, be, isFloat)) * invK);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 4, 4), (1f - ReadSample32AsFloat(planeBufs[1], off, be, isFloat)) * invK);
                BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 8, 4), (1f - ReadSample32AsFloat(planeBufs[2], off, be, isFloat)) * invK);
                if (ctx.HasAlpha)
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(d + 12, 4), ReadSample32AsFloat(planeBufs[ctx.AlphaSampleIndex], off, be, isFloat));
            }
        }
    }

    private static int ReadSubByteSample(ReadOnlySpan<byte> row, int sampleIndex, int bps, int mask)
    {
        if (bps == 8)
            return row[sampleIndex];
        int bitPos = sampleIndex * bps;
        int byteIdx = bitPos >> 3;
        int shift = 8 - bps - (bitPos & 7);
        return (row[byteIdx] >> shift) & mask;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> buf, int offset, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(offset, 2));

    private static float ReadSample32AsFloat(ReadOnlySpan<byte> buf, int offset, bool bigEndian, bool isFloat)
    {
        uint bits = bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
        return isFloat ? BitConverter.UInt32BitsToSingle(bits) : (bits * (1.0f / uint.MaxValue));
    }

    private static byte ScaleU16ToByte(ushort v) => (byte)((v + 128) / 257);
    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
    private static ushort ToUInt16(float v) => (ushort)Math.Clamp(MathF.Round(v * 65535f), 0f, 65535f);
}
