using System.Buffers.Binary;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>
/// 單一主影像（與可選 Alpha 輔助圖層）的零配置 ISOBMFF 檢視結構：直接持有原始位元組串流的 <see cref="ReadOnlySpan{T}"/> 切片，
/// 避免在標頭解析與拒絕外部 AV1/HEVC 位元串流時產生任何堆積配置或資料複製。
/// </summary>
internal ref struct IsoBmffView
{
    public uint MajorBrand;
    public uint PrimaryItemType;
    public bool IsGrid;
    public bool NeedsFullFallback;
    public int Width;
    public int Height;
    public ReadOnlySpan<byte> PrimaryBitstream;
    public ReadOnlySpan<byte> CodecConfig;
    public ReadOnlySpan<byte> AlphaBitstream;
    public ReadOnlySpan<byte> AlphaCodecConfig;
    public int RotationDegrees;
    public bool HasMirror;
    public int MirrorAxis;
    public bool HasClap;
    public int ClapWidth;
    public int ClapHeight;
    public int ClapHorizOff;
    public int ClapVertOff;
    public bool HasColr;
    public int MatrixCoefficients;
    public bool FullRange;
}

/// <summary>
/// 零配置 ISOBMFF（HEIF / AVIF）主項目快速解析器：
/// 直接以 32-bit FourCC 掃描 <c>ftyp</c> / <c>meta</c> / <c>pitm</c> / <c>iinf</c> / <c>iref</c> / <c>iprp</c> / <c>idat</c> / <c>iloc</c>，
/// 並對單一 Extent 的主影像與 Alpha 輔助圖層直接切片回傳；遇多 Extent 或超過 64 項 <c>ipco</c> 屬性時標記 <c>NeedsFullFallback</c> 交由完整解析器處理。
/// </summary>
internal static class IsoBmffFastView
{
    private const uint TagFtyp = 0x66747970; // 'ftyp'
    private const uint TagMeta = 0x6D657461; // 'meta'
    private const uint TagPitm = 0x7069746D; // 'pitm'
    private const uint TagIinf = 0x69696E66; // 'iinf'
    private const uint TagInfe = 0x696E6665; // 'infe'
    private const uint TagIref = 0x69726566; // 'iref'
    private const uint TagAuxl = 0x6175786C; // 'auxl'
    private const uint TagIprp = 0x69707270; // 'iprp'
    private const uint TagIpco = 0x6970636F; // 'ipco'
    private const uint TagIpma = 0x69706D61; // 'ipma'
    private const uint TagIdat = 0x69646174; // 'idat'
    private const uint TagIloc = 0x696C6F63; // 'iloc'
    private const uint TagIspe = 0x69737065; // 'ispe'
    private const uint TagAv1C = 0x61763143; // 'av1C'
    private const uint TagHvcC = 0x68766343; // 'hvcC'
    private const uint TagIrot = 0x69726F74; // 'irot'
    private const uint TagImir = 0x696D6972; // 'imir'
    private const uint TagClap = 0x636C6170; // 'clap'
    private const uint TagAuxC = 0x61757843; // 'auxC'
    private const uint TagGrid = 0x67726964; // 'grid'
    private const uint TagColr = 0x636F6C72; // 'colr'
    private const uint TagNclx = 0x6E636C78; // 'nclx'

    private const int MaxFastProperties = 64;
    private const int MaxAuxCandidates = 8;

    private readonly struct PropSlice(uint tag, int start, int length)
    {
        public readonly uint Tag = tag;
        public readonly int Start = start;
        public readonly int Length = length;
    }

    public static bool TryParsePrimary(ReadOnlySpan<byte> data, out IsoBmffView view)
    {
        view = default;
        if (data.Length < 12) return false;

        int ftypStart = -1, ftypLen = 0;
        int metaStart = -1, metaLen = 0;
        int pos = 0;
        while (TryReadBox(data, ref pos, data.Length, out uint tag, out int pStart, out int pLen))
        {
            if (tag == TagFtyp && ftypStart < 0)
            {
                ftypStart = pStart;
                ftypLen = pLen;
                if (metaStart >= 0) break;
            }
            else if (tag == TagMeta && metaStart < 0)
            {
                metaStart = pStart;
                metaLen = pLen;
                if (ftypStart >= 0) break;
            }
        }

        if (ftypStart < 0 || ftypLen < 4 || metaStart < 0 || metaLen < 4) return false;
        view.MajorBrand = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(ftypStart, 4));

