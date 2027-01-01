using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Hardware.Video;

internal static unsafe partial class MediaFoundationVideoInterop
{
    private const int StackallocNaluThreshold = 64;
    private const int StackallocRbspThreshold = 1024;

    private static ReadOnlySpan<byte> AnnexB3StartCode => [0, 0, 1];
    private static ReadOnlySpan<byte> AnnexB4StartCode => [0, 0, 0, 1];

    public static bool StartsWithAnnexBStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) ||
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFindNextStartCode(
        ReadOnlySpan<byte> data, int searchStart, out int startCodeOffset, out int startCodeLen)
    {
        if (searchStart >= data.Length)
        {
            startCodeOffset = -1;
            startCodeLen = 0;
            return false;
        }

        int rel = data.Slice(searchStart).IndexOf(AnnexB3StartCode);
        if (rel < 0)
        {
            startCodeOffset = -1;
            startCodeLen = 0;
            return false;
        }

        int idx = searchStart + rel;
        if (rel > 0 && data[idx - 1] == 0)
        {
            startCodeOffset = idx - 1;
            startCodeLen = 4;
        }
        else
        {
            startCodeOffset = idx;
            startCodeLen = 3;
        }
        return true;
    }

    public static List<(int Offset, int Length)> FindAnnexBNalus(ReadOnlySpan<byte> data)
    {
        var nalus = new List<(int Offset, int Length)>(4);
        int searchPos = 0;
        int nalStart = -1;
        while (TryFindNextStartCode(data, searchPos, out int scOffset, out int scLen))
        {
            if (nalStart >= 0 && scOffset > nalStart)
                nalus.Add((nalStart, scOffset - nalStart));
            searchPos = scOffset + scLen;
            nalStart = searchPos;
        }

        if (nalStart >= 0 && data.Length > nalStart)
            nalus.Add((nalStart, data.Length - nalStart));
        return nalus;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int FindAnnexBNalusInto(ReadOnlySpan<byte> data, Span<(int Offset, int Length)> destination)
    {
        int count = 0;
        int searchPos = 0;
        int nalStart = -1;
        while (TryFindNextStartCode(data, searchPos, out int scOffset, out int scLen))
        {
            if (nalStart >= 0 && scOffset > nalStart)
            {
                if (count >= destination.Length)
                    return -1;
                destination[count++] = (nalStart, scOffset - nalStart);
            }
            searchPos = scOffset + scLen;
            nalStart = searchPos;
        }

        if (nalStart >= 0 && data.Length > nalStart)
        {
            if (count >= destination.Length)
                return -1;
            destination[count++] = (nalStart, data.Length - nalStart);
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] AnnexBToLengthPrefixed(ReadOnlySpan<byte> annexB, out bool isKeyFrame, string codecFourCc)
    {
        Span<(int Offset, int Length)> stackNalus = stackalloc (int Offset, int Length)[StackallocNaluThreshold];
        int count = FindAnnexBNalusInto(annexB, stackNalus);
        if (count >= 0)
            return BuildLengthPrefixedFromNalus(annexB, stackNalus.Slice(0, count), out isKeyFrame, codecFourCc);

        int capacity = StackallocNaluThreshold * 2;
        while (true)
        {
            (int Offset, int Length)[] pooled = ArrayPool<(int Offset, int Length)>.Shared.Rent(capacity);
            try
            {
                count = FindAnnexBNalusInto(annexB, pooled);
                if (count >= 0)
                    return BuildLengthPrefixedFromNalus(annexB, pooled.AsSpan(0, count), out isKeyFrame, codecFourCc);
            }
            finally
            {
                ArrayPool<(int Offset, int Length)>.Shared.Return(pooled);
            }

            if (capacity > int.MaxValue / 2)
            {
                isKeyFrame = false;
                return annexB.ToArray();
            }
            capacity *= 2;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static byte[] BuildLengthPrefixedFromNalus(
        ReadOnlySpan<byte> annexB,
        ReadOnlySpan<(int Offset, int Length)> nalus,
        out bool isKeyFrame,
        string codecFourCc)
    {
        isKeyFrame = false;
        if (nalus.IsEmpty)
            return annexB.ToArray();

        long total = 0;
        bool isAvc = codecFourCc == "avc1";
        bool isHevc = codecFourCc == "hvc1";
        for (int i = 0; i < nalus.Length; i++)
        {
            int nLen = nalus[i].Length;
            total += 4L + nLen;
            byte first = annexB[nalus[i].Offset];
            if (isAvc && (first & 0x1F) == 5)
            {
                isKeyFrame = true;
            }
            else if (isHevc)
            {
                int type = (first >> 1) & 0x3F;
                if (type is >= 16 and <= 21) isKeyFrame = true;
            }
        }

        if (total > int.MaxValue)
            throw new InvalidOperationException("Length-prefixed Annex-B output exceeds Int32.MaxValue bytes.");

        byte[] output = GC.AllocateUninitializedArray<byte>((int)total);
        int dstPos = 0;
        for (int i = 0; i < nalus.Length; i++)
        {
            var (offset, length) = nalus[i];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dstPos, 4), (uint)length);
            annexB.Slice(offset, length).CopyTo(output.AsSpan(dstPos + 4));
            dstPos += 4 + length;
        }
        return output;
    }

    public static byte[]? BuildAvcCFromAnnexB(ReadOnlySpan<byte> annexB)
    {
        ReadOnlySpan<byte> sps = default;
        ReadOnlySpan<byte> pps = default;
        int searchPos = 0;
        int nalStart = -1;
        while (TryFindNextStartCode(annexB, searchPos, out int scOffset, out int scLen))
        {
            if (nalStart >= 0 && scOffset > nalStart)
                CaptureAvcParamSet(annexB.Slice(nalStart, scOffset - nalStart), ref sps, ref pps);
            searchPos = scOffset + scLen;
            nalStart = searchPos;
        }
        if (nalStart >= 0 && annexB.Length > nalStart)
            CaptureAvcParamSet(annexB.Slice(nalStart), ref sps, ref pps);

        if (sps.IsEmpty || pps.IsEmpty || sps.Length > ushort.MaxValue || pps.Length > ushort.MaxValue)
            return null;

        byte[] avcC = GC.AllocateUninitializedArray<byte>(7 + 2 + sps.Length + 1 + 2 + pps.Length);
        int p = 0;
        avcC[p++] = 1; // configurationVersion
        avcC[p++] = sps[1]; // AVCProfileIndication
        avcC[p++] = sps[2]; // profile_compatibility
        avcC[p++] = sps[3]; // AVCLevelIndication
        avcC[p++] = 0xFF; // lengthSizeMinusOne = 3 (4 bytes)
        avcC[p++] = 0xE1; // numOfSequenceParameterSets = 1
        BinaryPrimitives.WriteUInt16BigEndian(avcC.AsSpan(p, 2), (ushort)sps.Length); p += 2;
        sps.CopyTo(avcC.AsSpan(p)); p += sps.Length;
        avcC[p++] = 1; // numOfPictureParameterSets = 1
        BinaryPrimitives.WriteUInt16BigEndian(avcC.AsSpan(p, 2), (ushort)pps.Length); p += 2;
        pps.CopyTo(avcC.AsSpan(p));
        return avcC;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CaptureAvcParamSet(ReadOnlySpan<byte> nalu, ref ReadOnlySpan<byte> sps, ref ReadOnlySpan<byte> pps)
    {
        int type = nalu[0] & 0x1F;
        if (type == 7 && sps.IsEmpty && nalu.Length >= 4) sps = nalu;
        else if (type == 8 && pps.IsEmpty && nalu.Length >= 1) pps = nalu;
    }

    public static byte[]? BuildHvcCFromAnnexB(ReadOnlySpan<byte> annexB)
    {
        if (!TryComputeHvcCParts(annexB, out ReadOnlySpan<byte> vps, out ReadOnlySpan<byte> sps, out ReadOnlySpan<byte> pps, out int totalLen))
            return null;

        byte[] hvcC = GC.AllocateUninitializedArray<byte>(totalLen);
        return TryBuildHvcCFromPartsInto(vps, sps, pps, hvcC, out int written) && written == totalLen ? hvcC : null;
    }

    public static bool TryBuildHvcCFromAnnexBInto(ReadOnlySpan<byte> annexB, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (!TryComputeHvcCParts(annexB, out ReadOnlySpan<byte> vps, out ReadOnlySpan<byte> sps, out ReadOnlySpan<byte> pps, out int totalLen))
            return false;
        if (destination.Length < totalLen)
            return false;
        return TryBuildHvcCFromPartsInto(vps, sps, pps, destination, out bytesWritten);
    }

    private static bool TryComputeHvcCParts(
        ReadOnlySpan<byte> annexB,
        out ReadOnlySpan<byte> vps,
        out ReadOnlySpan<byte> sps,
        out ReadOnlySpan<byte> pps,
        out int totalLen)
    {
        vps = default;
        sps = default;
        pps = default;
        totalLen = 0;

        int searchPos = 0;
        int nalStart = -1;
        while (TryFindNextStartCode(annexB, searchPos, out int scOffset, out int scLen))
        {
            if (nalStart >= 0 && scOffset > nalStart)
                CaptureHevcParamSet(annexB.Slice(nalStart, scOffset - nalStart), ref vps, ref sps, ref pps);
            searchPos = scOffset + scLen;
            nalStart = searchPos;
        }
        if (nalStart >= 0 && annexB.Length > nalStart)
            CaptureHevcParamSet(annexB.Slice(nalStart), ref vps, ref sps, ref pps);

        if (sps.IsEmpty || pps.IsEmpty || sps.Length > ushort.MaxValue || pps.Length > ushort.MaxValue || vps.Length > ushort.MaxValue)
            return false;

        int len = 23;
        if (!vps.IsEmpty) len += 5 + vps.Length;
        len += 5 + sps.Length;
        len += 5 + pps.Length;
        totalLen = len;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CaptureHevcParamSet(
        ReadOnlySpan<byte> nalu,
        ref ReadOnlySpan<byte> vps,
        ref ReadOnlySpan<byte> sps,
        ref ReadOnlySpan<byte> pps)
    {
        if (nalu.Length < 2) return;
        int type = (nalu[0] >> 1) & 0x3F;
        if (type == 32 && vps.IsEmpty) vps = nalu;
        else if (type == 33 && sps.IsEmpty) sps = nalu;
        else if (type == 34 && pps.IsEmpty) pps = nalu;
    }

    private static bool TryBuildHvcCFromPartsInto(
        ReadOnlySpan<byte> vps,
        ReadOnlySpan<byte> sps,
        ReadOnlySpan<byte> pps,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        ReadOnlySpan<byte> spsBody = sps.Slice(2);
        byte[]? pooledRbsp = null;
        try
        {
            Span<byte> rbspBuf = spsBody.Length <= StackallocRbspThreshold
                ? stackalloc byte[spsBody.Length]
                : (pooledRbsp = ArrayPool<byte>.Shared.Rent(spsBody.Length));
            int rbspLen = RemoveEmulationPreventionInto(spsBody, rbspBuf);
            if (rbspLen < 13)
                return false;

            ReadOnlySpan<byte> spsRbsp = rbspBuf.Slice(0, rbspLen);
            int maxSubLayers = (spsRbsp[0] >> 1) & 0x07;
            int nestingFlag = spsRbsp[0] & 0x01;
            int arrayCount = (!vps.IsEmpty ? 1 : 0) + 2;

            int p = 0;
            destination[p++] = 1; // configurationVersion
            spsRbsp.Slice(1, 12).CopyTo(destination.Slice(p)); p += 12; // general_profile_space..general_level_idc
            destination[p++] = 0xF0; destination[p++] = 0x00; // min_spatial_segmentation_idc
            destination[p++] = 0xFC; // parallelismType
            destination[p++] = 0xFD; // chromaFormat = 1 (4:2:0)
            destination[p++] = 0xF8; // bitDepthLumaMinus8 = 0
            destination[p++] = 0xF8; // bitDepthChromaMinus8 = 0
            destination[p++] = 0x00; destination[p++] = 0x00; // avgFrameRate
            destination[p++] = (byte)(((maxSubLayers + 1) << 3) | (nestingFlag << 2) | 0x03); // lengthSizeMinusOne = 3
            destination[p++] = (byte)arrayCount;

            if (!vps.IsEmpty)
                WriteHvcCArrayInto(destination, ref p, 32, vps);
            WriteHvcCArrayInto(destination, ref p, 33, sps);
            WriteHvcCArrayInto(destination, ref p, 34, pps);

            bytesWritten = p;
            return true;
        }
        finally
        {
            if (pooledRbsp is not null)
                ArrayPool<byte>.Shared.Return(pooledRbsp);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHvcCArrayInto(Span<byte> dst, ref int pos, byte nalType, ReadOnlySpan<byte> data)
    {
        dst[pos] = (byte)(0x80 | nalType);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(pos + 1, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(pos + 3, 2), (ushort)data.Length);
        data.CopyTo(dst.Slice(pos + 5));
        pos += 5 + data.Length;
    }

    private static int RemoveEmulationPreventionInto(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int w = 0;
        int zeros = 0;
        for (int i = 0; i < src.Length; i++)
        {
            byte b = src[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            dst[w++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return w;
    }

    public static byte[]? BuildAv1CFromObus(ReadOnlySpan<byte> obus)
    {
        int pos = 0;
        while (pos < obus.Length)
        {
            byte hdr = obus[pos];
            int obuType = (hdr >> 3) & 0x0F;
            bool hasExt = (hdr & 0x04) != 0;
            bool hasSize = (hdr & 0x02) != 0;
            int headerLen = hasExt ? 2 : 1;
            if (headerLen > obus.Length - pos) break;

            int payloadStart = pos + headerLen;
            int payloadLen;
            if (hasSize)
            {
                if (!TryReadLeb128(obus[payloadStart..], out ulong sizeVal, out int consumed)) break;
                payloadStart += consumed;
                payloadLen = (int)Math.Min(sizeVal, (ulong)(obus.Length - payloadStart));
            }
            else
            {
                payloadLen = obus.Length - payloadStart;
            }

            if (obuType == 1 && payloadLen >= 2) // OBU_SEQUENCE_HEADER
            {
                int totalObuLen = (payloadStart + payloadLen) - pos;
                byte[] av1C = GC.AllocateUninitializedArray<byte>(4 + totalObuLen);
                int seqProfile = (obus[payloadStart] >> 5) & 0x07;
                int seqLevelIdx0 = obus[payloadStart] & 0x1F;
                av1C[0] = 0x81; // marker=1, version=1
                av1C[1] = (byte)((seqProfile << 5) | seqLevelIdx0);
                av1C[2] = 0x0C; // 8-bit 4:2:0 default (subsampling_x=1, subsampling_y=1)
                av1C[3] = 0x00;
                obus.Slice(pos, totalObuLen).CopyTo(av1C.AsSpan(4));
                return av1C;
            }
            pos = payloadStart + payloadLen;
        }
        return null;
    }

    private static bool TryReadLeb128(ReadOnlySpan<byte> data, out ulong value, out int consumed)
    {
        value = 0;
        consumed = 0;
        for (int i = 0; i < 8 && i < data.Length; i++)
        {
            byte b = data[i];
            value |= (ulong)(b & 0x7F) << (i * 7);
            consumed++;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    public static byte[]? ExtractParameterSetsAnnexBFromCodecConfig(string codecFourCc, ReadOnlySpan<byte> config, out int nalLengthSize)
    {
        nalLengthSize = 4;
        if (config.IsEmpty) return null;

        config = UnwrapCodecConfigBox(config);
        if (StartsWithAnnexBStartCode(config))
            return config.ToArray();

        if (!TryComputeParameterSetsAnnexBLength(codecFourCc, config, out int totalLen, out nalLengthSize) || totalLen <= 0)
            return null;

        byte[] result = GC.AllocateUninitializedArray<byte>(totalLen);
        return TryExtractParameterSetsAnnexBInto(codecFourCc, config, result, out int written, out nalLengthSize) && written == totalLen
            ? result
            : null;
    }

    public static bool TryExtractParameterSetsAnnexBInto(
        string codecFourCc,
        ReadOnlySpan<byte> config,
        Span<byte> destination,
        out int bytesWritten,
        out int nalLengthSize)
    {
        bytesWritten = 0;
        nalLengthSize = 4;
        if (config.IsEmpty) return false;

        config = UnwrapCodecConfigBox(config);
        if (StartsWithAnnexBStartCode(config))
        {
            if (destination.Length < config.Length) return false;
            config.CopyTo(destination);
            bytesWritten = config.Length;
            return true;
        }

        int w = 0;
        if (codecFourCc == "avc1" && config.Length >= 7 && config[0] == 1)
        {
            nalLengthSize = (config[4] & 0x03) + 1;
            int p = 5;
            int numSps = config[p++] & 0x1F;
            for (int i = 0; i < numSps && p + 2 <= config.Length; i++)
            {
                int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                if (nLen > config.Length - p || 4 + nLen > destination.Length - w) return false;
                AnnexB4StartCode.CopyTo(destination.Slice(w)); w += 4;
                config.Slice(p, nLen).CopyTo(destination.Slice(w)); w += nLen;
                p += nLen;
            }
            if (p < config.Length)
            {
                int numPps = config[p++];
                for (int i = 0; i < numPps && p + 2 <= config.Length; i++)
                {
                    int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                    if (nLen > config.Length - p || 4 + nLen > destination.Length - w) return false;
                    AnnexB4StartCode.CopyTo(destination.Slice(w)); w += 4;
                    config.Slice(p, nLen).CopyTo(destination.Slice(w)); w += nLen;
                    p += nLen;
                }
            }
            bytesWritten = w;
            return w > 0;
        }

        if (codecFourCc == "hvc1" && config.Length >= 23 && config[0] == 1)
        {
            nalLengthSize = (config[21] & 0x03) + 1;
            int numArrays = config[22];
            int p = 23;
            for (int a = 0; a < numArrays && p + 3 <= config.Length; a++)
            {
                p++;
                int numNalus = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                for (int i = 0; i < numNalus && p + 2 <= config.Length; i++)
                {
                    int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                    if (nLen > config.Length - p || 4 + nLen > destination.Length - w) return false;
                    AnnexB4StartCode.CopyTo(destination.Slice(w)); w += 4;
                    config.Slice(p, nLen).CopyTo(destination.Slice(w)); w += nLen;
                    p += nLen;
                }
            }
            bytesWritten = w;
            return w > 0;
        }

        return false;
    }

    private static bool TryComputeParameterSetsAnnexBLength(
        string codecFourCc, ReadOnlySpan<byte> config, out int totalLen, out int nalLengthSize)
    {
        totalLen = 0;
        nalLengthSize = 4;
        long total = 0;

        if (codecFourCc == "avc1" && config.Length >= 7 && config[0] == 1)
        {
            nalLengthSize = (config[4] & 0x03) + 1;
            int p = 5;
            int numSps = config[p++] & 0x1F;
            for (int i = 0; i < numSps && p + 2 <= config.Length; i++)
            {
                int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                if (nLen > config.Length - p) return false;
                total += 4L + nLen;
                p += nLen;
            }
            if (p < config.Length)
            {
                int numPps = config[p++];
                for (int i = 0; i < numPps && p + 2 <= config.Length; i++)
                {
                    int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                    if (nLen > config.Length - p) return false;
                    total += 4L + nLen;
                    p += nLen;
                }
            }
            if (total <= 0 || total > int.MaxValue) return false;
            totalLen = (int)total;
            return true;
        }

        if (codecFourCc == "hvc1" && config.Length >= 23 && config[0] == 1)
        {
            nalLengthSize = (config[21] & 0x03) + 1;
            int numArrays = config[22];
            int p = 23;
            for (int a = 0; a < numArrays && p + 3 <= config.Length; a++)
            {
                p++;
                int numNalus = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                for (int i = 0; i < numNalus && p + 2 <= config.Length; i++)
                {
                    int nLen = BinaryPrimitives.ReadUInt16BigEndian(config.Slice(p, 2)); p += 2;
                    if (nLen > config.Length - p) return false;
                    total += 4L + nLen;
                    p += nLen;
                }
            }
            if (total <= 0 || total > int.MaxValue) return false;
            totalLen = (int)total;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> UnwrapCodecConfigBox(ReadOnlySpan<byte> config)
    {
        if (config.Length >= 8)
        {
            uint declared = BinaryPrimitives.ReadUInt32BigEndian(config[..4]);
            if (declared == (uint)config.Length &&
                (config.Slice(4, 4).SequenceEqual("avcC"u8) || config.Slice(4, 4).SequenceEqual("hvcC"u8)))
            {
                return config[8..];
            }
        }
        return config;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryComputeLengthPrefixedAnnexBLength(
        ReadOnlySpan<byte> packet, int nalLengthSize, ReadOnlySpan<byte> prefixParameterSets, out int totalLength)
    {
        long total;
        if (StartsWithAnnexBStartCode(packet))
        {
            total = (long)prefixParameterSets.Length + packet.Length;
            if (total > int.MaxValue)
            {
                totalLength = 0;
                return false;
            }
            totalLength = (int)total;
            return true;
        }

        if (nalLengthSize is not (1 or 2 or 4)) nalLengthSize = 4;
        total = prefixParameterSets.Length;
        int p = 0;
        while (nalLengthSize <= packet.Length - p)
        {
            uint nLen = nalLengthSize switch
            {
                1 => packet[p],
                2 => BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(p, 2)),
                _ => BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(p, 4))
            };
            p += nalLengthSize;
            if (nLen == 0 || nLen > (uint)(packet.Length - p))
                break;

            total += 4L + nLen;
            if (total > int.MaxValue)
            {
                totalLength = 0;
                return false;
            }
            p += (int)nLen;
        }

        totalLength = (int)total;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryLengthPrefixedToAnnexBInto(
        ReadOnlySpan<byte> packet,
        int nalLengthSize,
        ReadOnlySpan<byte> prefixParameterSets,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (StartsWithAnnexBStartCode(packet))
        {
            long req = (long)prefixParameterSets.Length + packet.Length;
            if (req > destination.Length) return false;
            if (!prefixParameterSets.IsEmpty)
                prefixParameterSets.CopyTo(destination);
            packet.CopyTo(destination.Slice(prefixParameterSets.Length));
            bytesWritten = (int)req;
            return true;
        }

        if (nalLengthSize is not (1 or 2 or 4)) nalLengthSize = 4;
        if (prefixParameterSets.Length > destination.Length) return false;

        int w = 0;
        if (!prefixParameterSets.IsEmpty)
        {
            prefixParameterSets.CopyTo(destination);
            w = prefixParameterSets.Length;
        }

        int p = 0;
        while (nalLengthSize <= packet.Length - p)
        {
            uint nLen = nalLengthSize switch
            {
                1 => packet[p],
                2 => BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(p, 2)),
                _ => BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(p, 4))
            };
            p += nalLengthSize;
            if (nLen == 0 || nLen > (uint)(packet.Length - p))
                break;

            if (4L + nLen > destination.Length - w)
                return false;

            AnnexB4StartCode.CopyTo(destination.Slice(w));
            w += 4;
            packet.Slice(p, (int)nLen).CopyTo(destination.Slice(w));
            w += (int)nLen;
            p += (int)nLen;
        }

        bytesWritten = w;
        return true;
    }

    public static byte[] LengthPrefixedToAnnexB(ReadOnlySpan<byte> packet, int nalLengthSize, ReadOnlySpan<byte> prefixParameterSets)
    {
        if (!TryComputeLengthPrefixedAnnexBLength(packet, nalLengthSize, prefixParameterSets, out int totalLen) || totalLen <= 0)
            return [];

        byte[] output = GC.AllocateUninitializedArray<byte>(totalLen);
        return TryLengthPrefixedToAnnexBInto(packet, nalLengthSize, prefixParameterSets, output, out int written) && written == totalLen
            ? output
            : output[..written];
    }
}
