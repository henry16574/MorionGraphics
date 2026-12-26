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
        int idatLength = idat?.PayloadLength ?? 0;
        Dictionary<ushort, IlocEntry> ilocs = ParseIloc(data, FindBox(metaKids, "iloc"));

        if (!TryReadItemBytes(data, primaryId, ilocs, idatStart, idatLength, out byte[]? primaryBytes)) return false;

        string primaryType = itemTypes.GetValueOrDefault(primaryId, "");
        IsoBmffImageGrid? grid = null;
        if (primaryType == "grid" &&
            IsoBmffGridHelper.TryParseImageGridDescriptor(primaryBytes, out int gRows, out int gCols, out int gW, out int gH) &&
            dimgRefs.TryGetValue(primaryId, out List<ushort>? tileIds))
        {
            const long maxGridTotalBytes = 256L * 1024L * 1024L;
            long gridBudgetUsed = 0;
            grid = new IsoBmffImageGrid { Rows = gRows, Columns = gCols, OutputWidth = gW, OutputHeight = gH };
            foreach (ushort tid in tileIds)
            {
                if (!TryReadItemBytes(data, tid, ilocs, idatStart, idatLength, out byte[]? tileBytes)) continue;
                gridBudgetUsed += tileBytes.Length;
                if (gridBudgetUsed > maxGridTotalBytes) return false;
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
        if (alphaId != 0) _ = TryReadItemBytes(data, alphaId, ilocs, idatStart, idatLength, out alphaBytes);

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
        ReadOnlySpan<byte> aPay = alphaPayload;
        ReadOnlySpan<byte> aCfg = alphaConfigPayload;
        int totalLen = GetSingleItemContainerLength(configPayload, primaryPayload, aPay, aCfg, writeNclxColr);
        byte[] all = GC.AllocateUninitializedArray<byte>(totalLen);
        _ = TryWriteSingleItemContainerInto(
            all, out _, majorBrand, compatBrand, itemType, configBoxTag,
            configPayload, width, height, primaryPayload, aPay, aCfg,
            writeNclxColr, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange);
        return all;
    }

    internal static int GetSingleItemContainerLength(
        ReadOnlySpan<byte> configPayload,
        ReadOnlySpan<byte> primaryPayload,
        ReadOnlySpan<byte> alphaPayload = default,
        ReadOnlySpan<byte> alphaConfigPayload = default,
        bool writeNclxColr = false)
    {
        bool hasAlpha = !alphaPayload.IsEmpty;
        ReadOnlySpan<byte> aCfg = alphaConfigPayload.IsEmpty ? configPayload : alphaConfigPayload;
        int iinfLen = hasAlpha ? 66 : 40;
        int irefLen = hasAlpha ? 26 : 0;
        int cfgBoxLen = 8 + configPayload.Length;
        int colrLen = writeNclxColr ? 19 : 0;
        int auxLen = hasAlpha ? (56 + (8 + aCfg.Length) + 14) : 0;
        int ipcoLen = 8 + 20 + cfgBoxLen + 16 + colrLen + auxLen;
        int ipmaLen = 16 + (writeNclxColr ? 7 : 6) + (hasAlpha ? 7 : 0);
        int iprpLen = 8 + ipcoLen + ipmaLen;
        int ilocLen = hasAlpha ? 44 : 30;
        int metaLen = 12 + 33 + 14 + iinfLen + irefLen + iprpLen + ilocLen;
        int mdatLen = 8 + primaryPayload.Length + (hasAlpha ? alphaPayload.Length : 0);
        return 28 + metaLen + mdatLen;
    }

    internal static bool TryWriteSingleItemContainerInto(
        Span<byte> destination,
        out int bytesWritten,
        string majorBrand,
        string compatBrand,
        string itemType,
        string configBoxTag,
        ReadOnlySpan<byte> configPayload,
        int width,
        int height,
        ReadOnlySpan<byte> primaryPayload,
        ReadOnlySpan<byte> alphaPayload = default,
        ReadOnlySpan<byte> alphaConfigPayload = default,
        bool writeNclxColr = false,
        ushort colorPrimaries = 1,
        ushort transferCharacteristics = 13,
        ushort matrixCoefficients = 6,
        bool fullRange = true)
    {
        int totalLen = GetSingleItemContainerLength(configPayload, primaryPayload, alphaPayload, alphaConfigPayload, writeNclxColr);
        if (destination.Length < totalLen)
        {
            bytesWritten = 0;
            return false;
        }

        bool hasAlpha = !alphaPayload.IsEmpty;
        ReadOnlySpan<byte> aCfg = alphaConfigPayload.IsEmpty ? configPayload : alphaConfigPayload;
        int iinfLen = hasAlpha ? 66 : 40;
        int irefLen = hasAlpha ? 26 : 0;
        int cfgBoxLen = 8 + configPayload.Length;
        int colrLen = writeNclxColr ? 19 : 0;
        int aCfgBoxLen = 8 + aCfg.Length;
        int ipcoLen = 8 + 20 + cfgBoxLen + 16 + colrLen + (hasAlpha ? (56 + aCfgBoxLen + 14) : 0);
        int ipmaLen = 16 + (writeNclxColr ? 7 : 6) + (hasAlpha ? 7 : 0);
        int iprpLen = 8 + ipcoLen + ipmaLen;
        int ilocLen = hasAlpha ? 44 : 30;
        int metaLen = 12 + 33 + 14 + iinfLen + irefLen + iprpLen + ilocLen;
        int mdatLen = 8 + primaryPayload.Length + (hasAlpha ? alphaPayload.Length : 0);
        uint pOff = (uint)(28 + metaLen + 8);
        uint aOff = pOff + (uint)primaryPayload.Length;

        int p = 0;
        // ftyp (28 bytes)
        WriteBoxHdr(destination, ref p, 28, "ftyp"u8);
        WriteAscii4(destination, ref p, majorBrand);
        WriteU32Span(destination, ref p, 0);
        WriteAscii4(destination, ref p, majorBrand);
        WriteAscii4(destination, ref p, compatBrand);
        "miaf"u8.CopyTo(destination.Slice(p, 4)); p += 4;

        // meta
        WriteBoxHdr(destination, ref p, metaLen, "meta"u8);
        WriteU32Span(destination, ref p, 0);

        // hdlr (33 bytes)
        WriteBoxHdr(destination, ref p, 33, "hdlr"u8);
        WriteU32Span(destination, ref p, 0);
        WriteU32Span(destination, ref p, 0);
        "pict"u8.CopyTo(destination.Slice(p, 4)); p += 4;
        destination.Slice(p, 13).Clear(); p += 13;

        // pitm (14 bytes)
        WriteBoxHdr(destination, ref p, 14, "pitm"u8);
        WriteU32Span(destination, ref p, 0);
        WriteU16Span(destination, ref p, 1);

        // iinf
        WriteBoxHdr(destination, ref p, iinfLen, "iinf"u8);
        WriteU32Span(destination, ref p, 0);
        WriteU16Span(destination, ref p, (ushort)(hasAlpha ? 2 : 1));
        WriteBoxHdr(destination, ref p, 26, "infe"u8);
        WriteU32Span(destination, ref p, 0x02000000u);
        WriteU16Span(destination, ref p, 1);
        WriteU16Span(destination, ref p, 0);
        WriteAscii4(destination, ref p, itemType);
        "Image\0"u8.CopyTo(destination.Slice(p, 6)); p += 6;
        if (hasAlpha)
        {
            WriteBoxHdr(destination, ref p, 26, "infe"u8);
            WriteU32Span(destination, ref p, 0x02000000u);
            WriteU16Span(destination, ref p, 2);
            WriteU16Span(destination, ref p, 0);
            WriteAscii4(destination, ref p, itemType);
            "Alpha\0"u8.CopyTo(destination.Slice(p, 6)); p += 6;
        }

        // iref
        if (hasAlpha)
        {
            WriteBoxHdr(destination, ref p, 26, "iref"u8);
            WriteU32Span(destination, ref p, 0);
            WriteBoxHdr(destination, ref p, 14, "auxl"u8);
            WriteU16Span(destination, ref p, 2);
            WriteU16Span(destination, ref p, 1);
            WriteU16Span(destination, ref p, 1);
        }

        // iprp -> ipco + ipma
        WriteBoxHdr(destination, ref p, iprpLen, "iprp"u8);
        WriteBoxHdr(destination, ref p, ipcoLen, "ipco"u8);
        WriteBoxHdr(destination, ref p, 20, "ispe"u8);
        WriteU32Span(destination, ref p, 0);
        WriteU32Span(destination, ref p, (uint)width);
        WriteU32Span(destination, ref p, (uint)height);

        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(p, 4), (uint)cfgBoxLen); p += 4;
        WriteAscii4(destination, ref p, configBoxTag);
        configPayload.CopyTo(destination.Slice(p, configPayload.Length)); p += configPayload.Length;

        WriteBoxHdr(destination, ref p, 16, "pixi"u8);
        WriteU32Span(destination, ref p, 0);
        destination[p++] = 3;
        destination[p++] = 8; destination[p++] = 8; destination[p++] = 8;

        if (writeNclxColr)
        {
            WriteBoxHdr(destination, ref p, 19, "colr"u8);
            "nclx"u8.CopyTo(destination.Slice(p, 4)); p += 4;
            WriteU16Span(destination, ref p, colorPrimaries);
            WriteU16Span(destination, ref p, transferCharacteristics);
            WriteU16Span(destination, ref p, matrixCoefficients);
            destination[p++] = fullRange ? (byte)0x80 : (byte)0x00;
        }

        if (hasAlpha)
        {
            WriteBoxHdr(destination, ref p, 56, "auxC"u8);
            WriteU32Span(destination, ref p, 0);
            "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0"u8.CopyTo(destination.Slice(p, 44)); p += 44;

            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(p, 4), (uint)aCfgBoxLen); p += 4;
            WriteAscii4(destination, ref p, configBoxTag);
            aCfg.CopyTo(destination.Slice(p, aCfg.Length)); p += aCfg.Length;

            WriteBoxHdr(destination, ref p, 14, "pixi"u8);
            WriteU32Span(destination, ref p, 0);
            destination[p++] = 1;
            destination[p++] = 8;
        }

        byte alphaBaseIdx = writeNclxColr ? (byte)5 : (byte)4;
        WriteBoxHdr(destination, ref p, ipmaLen, "ipma"u8);
        WriteU32Span(destination, ref p, 0);
        WriteU32Span(destination, ref p, (uint)(hasAlpha ? 2 : 1));
        WriteU16Span(destination, ref p, 1);
        if (writeNclxColr)
        {
            destination[p++] = 4;
            destination[p++] = 0x81; destination[p++] = 0x82; destination[p++] = 3; destination[p++] = 0x84;
        }
        else
        {
            destination[p++] = 3;
            destination[p++] = 0x81; destination[p++] = 0x82; destination[p++] = 3;
        }
        if (hasAlpha)
        {
            WriteU16Span(destination, ref p, 2);
            destination[p++] = 4;
            destination[p++] = 0x81;
            destination[p++] = (byte)(0x80 | alphaBaseIdx);
            destination[p++] = (byte)(0x80 | (alphaBaseIdx + 1));
            destination[p++] = (byte)(alphaBaseIdx + 2);
        }

        // iloc
        WriteBoxHdr(destination, ref p, ilocLen, "iloc"u8);
        WriteU32Span(destination, ref p, 0);
        destination[p++] = 0x44;
        destination[p++] = 0x00;
        WriteU16Span(destination, ref p, (ushort)(hasAlpha ? 2 : 1));
        WriteU16Span(destination, ref p, 1);
        WriteU16Span(destination, ref p, 0);
        WriteU16Span(destination, ref p, 1);
        WriteU32Span(destination, ref p, pOff);
        WriteU32Span(destination, ref p, (uint)primaryPayload.Length);
        if (hasAlpha)
        {
            WriteU16Span(destination, ref p, 2);
            WriteU16Span(destination, ref p, 0);
            WriteU16Span(destination, ref p, 1);
            WriteU32Span(destination, ref p, aOff);
            WriteU32Span(destination, ref p, (uint)alphaPayload.Length);
        }

        // mdat
        WriteBoxHdr(destination, ref p, mdatLen, "mdat"u8);
        primaryPayload.CopyTo(destination.Slice(p, primaryPayload.Length)); p += primaryPayload.Length;
        if (hasAlpha)
        {
            alphaPayload.CopyTo(destination.Slice(p, alphaPayload.Length)); p += alphaPayload.Length;
        }

        bytesWritten = p;
        return true;
    }

    private static void WriteBoxHdr(Span<byte> dst, ref int p, int len, ReadOnlySpan<byte> tag4)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(p, 4), (uint)len);
        tag4.CopyTo(dst.Slice(p + 4, 4));
        p += 8;
    }

    private static void WriteAscii4(Span<byte> dst, ref int p, string tag)
    {
        dst[p] = tag.Length > 0 ? (byte)tag[0] : (byte)' ';
        dst[p + 1] = tag.Length > 1 ? (byte)tag[1] : (byte)' ';
        dst[p + 2] = tag.Length > 2 ? (byte)tag[2] : (byte)' ';
        dst[p + 3] = tag.Length > 3 ? (byte)tag[3] : (byte)' ';
        p += 4;
    }

    private static void WriteU32Span(Span<byte> dst, ref int p, uint v)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(p, 4), v);
        p += 4;
    }

    private static void WriteU16Span(Span<byte> dst, ref int p, ushort v)
    {
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(p, 2), v);
        p += 2;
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
            WriteTag(ms, majorBrand);
            WriteU32(ms, 0);
            WriteTag(ms, majorBrand);
            WriteTag(ms, compatBrand);
            ms.Write("miaf"u8);
        });
        byte[] hdlr = BuildBox("hdlr", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 0);
            ms.Write("pict"u8);
            ms.Write([0,0,0,0,0,0,0,0,0,0,0,0]); ms.WriteByte(0);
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
        ReadOnlySpan<byte> data, ushort id, Dictionary<ushort, IlocEntry> ilocs, int idatStart, int idatLength, [NotNullWhen(true)] out byte[]? bytes)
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

        if (entry.ConstructionMethod >= 2) return false;
        if (entry.ConstructionMethod == 1 && (idatStart <= 0 || idatLength <= 0)) return false;

        byte[] outBytes = new byte[(int)totalLen];
        int dstPos = 0;
        foreach ((ulong eo, ulong el) in entry.Extents)
        {
            if (entry.ConstructionMethod == 1)
            {
                if (entry.BaseOffset > (ulong)idatLength || eo > (ulong)idatLength - entry.BaseOffset) return false;
                ulong rel = entry.BaseOffset + eo;
                if (el > (ulong)idatLength - rel) return false;
                ulong offset = (ulong)idatStart + rel;
                if (offset > (ulong)data.Length || el > (ulong)data.Length - offset) return false;
                data.Slice((int)offset, (int)el).CopyTo(outBytes.AsSpan(dstPos, (int)el));
            }
            else
            {
                if (eo > ulong.MaxValue - entry.BaseOffset) return false;
                ulong offset = entry.BaseOffset + eo;
                if (offset > (ulong)data.Length || el > (ulong)data.Length - offset) return false;
                data.Slice((int)offset, (int)el).CopyTo(outBytes.AsSpan(dstPos, (int)el));
            }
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
            var targets = new List<ushort>(Math.Min(cnt, Math.Max(0, (end - p) / idSz)));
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
            if (!outDict.TryGetValue(id, out List<int>? list))
            {
                list = new List<int>(Math.Min(assocCnt, Math.Max(0, end - pos)));
                outDict[id] = list;
            }
            int entrySz = (flags & 1) != 0 ? 2 : 1;
            for (int a = 0; a < assocCnt && pos + entrySz <= end; a++)
            {
                int val = entrySz == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)) & 0x7FFF : data[pos] & 0x7F;
                pos += entrySz;
                list.Add(val);
            }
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
        if (offSz is not (0 or 4 or 8) || lenSz is not (0 or 4 or 8) ||
            baseSz is not (0 or 4 or 8) || idxSz is not (0 or 4 or 8))
            return dict;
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
            int extentEntrySz = idxSz + offSz + lenSz;
            var extents = new List<(ulong Offset, ulong Length)>(extentEntrySz > 0 ? Math.Min(extCnt, Math.Max(0, (end - pos) / extentEntrySz)) : 0);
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

    [ThreadStatic]
    private static MemoryStream? t_boxMs;

    private static void WriteTag(Stream ms, string t)
    {
        Span<byte> b =
        [
            (byte)(t.Length > 0 ? t[0] : 32),
            (byte)(t.Length > 1 ? t[1] : 32),
            (byte)(t.Length > 2 ? t[2] : 32),
            (byte)(t.Length > 3 ? t[3] : 32)
        ];
        ms.Write(b);
    }

    private static byte[] BuildBox(string tag, Action<MemoryStream> writePayload)
    {
        var ms = t_boxMs ?? new MemoryStream(256);
        t_boxMs = null;
        ms.SetLength(0);
        ms.Write([0, 0, 0, 0]);
        WriteTag(ms, tag);
        writePayload(ms);
        byte[] arr = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(arr.AsSpan(0, 4), (uint)arr.Length);
        if (ms.Capacity <= 65536)
        {
            ms.SetLength(0);
            t_boxMs ??= ms;
        }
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
