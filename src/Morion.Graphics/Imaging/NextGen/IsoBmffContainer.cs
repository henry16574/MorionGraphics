using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Morion.Graphics.Imaging.NextGen;

public sealed class IsoBmffParsedItem
{
    public int Width { get; init; }
    public int Height { get; init; }
    public string MajorBrand { get; init; } = string.Empty;
    public string PrimaryItemType { get; init; } = string.Empty;
    public byte[] PrimaryBitstream { get; init; } = [];
    public byte[]? CodecConfig { get; init; }
    public byte[]? AlphaBitstream { get; init; }
    public byte[]? AlphaCodecConfig { get; init; }
    public int RotationDegrees { get; init; }
    public bool MirrorHorizontal { get; init; }
    public int? MirrorAxis { get; init; }
    public IsoBmffCleanAperture? CleanAperture { get; init; }
    public IsoBmffImageGrid? Grid { get; init; }
    public bool FullRange { get; init; } = true;
    public int MatrixCoefficients { get; init; } = 6;
    public bool HasColr { get; init; }
}

/// <summary>
/// 純託管 ISO/IEC 14496-12 / 23008-12 (ISOBMFF / HEIF / AVIF) 容器解析與封裝器（規格合規，已以 libavif / libheif 產生的真實檔案驗證）：
/// 支援 <c>pitm</c>、<c>iinf</c>、<c>iref</c> (<c>auxl</c> Alpha 輔助圖層 / <c>dimg</c> Grid 拼貼)、
/// <c>iprp/ipco/ipma</c> (<c>ispe/av1C/hvcC/irot/imir/clap/colr</c>) 與多 Extent <c>iloc/idat/mdat</c>。
/// 已知限制：item ID 僅取低 16 位元（超過 65535 個 item 的檔案不支援）、<c>infe</c> 僅解析 version 2/3、<c>iloc</c> construction_method 2（item 內偏移）未支援。
/// 此類別只解析容器，不解碼像素。
/// </summary>
public static class IsoBmffContainer
{
    private sealed record BoxEntry(string Tag, int PayloadStart, int PayloadLength);
    private sealed record IlocEntry(ushort ItemId, byte ConstructionMethod, ulong BaseOffset, List<(ulong Offset, ulong Length)> Extents);
    private sealed record PropertyEntry(string Tag, byte[] Payload);

    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IsoBmffParsedItem? item)
    {
        item = null;
        if (data.Length < 12) return false;
        List<BoxEntry> top = ReadBoxes(data, 0, data.Length);
        BoxEntry? ftyp = FindBox(top, "ftyp");
        BoxEntry? meta = FindBox(top, "meta");
        if (ftyp is null || meta is null || meta.PayloadLength < 4 || ftyp.PayloadLength < 4) return false;

        string major = Encoding.ASCII.GetString(data.Slice(ftyp.PayloadStart, 4));

        // meta is FullBox (+4)
        List<BoxEntry> metaKids = ReadBoxes(data, meta.PayloadStart + 4, meta.PayloadLength - 4);
        ushort primaryId = ParsePitm(data, FindBox(metaKids, "pitm"));
        Dictionary<ushort, string> itemTypes = ParseIinf(data, FindBox(metaKids, "iinf"));
        if (primaryId == 0 && itemTypes.Count > 0)
        {
            foreach (ushort k in itemTypes.Keys) { primaryId = k; break; }
        }
        if (primaryId == 0) return false;

        Dictionary<ushort, ushort> auxlToPrimary = ParseIrefAuxl(data, FindBox(metaKids, "iref"));
        Dictionary<ushort, List<ushort>> dimgRefs = ParseIrefDimg(data, FindBox(metaKids, "iref"));
        List<PropertyEntry> properties = [];
        Dictionary<ushort, List<int>> itemProps = new();
        BoxEntry? iprp = FindBox(metaKids, "iprp");
        if (iprp is not null)
        {
            List<BoxEntry> iprpKids = ReadBoxes(data, iprp.PayloadStart, iprp.PayloadLength);
            BoxEntry? ipco = FindBox(iprpKids, "ipco");
            if (ipco is not null)
            {
                foreach (BoxEntry p in ReadBoxes(data, ipco.PayloadStart, ipco.PayloadLength))
                    properties.Add(new PropertyEntry(p.Tag, data.Slice(p.PayloadStart, p.PayloadLength).ToArray()));
            }
            foreach (BoxEntry ipma in iprpKids)
            {
                if (ipma.Tag == "ipma") ParseIpma(data, ipma, itemProps);
            }
        }

        BoxEntry? idat = FindBox(metaKids, "idat");
        int idatStart = idat?.PayloadStart ?? 0;
        Dictionary<ushort, IlocEntry> ilocs = ParseIloc(data, FindBox(metaKids, "iloc"));

        if (!TryReadItemBytes(data, primaryId, ilocs, idatStart, out byte[]? primaryBytes)) return false;

        string primaryType = itemTypes.GetValueOrDefault(primaryId, "");
        IsoBmffImageGrid? grid = null;
        if (primaryType == "grid" &&
            IsoBmffGridHelper.TryParseImageGridDescriptor(primaryBytes, out int gRows, out int gCols, out int gW, out int gH) &&
            dimgRefs.TryGetValue(primaryId, out List<ushort>? tileIds))
        {
            grid = new IsoBmffImageGrid { Rows = gRows, Columns = gCols, OutputWidth = gW, OutputHeight = gH };
            foreach (ushort tid in tileIds)
            {
                if (!TryReadItemBytes(data, tid, ilocs, idatStart, out byte[]? tileBytes)) continue;
                ReadItemProps(tid, itemProps, properties, out int tW, out int tH, out byte[]? tCfg, out int tRot, out int? tMir, out _, out _, out _, out _);
                grid.AddTile(new IsoBmffGridTile(tid, tileBytes, tCfg, tRot, tMir, tW, tH));
            }
        }

        ushort alphaId = 0;
        foreach ((ushort fromId, ushort toId) in auxlToPrimary)
        {
            if (toId != primaryId) continue;
            if (HasAlphaAuxC(fromId, itemProps, properties)) { alphaId = fromId; break; }
        }

        byte[]? alphaBytes = null;
        if (alphaId != 0) _ = TryReadItemBytes(data, alphaId, ilocs, idatStart, out alphaBytes);

        ReadItemProps(primaryId, itemProps, properties, out int w, out int h, out byte[]? codecCfg,
            out int rot, out int? mirrorAxis, out IsoBmffCleanAperture? clap, out bool fullRange, out int mc, out bool hasColr);
        if (grid is not null && (w <= 0 || h <= 0))
        {
            w = grid.OutputWidth;
            h = grid.OutputHeight;
        }

        byte[]? alphaCfg = null;
        if (alphaId != 0)
            ReadItemProps(alphaId, itemProps, properties, out _, out _, out alphaCfg, out _, out _, out _, out _, out _, out _);

        item = new IsoBmffParsedItem
        {
            Width = w,
            Height = h,
            MajorBrand = major,
            PrimaryItemType = primaryType,
            PrimaryBitstream = primaryBytes,
            CodecConfig = codecCfg,
            AlphaBitstream = alphaBytes,
            AlphaCodecConfig = alphaCfg,
            RotationDegrees = rot,
            MirrorHorizontal = mirrorAxis == 1,
            MirrorAxis = mirrorAxis,
            CleanAperture = clap,
            Grid = grid,
            FullRange = fullRange,
            MatrixCoefficients = mc,
            HasColr = hasColr
        };
        return true;
    }

    private static void ReadItemProps(
        ushort itemId,
        Dictionary<ushort, List<int>> itemProps,
        List<PropertyEntry> properties,
        out int w, out int h, out byte[]? codecCfg, out int rot, out int? mirrorAxis,
        out IsoBmffCleanAperture? clap, out bool fullRange, out int mc, out bool hasColr)
    {
        w = h = rot = 0;
        mc = 6;
        mirrorAxis = null;
        clap = null;
        fullRange = true;
        hasColr = false;
        codecCfg = null;

        if (!itemProps.TryGetValue(itemId, out List<int>? pList)) return;
        foreach (int oneBased in pList)
        {
            int idx = oneBased - 1;
            if ((uint)idx >= (uint)properties.Count) continue;
            PropertyEntry prop = properties[idx];
            if (prop.Tag == "ispe" && prop.Payload.Length >= 12)
            {
                w = (int)BinaryPrimitives.ReadUInt32BigEndian(prop.Payload.AsSpan(4, 4));
                h = (int)BinaryPrimitives.ReadUInt32BigEndian(prop.Payload.AsSpan(8, 4));
            }
            else if (prop.Tag is "av1C" or "hvcC")
            {
                codecCfg = prop.Payload;
            }
            else if (prop.Tag == "irot" && prop.Payload.Length >= 1)
            {
                rot = (prop.Payload[0] & 3) * 90;
            }
            else if (prop.Tag == "imir" && prop.Payload.Length >= 1)
            {
                mirrorAxis = prop.Payload[0] & 1;
            }
            else if (prop.Tag == "clap")
            {
                clap = IsoBmffGridHelper.ParseClap(prop.Payload);
            }
            else if (prop.Tag == "colr" && prop.Payload.Length >= 11 &&
                     Encoding.ASCII.GetString(prop.Payload, 0, 4) == "nclx")
            {
                mc = BinaryPrimitives.ReadUInt16BigEndian(prop.Payload.AsSpan(8, 2));
                fullRange = (prop.Payload[10] & 0x80) != 0;
                hasColr = true;
            }
        }
    }

    public static byte[] BuildSingleItemContainer(
        string majorBrand,
        string compatBrand,
        string itemType,
        string configBoxTag,
        byte[] configPayload,
        int width,
        int height,
        byte[] primaryPayload,
        byte[]? alphaPayload = null,
        byte[]? alphaConfigPayload = null,
        bool writeNclxColr = false,
        ushort colorPrimaries = 1,
        ushort transferCharacteristics = 13,
        ushort matrixCoefficients = 6,
        bool fullRange = true)
    {
        byte[] ftyp = BuildBox("ftyp", ms =>
        {
            ms.Write(Encoding.ASCII.GetBytes(majorBrand.PadRight(4)[..4]));
            WriteU32(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes(majorBrand.PadRight(4)[..4]));
            ms.Write(Encoding.ASCII.GetBytes(compatBrand.PadRight(4)[..4]));
            ms.Write(Encoding.ASCII.GetBytes("miaf"));
        });

        bool hasAlpha = alphaPayload is { Length: > 0 };
        byte[] hdlr = BuildBox("hdlr", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes("pict"));
            ms.Write(new byte[12]);
            ms.WriteByte(0);
        });
        byte[] pitm = BuildBox("pitm", ms => { WriteU32(ms, 0); WriteU16(ms, 1); });

        byte[] infe1 = BuildBox("infe", ms =>
        {
            WriteU32(ms, 0x02000000u); WriteU16(ms, 1); WriteU16(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes(itemType.PadRight(4)[..4]));
            ms.Write("Image\0"u8);
        });
        byte[] iinf = BuildBox("iinf", ms =>
        {
            WriteU32(ms, 0);
            WriteU16(ms, (ushort)(hasAlpha ? 2 : 1));
            ms.Write(infe1);
            if (hasAlpha)
            {
                ms.Write(BuildBox("infe", m2 =>
                {
                    WriteU32(m2, 0x02000000u); m2.Write([0, 2, 0, 0]);
                    m2.Write(Encoding.ASCII.GetBytes(itemType.PadRight(4)[..4]));
                    m2.Write("Alpha\0"u8);
                }));
            }
        });

        byte[] iref = hasAlpha
            ? BuildBox("iref", ms =>
            {
                WriteU32(ms, 0);
                ms.Write(BuildBox("auxl", m2 => { WriteU16(m2, 2); WriteU16(m2, 1); WriteU16(m2, 1); }));
            })
            : [];

        byte[] ispe = BuildBox("ispe", ms => { WriteU32(ms, 0); WriteU32(ms, (uint)width); WriteU32(ms, (uint)height); });
        byte[] cfgBox = BuildBox(configBoxTag, ms => ms.Write(configPayload));
        byte[] pixi = BuildBox("pixi", ms => { WriteU32(ms, 0); ms.WriteByte(3); ms.Write([8, 8, 8]); });
        byte[] colr = writeNclxColr
            ? BuildBox("colr", ms =>
            {
                ms.Write("nclx"u8);
                WriteU16(ms, colorPrimaries);
                WriteU16(ms, transferCharacteristics);
                WriteU16(ms, matrixCoefficients);
                ms.WriteByte(fullRange ? (byte)0x80 : (byte)0x00);
            })
            : [];
        byte[] auxC = hasAlpha ? BuildBox("auxC", ms => { WriteU32(ms, 0); ms.Write("urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0"u8); }) : [];
        byte[] aCfgBox = hasAlpha ? BuildBox(configBoxTag, ms => ms.Write(alphaConfigPayload ?? configPayload)) : [];
        byte[] aPixi = hasAlpha ? BuildBox("pixi", ms => { WriteU32(ms, 0); ms.WriteByte(1); ms.WriteByte(8); }) : [];

        byte[] ipco = BuildBox("ipco", ms =>
        {
            ms.Write(ispe);
            ms.Write(cfgBox);
            ms.Write(pixi);
            if (writeNclxColr) ms.Write(colr);
            if (hasAlpha) { ms.Write(auxC); ms.Write(aCfgBox); ms.Write(aPixi); }
        });
        byte alphaBaseIdx = writeNclxColr ? (byte)5 : (byte)4;
        byte[] ipma = BuildBox("ipma", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, (uint)(hasAlpha ? 2 : 1));
            if (writeNclxColr)
            {
                WriteU16(ms, 1); ms.WriteByte(4);
                ms.WriteByte(0x81); ms.WriteByte(0x82); ms.WriteByte(3); ms.WriteByte(0x84);
            }
            else
            {
                WriteU16(ms, 1); ms.WriteByte(3);
                ms.WriteByte(0x81); ms.WriteByte(0x82); ms.WriteByte(3);
            }
            if (hasAlpha)
            {
                WriteU16(ms, 2); ms.WriteByte(4);
                ms.WriteByte(0x81); ms.WriteByte((byte)(0x80 | alphaBaseIdx));
                ms.WriteByte((byte)(0x80 | (alphaBaseIdx + 1))); ms.WriteByte((byte)(alphaBaseIdx + 2));
            }
        });
        byte[] iprp = BuildBox("iprp", ms => { ms.Write(ipco); ms.Write(ipma); });

        byte[] ilocPlaceholder = BuildIloc(hasAlpha, 0, primaryPayload.Length, 0, alphaPayload?.Length ?? 0);
        int metaLen = 12 + hdlr.Length + pitm.Length + iinf.Length + iref.Length + iprp.Length + ilocPlaceholder.Length;
        int mdatHeaderOff = ftyp.Length + metaLen;
        int pOff = mdatHeaderOff + 8;
        int aOff = pOff + primaryPayload.Length;
        byte[] iloc = BuildIloc(hasAlpha, (uint)pOff, primaryPayload.Length, (uint)aOff, alphaPayload?.Length ?? 0);

        byte[] meta = BuildBox("meta", ms =>
        {
            WriteU32(ms, 0);
            ms.Write(hdlr); ms.Write(pitm); ms.Write(iinf);
            if (hasAlpha) ms.Write(iref);
            ms.Write(iprp); ms.Write(iloc);
        });
        byte[] mdat = BuildBox("mdat", ms =>
        {
            ms.Write(primaryPayload);
            if (hasAlpha && alphaPayload is not null) ms.Write(alphaPayload);
        });

        byte[] all = new byte[ftyp.Length + meta.Length + mdat.Length];
        ftyp.CopyTo(all, 0);
        meta.CopyTo(all, ftyp.Length);
        mdat.CopyTo(all, ftyp.Length + meta.Length);
        return all;
    }

    public static byte[] BuildGridContainer(
        string majorBrand,
        string compatBrand,
        string tileItemType,
        string configBoxTag,
        byte[] configPayload,
        int rows,
        int cols,
        int tileWidth,
        int tileHeight,
        int outputWidth,
        int outputHeight,
        IReadOnlyList<byte[]> tilePayloads)
    {
        byte[] ftyp = BuildBox("ftyp", ms =>
        {
            ms.Write(Encoding.ASCII.GetBytes(majorBrand.PadRight(4)[..4]));
            WriteU32(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes(majorBrand.PadRight(4)[..4]));
            ms.Write(Encoding.ASCII.GetBytes(compatBrand.PadRight(4)[..4]));
            ms.Write(Encoding.ASCII.GetBytes("miaf"));
        });
        byte[] hdlr = BuildBox("hdlr", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes("pict"));
            ms.Write(new byte[12]); ms.WriteByte(0);
        });
        byte[] pitm = BuildBox("pitm", ms => { WriteU32(ms, 0); WriteU16(ms, 1); });

        int tileCount = tilePayloads.Count;
        byte[] iinf = BuildBox("iinf", ms =>
        {
            WriteU32(ms, 0);
            WriteU16(ms, (ushort)(1 + tileCount));
            ms.Write(BuildBox("infe", m2 =>
            {
                WriteU32(m2, 0x02000000u); WriteU16(m2, 1); WriteU16(m2, 0);
                m2.Write("grid"u8);
                m2.Write("Grid\0"u8);
            }));
            for (int t = 0; t < tileCount; t++)
            {
                ushort tid = (ushort)(2 + t);
                ms.Write(BuildBox("infe", m2 =>
                {
                    WriteU32(m2, 0x02000000u); WriteU16(m2, tid); WriteU16(m2, 0);
                    m2.Write(Encoding.ASCII.GetBytes(tileItemType.PadRight(4)[..4]));
                    m2.Write("Tile\0"u8);
                }));
            }
        });

        byte[] iref = BuildBox("iref", ms =>
        {
            WriteU32(ms, 0);
            ms.Write(BuildBox("dimg", m2 =>
            {
                WriteU16(m2, 1);
                WriteU16(m2, (ushort)tileCount);
                for (int t = 0; t < tileCount; t++) WriteU16(m2, (ushort)(2 + t));
            }));
        });

        byte[] ispeGrid = BuildBox("ispe", ms => { WriteU32(ms, 0); WriteU32(ms, (uint)outputWidth); WriteU32(ms, (uint)outputHeight); });
        byte[] ispeTile = BuildBox("ispe", ms => { WriteU32(ms, 0); WriteU32(ms, (uint)tileWidth); WriteU32(ms, (uint)tileHeight); });
        byte[] cfgBox = BuildBox(configBoxTag, ms => ms.Write(configPayload));
        byte[] ipco = BuildBox("ipco", ms => { ms.Write(ispeGrid); ms.Write(ispeTile); ms.Write(cfgBox); });
        byte[] ipma = BuildBox("ipma", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, (uint)(1 + tileCount));
            WriteU16(ms, 1); ms.WriteByte(1); ms.WriteByte(0x81); // grid -> ispeGrid
            for (int t = 0; t < tileCount; t++)
            {
                WriteU16(ms, (ushort)(2 + t)); ms.WriteByte(2); ms.WriteByte(0x82); ms.WriteByte(0x83);
            }
        });
        byte[] iprp = BuildBox("iprp", ms => { ms.Write(ipco); ms.Write(ipma); });

        byte[] gridDesc = [0, 0, (byte)(rows - 1), (byte)(cols - 1), (byte)(outputWidth >> 8), (byte)outputWidth, (byte)(outputHeight >> 8), (byte)outputHeight];
        byte[] idat = BuildBox("idat", ms => ms.Write(gridDesc));

        int totalItems = 1 + tileCount;
        byte[] ilocPlaceholder = BuildGridIloc(totalItems, 0, gridDesc.Length, new uint[tileCount], tilePayloads);
        int metaLen = 12 + hdlr.Length + pitm.Length + iinf.Length + iref.Length + iprp.Length + idat.Length + ilocPlaceholder.Length;
        int mdatDataStart = ftyp.Length + metaLen + 8;

        uint[] tileOffs = new uint[tileCount];
        uint cur = (uint)mdatDataStart;
        for (int t = 0; t < tileCount; t++)
        {
            tileOffs[t] = cur;
            cur += (uint)tilePayloads[t].Length;
        }
        byte[] iloc = BuildGridIloc(totalItems, 0, gridDesc.Length, tileOffs, tilePayloads);

        byte[] meta = BuildBox("meta", ms =>
        {
            WriteU32(ms, 0);
            ms.Write(hdlr); ms.Write(pitm); ms.Write(iinf); ms.Write(iref); ms.Write(iprp); ms.Write(iloc); ms.Write(idat);
        });
        byte[] mdat = BuildBox("mdat", ms =>
        {
            for (int t = 0; t < tileCount; t++) ms.Write(tilePayloads[t]);
        });

        byte[] all = new byte[ftyp.Length + meta.Length + mdat.Length];
        ftyp.CopyTo(all, 0);
        meta.CopyTo(all, ftyp.Length);
        mdat.CopyTo(all, ftyp.Length + meta.Length);
        return all;
    }

    private static byte[] BuildGridIloc(int itemCount, uint idatOff, int idatLen, uint[] tileOffs, IReadOnlyList<byte[]> tiles) =>
        BuildBox("iloc", ms =>
        {
            WriteU32(ms, 0x01000000u); // v1, flags=0 (supports construction_method)
            ms.WriteByte(0x44); // offset=4, length=4
            ms.WriteByte(0x00);
            WriteU16(ms, (ushort)itemCount);
            WriteU16(ms, 1); WriteU16(ms, 1); WriteU16(ms, 0); WriteU16(ms, 1); WriteU32(ms, idatOff); WriteU32(ms, (uint)idatLen);
            for (int t = 0; t < tiles.Count; t++)
            {
                WriteU16(ms, (ushort)(2 + t)); WriteU16(ms, 0); WriteU16(ms, 0); WriteU16(ms, 1);
                WriteU32(ms, tileOffs[t]); WriteU32(ms, (uint)tiles[t].Length);
            }
        });

    private static byte[] BuildIloc(bool hasAlpha, uint off1, int len1, uint off2, int len2) =>
        BuildBox("iloc", ms =>
        {
            WriteU32(ms, 0); // v0, flags=0
            ms.WriteByte(0x44); // offset_size=4, length_size=4
            ms.WriteByte(0x00); // base_offset_size=0, reserved=0
            WriteU16(ms, (ushort)(hasAlpha ? 2 : 1));
            WriteU16(ms, 1); WriteU16(ms, 0); WriteU16(ms, 1); WriteU32(ms, off1); WriteU32(ms, (uint)len1);
            if (hasAlpha)
            {
                WriteU16(ms, 2); WriteU16(ms, 0); WriteU16(ms, 1); WriteU32(ms, off2); WriteU32(ms, (uint)len2);
            }
        });

    private static bool TryReadItemBytes(
        ReadOnlySpan<byte> data, ushort id, Dictionary<ushort, IlocEntry> ilocs, int idatStart, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (!ilocs.TryGetValue(id, out IlocEntry? entry) || entry.Extents.Count == 0) return false;

        ulong totalLen = 0;
        foreach ((_, ulong len) in entry.Extents)
        {
            if (len > 64_000_000UL - totalLen) return false;
            totalLen += len;
        }
        if (totalLen == 0) return false;

        byte[] outBytes = new byte[(int)totalLen];
        int dstPos = 0;
        foreach ((ulong eo, ulong el) in entry.Extents)
        {
            ulong basePlusIdat = entry.BaseOffset;
            if (entry.ConstructionMethod == 1)
            {
                if ((ulong)idatStart > ulong.MaxValue - basePlusIdat) return false;
                basePlusIdat += (ulong)idatStart;
            }
            if (eo > ulong.MaxValue - basePlusIdat) return false;
            ulong offset = basePlusIdat + eo;
            if (offset > (ulong)data.Length || el > (ulong)data.Length - offset) return false;
            data.Slice((int)offset, (int)el).CopyTo(outBytes.AsSpan(dstPos, (int)el));
            dstPos += (int)el;
        }
        bytes = outBytes;
        return true;
    }

    private static bool HasAlphaAuxC(ushort itemId, Dictionary<ushort, List<int>> itemProps, List<PropertyEntry> props)
    {
        if (!itemProps.TryGetValue(itemId, out List<int>? list)) return false;
        foreach (int ob in list)
        {
            int i = ob - 1;
            if ((uint)i < (uint)props.Count && props[i].Tag == "auxC")
            {
                ReadOnlySpan<byte> raw = props[i].Payload;
                if (raw.Length > 4)
                {
                    ReadOnlySpan<byte> urnBytes = raw[4..];
                    int nul = urnBytes.IndexOf((byte)0);
                    if (nul >= 0) urnBytes = urnBytes[..nul];
                    string urn = Encoding.ASCII.GetString(urnBytes);
                    if (urn.Contains("alpha", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(urn, "urn:mpeg:hevc:2015:auxid:1", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }

    private static List<BoxEntry> ReadBoxes(ReadOnlySpan<byte> data, int start, int len)
    {
        var list = new List<BoxEntry>();
        int pos = start, end = Math.Min(data.Length, start + len);
        while (pos + 8 <= end)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            ulong sz = sz32 == 0 ? (ulong)(end - pos) : sz32;
            int hdr = 8;
            if (sz == 1 && pos + 16 <= end)
            {
                sz = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                hdr = 16;
            }
            if (sz < (ulong)hdr || sz > (ulong)(end - pos)) break;
            string tag = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            list.Add(new BoxEntry(tag, pos + hdr, (int)sz - hdr));
            pos += (int)sz;
        }
        return list;
    }

    private static BoxEntry? FindBox(List<BoxEntry> list, string tag)
    {
        foreach (BoxEntry b in list) if (b.Tag == tag) return b;
        return null;
    }

    private static ushort ParsePitm(ReadOnlySpan<byte> data, BoxEntry? pitm)
    {
        if (pitm is null || pitm.PayloadLength < 6) return 0;
        byte ver = data[pitm.PayloadStart];
        if (ver == 0)
            return BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pitm.PayloadStart + 4, 2));
        return pitm.PayloadLength >= 8
            ? (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pitm.PayloadStart + 4, 4))
            : (ushort)0;
    }

    private static Dictionary<ushort, string> ParseIinf(ReadOnlySpan<byte> data, BoxEntry? iinf)
    {
        var dict = new Dictionary<ushort, string>();
        if (iinf is null || iinf.PayloadLength < 6) return dict;
        byte ver = data[iinf.PayloadStart];
        int kidsOff = ver == 0 ? 6 : 8;
        if (kidsOff >= iinf.PayloadLength) return dict;
        foreach (BoxEntry infe in ReadBoxes(data, iinf.PayloadStart + kidsOff, iinf.PayloadLength - kidsOff))
        {
            if (infe.Tag != "infe" || infe.PayloadLength < 8) continue;
            byte iv = data[infe.PayloadStart];
            ushort id = iv <= 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(infe.PayloadStart + 4, 2))
                                : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(infe.PayloadStart + 4, 4));
            int typeOff = iv <= 2 ? 8 : 10;
            if (typeOff + 4 <= infe.PayloadLength)
                dict[id] = Encoding.ASCII.GetString(data.Slice(infe.PayloadStart + typeOff, 4));
        }
        return dict;
    }

    private static Dictionary<ushort, List<ushort>> ParseIrefDimg(ReadOnlySpan<byte> data, BoxEntry? iref)
    {
        var dict = new Dictionary<ushort, List<ushort>>();
        if (iref is null || iref.PayloadLength < 4) return dict;
        byte ver = data[iref.PayloadStart];
        int idSz = ver == 0 ? 2 : 4;
        foreach (BoxEntry b in ReadBoxes(data, iref.PayloadStart + 4, iref.PayloadLength - 4))
        {
            if (b.Tag != "dimg" || b.PayloadLength < idSz + 2) continue;
            int p = b.PayloadStart, end = p + b.PayloadLength;
            ushort from = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(p, 2))
                                    : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p, 4));
            p += idSz;
            ushort cnt = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(p, 2));
            p += 2;
            var targets = new List<ushort>(cnt);
            for (int i = 0; i < cnt && p + idSz <= end; i++, p += idSz)
            {
                ushort to = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(p, 2))
                                      : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p, 4));
                targets.Add(to);
            }
            dict[from] = targets;
        }
        return dict;
    }

    private static Dictionary<ushort, ushort> ParseIrefAuxl(ReadOnlySpan<byte> data, BoxEntry? iref)
    {
        var dict = new Dictionary<ushort, ushort>();
        if (iref is null || iref.PayloadLength < 4) return dict;
        byte ver = data[iref.PayloadStart];
        foreach (BoxEntry b in ReadBoxes(data, iref.PayloadStart + 4, iref.PayloadLength - 4))
        {
            if (b.Tag != "auxl") continue;
            int idSz = ver == 0 ? 2 : 4;
            if (b.PayloadLength >= (idSz * 2) + 2)
            {
                ushort from = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(b.PayloadStart, 2))
                                        : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(b.PayloadStart, 4));
                ushort to = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(b.PayloadStart + 4, 2))
                                      : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(b.PayloadStart + idSz + 2, 4)); // from_item_ID, reference_count(2), to_item_ID[0]
                dict[from] = to;
            }
        }
        return dict;
    }

    private static void ParseIpma(ReadOnlySpan<byte> data, BoxEntry ipma, Dictionary<ushort, List<int>> outDict)
    {
        if (ipma.PayloadLength < 8) return;
        int p = ipma.PayloadStart;
        byte ver = data[p];
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p, 4)) & 0x00FFFFFFu;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p + 4, 4));
        int pos = p + 8, end = p + ipma.PayloadLength;
        int idSz = ver < 1 ? 2 : 4;
        for (uint i = 0; i < count && pos + idSz + 1 <= end; i++)
        {
            ushort id = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2))
                                  : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += idSz;
            byte assocCnt = data[pos++];
            var list = new List<int>(assocCnt);
            int entrySz = (flags & 1) != 0 ? 2 : 1;
            for (int a = 0; a < assocCnt && pos + entrySz <= end; a++)
            {
                int val = entrySz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0x7FFF : data[pos] & 0x7F;
                pos += entrySz;
                list.Add(val);
            }
            outDict[id] = list;
        }
    }

    private static Dictionary<ushort, IlocEntry> ParseIloc(ReadOnlySpan<byte> data, BoxEntry? iloc)
    {
        var dict = new Dictionary<ushort, IlocEntry>();
        if (iloc is null || iloc.PayloadLength < 8) return dict;
        int p = iloc.PayloadStart, end = p + iloc.PayloadLength;
        byte ver = data[p];
        int offSz = data[p + 4] >> 4, lenSz = data[p + 4] & 0xF;
        int baseSz = data[p + 5] >> 4, idxSz = ver >= 1 ? data[p + 5] & 0xF : 0;
        int pos = p + 6;
        if (ver >= 2 && pos + 4 > end) return dict;
        uint itemCount = ver < 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += ver < 2 ? 2 : 4;
        int idSz = ver < 2 ? 2 : 4;
        int fixedHdrSz = idSz + (ver is 1 or 2 ? 4 : 2);

        for (uint i = 0; i < itemCount && pos + fixedHdrSz <= end; i++)
        {
            ushort id = idSz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2))
                                  : (ushort)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += idSz;
            byte method = 0;
            if (ver is 1 or 2)
            {
                method = (byte)(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0xF);
                pos += 2;
            }
            pos += 2; // data_reference_index
            ulong baseOff = ReadSizedUInt(data, ref pos, baseSz, end);
            if (pos + 2 > end) break;
            ushort extCnt = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            var extents = new List<(ulong Offset, ulong Length)>(extCnt);
            for (int e = 0; e < extCnt && pos + idxSz + offSz + lenSz <= end; e++)
            {
                _ = ReadSizedUInt(data, ref pos, idxSz, end); // extent_index (iloc v1/v2, only meaningful for construction_method 2)
                ulong eo = ReadSizedUInt(data, ref pos, offSz, end);
                ulong el = ReadSizedUInt(data, ref pos, lenSz, end);
                if (el > 0) extents.Add((eo, el));
            }
            dict[id] = new IlocEntry(id, method, baseOff, extents);
        }
        return dict;
    }

    private static ulong ReadSizedUInt(ReadOnlySpan<byte> data, ref int pos, int bytes, int end)
    {
        if (bytes == 0 || pos + bytes > end) return 0;
        ulong v = 0;
        for (int i = 0; i < bytes; i++) v = (v << 8) | data[pos++];
        return v;
    }

    private static byte[] BuildBox(string tag, Action<MemoryStream> writePayload)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[4]);
        ms.Write(Encoding.ASCII.GetBytes(tag.PadRight(4)[..4]));
        writePayload(ms);
        byte[] arr = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(arr.AsSpan(0, 4), (uint)arr.Length);
        return arr;
    }

    private static void WriteU16(MemoryStream ms, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        ms.Write(b);
    }

    private static void WriteU32(MemoryStream ms, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        ms.Write(b);
    }
}
