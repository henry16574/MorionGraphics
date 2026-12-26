using System.Buffers.Binary;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>核心庫極輕量 PSD / PSB 零像素解碼標頭嗅探器（像素與圖層編解碼實作位於獨立 <c>Morion.Graphics.Codecs.Psd</c> 外掛）。</summary>
internal static class PsdHeaderProbe
{
    public static bool IsPsd(ReadOnlySpan<byte> data)
    {
        if (data.Length < 26 || !data[..4].SequenceEqual("8BPS"u8)) return false;
        ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (version is not (1 or 2)) return false;
        ushort channels = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        if (channels is < 1 or > 56) return false;
        uint height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(14, 4));
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(18, 4));
        uint maxDim = version == 2 ? 300_000u : 30_000u;
        if (height == 0 || width == 0 || height > maxDim || width > maxDim) return false;
        ushort depth = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(22, 2));
        return depth is 1 or 8 or 16 or 32;
    }

    public static bool TryReadImageHeader(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!IsPsd(data)) return false;

        bool isPsb = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2)) == 2;
        int channels = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        int height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(14, 4));
        int width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(18, 4));
        int depth = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(22, 2));
        ushort mode = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(24, 2));

        int pos = 26;
        if (pos + 4 > data.Length) return false;
        uint cmLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        if (cmLen > (uint)(data.Length - pos)) return false;
        pos += (int)cmLen;

        if (pos + 4 > data.Length) return false;
        uint resLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        if (resLen > (uint)(data.Length - pos)) return false;
        ParseResources(data.Slice(pos, (int)resLen), out ColorSpace cs, out int transIdx);
        pos += (int)resLen;

        bool negLayers = false;
        int lmField = isPsb ? 8 : 4;
        if (lmField + lmField + 2 <= data.Length - pos)
        {
            long lmLen = isPsb ? (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos, 8)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            long liLen = isPsb ? (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + lmField, 8)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + lmField, 4));
            if (lmLen > 0 && liLen >= 2)
                negLayers = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos + lmField + lmField, 2)) < 0;
        }

        info = BuildHeaderInfo(width, height, depth, mode, channels, negLayers, transIdx, cs);
        return true;
    }

    public static bool TryReadStreamHeader(Stream stream, long originPos, out ImageHeaderInfo info)
    {
        info = default;
        if (!stream.CanSeek) return false;
        try
        {
            stream.Position = originPos;
            Span<byte> hdr = stackalloc byte[30];
            if (stream.ReadAtLeast(hdr, 30, throwOnEndOfStream: false) < 30 || !IsPsd(hdr[..26]))
                return false;

            bool isPsb = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(4, 2)) == 2;
            int channels = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(12, 2));
            int height = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(14, 4));
            int width = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(18, 4));
            int depth = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(22, 2));
            ushort mode = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(24, 2));
            uint cmLen = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(26, 4));

            long pos = originPos + 30L;
            if (cmLen > stream.Length - pos) return false;
            pos += cmLen;
            ColorSpace cs = ColorSpace.Srgb;
            int transIdx = -1;
            Span<byte> b4 = stackalloc byte[4];
            if (pos + 4 <= stream.Length)
            {
                stream.Position = pos;
                if (stream.ReadAtLeast(b4, 4, throwOnEndOfStream: false) == 4)
                {
                    uint resLen = BinaryPrimitives.ReadUInt32BigEndian(b4);
                    pos += 4L;
                    if (resLen > stream.Length - pos) return false;
                    if (resLen > 0 && resLen <= 4 * 1024 * 1024)
                    {
                        byte[] rb = System.Buffers.ArrayPool<byte>.Shared.Rent((int)resLen);
                        try
                        {
                            if (stream.ReadAtLeast(rb.AsSpan(0, (int)resLen), (int)resLen, throwOnEndOfStream: false) == (int)resLen)
                                ParseResources(rb.AsSpan(0, (int)resLen), out cs, out transIdx);
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(rb);
                        }
                    }
                    pos += resLen;
                }
            }

            bool negLayers = false;
            int lmField = isPsb ? 8 : 4;
            int lmNeed = (lmField * 2) + 2;
            if (lmNeed <= stream.Length - pos)
            {
                stream.Position = pos;
                Span<byte> lmBuf = stackalloc byte[18];
                if (stream.ReadAtLeast(lmBuf[..lmNeed], lmNeed, throwOnEndOfStream: false) == lmNeed)
                {
                    long lmLen = isPsb ? (long)BinaryPrimitives.ReadUInt64BigEndian(lmBuf[..8]) : BinaryPrimitives.ReadUInt32BigEndian(lmBuf[..4]);
                    long liLen = isPsb ? (long)BinaryPrimitives.ReadUInt64BigEndian(lmBuf.Slice(lmField, 8)) : BinaryPrimitives.ReadUInt32BigEndian(lmBuf.Slice(lmField, 4));
                    if (lmLen > 0 && liLen >= 2)
                        negLayers = BinaryPrimitives.ReadInt16BigEndian(lmBuf.Slice(lmField * 2, 2)) < 0;
                }
            }

            info = BuildHeaderInfo(width, height, depth, mode, channels, negLayers, transIdx, cs);
            return true;
        }
        finally
        {
            stream.Position = originPos;
        }
    }

    private static ImageHeaderInfo BuildHeaderInfo(int w, int h, int depth, ushort mode, int ch, bool negLayers, int transIdx, ColorSpace cs)
    {
        bool hasAlpha = negLayers || (mode is 3 or 9 && ch >= 4) || (mode is 1 or 8 && ch >= 2) || (mode == 4 && ch >= 5) || (mode == 2 && transIdx >= 0);
        PixelFormat rec = depth == 32
            ? PixelFormat.RgbaF32
            : depth == 16
                ? (mode is 1 or 8 && !hasAlpha ? PixelFormat.Gray16 : PixelFormat.Rgba16161616)
                : (mode is 0 or 1 or 8 && !hasAlpha ? PixelFormat.Gray8 : PixelFormat.Rgba8888);

        return new ImageHeaderInfo(ImageFormat.Psd, w, h, depth, rec, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, EncodedOrigin.TopLeft, 1, cs, false, false);
    }

    private static void ParseResources(ReadOnlySpan<byte> res, out ColorSpace cs, out int transIdx)
    {
        cs = ColorSpace.Srgb;
        transIdx = -1;
        int p = 0;
        while (p + 10 <= res.Length && res.Slice(p, 4).SequenceEqual("8BIM"u8))
        {
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(res.Slice(p + 4, 2));
            int padName = ((1 + res[p + 6]) + 1) & ~1;
            int szPos = p + 6 + padName;
            if (szPos + 4 > res.Length) break;
            uint dLen = BinaryPrimitives.ReadUInt32BigEndian(res.Slice(szPos, 4));
            int dStart = szPos + 4;
            if (dLen > (uint)(res.Length - dStart)) break;
            ReadOnlySpan<byte> pl = res.Slice(dStart, (int)dLen);
            if (id == 0x040F && pl.Length > 0 && ColorSpace.TryFromIccProfile(pl, out ColorSpace? pcs) && pcs is not null)
                cs = pcs;
            else if (id == 0x0417 && pl.Length >= 2)
            {
                ushort idx = BinaryPrimitives.ReadUInt16BigEndian(pl[..2]);
                if (idx < 256) transIdx = idx;
            }
            p = dStart + (int)Math.Min((dLen + 1u) & ~1u, (uint)(res.Length - dStart));
        }
    }
}
