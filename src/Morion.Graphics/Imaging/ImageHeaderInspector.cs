using System.Buffers.Binary;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Imaging;

/// <summary>零像素解碼之影像標頭中繼資訊快照。</summary>
public readonly record struct ImageHeaderInfo(
    ImageFormat Format,
    int Width,
    int Height,
    int BitsPerChannel,
    PixelFormat RecommendedFormat,
    AlphaType AlphaType,
    EncodedOrigin Origin,
    int FrameCount,
    ColorSpace ColorSpace,
    bool HasAnimation,
    bool IsProgressive);

/// <summary>
/// 全格式零像素解碼快速標頭解析器（支援 PNG/APNG、JPEG、WebP、BMP、GIF、ICO、WBMP、AVIF、HEIF、JXL、DNG、PSD、SVG）。
/// 僅掃描容器標頭／Chunk／Marker 並跳過像素資料，絕不觸發熵解碼、IDCT、LZW 或 ZLib 解壓。
/// </summary>
public static class ImageHeaderInspector
{
    public static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        ImageFormat fmt = ImageCodec.DetectFormat(data);
        if (fmt == ImageFormat.Unknown) return false;

        return fmt switch
        {
            ImageFormat.Png => TryReadPng(data, out info),
            ImageFormat.Jpeg => TryReadJpeg(data, out info),
            ImageFormat.WebP => TryReadWebP(data, out info),
            ImageFormat.Bmp => TryReadBmp(data, out info),
            ImageFormat.Gif => TryReadGif(data, out info),
            ImageFormat.Ico => TryReadIco(data, out info),
            ImageFormat.Wbmp => TryReadWbmp(data, out info),
            ImageFormat.Avif => TryReadIsoBmff(data, ImageFormat.Avif, out info),
            ImageFormat.Heif => TryReadIsoBmff(data, ImageFormat.Heif, out info),
            ImageFormat.Jxl => TryReadJxl(data, out info),
            ImageFormat.Dng => TryReadDng(data, out info),
            ImageFormat.Psd => PsdHeaderProbe.TryReadImageHeader(data, out info),
            ImageFormat.Tiff => TryReadTiff(data, out info),
            ImageFormat.Exr => TryReadExr(data, out info),
            ImageFormat.Hdr => TryReadHdr(data, out info),
            ImageFormat.Pnm => TryReadPnm(data, out info),
            ImageFormat.Jpeg2000 => Jp2HeaderProbe.TryReadImageHeader(data, out info),
            ImageFormat.Svg => TryReadSvg(data, out info),
            _ => false
        };
    }

    public static bool TryReadHeader(Stream stream, out ImageHeaderInfo info)
    {
        ArgumentNullException.ThrowIfNull(stream);
        info = default;
        if (!stream.CanRead) return false;

        long originPos = stream.CanSeek ? stream.Position : 0;
        byte[] prefix = new byte[Math.Min(65536, stream.CanSeek ? (int)Math.Min(65536L, Math.Max(0L, stream.Length - originPos)) : 65536)];
        int read = ReadUpTo(stream, prefix);
        if (stream.CanSeek) stream.Position = originPos;
        if (read == 0) return false;

        if (TryReadHeader(prefix.AsSpan(0, read), out info))
            return true;

        // 針對標頭後置或位於大型 mdat/APP 之後之可搜尋串流：依格式跳讀
        if (!stream.CanSeek) return false;
        ImageFormat fmt = ImageCodec.DetectFormat(prefix.AsSpan(0, read));
        if (fmt == ImageFormat.Jpeg)
            return TryReadJpegStream(stream, originPos, out info);
        if (fmt == ImageFormat.WebP)
            return TryReadWebPStream(stream, originPos, out info);
        if (fmt is ImageFormat.Avif or ImageFormat.Heif)
            return TryReadIsoBmffStream(stream, originPos, fmt, out info);
        if (fmt == ImageFormat.Psd)
            return PsdHeaderProbe.TryReadStreamHeader(stream, originPos, out info);
        return false;
    }

    private static bool TryReadPng(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 33 || !PngCodec.IsPng(data)) return false;

        int pos = 8, width = 0, height = 0, frameCount = 1;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool seenIhdr = false, hasTrns = false, hasAnim = false;
        ColorSpace cs = ColorSpace.Srgb;

        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            ReadOnlySpan<byte> type = data.Slice(pos + 4, 4);
            int start = pos + 8;
            if (len > int.MaxValue || (long)start + len + 4 > data.Length) break;
            ReadOnlySpan<byte> chunk = data.Slice(start, (int)len);

            if (type.SequenceEqual("IHDR"u8) && chunk.Length >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8];
                colorType = chunk[9];
                interlace = chunk[12];
                seenIhdr = true;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                hasTrns = true;
            }
            else if (type.SequenceEqual("sRGB"u8))
            {
                cs = ColorSpace.Srgb;
            }
            else if (type.SequenceEqual("iCCP"u8) && TryExtractIccp(chunk, out byte[]? icc) &&
                     ColorSpace.TryFromIccProfile(icc, out ColorSpace? parsed) && parsed is not null)
            {
                cs = parsed;
            }
            else if (type.SequenceEqual("acTL"u8) && chunk.Length >= 8)
            {
                hasAnim = true;
                frameCount = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(chunk[..4]));
            }
            else if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
            {
                break;
            }

            pos = start + (int)len + 4;
        }

        if (!seenIhdr || width <= 0 || height <= 0) return false;

        bool hasAlpha = colorType is 4 or 6 || hasTrns;
        bool isGray = colorType == 0 && !hasTrns;
        PixelFormat recFmt = bitDepth == 16
            ? (isGray ? PixelFormat.Gray16 : PixelFormat.Rgba16161616)
            : (isGray ? PixelFormat.Gray8 : PixelFormat.Rgba8888);

        info = new ImageHeaderInfo(
            ImageFormat.Png, width, height, Math.Max(1, (int)bitDepth), recFmt,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            EncodedOrigin.TopLeft, frameCount, cs, hasAnim, interlace == 1);
        return true;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;

        int pos = 2, width = 0, height = 0, bpc = 8;
        bool isProg = false, seenSof = false;
        EncodedOrigin origin = EncodedOrigin.TopLeft;
        SortedDictionary<int, byte[]>? iccChunks = null;
        int iccTotalExpected = 0;

        while (pos < data.Length)
        {
            if (data[pos] != 0xFF) { pos++; continue; }
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;

            byte marker = data[pos++];
            if (marker is 0xD9 or 0xDA) break; // EOI / SOS — never decode entropy!
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) continue;
            if (pos + 2 > data.Length) break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length) break;
            ReadOnlySpan<byte> seg = data.Slice(pos + 2, segLen - 2);
            pos += segLen;

            if (marker == 0xE1 && JpegDecoder.TryParseExifOrientation(seg, out EncodedOrigin ori))
            {
                origin = ori;
            }
            else if (marker == 0xE2 && seg.Length > 14 && seg[..12].SequenceEqual("ICC_PROFILE\0"u8))
            {
                int seq = seg[12];
                int count = seg[13];
                if (seq >= 1 && count >= 1 && count <= 255)
                {
                    iccChunks ??= new SortedDictionary<int, byte[]>();
                    iccTotalExpected = count;
                    iccChunks[seq] = seg[14..].ToArray();
                }
            }
            else if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 && seg.Length >= 6)
            {
                bpc = seg[0];
                height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
                isProg = marker == 0xC2;
                seenSof = width > 0 && height > 0;
            }
        }

        if (!seenSof) return false;
        ColorSpace cs = AssembleIccColorSpace(iccChunks, iccTotalExpected);
        PixelFormat recFmt = bpc > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888;
        info = new ImageHeaderInfo(
            ImageFormat.Jpeg, width, height, bpc, recFmt, AlphaType.Opaque,
            origin, 1, cs, false, isProg);
        return true;
    }

    private static bool TryReadJpegStream(Stream stream, long startPos, out ImageHeaderInfo info)
    {
        info = default;
        try
        {
            stream.Position = startPos;
            Span<byte> hdr = stackalloc byte[4];
            if (stream.Read(hdr[..2]) != 2 || hdr[0] != 0xFF || hdr[1] != 0xD8) return false;

            int width = 0, height = 0, bpc = 8;
            bool isProg = false, seenSof = false;
            EncodedOrigin origin = EncodedOrigin.TopLeft;
            SortedDictionary<int, byte[]>? iccChunks = null;
            int iccTotal = 0;

            while (stream.Position < stream.Length)
            {
                int b = stream.ReadByte();
                if (b < 0) break;
                if (b != 0xFF) continue;
                do { b = stream.ReadByte(); } while (b == 0xFF);
                if (b < 0 || b == 0xD9 || b == 0xDA) break;
                if (b == 0x00 || (b >= 0xD0 && b <= 0xD8)) continue;

                if (stream.Read(hdr[..2]) != 2) break;
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(hdr[..2]);
                if (segLen < 2) break;
                int payloadLen = segLen - 2;

                if (b is 0xE1 or 0xE2 or 0xC0 or 0xC1 or 0xC2 or 0xC3)
                {
                    byte[] seg = new byte[payloadLen];
                    if (ReadUpTo(stream, seg) != payloadLen) break;
                    if (b == 0xE1 && JpegDecoder.TryParseExifOrientation(seg, out EncodedOrigin ori)) origin = ori;
                    else if (b == 0xE2 && seg.Length > 14 && seg.AsSpan(0, 12).SequenceEqual("ICC_PROFILE\0"u8))
                    {
                        int seq = seg[12], cnt = seg[13];
                        if (seq >= 1 && cnt >= 1)
                        {
                            iccChunks ??= new SortedDictionary<int, byte[]>();
                            iccTotal = cnt;
                            iccChunks[seq] = seg[14..];
                        }
                    }
                    else if (b is 0xC0 or 0xC1 or 0xC2 or 0xC3 && seg.Length >= 6)
                    {
                        bpc = seg[0];
                        height = BinaryPrimitives.ReadUInt16BigEndian(seg.AsSpan(1, 2));
                        width = BinaryPrimitives.ReadUInt16BigEndian(seg.AsSpan(3, 2));
                        isProg = b == 0xC2;
                        seenSof = width > 0 && height > 0;
                    }
                }
                else
                {
                    stream.Seek(payloadLen, SeekOrigin.Current);
                }
            }

            if (!seenSof) return false;
            info = new ImageHeaderInfo(
                ImageFormat.Jpeg, width, height, bpc,
                bpc > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888,
                AlphaType.Opaque, origin, 1, AssembleIccColorSpace(iccChunks, iccTotal), false, isProg);
            return true;
        }
        finally
        {
            stream.Position = startPos;
        }
    }

    private static bool TryReadWebP(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!WebPDecoder.IsWebP(data)) return false;

        int pos = 12, width = 0, height = 0, animFrames = 0;
        bool hasAlpha = false, hasAnim = false;
        EncodedOrigin origin = EncodedOrigin.TopLeft;
        ColorSpace cs = ColorSpace.Srgb;

        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> tag = data.Slice(pos, 4);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int start = pos + 8;
            if ((long)start + len > data.Length) break;
            ReadOnlySpan<byte> chunk = data.Slice(start, (int)len);

            if (tag.SequenceEqual("VP8X"u8) && chunk.Length >= 10)
            {
                byte flags = chunk[0];
                hasAnim = (flags & 0x02) != 0;
                hasAlpha = (flags & 0x10) != 0;
                width = 1 + (chunk[4] | (chunk[5] << 8) | (chunk[6] << 16));
                height = 1 + (chunk[7] | (chunk[8] << 8) | (chunk[9] << 16));
            }
            else if (tag.SequenceEqual("VP8L"u8) && chunk.Length >= 5 && chunk[0] == 0x2F)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(1, 4));
                int ver = (int)((bits >> 29) & 0x7u);
                if (ver != 0) return false;
                if (width == 0 || height == 0)
                {
                    width = (int)(bits & 0x3FFFu) + 1;
                    height = (int)((bits >> 14) & 0x3FFFu) + 1;
                }
                if (((bits >> 28) & 1u) != 0) hasAlpha = true;
            }
            else if (tag.SequenceEqual("VP8 "u8) && chunk.Length >= 10)
            {
                if ((chunk[0] & 1) == 0 && chunk[3] == 0x9D && chunk[4] == 0x01 && chunk[5] == 0x2A)
                {
                    if (width == 0 || height == 0)
                    {
                        width = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(6, 2)) & 0x3FFF;
                        height = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(8, 2)) & 0x3FFF;
                    }
                }
                else if (width == 0 || height == 0)
                {
                    return false;
                }
            }
            else if (tag.SequenceEqual("ALPH"u8))
            {
                hasAlpha = true;
            }
            else if (tag.SequenceEqual("ANMF"u8))
            {
                animFrames++;
            }
            else if (tag.SequenceEqual("ICCP"u8) && ColorSpace.TryFromIccProfile(chunk, out ColorSpace? parsed) && parsed is not null)
            {
                cs = parsed;
            }
            else if (tag.SequenceEqual("EXIF"u8) && TryParseWebPExifOrigin(chunk, out EncodedOrigin ori))
            {
                origin = ori;
            }

            pos = start + (int)(len + (len & 1u));
        }

        if (width <= 0 || height <= 0) return false;
        info = new ImageHeaderInfo(
            ImageFormat.WebP, width, height, 8, PixelFormat.Rgba8888,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            origin, Math.Max(1, animFrames > 0 ? animFrames : 1), cs, hasAnim || animFrames > 0, false);
        return true;
    }

    private static bool TryReadWebPStream(Stream stream, long startPos, out ImageHeaderInfo info)
    {
        info = default;
        try
        {
            stream.Position = startPos;
            Span<byte> hdr = stackalloc byte[12];
            if (stream.Read(hdr) != 12 || !hdr[..4].SequenceEqual("RIFF"u8) || !hdr.Slice(8, 4).SequenceEqual("WEBP"u8))
                return false;

            int width = 0, height = 0, animFrames = 0;
            bool hasAlpha = false, hasAnim = false;
            EncodedOrigin origin = EncodedOrigin.TopLeft;
            ColorSpace cs = ColorSpace.Srgb;
            Span<byte> ch = stackalloc byte[8];
            Span<byte> pBuf = stackalloc byte[10];

            while (stream.Position + 8 <= stream.Length)
            {
                if (stream.Read(ch) != 8) break;
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(ch.Slice(4, 4));
                long payloadStart = stream.Position;
                long padded = len + (len & 1u);
                if (payloadStart + len > stream.Length) break;

                if (ch[..4].SequenceEqual("VP8X"u8) && len >= 10)
                {
                    Span<byte> p = pBuf[..10];
                    if (stream.Read(p) == 10)
                    {
                        hasAnim = (p[0] & 0x02) != 0;
                        hasAlpha = (p[0] & 0x10) != 0;
                        width = 1 + (p[4] | (p[5] << 8) | (p[6] << 16));
                        height = 1 + (p[7] | (p[8] << 8) | (p[9] << 16));
                    }
                }
                else if (ch[..4].SequenceEqual("VP8L"u8) && len >= 5)
                {
                    Span<byte> p = pBuf[..5];
                    if (stream.Read(p) == 5 && p[0] == 0x2F)
                    {
                        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(p[1..]);
                        if (((bits >> 29) & 0x7u) != 0) return false;
                        if (width == 0 || height == 0)
                        {
                            width = (int)(bits & 0x3FFFu) + 1;
                            height = (int)((bits >> 14) & 0x3FFFu) + 1;
                        }
                        if (((bits >> 28) & 1u) != 0) hasAlpha = true;
                    }
                }
                else if (ch[..4].SequenceEqual("VP8 "u8) && len >= 10)
                {
                    Span<byte> p = pBuf[..10];
                    if (stream.Read(p) == 10 && (p[0] & 1) == 0 && p[3] == 0x9D && p[4] == 0x01 && p[5] == 0x2A && (width == 0 || height == 0))
                    {
                        width = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(6, 2)) & 0x3FFF;
                        height = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(8, 2)) & 0x3FFF;
                    }
                }
                else if (ch[..4].SequenceEqual("ALPH"u8)) hasAlpha = true;
                else if (ch[..4].SequenceEqual("ANMF"u8)) animFrames++;
                else if (ch[..4].SequenceEqual("ICCP"u8) && len <= 1024 * 1024)
                {
                    byte[] icc = new byte[len];
                    if (ReadUpTo(stream, icc) == len && ColorSpace.TryFromIccProfile(icc, out ColorSpace? parsed) && parsed is not null)
                        cs = parsed;
                }
                else if (ch[..4].SequenceEqual("EXIF"u8) && len <= 262144)
                {
                    byte[] exif = new byte[len];
                    if (ReadUpTo(stream, exif) == len && TryParseWebPExifOrigin(exif, out EncodedOrigin ori))
                        origin = ori;
                }

                stream.Position = Math.Min(stream.Length, payloadStart + padded);
            }

            if (width <= 0 || height <= 0) return false;
            info = new ImageHeaderInfo(
                ImageFormat.WebP, width, height, 8, PixelFormat.Rgba8888,
                hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
                origin, Math.Max(1, animFrames > 0 ? animFrames : 1), cs, hasAnim || animFrames > 0, false);
            return true;
        }
        finally
        {
            stream.Position = startPos;
        }
    }

    private static bool TryReadBmp(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 26 || !BmpDecoder.IsBmp(data)) return false;
        int dib = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(14, 4));
        int w, rh;
        ushort bpp;
        if (dib == 12)
        {
            w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
            rh = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(24, 2));
        }
        else if (dib >= 40 && data.Length >= 30)
        {
            w = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            rh = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2));
        }
        else return false;

        int h = rh == int.MinValue ? 0 : Math.Abs(rh);
        if (w <= 0 || h <= 0) return false;
        bool hasAlpha = bpp == 32;
        info = new ImageHeaderInfo(
            ImageFormat.Bmp, w, h, 8, PixelFormat.Rgba8888,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            EncodedOrigin.TopLeft, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadGif(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 13 || !GifDecoder.IsGif(data)) return false;
        int w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        int h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
        if (w <= 0 || h <= 0) return false;

        byte packed = data[10];
        int pos = 13;
        if ((packed & 0x80) != 0) pos += (1 << ((packed & 0x07) + 1)) * 3;
        int frames = 0;
        bool hasTrans = false;

        while (pos < data.Length)
        {
            byte id = data[pos++];
            if (id == 0x3B) break;
            if (id == 0x21)
            {
                if (pos >= data.Length) break;
                byte label = data[pos++];
                if (label == 0xF9 && pos + 2 < data.Length && data[pos] >= 4 && (data[pos + 1] & 1) != 0)
                    hasTrans = true;
                while (pos < data.Length)
                {
                    byte sb = data[pos++];
                    if (sb == 0) break;
                    pos += sb;
                }
            }
            else if (id == 0x2C && pos + 9 <= data.Length)
            {
                frames++;
                byte imgPacked = data[pos + 8];
                pos += 9;
                if ((imgPacked & 0x80) != 0) pos += (1 << ((imgPacked & 0x07) + 1)) * 3;
                if (pos >= data.Length) break;
                pos++; // LZW minCodeSize
                while (pos < data.Length)
                {
                    byte sb = data[pos++];
                    if (sb == 0) break;
                    pos += sb;
                }
            }
            else break;
        }

        info = new ImageHeaderInfo(
            ImageFormat.Gif, w, h, 8, PixelFormat.Rgba8888,
            hasTrans ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            EncodedOrigin.TopLeft, Math.Max(1, frames), ColorSpace.Srgb, frames > 1, false);
        return true;
    }

    private static bool TryReadIco(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!IcoCodec.IsIco(data)) return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (6 + (count * 16) > data.Length) return false;
        int bestW = 0, bestH = 0, bestArea = -1;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + (i * 16);
            int w = data[e] == 0 ? 256 : data[e];
            int h = data[e + 1] == 0 ? 256 : data[e + 1];
            if (w * h > bestArea) { bestArea = w * h; bestW = w; bestH = h; }
        }
        if (bestW <= 0 || bestH <= 0) return false;
        info = new ImageHeaderInfo(
            ImageFormat.Ico, bestW, bestH, 8, PixelFormat.Rgba8888,
            AlphaType.Unpremultiplied, EncodedOrigin.TopLeft, count, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadWbmp(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 5 || data[0] != 0 || data[1] != 0) return false;
        int pos = 2;
        if (!ReadUintVar(data, ref pos, out int w) || !ReadUintVar(data, ref pos, out int h) || w <= 0 || h <= 0)
            return false;
        info = new ImageHeaderInfo(
            ImageFormat.Wbmp, w, h, 1, PixelFormat.Gray8,
            AlphaType.Opaque, EncodedOrigin.TopLeft, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadIsoBmff(ReadOnlySpan<byte> data, ImageFormat fmt, out ImageHeaderInfo info)
    {
        info = default;
        bool hasDims = NextGenImageCodec.TryParseIsoBmffDimensions(data, out int w, out int h);
        int frames = 1;
        bool hasAnim = false;
        if (IsoBmffTrackParser.TryParse(data, out IsoBmffMovieInfo? movie) &&
            movie.PrimaryVisualTrack is { Samples.Count: > 0 } track)
        {
            frames = track.Samples.Count;
            hasAnim = frames > 1;
            if (!hasDims && track.Width > 0 && track.Height > 0)
            {
                IsoBmffGridHelper.ComputeOutputSize(track.Width, track.Height, track.CleanAperture, track.RotationDegrees, out w, out h);
                hasDims = true;
            }
        }
        if (!hasDims || w <= 0 || h <= 0) return false;
        info = new ImageHeaderInfo(
            fmt, w, h, 8, PixelFormat.Rgba8888,
            AlphaType.Opaque, EncodedOrigin.TopLeft, frames, ColorSpace.Srgb, hasAnim, false);
        return true;
    }

    private static bool TryReadIsoBmffStream(Stream stream, long startPos, ImageFormat fmt, out ImageHeaderInfo info)
    {
        info = default;
        stream.Position = startPos;
        if (IsoBmffStreamTrackParser.TryParse(stream, out IsoBmffMovieInfo? movie) &&
            movie.PrimaryVisualTrack is { Samples.Count: > 0 } track)
        {
            IsoBmffGridHelper.ComputeOutputSize(track.Width, track.Height, track.CleanAperture, track.RotationDegrees, out int w, out int h);
            if (w > 0 && h > 0)
            {
                info = new ImageHeaderInfo(
                    fmt, w, h, 8, PixelFormat.Rgba8888,
                    movie.AlphaTrack is not null ? AlphaType.Unpremultiplied : AlphaType.Opaque,
                    EncodedOrigin.TopLeft, track.Samples.Count, ColorSpace.Srgb, track.Samples.Count > 1, false);
                stream.Position = startPos;
                return true;
            }
        }
        stream.Position = startPos;
        return false;
    }

    private static bool TryReadJxl(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!NextGenImageCodec.TryParseJxlDimensions(data, out int w, out int h) || w <= 0 || h <= 0)
            return false;
        info = new ImageHeaderInfo(
            ImageFormat.Jxl, w, h, 8, PixelFormat.Rgba8888,
            AlphaType.Opaque, EncodedOrigin.TopLeft, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadDng(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!DngContainerParser.TryParseHeaderInfo(data, out int w, out int h, out int bps, out EncodedOrigin ori))
            return false;
        info = new ImageHeaderInfo(
            ImageFormat.Dng, w, h, bps, bps > 8 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888,
            AlphaType.Opaque, ori, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadTiff(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (data.Length < 8) return false;
        bool be;
        if (data[0] == 'I' && data[1] == 'I') be = false;
        else if (data[0] == 'M' && data[1] == 'M') be = true;
        else return false;

        ushort magic = be ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2));
        bool bigTiff = magic == 43;
        if (!bigTiff && magic != 42) return false;
        if (bigTiff && data.Length < 16) return false;

        ulong firstIfd = bigTiff
            ? (be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(8, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(8, 8)))
            : (be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)));
        if (firstIfd == 0 || firstIfd >= (ulong)data.Length) return false;

        int width = 0, height = 0, bps = 8, spp = 1, photometric = 2, orientation = 1, sampleFmt = 1, extraSamples = 0;
        int pageCount = 0;
        ulong cur = firstIfd;
        Span<ulong> visited = stackalloc ulong[64];
        int visitedCount = 0;

        while (cur > 0 && cur < (ulong)data.Length && visitedCount < visited.Length)
        {
            bool seen = false;
            for (int v = 0; v < visitedCount; v++)
            {
                if (visited[v] == cur) { seen = true; break; }
            }
            if (seen) break;
            visited[visitedCount++] = cur;

            int entryOffset = (int)cur;
            ulong entryCount;
            int entrySize = bigTiff ? 20 : 12;
            if (bigTiff)
            {
                if (entryOffset > data.Length - 8) break;
                entryCount = be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(entryOffset, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(entryOffset, 8));
                entryOffset += 8;
            }
            else
            {
                if (entryOffset > data.Length - 2) break;
                entryCount = be ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(entryOffset, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(entryOffset, 2));
                entryOffset += 2;
            }

            if (entryCount > 4096) break;
            if (pageCount == 0)
            {
                for (ulong i = 0; i < entryCount && entryOffset <= data.Length - entrySize; i++, entryOffset += entrySize)
                {
                    ushort tag = be ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(entryOffset, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(entryOffset, 2));
                    ushort type = be ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(entryOffset + 2, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(entryOffset + 2, 2));
                    int countOff = entryOffset + 4;
                    int valOff = bigTiff ? entryOffset + 12 : entryOffset + 8;
                    ulong cnt = bigTiff
                        ? (be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(countOff, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(countOff, 8)))
                        : (be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(countOff, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(countOff, 4)));
                    if (cnt == 0) continue;
                    int val = ReadTiffScalarInt(data, valOff, type, cnt, bigTiff, be);
                    switch (tag)
                    {
                        case 0x0100: width = val; break;
                        case 0x0101: height = val; break;
                        case 0x0102: bps = val; break;
                        case 0x0106: photometric = val; break;
                        case 0x0112: orientation = val; break;
                        case 0x0115: spp = val; break;
                        case 0x0152: extraSamples = val; break;
                        case 0x0153: sampleFmt = val; break;
                    }
                }
            }
            else
            {
                long nextOff = (long)entryOffset + ((long)entryCount * entrySize);
                if (nextOff > int.MaxValue || nextOff > data.Length) break;
                entryOffset = (int)nextOff;
            }

            pageCount++;
            int ptrSize = bigTiff ? 8 : 4;
            if (entryOffset > data.Length - ptrSize) break;
            cur = bigTiff
                ? (be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(entryOffset, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(entryOffset, 8)))
                : (be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOffset, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(entryOffset, 4)));
        }

        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount) return false;
        bool isFloat = sampleFmt == 3;
        bool hasAlpha = extraSamples > 0 || spp is 2 or 4;
        bool isGray = photometric is 0 or 1 && spp <= 2;
        PixelFormat recFmt = isFloat
            ? (isGray && !hasAlpha ? PixelFormat.GrayF32 : (hasAlpha ? PixelFormat.RgbaF32 : PixelFormat.RgbF32))
            : (bps >= 16
                ? (isGray && !hasAlpha ? PixelFormat.Gray16 : (hasAlpha ? PixelFormat.Rgba16161616 : PixelFormat.Rgb161616))
                : (isGray && !hasAlpha ? PixelFormat.Gray8 : (hasAlpha ? PixelFormat.Rgba8888 : PixelFormat.Rgb888)));
        EncodedOrigin ori = orientation is >= 1 and <= 8 ? (EncodedOrigin)orientation : EncodedOrigin.TopLeft;
        AlphaType alpha = hasAlpha ? (extraSamples == 1 ? AlphaType.Premultiplied : AlphaType.Unpremultiplied) : AlphaType.Opaque;
        info = new ImageHeaderInfo(
            ImageFormat.Tiff, width, height, Math.Clamp(bps, 1, 32), recFmt,
            alpha, ori, Math.Max(1, pageCount), isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb, false, false);
        return true;
    }

    private static int ReadTiffScalarInt(ReadOnlySpan<byte> data, int valFieldOff, ushort type, ulong count, bool bigTiff, bool be)
    {
        int elemSz = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 16 or 17 or 18 => 8, _ => 4 };
        int inlineLimit = bigTiff ? 8 : 4;
        long total = (long)Math.Min(count, 64UL) * elemSz;
        int off = valFieldOff;
        if (total > inlineLimit)
        {
            ulong ptr = bigTiff
                ? (be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(valFieldOff, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(valFieldOff, 8)))
                : (be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(valFieldOff, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(valFieldOff, 4)));
            if (ptr >= (ulong)data.Length) return 0;
            off = (int)ptr;
        }
        if (off < 0 || elemSz > data.Length - off) return 0;
        return elemSz switch
        {
            1 => data[off],
            2 => be ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(off, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(off, 2)),
            8 => (int)Math.Min(int.MaxValue, be ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(off, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off, 8))),
            _ => (int)(be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(off, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4)))
        };
    }

    private static bool TryReadExr(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!ImageCodec.IsExr(data) || data.Length < 10) return false;
        uint versionField = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        const uint FlagLongNames = 0x00000400u;
        if ((versionField & 0x000000FFu) != 2u || (versionField & ~0x000000FFu & ~FlagLongNames) != 0u)
            return false;
        int pos = 8; // 4-byte magic + 4-byte version/flags
        int width = 0, height = 0, maxType = 1;
        bool hasAlpha = false, hasColor = false;

        while (pos < data.Length)
        {
            if (data[pos] == 0) break; // end of header
            int nameLen = data[pos..].IndexOf((byte)0);
            if (nameLen <= 0) return false;
            ReadOnlySpan<byte> name = data.Slice(pos, nameLen);
            pos += nameLen + 1;

            int typeLen = data[pos..].IndexOf((byte)0);
            if (typeLen <= 0) return false;
            pos += typeLen + 1;

            if (pos + 4 > data.Length) return false;
            int attrSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (attrSize < 0 || attrSize > data.Length - pos) return false;
            ReadOnlySpan<byte> val = data.Slice(pos, attrSize);
            pos += attrSize;

            if (name.SequenceEqual("dataWindow"u8) && val.Length == 16)
            {
                int xMin = BinaryPrimitives.ReadInt32LittleEndian(val[..4]);
                int yMin = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(4, 4));
                int xMax = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(8, 4));
                int yMax = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(12, 4));
                long w = (long)xMax - xMin + 1;
                long h = (long)yMax - yMin + 1;
                if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue || w * h > RgbaImage.MaxPixelCount)
                    return false;
                width = (int)w;
                height = (int)h;
            }
            else if (name.SequenceEqual("channels"u8))
            {
                int cPos = 0;
                while (cPos < val.Length && val[cPos] != 0)
                {
                    int cNameLen = val[cPos..].IndexOf((byte)0);
                    if (cNameLen <= 0 || cPos + cNameLen + 1 + 16 > val.Length) break;
                    ReadOnlySpan<byte> chName = val.Slice(cPos, cNameLen);
                    cPos += cNameLen + 1;
                    int pxType = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(cPos, 4));
                    if (pxType == 2) maxType = 2; // FLOAT
                    if (chName.SequenceEqual("A"u8)) hasAlpha = true;
                    if (chName.SequenceEqual("R"u8) || chName.SequenceEqual("G"u8) || chName.SequenceEqual("B"u8)) hasColor = true;
                    cPos += 16;
                }
            }
        }

        if (width <= 0 || height <= 0) return false;
        PixelFormat recFmt = maxType == 2
            ? (hasAlpha ? PixelFormat.RgbaF32 : (hasColor ? PixelFormat.RgbF32 : PixelFormat.GrayF32))
            : PixelFormat.RgbaF16;
        int bpc = maxType == 2 ? 32 : 16;
        info = new ImageHeaderInfo(
            ImageFormat.Exr, width, height, bpc, recFmt,
            hasAlpha ? AlphaType.Premultiplied : AlphaType.Opaque,
            EncodedOrigin.TopLeft, 1, ColorSpace.LinearSrgb, false, false);
        return true;
    }

    private static bool TryReadHdr(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!RadianceHdrCodec.TryParseHeader(data, out RadianceHdrCodec.HdrHeader h, out _))
            return false;
        info = new ImageHeaderInfo(
            ImageFormat.Hdr, h.Width, h.Height, 32, PixelFormat.RgbF32,
            AlphaType.Opaque, EncodedOrigin.TopLeft, 1, ColorSpace.LinearSrgb, false, false);
        return true;
    }

    private static bool TryReadPnm(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!PnmCodec.TryParseHeader(data, out PnmCodec.PnmHeader h, out _))
            return false;
        int bpc = h.MagicDigit is (byte)'1' or (byte)'4' ? 1 : (h.MaxVal > 255 ? 16 : 8);
        info = new ImageHeaderInfo(
            ImageFormat.Pnm, h.Width, h.Height, bpc, h.RecommendedFormat,
            h.AlphaType, EncodedOrigin.TopLeft, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryReadSvg(ReadOnlySpan<byte> data, out ImageHeaderInfo info)
    {
        info = default;
        if (!SvgInspector.TryParseMetadata(data, out SvgImageMetadata meta)) return false;
        info = new ImageHeaderInfo(
            ImageFormat.Svg, meta.WidthPx, meta.HeightPx, 8, PixelFormat.Rgba8888,
            AlphaType.Unpremultiplied, EncodedOrigin.TopLeft, 1, ColorSpace.Srgb, false, false);
        return true;
    }

    private static bool TryParseWebPExifOrigin(ReadOnlySpan<byte> exif, out EncodedOrigin origin)
    {
        origin = EncodedOrigin.TopLeft;
        if (exif.Length >= 14 && exif[..6].SequenceEqual("Exif\0\0"u8))
            return JpegDecoder.TryParseExifOrientation(exif, out origin);

        // 部分 WebP 編碼器省略 "Exif\0\0" 前綴，直接由 TIFF 標頭 (II/MM) 開始
        if (exif.Length >= 8 && ((exif[0] == 'I' && exif[1] == 'I') || (exif[0] == 'M' && exif[1] == 'M')))
        {
            byte[] wrapped = new byte[6 + exif.Length];
            "Exif\0\0"u8.CopyTo(wrapped);
            exif.CopyTo(wrapped.AsSpan(6));
            return JpegDecoder.TryParseExifOrientation(wrapped, out origin);
        }
        return false;
    }

    private static bool TryExtractIccp(ReadOnlySpan<byte> chunk, out byte[]? iccBytes)
    {
        iccBytes = null;
        int nul = chunk.IndexOf((byte)0);
        if (nul < 1 || nul + 2 >= chunk.Length || chunk[nul + 1] != 0) return false;
        const int MaxIccBytes = 4 * 1024 * 1024;
        try
        {
            using var ms = new MemoryStream(chunk[(nul + 2)..].ToArray());
            using var z = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (outMs.Length + n > MaxIccBytes) return false;
                outMs.Write(buf, 0, n);
            }
            iccBytes = outMs.ToArray();
            return iccBytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static ColorSpace AssembleIccColorSpace(SortedDictionary<int, byte[]>? chunks, int expected)
    {
        if (chunks is null || expected <= 0 || chunks.Count < expected) return ColorSpace.Srgb;
        int total = 0;
        foreach (byte[] c in chunks.Values) total += c.Length;
        byte[] icc = new byte[total];
        int off = 0;
        for (int i = 1; i <= expected; i++)
        {
            if (!chunks.TryGetValue(i, out byte[]? part)) return ColorSpace.Srgb;
            part.CopyTo(icc, off);
            off += part.Length;
        }
        return ColorSpace.TryFromIccProfile(icc, out ColorSpace? cs) && cs is not null ? cs : ColorSpace.Srgb;
    }

    private static bool ReadUintVar(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        value = 0;
        for (int i = 0; i < 5 && pos < data.Length; i++)
        {
            byte b = data[pos++];
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static int ReadUpTo(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