        int pitmStart = -1, pitmLen = 0;
        int iinfStart = -1, iinfLen = 0;
        int irefStart = -1, irefLen = 0;
        int iprpStart = -1, iprpLen = 0;
        int idatStart = 0;
        int ilocStart = -1, ilocLen = 0;

        int metaPos = metaStart + 4;
        int metaEnd = metaStart + metaLen;
        while (TryReadBox(data, ref metaPos, metaEnd, out uint tag, out int pStart, out int pLen))
        {
            switch (tag)
            {
                case TagPitm when pitmStart < 0: pitmStart = pStart; pitmLen = pLen; break;
                case TagIinf when iinfStart < 0: iinfStart = pStart; iinfLen = pLen; break;
                case TagIref when irefStart < 0: irefStart = pStart; irefLen = pLen; break;
                case TagIprp when iprpStart < 0: iprpStart = pStart; iprpLen = pLen; break;
                case TagIdat when idatStart == 0: idatStart = pStart; break;
                case TagIloc when ilocStart < 0: ilocStart = pStart; ilocLen = pLen; break;
            }
        }

        ushort primaryId = 0;
        if (pitmStart >= 0 && pitmLen >= 6)
        {
            byte ver = data[pitmStart];
            primaryId = ver == 0
                ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pitmStart + 4, 2))
                : pitmLen >= 8
                    ? (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pitmStart + 4, 4))
                    : (ushort)0;
        }

        uint primaryType = 0;
        if (iinfStart >= 0 && iinfLen >= 6)
        {
            byte ver = data[iinfStart];
            int kidsOff = ver == 0 ? 6 : 8;
            if (kidsOff < iinfLen)
            {
                int iPos = iinfStart + kidsOff;
                int iEnd = iinfStart + iinfLen;
                while (TryReadBox(data, ref iPos, iEnd, out uint tag, out int pStart, out int pLen))
                {
                    if (tag != TagInfe || pLen < 8) continue;
                    byte iv = data[pStart];
                    ushort id = iv <= 2
                        ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pStart + 4, 2))
                        : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pStart + 4, 4));
                    int typeOff = iv <= 2 ? 8 : 10;
                    if (typeOff + 4 > pLen) continue;
                    uint itemType = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pStart + typeOff, 4));
                    if (primaryId == 0)
                    {
                        primaryId = id;
                        primaryType = itemType;
                        break;
                    }
                    if (id == primaryId)
                    {
                        primaryType = itemType;
                        break;
                    }
                }
            }
        }

        if (primaryId == 0) return false;
        view.PrimaryItemType = primaryType;
        view.IsGrid = primaryType == TagGrid;

        Span<ushort> auxCandidates = stackalloc ushort[MaxAuxCandidates];
        int auxCount = 0;
        if (irefStart >= 0 && irefLen >= 4)
        {
            byte ver = data[irefStart];
            int idSz = ver == 0 ? 2 : 4;
            int rPos = irefStart + 4;
            int rEnd = irefStart + irefLen;
            while (TryReadBox(data, ref rPos, rEnd, out uint tag, out int pStart, out int pLen))
            {
                if (tag != TagAuxl || pLen < (idSz * 2) + 2) continue;
                ushort from = idSz == 2
                    ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pStart, 2))
                    : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pStart, 4));
                ushort to = idSz == 2
                    ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pStart + 4, 2))
                    : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pStart + idSz + 2, 4));
                if (to != primaryId) continue;
                if (auxCount >= MaxAuxCandidates)
                {
                    view.NeedsFullFallback = true;
                    return false;
                }
                auxCandidates[auxCount++] = from;
            }
        }

        ushort alphaId = 0;
        if (iprpStart >= 0 && iprpLen > 0)
        {
            Span<PropSlice> props = stackalloc PropSlice[MaxFastProperties];
            int propCount = 0;
            int iprpPos = iprpStart;
            int iprpEnd = iprpStart + iprpLen;
            while (TryReadBox(data, ref iprpPos, iprpEnd, out uint tag, out int pStart, out int pLen))
            {
                if (tag != TagIpco) continue;
                int cPos = pStart;
                int cEnd = pStart + pLen;
                while (TryReadBox(data, ref cPos, cEnd, out uint pTag, out int ppStart, out int ppLen))
                {
                    if (propCount >= MaxFastProperties)
                    {
                        view.NeedsFullFallback = true;
                        return false;
                    }
                    props[propCount++] = new PropSlice(pTag, ppStart, ppLen);
                }
                break;
            }

            Span<int> auxCfgStart = stackalloc int[MaxAuxCandidates];
            Span<int> auxCfgLen = stackalloc int[MaxAuxCandidates];
            auxCfgLen.Clear();
            byte auxAlphaMask = 0;

            iprpPos = iprpStart;
            while (TryReadBox(data, ref iprpPos, iprpEnd, out uint tag, out int pStart, out int pLen))
            {
                if (tag != TagIpma || pLen < 8) continue;
                ScanIpma(data, pStart, pLen, primaryId, auxCandidates[..auxCount], props[..propCount],
                    ref view, auxCfgStart, auxCfgLen, ref auxAlphaMask);
            }

            if (auxCount > 0)
            {
                int chosenIdx = -1;
                for (int i = 0; i < auxCount; i++)
                {
                    if ((auxAlphaMask & (1 << i)) != 0)
                    {
                        chosenIdx = i;
                        break;
                    }
                }
                if (chosenIdx >= 0)
                {
                    alphaId = auxCandidates[chosenIdx];
                    if (auxCfgLen[chosenIdx] > 0)
                    {
                        view.AlphaCodecConfig = data.Slice(auxCfgStart[chosenIdx], auxCfgLen[chosenIdx]);
                    }
                }
            }
        }

        if (ilocStart < 0 || ilocLen < 8) return false;
        if (!TryScanIloc(data, ilocStart, ilocLen, idatStart, primaryId, alphaId, ref view))
        {
            return false;
        }

        if (view.IsGrid && (view.Width <= 0 || view.Height <= 0) &&
            IsoBmffGridHelper.TryParseImageGridDescriptor(view.PrimaryBitstream, out _, out _, out int gW, out int gH))
        {
            view.Width = gW;
            view.Height = gH;
        }

        return true;
    }

    private static void ScanIpma(
        ReadOnlySpan<byte> data,
        int ipmaStart,
        int ipmaLen,
        ushort primaryId,
        scoped ReadOnlySpan<ushort> auxCandidates,
        scoped ReadOnlySpan<PropSlice> props,
        ref IsoBmffView view,
        scoped Span<int> auxCfgStart,
        scoped Span<int> auxCfgLen,
        ref byte auxAlphaMask)
    {
        byte ver = data[ipmaStart];
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(ipmaStart, 4)) & 0x00FFFFFFu;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(ipmaStart + 4, 4));
        int pos = ipmaStart + 8;
        int end = ipmaStart + ipmaLen;
        int idSz = ver < 1 ? 2 : 4;
        int entrySz = (flags & 1) != 0 ? 2 : 1;

        for (uint i = 0; i < count && pos + idSz + 1 <= end; i++)
        {
            ushort id = idSz == 2
                ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2))
                : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += idSz;
            byte assocCnt = data[pos++];

            if (id == primaryId)
            {
                for (int a = 0; a < assocCnt && pos + entrySz <= end; a++)
                {
                    int oneBased = entrySz == 2
                        ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0x7FFF
                        : data[pos] & 0x7F;
                    pos += entrySz;
                    int idx = oneBased - 1;
                    if ((uint)idx >= (uint)props.Length) continue;
                    ref readonly PropSlice prop = ref props[idx];
                    switch (prop.Tag)
                    {
                        case TagIspe when prop.Length >= 12:
                            view.Width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(prop.Start + 4, 4));
                            view.Height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(prop.Start + 8, 4));
                            break;
                        case TagAv1C:
                        case TagHvcC:
                            view.CodecConfig = data.Slice(prop.Start, prop.Length);
                            break;
                        case TagIrot when prop.Length >= 1:
                            view.RotationDegrees = (data[prop.Start] & 3) * 90;
                            break;
                        case TagImir when prop.Length >= 1:
                            view.HasMirror = true;
                            view.MirrorAxis = data[prop.Start] & 1;
                            break;
                        case TagClap when prop.Length >= 32:
                            if (IsoBmffGridHelper.TryParseClap(data.Slice(prop.Start, prop.Length),
                                    out view.ClapWidth, out view.ClapHeight, out view.ClapHorizOff, out view.ClapVertOff))
                            {
                                view.HasClap = true;
                            }
                            break;
                        case TagColr when prop.Length >= 11 &&
                            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(prop.Start, 4)) == TagNclx:
                            view.HasColr = true;
                            view.MatrixCoefficients = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(prop.Start + 8, 2));
                            view.FullRange = (data[prop.Start + 10] & 0x80) != 0;
                            break;
                    }
                }
                continue;
            }

            int auxIdx = -1;
            for (int c = 0; c < auxCandidates.Length; c++)
            {
                if (auxCandidates[c] == id) { auxIdx = c; break; }
            }

            if (auxIdx < 0)
            {
                int skip = assocCnt * entrySz;
                if (pos + skip > end) break;
                pos += skip;
                continue;
            }

            for (int a = 0; a < assocCnt && pos + entrySz <= end; a++)
            {
                int oneBased = entrySz == 2
                    ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0x7FFF
                    : data[pos] & 0x7F;
                pos += entrySz;
                int idx = oneBased - 1;
                if ((uint)idx >= (uint)props.Length) continue;
                ref readonly PropSlice prop = ref props[idx];
                if (prop.Tag == TagAuxC && ContainsAsciiAlphaIgnoreCase(data.Slice(prop.Start, prop.Length)))
                {
                    auxAlphaMask |= (byte)(1 << auxIdx);
                }
                else if (prop.Tag is TagAv1C or TagHvcC)
                {
                    auxCfgStart[auxIdx] = prop.Start;
                    auxCfgLen[auxIdx] = prop.Length;
                }
            }
        }
    }

    private static bool TryScanIloc(
        ReadOnlySpan<byte> data,
        int ilocStart,
        int ilocLen,
        int idatStart,
        ushort primaryId,
        ushort alphaId,
        ref IsoBmffView view)
    {
        int end = ilocStart + ilocLen;
        byte ver = data[ilocStart];
        int offSz = data[ilocStart + 4] >> 4;
        int lenSz = data[ilocStart + 4] & 0xF;
        int baseSz = data[ilocStart + 5] >> 4;
        int idxSz = ver >= 1 ? data[ilocStart + 5] & 0xF : 0;
        int pos = ilocStart + 6;
        int idSz = ver < 2 ? 2 : 4;
        if (pos + idSz > end) return false;
        uint itemCount = ver < 2
            ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += idSz;

        int extentStride = idxSz + offSz + lenSz;
        bool foundPrimary = false;
        bool foundAlpha = false;

        for (uint i = 0; i < itemCount && pos + idSz + 2 <= end; i++)
        {
            ushort id = idSz == 2
                ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2))
                : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += idSz;

            byte method = 0;
            if (ver is 1 or 2)
            {
                if (pos + 2 > end) break;
                method = (byte)(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0xF);
                pos += 2;
            }
            if (pos + 2 + baseSz > end) break;
            pos += 2; // data_reference_index

            bool isPrimary = id == primaryId;
            bool isAlpha = alphaId != 0 && id == alphaId;
            if (!isPrimary && !isAlpha)
            {
                pos += baseSz;
                if (pos + 2 > end) break;
                ushort skipExt = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                pos += 2;
                long bytesToSkip = (long)skipExt * extentStride;
                if (pos + bytesToSkip > end) break;
                pos += (int)bytesToSkip;
                continue;
            }

            ulong baseOff = ReadSizedUInt(data, ref pos, baseSz, end);
            if (pos + 2 > end) break;
            ushort extCnt = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;

            int nonZeroExtents = 0;
            ulong singleOff = 0, singleLen = 0;
            for (int e = 0; e < extCnt && pos + extentStride <= end; e++)
            {
                _ = ReadSizedUInt(data, ref pos, idxSz, end);
                ulong eo = ReadSizedUInt(data, ref pos, offSz, end);
                ulong el = ReadSizedUInt(data, ref pos, lenSz, end);
                if (el > 0)
                {
                    nonZeroExtents++;
                    if (nonZeroExtents > 1)
                    {
                        view.NeedsFullFallback = true;
                        return false;
                    }
                    singleOff = eo;
                    singleLen = el;
                }
            }

            if (nonZeroExtents == 1 && singleLen <= 64_000_000)
            {
                ulong basePlusIdat = baseOff;
                bool okOff = true;
                if (method == 1)
                {
                    if ((ulong)idatStart > ulong.MaxValue - basePlusIdat) okOff = false;
                    else basePlusIdat += (ulong)idatStart;
                }
                if (okOff && singleOff <= ulong.MaxValue - basePlusIdat)
                {
                    ulong absOff = basePlusIdat + singleOff;
                    if (absOff <= (ulong)data.Length && singleLen <= (ulong)data.Length - absOff)
                    {
                        ReadOnlySpan<byte> slice = data.Slice((int)absOff, (int)singleLen);
                        if (isPrimary)
                        {
                            view.PrimaryBitstream = slice;
                            foundPrimary = true;
                        }
                        else
                        {
                            view.AlphaBitstream = slice;
                            foundAlpha = true;
                        }
                    }
                }
                else if (isPrimary)
                {
                    return false;
                }
            }
            else if (isPrimary)
            {
                return false;
            }

            if (foundPrimary && (alphaId == 0 || foundAlpha)) break;
        }

        return foundPrimary;
    }

    private static bool TryReadBox(
        ReadOnlySpan<byte> data, ref int pos, int end,
        out uint tag, out int payloadStart, out int payloadLen)
    {
        tag = 0;
        payloadStart = payloadLen = 0;
        if (pos + 8 > end) return false;
        uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        ulong sz = sz32 == 0 ? (ulong)(end - pos) : sz32;
        int hdr = 8;
        if (sz == 1 && pos + 16 <= end)
        {
            sz = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
            hdr = 16;
        }
        if (sz < (ulong)hdr || sz > (ulong)(end - pos)) return false;
        tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
        payloadStart = pos + hdr;
        payloadLen = (int)sz - hdr;
        pos += (int)sz;
        return true;
    }

    private static ulong ReadSizedUInt(ReadOnlySpan<byte> data, ref int pos, int bytes, int end)
    {
        if (bytes == 0 || pos + bytes > end) return 0;
        ulong v = 0;
        for (int i = 0; i < bytes; i++) v = (v << 8) | data[pos++];
        return v;
    }

    private static bool ContainsAsciiAlphaIgnoreCase(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 5; i++)
        {
            if ((span[i] | 0x20) == (byte)'a' &&
                (span[i + 1] | 0x20) == (byte)'l' &&
                (span[i + 2] | 0x20) == (byte)'p' &&
                (span[i + 3] | 0x20) == (byte)'h' &&
                (span[i + 4] | 0x20) == (byte)'a')
            {
                return true;
            }
        }
        ReadOnlySpan<byte> hevcAlpha = "urn:mpeg:hevc:2015:auxid:1"u8;
        if (span.Length > 4)
        {
            ReadOnlySpan<byte> urn = span[4..];
            int nul = urn.IndexOf((byte)0);
            if (nul >= 0) urn = urn[..nul];
            if (urn.Length == hevcAlpha.Length)
            {
                for (int i = 0; i < hevcAlpha.Length; i++)
                {
                    if ((urn[i] | 0x20) != hevcAlpha[i])
                        return false;
                }
                return true;
            }
        }
        return false;
    }
}
