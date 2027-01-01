using System.Buffers.Binary;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>核心庫極輕量 JPEG 2000（.jp2 / .j2k）零像素解碼標頭嗅探器（編解碼實作位於獨立 <c>Morion.Graphics.Codecs.Jp2</c> 外掛）。</summary>
internal static class Jp2HeaderProbe
{
    private static ReadOnlySpan<byte> Jp2SignatureBox => [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];

    public static bool IsJp2Container(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[..12].SequenceEqual(Jp2SignatureBox);

    public static bool IsJ2kCodestream(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0xFF && data[1] == 0x4F && data[2] == 0xFF && data[3] == 0x51;

    public static bool IsJp2OrJ2k(ReadOnlySpan<byte> data) =>
        IsJp2Container(data) || IsJ2kCodestream(data);

    public static bool TryReadImageHeader(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (IsJ2kCodestream(data))
            return TryParseCodestreamSiz(data, out info);

        if (!IsJp2Container(data))
            return false;

        int pos = 12;
        bool hasIhdr = false;
        int width = 0, height = 0, numComp = 0, bpc = 8;
        bool hasAlpha = false;
        ColorSpace cs = ColorSpace.Srgb;

        while (pos <= data.Length - 8)
        {
            uint boxLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            ReadOnlySpan<byte> boxType = data.Slice(pos + 4, 4);
            long payloadStart = pos + 8L;
            long boxEnd;
            if (boxLen == 0)
            {
                boxEnd = data.Length;
            }
            else if (boxLen == 1)
            {
                if (pos > data.Length - 16) break;
                ulong extLen = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                if (extLen < 16 || extLen > (ulong)(data.Length - pos)) break;
                payloadStart = pos + 16L;
                boxEnd = pos + (long)extLen;
            }
            else if (boxLen >= 8 && boxLen <= (uint)(data.Length - pos))
            {
                boxEnd = pos + (long)boxLen;
            }
            else
            {
                break;
            }

            ReadOnlySpan<byte> payload = data.Slice((int)payloadStart, (int)(boxEnd - payloadStart));
            if (boxType.SequenceEqual("jp2h"u8))
            {
                ParseJp2HeaderSuperbox(payload, ref hasIhdr, ref width, ref height, ref numComp, ref bpc, ref hasAlpha, ref cs);
            }
            else if (boxType.SequenceEqual("jp2c"u8))
            {
                if (TryParseCodestreamSiz(payload, out ImageHeaderInfo sizInfo))
                {
                    if (!hasIhdr)
                    {
                        info = sizInfo with
                        {
                            ColorSpace = cs,
                            AlphaType = hasAlpha ? AlphaType.Unpremultiplied : sizInfo.AlphaType
                        };
                        return true;
                    }
                }
                break;
            }

            pos = (int)boxEnd;
        }

        if (!hasIhdr || width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount)
            return false;

        info = BuildHeaderInfo(width, height, numComp, bpc, hasAlpha, cs);
        return true;
    }

    private static void ParseJp2HeaderSuperbox(
        ReadOnlySpan<byte> superbox,
        ref bool hasIhdr,
        ref int width,
        ref int height,
        ref int numComp,
        ref int bpc,
        ref bool hasAlpha,
        ref ColorSpace cs)
    {
        int pos = 0;
        while (pos <= superbox.Length - 8)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(superbox.Slice(pos, 4));
            ReadOnlySpan<byte> type = superbox.Slice(pos + 4, 4);
            long payloadStart = pos + 8L;
            long end;
            if (len == 0)
            {
                end = superbox.Length;
            }
            else if (len == 1)
            {
                if (pos > superbox.Length - 16) break;
                ulong extLen = BinaryPrimitives.ReadUInt64BigEndian(superbox.Slice(pos + 8, 8));
                if (extLen < 16 || extLen > (ulong)(superbox.Length - pos)) break;
                payloadStart = pos + 16L;
                end = pos + (long)extLen;
            }
            else if (len >= 8 && len <= (uint)(superbox.Length - pos))
            {
                end = pos + (long)len;
            }
            else
            {
                break;
            }

            ReadOnlySpan<byte> pl = superbox.Slice((int)payloadStart, (int)(end - payloadStart));
            if (type.SequenceEqual("ihdr"u8) && pl.Length >= 14)
            {
                uint h = BinaryPrimitives.ReadUInt32BigEndian(pl[..4]);
                uint w = BinaryPrimitives.ReadUInt32BigEndian(pl.Slice(4, 4));
                ushort nc = BinaryPrimitives.ReadUInt16BigEndian(pl.Slice(8, 2));
                byte bpcRaw = pl[10];
                if (w > 0 && h > 0 && w <= int.MaxValue && h <= int.MaxValue && nc > 0 && bpcRaw != 0xFF)
                {
                    width = (int)w;
                    height = (int)h;
                    numComp = nc;
                    bpc = (bpcRaw & 0x7F) + 1;
                    hasIhdr = true;
                }
            }
            else if (type.SequenceEqual("colr"u8) && pl.Length >= 7)
            {
                byte meth = pl[0];
                if (meth == 1)
                {
                    _ = BinaryPrimitives.ReadUInt32BigEndian(pl.Slice(3, 4));
                    cs = ColorSpace.Srgb;
                }
                else if (meth == 2 && pl.Length > 3 && ColorSpace.TryFromIccProfile(pl[3..], out ColorSpace? parsed) && parsed is not null)
                {
                    cs = parsed;
                }
            }
            else if (type.SequenceEqual("cdef"u8) && pl.Length >= 2)
            {
                ushort count = BinaryPrimitives.ReadUInt16BigEndian(pl[..2]);
                int off = 2;
                for (int i = 0; i < count && off <= pl.Length - 6; i++, off += 6)
                {
                    ushort typ = BinaryPrimitives.ReadUInt16BigEndian(pl.Slice(off + 2, 2));
                    if (typ == 1) hasAlpha = true;
                }
            }

            pos = (int)end;
        }
    }

    private static bool TryParseCodestreamSiz(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!IsJ2kCodestream(data) || data.Length < 45)
            return false;

        int lsiz = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (lsiz < 38 || lsiz > data.Length - 4)
            return false;

        uint xsiz = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        uint ysiz = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
        uint xosiz = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4));
        uint yosiz = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
        ushort csiz = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(40, 2));

        if (csiz == 0 || lsiz < 38 + (csiz * 3) || data.Length < 42 + (csiz * 3))
            return false;
        if (xsiz <= xosiz || ysiz <= yosiz)
            return false;

        ulong w = xsiz - xosiz;
        ulong h = ysiz - yosiz;
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue || w * h > RgbaImage.MaxPixelCount)
            return false;

        int bpc = (data[42] & 0x7F) + 1;
        bool hasAlpha = csiz is 2 or 4;
        info = BuildHeaderInfo((int)w, (int)h, csiz, bpc, hasAlpha, ColorSpace.Srgb);
        return true;
    }

    private static ImageHeaderInfo BuildHeaderInfo(int width, int height, int numComp, int bpc, bool hasAlpha, ColorSpace cs)
    {
        bool effAlpha = hasAlpha || numComp is 2 or 4;
        PixelFormat recFmt = bpc > 8
            ? (numComp == 1 ? PixelFormat.Gray16 : (numComp == 3 && !effAlpha ? PixelFormat.Rgb161616 : PixelFormat.Rgba16161616))
            : (numComp == 1 ? PixelFormat.Gray8 : (numComp == 3 && !effAlpha ? PixelFormat.Rgb888 : PixelFormat.Rgba8888));

        return new ImageHeaderInfo(
            ImageFormat.Jpeg2000,
            width,
            height,
            Math.Clamp(bpc, 1, 32),
            recFmt,
            effAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            EncodedOrigin.TopLeft,
            1,
            cs,
            HasAnimation: false,
            IsProgressive: false);
    }
}
