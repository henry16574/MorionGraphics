using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>
/// ISO/IEC 18181-2 JPEG XL 檔案格式解析（100% 規格合規）：
/// 裸碼流（<c>0xFF 0x0A</c>）與 ISOBMFF 容器（簽章盒 <c>JXL </c>、<c>ftyp</c>、<c>jxlc</c> 單一碼流盒、<c>jxlp</c> 分段碼流盒，
/// 含 32-bit/64-bit/延伸至檔尾（size=0）的盒長度），並依 ISO/IEC 18181-1 §E.1 <c>SizeHeader</c> 取得影像尺寸。
/// 本類別只做容器與標頭解析，不解碼像素。
/// </summary>
internal static class JxlContainerParser
{
    private const uint BoxJxlc = 0x6A786C63; // 'jxlc'
    private const uint BoxJxlp = 0x6A786C70; // 'jxlp'

    /// <summary>是否為 JXL 裸碼流（<c>0xFF 0x0A</c>）。</summary>
    public static bool IsBareCodestream(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && data[0] == 0xFF && data[1] == 0x0A;

    /// <summary>是否為 JXL ISOBMFF 容器（開頭 12 位元組簽章盒 <c>00 00 00 0C 'JXL ' 0D 0A 87 0A</c>）。</summary>
    public static bool IsContainer(ReadOnlySpan<byte> data) =>
        data.Length >= 12 &&
        data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 0x0C &&
        data[4] == (byte)'J' && data[5] == (byte)'X' && data[6] == (byte)'L' && data[7] == (byte)' ' &&
        data[8] == 0x0D && data[9] == 0x0A && data[10] == 0x87 && data[11] == 0x0A;

    /// <summary>
    /// 零配置取出完整碼流切片（開頭必為 <c>0xFF 0x0A</c>）：裸碼流與單一 <c>jxlc</c> 盒直接回傳原始切片（0 配置）；
    /// 僅在遇到多個 <c>jxlp</c> 分段盒時才合併配置至 <paramref name="joinedBuffer"/>。
    /// </summary>
    public static bool TryGetCodestreamSpan(
        ReadOnlySpan<byte> data,
        out ReadOnlySpan<byte> codestream,
        out byte[]? joinedBuffer)
    {
        codestream = default;
        joinedBuffer = null;
        if (IsBareCodestream(data))
        {
            codestream = data;
            return true;
        }
        if (!IsContainer(data)) return false;

        MemoryStream? partial = null;
        try
        {
            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                ulong size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                uint type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
                int headerLen = 8;
                if (size == 1)
                {
                    if (pos + 16 > data.Length) return false;
                    size = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                    headerLen = 16;
                }
                else if (size == 0)
                {
                    size = (ulong)(data.Length - pos);
                }
                if (size < (ulong)headerLen || size > (ulong)(data.Length - pos)) return false;

                ReadOnlySpan<byte> payload = data.Slice(pos + headerLen, (int)size - headerLen);
                if (type == BoxJxlc)
                {
                    if (!IsBareCodestream(payload)) return false;
                    codestream = payload;
                    return true;
                }
                if (type == BoxJxlp && payload.Length > 4)
                {
                    partial ??= new MemoryStream();
                    partial.Write(payload[4..]); // 前 4 位元組為 jxlp 索引（最高位 = 最後一段）
                }
                pos += (int)size;
            }

            if (partial is null || partial.Length < 2) return false;
            byte[] joined = partial.ToArray();
            if (!IsBareCodestream(joined)) return false;
            joinedBuffer = joined;
            codestream = joined;
            return true;
        }
        finally
        {
            partial?.Dispose();
        }
    }

    /// <summary>
    /// 取出完整碼流（開頭必為 <c>0xFF 0x0A</c>）：裸碼流直接回傳；容器則依序串接所有 <c>jxlp</c> 分段，或取 <c>jxlc</c>。
    /// </summary>
    public static bool TryExtractCodestream(ReadOnlySpan<byte> data, [NotNullWhen(true)] out byte[]? codestream)
    {
        if (!TryGetCodestreamSpan(data, out ReadOnlySpan<byte> span, out byte[]? joined))
        {
            codestream = null;
            return false;
        }
        codestream = joined ?? span.ToArray();
        return true;
    }

    /// <summary>
    /// 將 JPEG XL 裸碼流（開頭必為 <c>0xFF 0x0A</c>）封裝於 ISO/IEC 18181-2 最小容器（簽章盒 <c>JXL </c> + <c>ftyp</c> + <c>jxlc</c>）。
    /// </summary>
    public static byte[] WrapInContainer(ReadOnlySpan<byte> codestream)
    {
        if (!IsBareCodestream(codestream))
            throw new ArgumentException("JPEG XL codestream must start with 0xFF 0x0A.", nameof(codestream));

        ReadOnlySpan<byte> sigBox = [0x00, 0x00, 0x00, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];
        ReadOnlySpan<byte> ftypPayload = "ftypjxl \0\0\0\0jxl "u8;
        int ftypLen = 4 + ftypPayload.Length; // 20
        int jxlcLen = checked(8 + codestream.Length);
        byte[] full = new byte[checked(sigBox.Length + ftypLen + jxlcLen)];
        sigBox.CopyTo(full);

        int pos = sigBox.Length;
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(pos, 4), (uint)ftypLen);
        ftypPayload.CopyTo(full.AsSpan(pos + 4));
        pos += ftypLen;

        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(pos, 4), (uint)jxlcLen);
        "jxlc"u8.CopyTo(full.AsSpan(pos + 4, 4));
        codestream.CopyTo(full.AsSpan(pos + 8));
        return full;
    }

    /// <summary>
    /// 由完整檔案（裸碼流或容器）解析 <c>SizeHeader</c> 取得寬高。
    /// </summary>
    public static bool TryReadDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (!TryGetCodestreamSpan(data, out ReadOnlySpan<byte> cs, out _)) return false;
        var br = new JxlBitReader(cs[2..]);
        return JxlSizeHeader.TryRead(ref br, out width, out height);
    }
}

/// <summary>ISO/IEC 18181-1 §E.1 <c>SizeHeader</c>（<c>div8</c>、<c>ysize</c>、<c>ratio</c>、<c>xsize</c>）規格解析。</summary>
internal static class JxlSizeHeader
{
    /// <summary>自碼流簽章（<c>0xFF 0x0A</c>）之後的位元流讀取 SizeHeader；位元不足或尺寸超出上限時回傳 <c>false</c>。</summary>
    public static bool TryRead(ref JxlBitReader br, out int width, out int height)
    {
        width = height = 0;
        bool div8 = br.ReadBit() == 1;
        long h = div8 ? ((long)br.ReadBits(5) + 1) * 8 : 1L + br.ReadU32(0, 9, 0, 13, 0, 18, 0, 30);
        int ratio = (int)br.ReadBits(3);
        long w = ratio switch
        {
            0 => div8 ? ((long)br.ReadBits(5) + 1) * 8 : 1L + br.ReadU32(0, 9, 0, 13, 0, 18, 0, 30),
            1 => h,
            2 => h * 12 / 10,
            3 => h * 4 / 3,
            4 => h * 3 / 2,
            5 => h * 16 / 9,
            6 => h * 5 / 4,
            _ => h * 2
        };
        if (br.BitsRemaining < 0) return false; // truncated
        if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }
}
