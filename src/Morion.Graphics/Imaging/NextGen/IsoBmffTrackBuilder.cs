using System.Buffers.Binary;
using System.Text;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>封裝 AVIF 影像序列（<c>avis</c>）時單一影格之樣本資料。</summary>
public readonly record struct IsoBmffTrackFrameInput(
    byte[] PrimaryPayload,
    byte[]? AlphaPayload,
    int DelayMs,
    bool IsSyncSample = true);

/// <summary>
/// ISO/IEC 14496-12 / AVIF-ISOBMFF 序列容器（<c>avis</c>）封裝建構器：
/// 以兩階段精確計算檔案偏移，將主軌（<c>pict</c>）與可選 Alpha 輔助軌（<c>auxv</c> + <c>tref/auxl</c>）
/// 以及可選相容靜態預覽 <c>meta</c> box（共享 <c>mdat</c> 第 0 幀，零資料重複）封裝為標準 <c>avis</c> 檔案。
/// </summary>
public static class IsoBmffTrackBuilder
{
    private const uint TimescaleMs = 1000u;
    private const string AlphaAuxUrn = "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0";

    /// <summary>將一或多組已編碼之 AV1 OBU 影格封裝為符合規格之 <c>avis</c> 容器位元組。</summary>
    public static byte[] BuildAvifSequenceContainer(
        int width,
        int height,
        byte[] primaryCodecConfig,
        IReadOnlyList<IsoBmffTrackFrameInput> frames,
        int loopCount = 0,
        byte[]? alphaCodecConfig = null,
        bool writeNclxColr = true,
        ushort colorPrimaries = 1,
        ushort transferCharacteristics = 13,
        ushort matrixCoefficients = 6,
        bool fullRange = true,
        bool includePrimaryMetaBox = true)
    {
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "Sequence dimensions must be in 1..65535.");
        ArgumentNullException.ThrowIfNull(primaryCodecConfig);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            throw new ArgumentException("At least one frame is required.", nameof(frames));

