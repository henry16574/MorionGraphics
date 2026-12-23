using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>
/// 支援 >2GB／>4GB 大檔之串流式 ISOBMFF（MP4 / AVIS）軌道解析器：
/// 使用 64-bit <c>largesize</c> 與 <c>stream.Seek</c> 直接跳過 <c>mdat</c> 媒體資料區塊，
/// 僅讀取輕量之 <c>ftyp</c> 與 <c>moov</c> box 並支援 <c>co64</c> 64 位元區塊偏移。
/// </summary>
public static class IsoBmffStreamTrackParser
{
    private const uint TagFtyp = 0x66747970; // 'ftyp'
    private const uint TagMoov = 0x6D6F6F76; // 'moov'
    private const uint TagMoof = 0x6D6F6F66; // 'moof'
    private const long MaxMoovBytes = 256L * 1024 * 1024; // 256 MB safety cap for metadata

    public static bool TryParse(Stream stream, [NotNullWhen(true)] out IsoBmffMovieInfo? movie)
    {
        ArgumentNullException.ThrowIfNull(stream);
        movie = null;
        if (!stream.CanRead || !stream.CanSeek) return false;

        long basePos = stream.Position;
        long totalLen = stream.Length;
        if (totalLen - basePos < 16) return false;

        bool hasFtyp = false;
        string majorBrand = string.Empty;
        var compatBrands = new List<string>();
        byte[]? moovBytes = null;
        List<(long MoofStart, byte[] Payload)>? moofs = null;
        Span<byte> hdr = stackalloc byte[16];

        long pos = basePos;
        while (pos + 8 <= totalLen)
        {
            stream.Position = pos;
            if (!ReadExact(stream, hdr[..8])) break;

            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(4, 4));
            int headerLen = 8;
            long boxSize;

            if (sz32 == 1)
            {
                if (pos + 16 > totalLen || !ReadExact(stream, hdr.Slice(8, 8))) return false;
                ulong sz64 = BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                if (sz64 > long.MaxValue) return false;
                boxSize = (long)sz64;
                headerLen = 16;
            }
            else if (sz32 == 0)
            {
                boxSize = totalLen - pos;
            }
            else
            {
                boxSize = sz32;
            }

            if (boxSize < headerLen || boxSize > totalLen - pos) return false;
            long payloadLen = boxSize - headerLen;

            if (tag == TagFtyp && !hasFtyp && payloadLen >= 4 && payloadLen <= 65536)
            {
                byte[] ftypBuf = new byte[payloadLen];
                if (!ReadExact(stream, ftypBuf)) return false;
                hasFtyp = true;
                majorBrand = Encoding.ASCII.GetString(ftypBuf, 0, 4);
                for (int off = 8; off + 4 <= ftypBuf.Length; off += 4)
                    compatBrands.Add(Encoding.ASCII.GetString(ftypBuf, off, 4));
            }
            else if (tag == TagMoov && moovBytes is null)
            {
                if (payloadLen <= 0 || payloadLen > MaxMoovBytes) return false;
                moovBytes = new byte[payloadLen];
                if (!ReadExact(stream, moovBytes)) return false;
            }
            else if (tag == TagMoof)
            {
                if (payloadLen <= 0 || payloadLen > MaxMoovBytes) return false;
                byte[] moofBuf = new byte[payloadLen];
                if (!ReadExact(stream, moofBuf)) return false;
                (moofs ??= []).Add((pos, moofBuf));
            }

            pos += boxSize;
        }

        if (!hasFtyp || moovBytes is null) return false;
        return IsoBmffTrackParser.TryParseMoovPayload(
            majorBrand, compatBrands, moovBytes, totalLen - basePos, basePos, out movie, moofs);
    }

    private static bool ReadExact(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst[total..]);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }
}
