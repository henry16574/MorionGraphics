using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// H.264 / HEVC MP4 長度前綴（AVCC/HVCC）與 Annex-B 起始碼雙向轉換與參數集組裝工具。
/// </summary>
internal static class CudaVideoBitstreamHelper
{
    private static ReadOnlySpan<byte> AnnexB3StartCode => [0, 0, 1];
    private static ReadOnlySpan<byte> AnnexB4StartCode => [0, 0, 0, 1];

    internal static bool StartsWithAnnexBStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) ||
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1);

    internal static byte[] ExtractParameterSetsAnnexB(string codecFourCc, ReadOnlySpan<byte> codecConfig, out int nalLengthSize)
    {
        nalLengthSize = 4;
        if (codecConfig.IsEmpty) return [];

        using var ms = new MemoryStream(codecConfig.Length + 32);
        if (codecFourCc == "avc1" && codecConfig.Length >= 7)
        {
            nalLengthSize = (codecConfig[4] & 0x03) + 1;
            int numSps = codecConfig[5] & 0x1F;
            int pos = 6;
            for (int i = 0; i < numSps && pos + 2 <= codecConfig.Length; i++)
            {
                int len = BinaryPrimitives.ReadUInt16BigEndian(codecConfig.Slice(pos, 2));
                pos += 2;
                if (len <= 0 || len > codecConfig.Length - pos) break;
                ms.Write(AnnexB4StartCode);
                ms.Write(codecConfig.Slice(pos, len));
                pos += len;
            }
            if (pos < codecConfig.Length)
            {
                int numPps = codecConfig[pos++];
                for (int i = 0; i < numPps && pos + 2 <= codecConfig.Length; i++)
                {
                    int len = BinaryPrimitives.ReadUInt16BigEndian(codecConfig.Slice(pos, 2));
                    pos += 2;
                    if (len <= 0 || len > codecConfig.Length - pos) break;
                    ms.Write(AnnexB4StartCode);
                    ms.Write(codecConfig.Slice(pos, len));
                    pos += len;
                }
            }
            return ms.ToArray();
        }

        if (codecFourCc == "hvc1" && codecConfig.Length >= 23)
        {
            nalLengthSize = (codecConfig[21] & 0x03) + 1;
            int numArrays = codecConfig[22];
            int pos = 23;
            for (int a = 0; a < numArrays && pos + 3 <= codecConfig.Length; a++)
            {
                pos++; // array_completeness | nal_unit_type
                int numNalus = BinaryPrimitives.ReadUInt16BigEndian(codecConfig.Slice(pos, 2));
                pos += 2;
                for (int n = 0; n < numNalus && pos + 2 <= codecConfig.Length; n++)
                {
                    int len = BinaryPrimitives.ReadUInt16BigEndian(codecConfig.Slice(pos, 2));
                    pos += 2;
                    if (len <= 0 || len > codecConfig.Length - pos) break;
                    ms.Write(AnnexB4StartCode);
                    ms.Write(codecConfig.Slice(pos, len));
                    pos += len;
                }
            }
            return ms.ToArray();
        }

        return [];
    }

    internal static int ConvertLengthPrefixedToAnnexBInto(
        ReadOnlySpan<byte> input,
        int nalLengthSize,
        Span<byte> output)
    {
        if (nalLengthSize is not (1 or 2 or 3 or 4)) nalLengthSize = 4;
        int srcPos = 0;
        int dstPos = 0;
        while (srcPos + nalLengthSize <= input.Length)
        {
            int nalLen = nalLengthSize switch
            {
                4 => (int)BinaryPrimitives.ReadUInt32BigEndian(input.Slice(srcPos, 4)),
                2 => BinaryPrimitives.ReadUInt16BigEndian(input.Slice(srcPos, 2)),
                1 => input[srcPos],
                _ => (input[srcPos] << 16) | (input[srcPos + 1] << 8) | input[srcPos + 2]
            };
            srcPos += nalLengthSize;
            if (nalLen <= 0 || nalLen > input.Length - srcPos) break;
            if (4 + nalLen > output.Length - dstPos) return -1;

            AnnexB4StartCode.CopyTo(output.Slice(dstPos, 4));
            dstPos += 4;
            input.Slice(srcPos, nalLen).CopyTo(output.Slice(dstPos, nalLen));
            dstPos += nalLen;
            srcPos += nalLen;
        }
        return dstPos;
    }

    internal static byte[] AnnexBToLengthPrefixed(ReadOnlySpan<byte> annexB, string codecFourCc, out bool isKeyFrame)
    {
        Span<(int Offset, int Length)> stackNalus = stackalloc (int Offset, int Length)[64];
        int count = FindAnnexBNalusInto(annexB, stackNalus);
        if (count >= 0)
            return BuildLengthPrefixed(annexB, stackNalus.Slice(0, count), codecFourCc, out isKeyFrame);

        int cap = 128;
        while (true)
        {
            (int Offset, int Length)[] rented = ArrayPool<(int Offset, int Length)>.Shared.Rent(cap);
            try
            {
                count = FindAnnexBNalusInto(annexB, rented);
                if (count >= 0)
                    return BuildLengthPrefixed(annexB, rented.AsSpan(0, count), codecFourCc, out isKeyFrame);
            }
            finally
            {
                ArrayPool<(int Offset, int Length)>.Shared.Return(rented);
            }
            if (cap > int.MaxValue / 2)
            {
                isKeyFrame = false;
                return annexB.ToArray();
            }
            cap *= 2;
        }
    }

    internal static byte[]? TryBuildCodecConfigFromAnnexB(ReadOnlySpan<byte> annexB, string codecFourCc)
    {
        if (codecFourCc == "avc1") return BuildAvcCFromAnnexB(annexB);
        if (codecFourCc == "hvc1") return BuildHvcCFromAnnexB(annexB);
        return null;
    }

    private static byte[]? BuildAvcCFromAnnexB(ReadOnlySpan<byte> annexB)
    {
        Span<(int Offset, int Length)> nalus = stackalloc (int Offset, int Length)[64];
        int count = FindAnnexBNalusInto(annexB, nalus);
        if (count <= 0) return null;

        ReadOnlySpan<byte> sps = default;
        ReadOnlySpan<byte> pps = default;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> nal = annexB.Slice(nalus[i].Offset, nalus[i].Length);
            if (nal.IsEmpty) continue;
            int type = nal[0] & 0x1F;
            if (type == 7 && sps.IsEmpty) sps = nal;
            else if (type == 8 && pps.IsEmpty) pps = nal;
        }

        if (sps.Length < 4 || pps.IsEmpty) return null;
        byte[] buf = new byte[11 + sps.Length + pps.Length];
        buf[0] = 1; // configurationVersion
        buf[1] = sps[1];
        buf[2] = sps[2];
        buf[3] = sps[3];
        buf[4] = 0xFF; // lengthSizeMinusOne = 3 (4 bytes)
        buf[5] = 0xE1; // numOfSequenceParameterSets = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)sps.Length);
        sps.CopyTo(buf.AsSpan(8));
        int pos = 8 + sps.Length;
        buf[pos++] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)pps.Length);
        pos += 2;
        pps.CopyTo(buf.AsSpan(pos));
        return buf;
    }

    private static byte[]? BuildHvcCFromAnnexB(ReadOnlySpan<byte> annexB)
    {
        Span<(int Offset, int Length)> nalus = stackalloc (int Offset, int Length)[64];
        int count = FindAnnexBNalusInto(annexB, nalus);
        if (count <= 0) return null;

        ReadOnlySpan<byte> vps = default;
        ReadOnlySpan<byte> sps = default;
        ReadOnlySpan<byte> pps = default;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> nal = annexB.Slice(nalus[i].Offset, nalus[i].Length);
            if (nal.Length < 2) continue;
            int type = (nal[0] >> 1) & 0x3F;
            if (type == 32 && vps.IsEmpty) vps = nal;
            else if (type == 33 && sps.IsEmpty) sps = nal;
            else if (type == 34 && pps.IsEmpty) pps = nal;
        }

        if (sps.IsEmpty || pps.IsEmpty) return null;
        int arrays = (vps.IsEmpty ? 0 : 1) + 2;
        int len = 23 + (arrays * 5) + vps.Length + sps.Length + pps.Length;
        byte[] buf = new byte[len];
        buf[0] = 1; // configurationVersion
        buf[21] = 0xFF; // lengthSizeMinusOne = 3
        buf[22] = (byte)arrays;
        int pos = 23;
        if (!vps.IsEmpty) pos = WriteHevcArray(buf, pos, 32, vps);
        pos = WriteHevcArray(buf, pos, 33, sps);
        _ = WriteHevcArray(buf, pos, 34, pps);
        return buf;
    }

    private static int WriteHevcArray(byte[] buf, int pos, byte nalType, ReadOnlySpan<byte> nal)
    {
        buf[pos++] = (byte)(0x80 | nalType);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), 1);
        pos += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)nal.Length);
        pos += 2;
        nal.CopyTo(buf.AsSpan(pos));
        return pos + nal.Length;
    }

    private static byte[] BuildLengthPrefixed(
        ReadOnlySpan<byte> annexB,
        ReadOnlySpan<(int Offset, int Length)> nalus,
        string codecFourCc,
        out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (nalus.IsEmpty) return annexB.ToArray();

        bool isAvc = codecFourCc == "avc1";
        bool isHevc = codecFourCc == "hvc1";
        long total = 0;
        for (int i = 0; i < nalus.Length; i++)
        {
            total += 4L + nalus[i].Length;
            byte first = annexB[nalus[i].Offset];
            if (isAvc && (first & 0x1F) == 5) isKeyFrame = true;
            else if (isHevc && ((first >> 1) & 0x3F) is >= 16 and <= 21) isKeyFrame = true;
        }

        byte[] output = GC.AllocateUninitializedArray<byte>(checked((int)total));
        int pos = 0;
        for (int i = 0; i < nalus.Length; i++)
        {
            var (off, len) = nalus[i];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(pos, 4), (uint)len);
            annexB.Slice(off, len).CopyTo(output.AsSpan(pos + 4));
            pos += 4 + len;
        }
        return output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindAnnexBNalusInto(ReadOnlySpan<byte> data, Span<(int Offset, int Length)> dst)
    {
        int count = 0;
        int searchPos = 0;
        int nalStart = -1;
        while (searchPos < data.Length)
        {
            int rel = data.Slice(searchPos).IndexOf(AnnexB3StartCode);
            if (rel < 0) break;
            int idx = searchPos + rel;
            int scOffset = rel > 0 && data[idx - 1] == 0 ? idx - 1 : idx;
            int scLen = scOffset < idx ? 4 : 3;
            if (nalStart >= 0 && scOffset > nalStart)
            {
                if (count >= dst.Length) return -1;
                dst[count++] = (nalStart, scOffset - nalStart);
            }
            searchPos = scOffset + scLen;
            nalStart = searchPos;
        }
        if (nalStart >= 0 && data.Length > nalStart)
        {
            if (count >= dst.Length) return -1;
            dst[count++] = (nalStart, data.Length - nalStart);
        }
        return count;
    }
}