        bool hasAlpha = false;
        int[] delays = new int[frames.Count];
        uint singleLoopMs = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].PrimaryPayload is null || frames[i].PrimaryPayload.Length == 0)
                throw new ArgumentException($"Frame {i} primary payload cannot be empty.", nameof(frames));
            if (frames[i].AlphaPayload is { Length: > 0 }) hasAlpha = true;
            int d = Math.Max(1, frames[i].DelayMs > 0 ? frames[i].DelayMs : 100);
            delays[i] = d;
            singleLoopMs = unchecked(singleLoopMs + (uint)d);
        }
        if (hasAlpha && alphaCodecConfig is null)
            throw new ArgumentException("alphaCodecConfig is required when any frame contains AlphaPayload.", nameof(alphaCodecConfig));

        // 驗證 Alpha 軌道需每幀都有資料，避免 sample 對齊失衡
        if (hasAlpha)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i].AlphaPayload is not { Length: > 0 })
                    throw new ArgumentException($"Frame {i} is missing AlphaPayload while other frames include alpha.", nameof(frames));
            }
        }

        byte[] ftyp = BuildBox("ftyp", ms =>
        {
            WriteFourCc(ms, "avis");
            WriteU32(ms, 0);
            WriteFourCc(ms, "avif");
            WriteFourCc(ms, "avis");
            WriteFourCc(ms, "msf1");
            WriteFourCc(ms, "miaf");
        });

        uint[] zeroPrimaryOffsets = new uint[frames.Count];
        uint[] zeroAlphaOffsets = new uint[frames.Count];

        // Pass 1: placeholders to compute exact meta/moov sizes and mdat data start.
        byte[] metaPlaceholder = includePrimaryMetaBox
            ? BuildPreviewMeta(width, height, primaryCodecConfig, hasAlpha ? alphaCodecConfig : null,
                0, (uint)frames[0].PrimaryPayload.Length, 0, hasAlpha ? (uint)frames[0].AlphaPayload!.Length : 0,
                writeNclxColr, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange)
            : [];
        byte[] moovPlaceholder = BuildMoov(width, height, primaryCodecConfig, hasAlpha ? alphaCodecConfig : null,
            frames, delays, singleLoopMs, loopCount, zeroPrimaryOffsets, hasAlpha ? zeroAlphaOffsets : null,
            writeNclxColr, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange);

        uint cursor = (uint)(ftyp.Length + metaPlaceholder.Length + moovPlaceholder.Length + 8);
        uint[] primaryOffsets = new uint[frames.Count];
        uint[]? alphaOffsets = hasAlpha ? new uint[frames.Count] : null;
        for (int i = 0; i < frames.Count; i++)
        {
            primaryOffsets[i] = cursor;
            cursor += (uint)frames[i].PrimaryPayload.Length;
        }
        if (hasAlpha && alphaOffsets is not null)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                alphaOffsets[i] = cursor;
                cursor += (uint)frames[i].AlphaPayload!.Length;
            }
        }

        // Pass 2: finalize boxes with exact file offsets.
        byte[] meta = includePrimaryMetaBox
            ? BuildPreviewMeta(width, height, primaryCodecConfig, hasAlpha ? alphaCodecConfig : null,
                primaryOffsets[0], (uint)frames[0].PrimaryPayload.Length,
                hasAlpha ? alphaOffsets![0] : 0, hasAlpha ? (uint)frames[0].AlphaPayload!.Length : 0,
                writeNclxColr, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange)
            : [];
        byte[] moov = BuildMoov(width, height, primaryCodecConfig, hasAlpha ? alphaCodecConfig : null,
            frames, delays, singleLoopMs, loopCount, primaryOffsets, alphaOffsets,
            writeNclxColr, colorPrimaries, transferCharacteristics, matrixCoefficients, fullRange);

        byte[] mdat = BuildBox("mdat", ms =>
        {
            for (int i = 0; i < frames.Count; i++)
                ms.Write(frames[i].PrimaryPayload);
            if (hasAlpha)
            {
                for (int i = 0; i < frames.Count; i++)
                    ms.Write(frames[i].AlphaPayload!);
            }
        });

        byte[] result = new byte[ftyp.Length + meta.Length + moov.Length + mdat.Length];
        int dst = 0;
        ftyp.CopyTo(result, dst); dst += ftyp.Length;
        meta.CopyTo(result, dst); dst += meta.Length;
        moov.CopyTo(result, dst); dst += moov.Length;
        mdat.CopyTo(result, dst);
        return result;
    }

    private static byte[] BuildPreviewMeta(
        int width, int height,
        byte[] primaryCfg, byte[]? alphaCfg,
        uint primaryOff, uint primaryLen, uint alphaOff, uint alphaLen,
        bool writeNclxColr, ushort primaries, ushort transfer, ushort matrix, bool fullRange)
    {
        bool hasAlpha = alphaCfg is not null && alphaLen > 0;
        byte[] hdlr = BuildHdlr("pict");
        byte[] pitm = BuildBox("pitm", ms => { WriteU32(ms, 0); WriteU16(ms, 1); });
        byte[] iinf = BuildBox("iinf", ms =>
        {
            WriteU32(ms, 0);
            WriteU16(ms, (ushort)(hasAlpha ? 2 : 1));
            ms.Write(BuildBox("infe", m2 =>
            {
                WriteU32(m2, 0x02000000u); WriteU16(m2, 1); WriteU16(m2, 0);
                WriteFourCc(m2, "av01"); m2.Write("Image\0"u8);
            }));
            if (hasAlpha)
            {
                ms.Write(BuildBox("infe", m2 =>
                {
                    WriteU32(m2, 0x02000000u); WriteU16(m2, 2); WriteU16(m2, 0);
                    WriteFourCc(m2, "av01"); m2.Write("Alpha\0"u8);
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
        byte[] pCfg = BuildBox("av1C", ms => ms.Write(primaryCfg));
        byte[] pixi = BuildBox("pixi", ms => { WriteU32(ms, 0); ms.WriteByte(3); ms.Write([8, 8, 8]); });
        byte[] colr = writeNclxColr ? BuildNclxColr(primaries, transfer, matrix, fullRange) : [];
        byte[] auxC = hasAlpha ? BuildAlphaAuxC() : [];
        byte[] aCfg = hasAlpha ? BuildBox("av1C", ms => ms.Write(alphaCfg!)) : [];
        byte[] aPixi = hasAlpha ? BuildBox("pixi", ms => { WriteU32(ms, 0); ms.WriteByte(1); ms.WriteByte(8); }) : [];

        byte[] ipco = BuildBox("ipco", ms =>
        {
            ms.Write(ispe);
            ms.Write(pCfg);
            ms.Write(pixi);
            if (colr.Length > 0) ms.Write(colr);
            if (hasAlpha) { ms.Write(auxC); ms.Write(aCfg); ms.Write(aPixi); }
        });
        byte[] ipma = BuildBox("ipma", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, (uint)(hasAlpha ? 2 : 1));
            if (colr.Length > 0)
            {
                WriteU16(ms, 1); ms.WriteByte(4);
                ms.WriteByte(0x81); ms.WriteByte(0x82); ms.WriteByte(3); ms.WriteByte(4);
                if (hasAlpha)
                {
                    WriteU16(ms, 2); ms.WriteByte(4);
                    ms.WriteByte(0x81); ms.WriteByte(0x85); ms.WriteByte(0x86); ms.WriteByte(7);
                }
            }
            else
            {
                WriteU16(ms, 1); ms.WriteByte(3);
                ms.WriteByte(0x81); ms.WriteByte(0x82); ms.WriteByte(3);
                if (hasAlpha)
                {
                    WriteU16(ms, 2); ms.WriteByte(4);
                    ms.WriteByte(0x81); ms.WriteByte(0x84); ms.WriteByte(0x85); ms.WriteByte(6);
                }
            }
        });
        byte[] iprp = BuildBox("iprp", ms => { ms.Write(ipco); ms.Write(ipma); });
        byte[] iloc = BuildBox("iloc", ms =>
        {
            WriteU32(ms, 0);
            ms.WriteByte(0x44); // offset=4, length=4
            ms.WriteByte(0x00);
            WriteU16(ms, (ushort)(hasAlpha ? 2 : 1));
            WriteU16(ms, 1); WriteU16(ms, 0); WriteU16(ms, 1); WriteU32(ms, primaryOff); WriteU32(ms, primaryLen);
            if (hasAlpha)
            {
                WriteU16(ms, 2); WriteU16(ms, 0); WriteU16(ms, 1); WriteU32(ms, alphaOff); WriteU32(ms, alphaLen);
            }
        });

        return BuildBox("meta", ms =>
        {
            WriteU32(ms, 0);
            ms.Write(hdlr); ms.Write(pitm); ms.Write(iinf);
            if (iref.Length > 0) ms.Write(iref);
            ms.Write(iprp); ms.Write(iloc);
        });
    }

    private static byte[] BuildMoov(
        int width, int height,
        byte[] primaryCfg, byte[]? alphaCfg,
        IReadOnlyList<IsoBmffTrackFrameInput> frames,
        int[] delays,
        uint singleLoopMs,
        int loopCount,
        uint[] primaryOffsets,
        uint[]? alphaOffsets,
        bool writeNclxColr, ushort primaries, ushort transfer, ushort matrix, bool fullRange)
    {
        bool hasAlpha = alphaCfg is not null && alphaOffsets is not null;
        uint trackDuration = loopCount <= 0
            ? uint.MaxValue
            : (uint)Math.Min(uint.MaxValue - 1UL, (ulong)singleLoopMs * (ulong)loopCount);

        byte[] mvhd = BuildBox("mvhd", ms =>
        {
            WriteU32(ms, 0); // v0
            WriteU32(ms, 0); WriteU32(ms, 0); // creation/mod
            WriteU32(ms, TimescaleMs);
            WriteU32(ms, singleLoopMs);
            WriteU32(ms, 0x00010000u); // rate 1.0
            WriteU16(ms, 0x0100); WriteU16(ms, 0); WriteU32(ms, 0); WriteU32(ms, 0);
            WriteIdentityMatrix(ms);
            ms.Write(new byte[24]); // pre_defined
            WriteU32(ms, (uint)(hasAlpha ? 3 : 2)); // next_track_ID
        });

        int[] primarySizes = new int[frames.Count];
        bool[] syncFlags = new bool[frames.Count];
        int[]? alphaSizes = hasAlpha ? new int[frames.Count] : null;
        for (int i = 0; i < frames.Count; i++)
        {
            primarySizes[i] = frames[i].PrimaryPayload.Length;
            syncFlags[i] = frames[i].IsSyncSample;
            if (hasAlpha) alphaSizes![i] = frames[i].AlphaPayload!.Length;
        }

        byte[] primaryTrak = BuildTrack(
            trackId: 1, handlerType: "pict", width, height, primaryCfg,
            isAlpha: false, refTrackId: null,
            trackDuration, singleLoopMs, loopCount,
            delays, primarySizes, primaryOffsets, syncFlags,
            writeNclxColr, primaries, transfer, matrix, fullRange);

        byte[]? alphaTrak = hasAlpha
            ? BuildTrack(
                trackId: 2, handlerType: "auxv", width, height, alphaCfg!,
                isAlpha: true, refTrackId: 1u,
                trackDuration, singleLoopMs, loopCount,
                delays, alphaSizes!, alphaOffsets!, syncFlags,
                writeNclxColr: false, primaries, transfer, matrix, fullRange: true)
            : null;

        return BuildBox("moov", ms =>
        {
            ms.Write(mvhd);
            ms.Write(primaryTrak);
            if (alphaTrak is not null) ms.Write(alphaTrak);
        });
    }

    private static byte[] BuildTrack(
        uint trackId, string handlerType, int width, int height, byte[] codecCfg,
        bool isAlpha, uint? refTrackId,
        uint trackDuration, uint singleLoopMs, int loopCount,
        int[] delays, int[] sampleSizes, uint[] sampleOffsets, bool[] syncFlags,
        bool writeNclxColr, ushort primaries, ushort transfer, ushort matrix, bool fullRange)
    {
        byte[] tkhd = BuildBox("tkhd", ms =>
        {
            WriteU32(ms, 0x00000003u); // v0, enabled | in_movie
            WriteU32(ms, 0); WriteU32(ms, 0);
            WriteU32(ms, trackId);
            WriteU32(ms, 0);
            WriteU32(ms, trackDuration);
            WriteU32(ms, 0); WriteU32(ms, 0);
            WriteU16(ms, 0); WriteU16(ms, 0); WriteU16(ms, 0); WriteU16(ms, 0);
            WriteIdentityMatrix(ms);
            WriteU32(ms, (uint)width << 16);
            WriteU32(ms, (uint)height << 16);
        });

        bool repeats = loopCount != 1;
        byte[] edts = BuildBox("edts", ms =>
        {
            ms.Write(BuildBox("elst", m2 =>
            {
                WriteU32(m2, repeats ? 0x00000001u : 0u); // v0, flags bit 0 = repeat
                WriteU32(m2, 1);
                WriteU32(m2, singleLoopMs);
                WriteU32(m2, 0); // media_time = 0
                WriteU16(m2, 1); WriteU16(m2, 0); // media_rate = 1.0
            }));
        });

        byte[] tref = refTrackId.HasValue
            ? BuildBox("tref", ms => ms.Write(BuildBox("auxl", m2 => WriteU32(m2, refTrackId.Value))))
            : [];

        byte[] mdhd = BuildBox("mdhd", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, 0); WriteU32(ms, 0);
            WriteU32(ms, TimescaleMs);
            WriteU32(ms, singleLoopMs);
            WriteU16(ms, 0x55C4); // 'und'
            WriteU16(ms, 0);
        });
        byte[] hdlr = BuildHdlr(handlerType);

        byte[] vmhd = BuildBox("vmhd", ms => { WriteU32(ms, 0x00000001u); WriteU16(ms, 0); ms.Write(new byte[6]); });
        byte[] dinf = BuildBox("dinf", ms => ms.Write(BuildBox("dref", m2 =>
        {
            WriteU32(m2, 0); WriteU32(m2, 1);
            m2.Write(BuildBox("url ", m3 => WriteU32(m3, 0x00000001u)));
        })));

        byte[] stsd = BuildStsd(width, height, codecCfg, isAlpha, writeNclxColr, primaries, transfer, matrix, fullRange);
        byte[] stts = BuildStts(delays);
        byte[] stsc = BuildBox("stsc", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 1);
            WriteU32(ms, 1); WriteU32(ms, 1); WriteU32(ms, 1); // 1 sample per chunk
        });
        byte[] stsz = BuildBox("stsz", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 0); WriteU32(ms, (uint)sampleSizes.Length);
            foreach (int sz in sampleSizes) WriteU32(ms, (uint)sz);
        });
        byte[] stco = BuildBox("stco", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, (uint)sampleOffsets.Length);
            foreach (uint off in sampleOffsets) WriteU32(ms, off);
        });
        byte[] stss = BuildStss(syncFlags);

        byte[] stbl = BuildBox("stbl", ms =>
        {
            ms.Write(stsd); ms.Write(stts); ms.Write(stsc); ms.Write(stsz); ms.Write(stco);
            if (stss.Length > 0) ms.Write(stss);
        });
        byte[] minf = BuildBox("minf", ms => { ms.Write(vmhd); ms.Write(dinf); ms.Write(stbl); });
        byte[] mdia = BuildBox("mdia", ms => { ms.Write(mdhd); ms.Write(hdlr); ms.Write(minf); });

        return BuildBox("trak", ms =>
        {
            ms.Write(tkhd);
            ms.Write(edts);
            if (tref.Length > 0) ms.Write(tref);
            ms.Write(mdia);
        });
    }

    private static byte[] BuildStsd(
        int width, int height, byte[] codecCfg, bool isAlpha,
        bool writeNclxColr, ushort primaries, ushort transfer, ushort matrix, bool fullRange) =>
        BuildBox("stsd", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 1);
            ms.Write(BuildBox("av01", m2 =>
            {
                m2.Write(new byte[6]); // reserved
                WriteU16(m2, 1);       // data_reference_index
                m2.Write(new byte[16]); // pre_defined + reserved
                WriteU16(m2, (ushort)width);
                WriteU16(m2, (ushort)height);
                WriteU32(m2, 0x00480000u); // 72 dpi
                WriteU32(m2, 0x00480000u);
                WriteU32(m2, 0);
                WriteU16(m2, 1); // frame_count
                m2.Write(new byte[32]); // compressorname
                WriteU16(m2, 0x0018);   // depth
                WriteU16(m2, 0xFFFF);   // pre_defined = -1
                m2.Write(BuildBox("av1C", m3 => m3.Write(codecCfg)));
                if (writeNclxColr)
                    m2.Write(BuildNclxColr(primaries, transfer, matrix, fullRange));
                if (isAlpha)
                    m2.Write(BuildAlphaAuxC());
            }));
        });

    private static byte[] BuildStts(int[] delays)
    {
        var runs = new List<(uint Count, uint Delta)>();
        foreach (int d in delays)
        {
            uint delta = (uint)d;
            if (runs.Count > 0 && runs[^1].Delta == delta)
                runs[^1] = (runs[^1].Count + 1, delta);
            else
                runs.Add((1, delta));
        }

        return BuildBox("stts", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, (uint)runs.Count);
            foreach ((uint cnt, uint delta) in runs) { WriteU32(ms, cnt); WriteU32(ms, delta); }
        });
    }

    private static byte[] BuildStss(bool[] syncFlags)
    {
        var syncs = new List<uint>();
        for (int i = 0; i < syncFlags.Length; i++)
            if (syncFlags[i]) syncs.Add((uint)(i + 1));

        return BuildBox("stss", ms =>
        {
            WriteU32(ms, 0);
            WriteU32(ms, (uint)syncs.Count);
            foreach (uint s in syncs) WriteU32(ms, s);
        });
    }

    private static byte[] BuildHdlr(string handlerType) =>
        BuildBox("hdlr", ms =>
        {
            WriteU32(ms, 0); WriteU32(ms, 0);
            WriteFourCc(ms, handlerType);
            ms.Write(new byte[12]);
            ms.WriteByte(0);
        });

    private static byte[] BuildNclxColr(ushort primaries, ushort transfer, ushort matrix, bool fullRange) =>
        BuildBox("colr", ms =>
        {
            WriteFourCc(ms, "nclx");
            WriteU16(ms, primaries);
            WriteU16(ms, transfer);
            WriteU16(ms, matrix);
            ms.WriteByte(fullRange ? (byte)0x80 : (byte)0x00);
        });

    private static byte[] BuildAlphaAuxC() =>
        BuildBox("auxC", ms =>
        {
            WriteU32(ms, 0);
            ms.Write(Encoding.ASCII.GetBytes(AlphaAuxUrn));
        });

    private static void WriteIdentityMatrix(MemoryStream ms)
    {
        WriteU32(ms, 0x00010000u); WriteU32(ms, 0); WriteU32(ms, 0);
        WriteU32(ms, 0); WriteU32(ms, 0x00010000u); WriteU32(ms, 0);
        WriteU32(ms, 0); WriteU32(ms, 0); WriteU32(ms, 0x40000000u);
    }

    private static byte[] BuildBox(string tag, Action<MemoryStream> writePayload)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[4]);
        WriteFourCc(ms, tag);
        writePayload(ms);
        byte[] arr = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(arr.AsSpan(0, 4), (uint)arr.Length);
        return arr;
    }

    private static void WriteFourCc(MemoryStream ms, string tag) =>
        ms.Write(Encoding.ASCII.GetBytes(tag.PadRight(4)[..4]));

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
