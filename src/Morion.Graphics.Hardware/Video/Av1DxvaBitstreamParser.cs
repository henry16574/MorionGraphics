using System.Buffers;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// 自包含且 100% 符合 AV1 §5.5/§5.9 規範之 OBU／標頭／Tile Group 解析器與 8-slot 邏輯 DPB，
/// 直接輸出 DXVA <see cref="DXVA_PicParams_AV1"/>、<see cref="DXVA_Tile_AV1"/> 與 128-byte 對齊之位元串緩衝區。
/// 零參考 <c>Morion.Graphics.Codecs.Av1</c>。
/// </summary>
internal sealed unsafe partial class Av1DxvaBitstreamParser
{
    public const int RefSlotCount = 8;

    /// <summary>檢查 <c>av1C</c> 4-byte 組態標頭是否為硬體 VLD Profile 0（8-bit 4:2:0 / 單色）。</summary>
    internal static bool IsProfile0EightBitConfig(ReadOnlySpan<byte> codecConfig)
    {
        if (codecConfig.Length < 4) return true;
        int seqProfile = (codecConfig[1] >> 5) & 0x07;
        bool highBitdepth = (codecConfig[2] & 0x40) != 0;
        bool twelveBit = (codecConfig[2] & 0x20) != 0;
        return seqProfile == 0 && !highBitdepth && !twelveBit;
    }

    private const int ObuSequenceHeader = 1;
    private const int ObuFrameHeader = 3;
    private const int ObuTileGroup = 4;
    private const int ObuFrame = 6;

    private const int KeyFrame = 0;
    private const int InterFrame = 1;
    private const int IntraOnlyFrame = 2;
    private const int SwitchFrame = 3;

    public struct DpbSlot
    {
        public bool Valid;
        public int PoolIndex;
        public int Width;
        public int Height;
        public int UpscaledWidth;
        public int OrderHint;
        public int FrameType;
        public int FrameId;
        public bool ShowableFrame;
        public sbyte[]? LfRefDeltas;
        public sbyte[]? LfModeDeltas;
        public byte[]? SegFeatureMask;
        public short[]? SegFeatureData;
        public int[]? GmM; // [7 * 6]
        public DXVA_PicParams_AV1_FilmGrain FilmGrain;
    }

    public struct ParsedFrame
    {
        public DXVA_PicParams_AV1 PicParams;
        public DXVA_Tile_AV1[] Tiles;
        public int TileCount;
        public byte[] Bitstream;
        public int BitstreamLength;
        public int OutputPoolIndex;
        public bool ShowFrame;
        public bool ShowExistingFrame;
        public byte RefreshFrameFlags;
        public int MatrixCoefficients;
        public bool FullRange;
        public int Width;
        public int Height;
    }

    private struct SeqHeader
    {
        public bool Valid;
        public int Profile;
        public bool StillPicture;
        public bool ReducedStillPictureHeader;
        public bool TimingInfoPresent;
        public bool EqualPictureInterval;
        public bool DecoderModelInfoPresent;
        public int FramePresentationTimeLength;
        public int BufferRemovalTimeLength;
        public int OperatingPointsCount;
        public int[]? OperatingPointIdc;
        public bool[]? OpDecoderModelPresent;
        public bool Use128x128Sb;
        public bool EnableFilterIntra;
        public bool EnableIntraEdgeFilter;
        public bool EnableInterIntraCompound;
        public bool EnableMaskedCompound;
        public bool EnableWarpedMotion;
        public bool EnableDualFilter;
        public bool EnableOrderHint;
        public bool EnableJntComp;
        public bool EnableRefFrameMvs;
        public int SeqForceScreenContentTools;
        public int SeqForceIntegerMv;
        public bool EnableSuperres;
        public bool EnableCdef;
        public bool EnableRestoration;
        public int OrderHintBits;
        public int MaxFrameWidth;
        public int MaxFrameHeight;
        public int FrameWidthBits;
        public int FrameHeightBits;
        public bool FrameIdNumbersPresent;
        public int DeltaFrameIdLength;
        public int FrameIdLength;
        public int BitDepth;
        public bool Monochrome;
        public int SubsamplingX;
        public int SubsamplingY;
        public bool FilmGrainParamsPresent;
        public int ColorRange;
        public int MatrixCoefficients;
        public bool SeparateUvDeltaQ;
    }

    private SeqHeader _seq;
    private readonly DpbSlot[] _dpb = new DpbSlot[RefSlotCount];
    private readonly int[] _poolRefCount = new int[16];

    public bool HasSequenceHeader => _seq.Valid;
    public int MaxWidth => _seq.MaxFrameWidth;
    public int MaxHeight => _seq.MaxFrameHeight;
    public int BitDepth => _seq.BitDepth == 0 ? 8 : _seq.BitDepth;
    public int MatrixCoefficients => _seq.MatrixCoefficients;
    public bool FullRange => _seq.ColorRange != 0;

    public DpbSlot GetSlot(int i) => _dpb[i];

    public void Reset()
    {
        Array.Clear(_dpb);
        Array.Clear(_poolRefCount);
    }

    public int AllocatePoolSlot()
    {
        for (int i = 0; i < 16; i++)
        {
            if (_poolRefCount[i] == 0) { _poolRefCount[i] = 1; return i; }
        }
        return -1;
    }

    public void ReleasePoolSlot(int idx)
    {
        if ((uint)idx < 16 && _poolRefCount[idx] > 0) _poolRefCount[idx]--;
    }

    public void RetainPoolSlot(int idx)
    {
        if ((uint)idx < 16) _poolRefCount[idx]++;
    }

    public bool TryParsePacket(ReadOnlySpan<byte> packetBytes, ReadOnlySpan<byte> configObus, List<ParsedFrame> outFrames)
    {
        if (!_seq.Valid && !configObus.IsEmpty)
        {
            int cPos = 0;
            while (TryReadObu(configObus, ref cPos, out int cType, out int cStart, out int cLen, out _, out _))
            {
                if (cType == ObuSequenceHeader)
                    _ = TryParseSeqHeader(configObus.Slice(cStart, cLen), ref _seq);
            }
        }

        int pos = 0;
        bool hasPending = false;
        ParsedFrame pending = default;
        var tileList = new List<(int Row, int Col, int Start, int Len)>(16);
        int tileCols = 1, tileRows = 1, tileSizeBytes = 1;

        static void FlushPending(ReadOnlySpan<byte> pkt, ref bool hasPendingRef, ref ParsedFrame pendingRef, List<(int Row, int Col, int Start, int Len)> tilesList, List<ParsedFrame> outList, Av1DxvaBitstreamParser self)
        {
            if (!hasPendingRef) return;
            hasPendingRef = false;
            if (tilesList.Count == 0) { self.ReleasePoolSlot(pendingRef.OutputPoolIndex); return; }

            int totalRaw = 0;
            for (int i = 0; i < tilesList.Count; i++) totalRaw += tilesList[i].Len;
            int padded = (totalRaw + 127) & ~127;
            byte[] bs = ArrayPool<byte>.Shared.Rent(padded);
            bs.AsSpan(0, padded).Clear();
            var tiles = ArrayPool<DXVA_Tile_AV1>.Shared.Rent(tilesList.Count);
            int off = 0;
            for (int i = 0; i < tilesList.Count; i++)
            {
                var t = tilesList[i];
                pkt.Slice(t.Start, t.Len).CopyTo(bs.AsSpan(off, t.Len));
                tiles[i] = new DXVA_Tile_AV1 { DataOffset = (uint)off, DataSize = (uint)t.Len, Row = (ushort)t.Row, Column = (ushort)t.Col, AnchorFrame = 0xFF };
                off += t.Len;
            }
            pendingRef.TileCount = tilesList.Count;
            tilesList.Clear();
            pendingRef.Bitstream = bs;
            pendingRef.BitstreamLength = padded;
            pendingRef.Tiles = tiles;
            outList.Add(pendingRef);
        }

        while (TryReadObu(packetBytes, ref pos, out int obuType, out int pStart, out int pLen, out int tid, out int sid))
        {
            ReadOnlySpan<byte> payload = packetBytes.Slice(pStart, pLen);
            switch (obuType)
            {
                case ObuSequenceHeader:
                {
                    FlushPending(packetBytes, ref hasPending, ref pending, tileList, outFrames, this);
                    bool hadSeq = _seq.Valid;
                    int prevW = _seq.MaxFrameWidth;
                    int prevH = _seq.MaxFrameHeight;
                    if (!TryParseSeqHeader(payload, ref _seq)) return false;
                    if (hadSeq && (_seq.MaxFrameWidth != prevW || _seq.MaxFrameHeight != prevH))
                        Reset();
                    break;
                }
                case ObuFrameHeader:
                case ObuFrame:
                    FlushPending(packetBytes, ref hasPending, ref pending, tileList, outFrames, this);
                    if (!_seq.Valid) return false;
                    if (!TryParseFrameHeader(payload, tid, sid, out ParsedFrame pf, out int fhBytes, out tileCols, out tileRows, out tileSizeBytes))
                        return false;
                    if (pf.ShowExistingFrame) { outFrames.Add(pf); break; }
                    pending = pf;
                    hasPending = true;
                    if (obuType == ObuFrame && fhBytes < pLen)
                        ParseTileGroup(payload.Slice(fhBytes), pStart + fhBytes, tileCols, tileRows, tileSizeBytes, tileList);
                    break;
                case ObuTileGroup:
                    if (!hasPending) return false;
                    ParseTileGroup(payload, pStart, tileCols, tileRows, tileSizeBytes, tileList);
                    break;
            }
        }
        FlushPending(packetBytes, ref hasPending, ref pending, tileList, outFrames, this);
        return outFrames.Count > 0;
    }

    private static bool TryReadObu(ReadOnlySpan<byte> data, ref int pos, out int type, out int pStart, out int pLen, out int tid, out int sid)
    {
        type = pStart = pLen = tid = sid = 0;
        if (pos >= data.Length) return false;
        byte hdr = data[pos++];
        type = (hdr >> 3) & 0x0F;
        bool hasExt = (hdr & 0x04) != 0;
        bool hasSize = (hdr & 0x02) != 0;
        if (hasExt)
        {
            if (pos >= data.Length) return false;
            byte ext = data[pos++];
            tid = (ext >> 5) & 7;
            sid = (ext >> 3) & 3;
        }
        if (hasSize)
        {
            ulong sz = 0;
            for (int i = 0; i < 8; i++)
            {
                if (pos >= data.Length) return false;
                byte b = data[pos++];
                sz |= (ulong)(b & 0x7F) << (i * 7);
                if ((b & 0x80) == 0) break;
            }
            if (pos + (long)sz > data.Length) return false;
            pStart = pos; pLen = (int)sz; pos += pLen;
        }
        else { pStart = pos; pLen = data.Length - pos; pos = data.Length; }
        return true;
    }

    private static void ParseTileGroup(ReadOnlySpan<byte> tg, int baseOffset, int cols, int rows, int tileSizeBytes, List<(int, int, int, int)> dst)
    {
        int numTiles = cols * rows;
        int start = 0, end = numTiles - 1, posBytes = 0;
        if (numTiles > 1)
        {
            var br = new BitReader(tg);
            if (br.ReadBit() != 0)
            {
                int tBits = TileLog2(1, cols) + TileLog2(1, rows);
                start = (int)br.ReadBits(tBits);
                end = (int)br.ReadBits(tBits);
            }
            posBytes = (br.BitPosition + 7) >> 3;
        }
        int off = posBytes;
        for (int i = start; i <= end; i++)
        {
            int sz;
            if (i == end) sz = tg.Length - off;
            else
            {
                if (off + tileSizeBytes > tg.Length) break;
                sz = 0;
                for (int b = 0; b < tileSizeBytes; b++) sz |= tg[off + b] << (b * 8);
                sz += 1; off += tileSizeBytes;
            }
            if (sz < 0 || off + sz > tg.Length) break;
            dst.Add((i / cols, i % cols, baseOffset + off, sz));
            off += sz;
        }
    }

    private static bool TryParseSeqHeader(ReadOnlySpan<byte> data, ref SeqHeader s)
    {
        var br = new BitReader(data);
        s = default;
        s.Profile = (int)br.ReadBits(3);
        if (s.Profile > 2) return false;
        s.StillPicture = br.ReadBit() != 0;
        s.ReducedStillPictureHeader = br.ReadBit() != 0;
        s.OperatingPointsCount = 1;
        s.OperatingPointIdc = [0];
        s.OpDecoderModelPresent = [false];
        s.SeqForceScreenContentTools = 2;
        s.SeqForceIntegerMv = 2;

        if (s.ReducedStillPictureHeader) { br.ReadBits(5); }
        else
        {
            s.TimingInfoPresent = br.ReadBit() != 0;
            int bufDelayLen = 0;
            if (s.TimingInfoPresent)
            {
                br.ReadBits(32); br.ReadBits(32);
                s.EqualPictureInterval = br.ReadBit() != 0;
                if (s.EqualPictureInterval) br.ReadUvlc();
                s.DecoderModelInfoPresent = br.ReadBit() != 0;
                if (s.DecoderModelInfoPresent)
                {
                    bufDelayLen = (int)br.ReadBits(5) + 1;
                    br.ReadBits(32);
                    s.BufferRemovalTimeLength = (int)br.ReadBits(5) + 1;
                    s.FramePresentationTimeLength = (int)br.ReadBits(5) + 1;
                }
            }
            bool initDelay = br.ReadBit() != 0;
            s.OperatingPointsCount = (int)br.ReadBits(5) + 1;
            s.OperatingPointIdc = new int[s.OperatingPointsCount];
            s.OpDecoderModelPresent = new bool[s.OperatingPointsCount];
            for (int i = 0; i < s.OperatingPointsCount; i++)
            {
                s.OperatingPointIdc[i] = (int)br.ReadBits(12);
                int lvl = (int)br.ReadBits(5);
                if (lvl > 7) br.ReadBit();
                if (s.DecoderModelInfoPresent && br.ReadBit() != 0)
                {
                    s.OpDecoderModelPresent[i] = true;
                    br.ReadBits(bufDelayLen); br.ReadBits(bufDelayLen); br.ReadBit();
                }
                if (initDelay && br.ReadBit() != 0) br.ReadBits(4);
            }
        }

        s.FrameWidthBits = (int)br.ReadBits(4) + 1;
        s.FrameHeightBits = (int)br.ReadBits(4) + 1;
        s.MaxFrameWidth = (int)br.ReadBits(s.FrameWidthBits) + 1;
        s.MaxFrameHeight = (int)br.ReadBits(s.FrameHeightBits) + 1;
        if (!s.ReducedStillPictureHeader)
        {
            s.FrameIdNumbersPresent = br.ReadBit() != 0;
            if (s.FrameIdNumbersPresent)
            {
                s.DeltaFrameIdLength = (int)br.ReadBits(4) + 2;
                s.FrameIdLength = s.DeltaFrameIdLength + (int)br.ReadBits(3) + 1;
            }
        }

        s.Use128x128Sb = br.ReadBit() != 0;
        s.EnableFilterIntra = br.ReadBit() != 0;
        s.EnableIntraEdgeFilter = br.ReadBit() != 0;
        if (!s.ReducedStillPictureHeader)
        {
            s.EnableInterIntraCompound = br.ReadBit() != 0;
            s.EnableMaskedCompound = br.ReadBit() != 0;
            s.EnableWarpedMotion = br.ReadBit() != 0;
            s.EnableDualFilter = br.ReadBit() != 0;
            s.EnableOrderHint = br.ReadBit() != 0;
            if (s.EnableOrderHint) { s.EnableJntComp = br.ReadBit() != 0; s.EnableRefFrameMvs = br.ReadBit() != 0; }
            s.SeqForceScreenContentTools = br.ReadBit() != 0 ? 2 : (int)br.ReadBit();
            if (s.SeqForceScreenContentTools > 0)
                s.SeqForceIntegerMv = br.ReadBit() != 0 ? 2 : (int)br.ReadBit();
            if (s.EnableOrderHint) s.OrderHintBits = (int)br.ReadBits(3) + 1;
        }
        s.EnableSuperres = br.ReadBit() != 0;
        s.EnableCdef = br.ReadBit() != 0;
        s.EnableRestoration = br.ReadBit() != 0;

        bool highBit = br.ReadBit() != 0;
        if (s.Profile == 2 && highBit) s.BitDepth = br.ReadBit() != 0 ? 12 : 10;
        else s.BitDepth = highBit ? 10 : 8;
        s.Monochrome = s.Profile != 1 && br.ReadBit() != 0;
        int cp = 2, tc = 2, mc = 2;
        if (br.ReadBit() != 0) { cp = (int)br.ReadBits(8); tc = (int)br.ReadBits(8); mc = (int)br.ReadBits(8); }
        s.MatrixCoefficients = mc;
        if (s.Monochrome) { s.ColorRange = (int)br.ReadBit(); s.SubsamplingX = 1; s.SubsamplingY = 1; }
        else if (cp == 1 && tc == 13 && mc == 0) { s.ColorRange = 1; s.SubsamplingX = 0; s.SubsamplingY = 0; }
        else
        {
            s.ColorRange = (int)br.ReadBit();
            if (s.Profile == 0) { s.SubsamplingX = 1; s.SubsamplingY = 1; }
            else if (s.Profile == 1) { s.SubsamplingX = 0; s.SubsamplingY = 0; }
            else if (s.BitDepth == 12) { s.SubsamplingX = (int)br.ReadBit(); s.SubsamplingY = s.SubsamplingX != 0 ? (int)br.ReadBit() : 0; }
            else { s.SubsamplingX = 1; s.SubsamplingY = 0; }
            if (s.SubsamplingX != 0 && s.SubsamplingY != 0) br.ReadBits(2);
        }
        if (!s.Monochrome) s.SeparateUvDeltaQ = br.ReadBit() != 0;
        s.FilmGrainParamsPresent = br.ReadBit() != 0;
        s.Valid = true;
        return true;
    }

    private bool TryParseFrameHeader(
        ReadOnlySpan<byte> data, int tid, int sid, out ParsedFrame pf, out int bytesRead,
        out int tileCols, out int tileRows, out int tileSizeBytes)
    {
        pf = default; bytesRead = 0; tileCols = 1; tileRows = 1; tileSizeBytes = 1;
        var br = new BitReader(data);
        ref DXVA_PicParams_AV1 pp = ref pf.PicParams;
        pp.MaxWidth = (uint)_seq.MaxFrameWidth;
        pp.MaxHeight = (uint)_seq.MaxFrameHeight;
        pp.BitDepth = (byte)_seq.BitDepth;
        pp.SeqProfile = (byte)_seq.Profile;
        pp.OrderHintBits = (byte)(_seq.EnableOrderHint ? _seq.OrderHintBits : 0);
        for (int i = 0; i < 8; i++) pp.RefFrameMapTextureIndex[i] = 0xFF;

        if (!_seq.ReducedStillPictureHeader && br.ReadBit() != 0)
        {
            int mapIdx = (int)br.ReadBits(3);
            if (_seq.DecoderModelInfoPresent && !_seq.EqualPictureInterval) br.ReadBits(_seq.FramePresentationTimeLength);
            if (_seq.FrameIdNumbersPresent) br.ReadBits(_seq.FrameIdLength);
            DpbSlot slot = _dpb[mapIdx];
            if (!slot.Valid) return false;
            if (slot.FrameType == KeyFrame)
            {
                for (int i = 0; i < RefSlotCount; i++)
                {
                    if (_dpb[i].Valid) ReleasePoolSlot(_dpb[i].PoolIndex);
                    RetainPoolSlot(slot.PoolIndex);
                    _dpb[i] = slot;
                }
            }
            RetainPoolSlot(slot.PoolIndex);
            pf.ShowExistingFrame = true;
            pf.ShowFrame = true;
            pf.OutputPoolIndex = slot.PoolIndex;
            pf.Width = slot.UpscaledWidth;
            pf.Height = slot.Height;
            pf.MatrixCoefficients = _seq.MatrixCoefficients;
            pf.FullRange = _seq.ColorRange != 0;
            bytesRead = (br.BitPosition + 7) >> 3;
            return true;
        }

        int frameType = _seq.ReducedStillPictureHeader ? KeyFrame : (int)br.ReadBits(2);
        bool showFrame = _seq.ReducedStillPictureHeader || br.ReadBit() != 0;
        bool showableFrame = showFrame ? frameType != KeyFrame : br.ReadBit() != 0;
        if (showFrame && _seq.DecoderModelInfoPresent && !_seq.EqualPictureInterval) br.ReadBits(_seq.FramePresentationTimeLength);

        bool isIntraOrKey = frameType is KeyFrame or IntraOnlyFrame;
        bool errorRes = (frameType == KeyFrame && showFrame) || frameType == SwitchFrame || _seq.ReducedStillPictureHeader || br.ReadBit() != 0;
        bool disableCdf = br.ReadBit() != 0;
        bool allowScreen = _seq.SeqForceScreenContentTools == 2 ? br.ReadBit() != 0 : _seq.SeqForceScreenContentTools != 0;
        bool forceIntMv = allowScreen && (_seq.SeqForceIntegerMv == 2 ? br.ReadBit() != 0 : _seq.SeqForceIntegerMv != 0);
        if (isIntraOrKey) forceIntMv = true;
        int frameId = _seq.FrameIdNumbersPresent ? (int)br.ReadBits(_seq.FrameIdLength) : 0;
        bool frameSizeOverride = !_seq.ReducedStillPictureHeader && (frameType == SwitchFrame || br.ReadBit() != 0);
        int orderHint = _seq.EnableOrderHint ? (int)br.ReadBits(_seq.OrderHintBits) : 0;
        int primaryRef = (!errorRes && !isIntraOrKey) ? (int)br.ReadBits(3) : 7;

        if (_seq.DecoderModelInfoPresent && br.ReadBit() != 0)
        {
            for (int i = 0; i < _seq.OperatingPointsCount; i++)
            {
                if (!_seq.OpDecoderModelPresent![i]) continue;
                int idc = _seq.OperatingPointIdc![i];
                if (idc == 0 || (((idc >> tid) & 1) != 0 && ((idc >> (sid + 8)) & 1) != 0))
                    br.ReadBits(_seq.BufferRemovalTimeLength);
            }
        }

        byte refreshFlags;
        Span<int> refIdx = stackalloc int[7];
        int frameW = _seq.MaxFrameWidth, frameH = _seq.MaxFrameHeight, upscaledW = _seq.MaxFrameWidth, superresDenom = 8;
        bool useSuperres = false, allowIntraBc = false, allowHpMv = false, switchMotion = false, useRefMvs = false;

        if (isIntraOrKey)
        {
            refreshFlags = (frameType == KeyFrame && showFrame) ? (byte)0xFF : (byte)br.ReadBits(8);
            if (refreshFlags != 0xFF && errorRes && _seq.EnableOrderHint)
                for (int i = 0; i < 8; i++) br.ReadBits(_seq.OrderHintBits);
            ReadFrameSize(ref br, false, refIdx, frameSizeOverride, out upscaledW, out frameW, out frameH, out useSuperres, out superresDenom);
            allowIntraBc = allowScreen && !useSuperres && br.ReadBit() != 0;
        }
        else
        {
            refreshFlags = frameType == SwitchFrame ? (byte)0xFF : (byte)br.ReadBits(8);
            if (errorRes && _seq.EnableOrderHint)
                for (int i = 0; i < 8; i++) br.ReadBits(_seq.OrderHintBits);
            bool shortSig = _seq.EnableOrderHint && br.ReadBit() != 0;
            if (shortSig) ResolveShortRefs(ref br, orderHint, refIdx);
            for (int i = 0; i < 7; i++)
            {
                if (!shortSig) refIdx[i] = (int)br.ReadBits(3);
                if (_seq.FrameIdNumbersPresent) br.ReadBits(_seq.DeltaFrameIdLength);
            }
            ReadFrameSize(ref br, !errorRes && frameSizeOverride, refIdx, frameSizeOverride, out upscaledW, out frameW, out frameH, out useSuperres, out superresDenom);
            allowHpMv = !forceIntMv && br.ReadBit() != 0;
            pp.InterpFilter = br.ReadBit() != 0 ? (byte)4 : (byte)br.ReadBits(2);
            switchMotion = br.ReadBit() != 0;
            useRefMvs = !errorRes && _seq.EnableRefFrameMvs && _seq.EnableOrderHint && br.ReadBit() != 0;
        }

        bool disableEndUpd = !_seq.ReducedStillPictureHeader && !disableCdf && br.ReadBit() != 0;

        // Tile info
        if (!ParseTileInfo(ref br, frameW, frameH, ref pp.Tiles, out tileCols, out tileRows, out tileSizeBytes))
            return false;

        // Quantization
        pp.Quantization.BaseQIndex = (byte)br.ReadBits(8);
        pp.Quantization.YDcDeltaQ = br.ReadBit() != 0 ? (sbyte)br.ReadSu(7) : (sbyte)0;
        if (!_seq.Monochrome)
        {
            bool diffUv = _seq.SeparateUvDeltaQ && br.ReadBit() != 0;
            pp.Quantization.UDcDeltaQ = br.ReadBit() != 0 ? (sbyte)br.ReadSu(7) : (sbyte)0;
            pp.Quantization.UAcDeltaQ = br.ReadBit() != 0 ? (sbyte)br.ReadSu(7) : (sbyte)0;
            if (diffUv)
            {
                pp.Quantization.VDcDeltaQ = br.ReadBit() != 0 ? (sbyte)br.ReadSu(7) : (sbyte)0;
                pp.Quantization.VAcDeltaQ = br.ReadBit() != 0 ? (sbyte)br.ReadSu(7) : (sbyte)0;
            }
            else { pp.Quantization.VDcDeltaQ = pp.Quantization.UDcDeltaQ; pp.Quantization.VAcDeltaQ = pp.Quantization.UAcDeltaQ; }
        }
        if (br.ReadBit() != 0)
        {
            pp.Quantization.QmY = (byte)br.ReadBits(4);
            pp.Quantization.QmU = (byte)br.ReadBits(4);
            pp.Quantization.QmV = _seq.SeparateUvDeltaQ ? (byte)br.ReadBits(4) : pp.Quantization.QmU;
        }
        else pp.Quantization.QmY = pp.Quantization.QmU = pp.Quantization.QmV = 0xFF;

        // Segmentation
        byte[] segMasks = new byte[8];
        short[] segData = new short[64];
        bool allLossless = pp.Quantization.BaseQIndex == 0 &&
            pp.Quantization.YDcDeltaQ == 0 && pp.Quantization.UDcDeltaQ == 0 && pp.Quantization.UAcDeltaQ == 0 &&
            pp.Quantization.VDcDeltaQ == 0 && pp.Quantization.VAcDeltaQ == 0;
        if (br.ReadBit() != 0)
        {
            bool updMap = primaryRef == 7 || br.ReadBit() != 0;
            bool tempUpd = primaryRef != 7 && updMap && br.ReadBit() != 0;
            bool updData = primaryRef == 7 || br.ReadBit() != 0;
            pp.Segmentation.ControlFlags = (byte)(1 | (updMap ? 2 : 0) | (updData ? 4 : 0) | (tempUpd ? 8 : 0));
            if (updData)
            {
                ReadOnlySpan<byte> sBits = [9, 7, 7, 7, 7, 3, 0, 0];
                ReadOnlySpan<byte> sSigned = [1, 1, 1, 1, 1, 0, 0, 0];
                for (int i = 0; i < 8; i++)
                {
                    byte mask = 0;
                    for (int j = 0; j < 8; j++)
                    {
                        if (br.ReadBit() != 0)
                        {
                            mask |= (byte)(1 << j);
                            int v = sBits[j] == 0 ? 0 : (sSigned[j] != 0 ? br.ReadSu(sBits[j]) : (int)br.ReadBits(sBits[j]));
                            segData[(i * 8) + j] = (short)v;
                        }
                    }
                    segMasks[i] = mask;
                }
            }
            else if (primaryRef != 7 && _dpb[refIdx[primaryRef]].SegFeatureMask is not null)
            {
                Array.Copy(_dpb[refIdx[primaryRef]].SegFeatureMask!, segMasks, 8);
                Array.Copy(_dpb[refIdx[primaryRef]].SegFeatureData!, segData, 64);
            }
            allLossless = true;
            for (int i = 0; i < 8; i++)
            {
                int q = Math.Clamp(pp.Quantization.BaseQIndex + segData[i * 8], 0, 255);
                allLossless &= (q == 0 && pp.Quantization.YDcDeltaQ == 0 && pp.Quantization.UDcDeltaQ == 0 &&
                                pp.Quantization.UAcDeltaQ == 0 && pp.Quantization.VDcDeltaQ == 0 && pp.Quantization.VAcDeltaQ == 0);
            }
            for (int i = 0; i < 8; i++) pp.Segmentation.FeatureMask[i] = segMasks[i];
            for (int i = 0; i < 64; i++) pp.Segmentation.FeatureData[i] = segData[i];
        }

        // Delta Q / LF
        bool dqPresent = pp.Quantization.BaseQIndex != 0 && br.ReadBit() != 0;
        int dqRes = dqPresent ? (int)br.ReadBits(2) : 0;
        pp.Quantization.ControlFlags = (byte)((dqPresent ? 1 : 0) | (dqRes << 1));
        bool dlfPresent = dqPresent && !allowIntraBc && br.ReadBit() != 0;
        int dlfRes = dlfPresent ? (int)br.ReadBits(2) : 0;
        bool dlfMulti = dlfPresent && br.ReadBit() != 0;

        // Loop filter (inherit deltas from primaryRef or default [1,0,0,0,-1,0,-1,-1])
        sbyte[] refDeltas = [1, 0, 0, 0, -1, 0, -1, -1];
        sbyte[] modeDeltas = [0, 0];
        bool lfDeltaEn = allLossless || allowIntraBc;
        bool lfDeltaUpd = false;
        if (!allLossless && !allowIntraBc)
        {
            pp.LoopFilter.FilterLevel[0] = (byte)br.ReadBits(6);
            pp.LoopFilter.FilterLevel[1] = (byte)br.ReadBits(6);
            if (!_seq.Monochrome && (pp.LoopFilter.FilterLevel[0] != 0 || pp.LoopFilter.FilterLevel[1] != 0))
            {
                pp.LoopFilter.FilterLevelU = (byte)br.ReadBits(6);
                pp.LoopFilter.FilterLevelV = (byte)br.ReadBits(6);
            }
            pp.LoopFilter.SharpnessLevel = (byte)br.ReadBits(3);
            if (primaryRef != 7 && _dpb[refIdx[primaryRef]].LfRefDeltas is not null)
            {
                Array.Copy(_dpb[refIdx[primaryRef]].LfRefDeltas!, refDeltas, 8);
                Array.Copy(_dpb[refIdx[primaryRef]].LfModeDeltas!, modeDeltas, 2);
            }
            lfDeltaEn = br.ReadBit() != 0;
            lfDeltaUpd = lfDeltaEn && br.ReadBit() != 0;
            if (lfDeltaUpd)
            {
                for (int i = 0; i < 8; i++) if (br.ReadBit() != 0) refDeltas[i] = (sbyte)br.ReadSu(7);
                for (int i = 0; i < 2; i++) if (br.ReadBit() != 0) modeDeltas[i] = (sbyte)br.ReadSu(7);
            }
        }
        for (int i = 0; i < 8; i++) pp.LoopFilter.RefDeltas[i] = refDeltas[i];
        for (int i = 0; i < 2; i++) pp.LoopFilter.ModeDeltas[i] = modeDeltas[i];
        pp.LoopFilter.ControlFlags = (byte)((lfDeltaEn ? 1 : 0) | (lfDeltaUpd ? 2 : 0) | (dlfMulti ? 4 : 0) | (dlfPresent ? 8 : 0));
        pp.LoopFilter.DeltaLfRes = (byte)dlfRes;

        // CDEF
        if (!allLossless && _seq.EnableCdef && !allowIntraBc)
        {
            int damp = (int)br.ReadBits(2);
            int cBits = (int)br.ReadBits(2);
            pp.Cdef.ControlFlags = (byte)((damp & 3) | ((cBits & 3) << 2));
            int n = 1 << cBits;
            for (int i = 0; i < n; i++)
            {
                int yp = (int)br.ReadBits(4), ys = (int)br.ReadBits(2);
                pp.Cdef.YStrengths[i] = (byte)((yp & 0x3F) | ((ys & 3) << 6));
                if (!_seq.Monochrome)
                {
                    int up = (int)br.ReadBits(4), us = (int)br.ReadBits(2);
                    pp.Cdef.UvStrengths[i] = (byte)((up & 0x3F) | ((us & 3) << 6));
                }
            }
        }

        // Loop restoration
        pp.LoopFilter.Log2RestorationUnitSize[0] = 8;
        pp.LoopFilter.Log2RestorationUnitSize[1] = 8;
        pp.LoopFilter.Log2RestorationUnitSize[2] = 8;
        if ((!allLossless || useSuperres) && _seq.EnableRestoration && !allowIntraBc)
        {
            int nPlanes = _seq.Monochrome ? 1 : 3;
            Span<byte> rawLr = stackalloc byte[3];
            ReadOnlySpan<byte> remapLr = [0, 3, 1, 2];
            bool anyLr = false;
            for (int p = 0; p < nPlanes; p++)
            {
                byte t = (byte)br.ReadBits(2);
                rawLr[p] = t;
                pp.LoopFilter.FrameRestorationType[p] = remapLr[t];
                if (t != 0) anyLr = true;
            }
            if (anyLr)
            {
                int yLog = _seq.Use128x128Sb ? 7 : 6;
                int sh = (int)br.ReadBit();
                yLog += sh;
                if (sh != 0 && !_seq.Use128x128Sb) yLog += (int)br.ReadBit();
                int uvSh = (_seq.SubsamplingX != 0 && _seq.SubsamplingY != 0 && (rawLr[1] != 0 || rawLr[2] != 0)) ? (int)br.ReadBit() : 0;
                pp.LoopFilter.Log2RestorationUnitSize[0] = (ushort)yLog;
                pp.LoopFilter.Log2RestorationUnitSize[1] = (ushort)(yLog - uvSh);
                pp.LoopFilter.Log2RestorationUnitSize[2] = (ushort)(yLog - uvSh);
            }
        }

        int txMode = allLossless ? 0 : (br.ReadBit() != 0 ? 2 : 1);
        bool refSelect = !isIntraOrKey && br.ReadBit() != 0;
        bool skipModeAllowed = refSelect && !isIntraOrKey && _seq.EnableOrderHint && CanUseSkipMode(orderHint, refIdx);
        bool skipMode = skipModeAllowed && br.ReadBit() != 0;
        bool allowWarp = !errorRes && !isIntraOrKey && _seq.EnableWarpedMotion && br.ReadBit() != 0;
        bool reducedTx = br.ReadBit() != 0;

        // Global motion (exact subexp decoding matching AV1 §5.9.24)
        int[] gmStore = new int[7 * 6];
        for (int i = 0; i < 7; i++)
        {
            ref DXVA_PicEntry_AV1 fe = ref pp.GetFrameRef(i);
            gmStore[(i * 6) + 2] = 65536; gmStore[(i * 6) + 5] = 65536;
            fe.WmMat[2] = 65536; fe.WmMat[5] = 65536;
            fe.Index = (byte)(isIntraOrKey ? 0xFF : refIdx[i]);
            if (isIntraOrKey) continue;
            int type = br.ReadBit() == 0 ? 0 : (br.ReadBit() != 0 ? 2 : (br.ReadBit() != 0 ? 1 : 3));
            if (type != 0)
            {
                int[]? prev = (primaryRef != 7) ? _dpb[refIdx[primaryRef]].GmM : null;
                int p0 = prev is not null ? prev[i * 6] : 0, p1 = prev is not null ? prev[(i * 6) + 1] : 0;
                int p2 = prev is not null ? prev[(i * 6) + 2] : 65536, p3 = prev is not null ? prev[(i * 6) + 3] : 0;
                int p4 = prev is not null ? prev[(i * 6) + 4] : 0, p5 = prev is not null ? prev[(i * 6) + 5] : 65536;
                int m0, m1, m2 = 65536, m3 = 0, m4, m5, bits, shift;
                if (type >= 2) { m2 = 65536 + (2 * ReadSignedSubexp(ref br, (p2 - 65536) >> 1, 12)); m3 = 2 * ReadSignedSubexp(ref br, p3 >> 1, 12); bits = 12; shift = 10; }
                else { bits = allowHpMv ? 9 : 8; shift = allowHpMv ? 13 : 14; }
                if (type == 3) { m4 = 2 * ReadSignedSubexp(ref br, p4 >> 1, 12); m5 = 65536 + (2 * ReadSignedSubexp(ref br, (p5 - 65536) >> 1, 12)); }
                else { m4 = -m3; m5 = m2; }
                m0 = ReadSignedSubexp(ref br, p0 >> shift, bits) * (1 << shift);
                m1 = ReadSignedSubexp(ref br, p1 >> shift, bits) * (1 << shift);
                gmStore[i * 6] = fe.WmMat[0] = m0; gmStore[(i * 6) + 1] = fe.WmMat[1] = m1;
                gmStore[(i * 6) + 2] = fe.WmMat[2] = m2; gmStore[(i * 6) + 3] = fe.WmMat[3] = m3;
                gmStore[(i * 6) + 4] = fe.WmMat[4] = m4; gmStore[(i * 6) + 5] = fe.WmMat[5] = m5;
            }
            fe.GlobalMotionFlags = (byte)((type & 3) << 1);
            DpbSlot rs = _dpb[refIdx[i]];
            fe.Width = (uint)rs.UpscaledWidth;
            fe.Height = (uint)rs.Height;
        }

        // Skip film_grain_params cleanly to land on exact byte boundary before tile group
        if (_seq.FilmGrainParamsPresent && (showFrame || showableFrame))
        {
            if (!SkipAndFillFilmGrain(ref br, ref pp.FilmGrain, _seq.Monochrome, _seq.MatrixCoefficients == 0, frameType, _dpb))
                return false;
        }

        pp.CodingParamToolFlags =
            (_seq.Use128x128Sb ? 1u << 0 : 0) |
            (_seq.EnableIntraEdgeFilter ? 1u << 1 : 0) |
            (_seq.EnableInterIntraCompound ? 1u << 2 : 0) |
            (_seq.EnableMaskedCompound ? 1u << 3 : 0) |
            (allowWarp ? 1u << 4 : 0) |
            (_seq.EnableDualFilter ? 1u << 5 : 0) |
            (_seq.EnableJntComp ? 1u << 6 : 0) |
            (allowScreen ? 1u << 7 : 0) |
            (forceIntMv ? 1u << 8 : 0) |
            (_seq.EnableCdef ? 1u << 9 : 0) |
            (_seq.EnableRestoration ? 1u << 10 : 0) |
            (_seq.FilmGrainParamsPresent ? 1u << 11 : 0) |
            (allowIntraBc ? 1u << 12 : 0) |
            (allowHpMv ? 1u << 13 : 0) |
            (switchMotion ? 1u << 14 : 0) |
            (_seq.EnableFilterIntra ? 1u << 15 : 0) |
            (disableEndUpd ? 1u << 16 : 0) |
            (disableCdf ? 1u << 17 : 0) |
            (refSelect ? 1u << 18 : 0) |
            (skipMode ? 1u << 19 : 0) |
            (reducedTx ? 1u << 20 : 0) |
            (useSuperres ? 1u << 21 : 0) |
            ((uint)(txMode & 3) << 22) |
            (useRefMvs ? 1u << 24 : 0) |
            (_seq.EnableRefFrameMvs ? 1u << 25 : 0) |
            (1u << 26);

        pp.FormatAndPictureInfoFlags = (byte)(
            (frameType & 3) | (showFrame ? 1 << 2 : 0) | (showableFrame ? 1 << 3 : 0) |
            ((_seq.SubsamplingX & 1) << 4) | ((_seq.SubsamplingY & 1) << 5) | ((_seq.Monochrome ? 1 : 0) << 6));

        pp.Width = (uint)frameW; pp.Height = (uint)frameH;
        pp.SuperresDenom = (byte)superresDenom;
        pp.PrimaryRefFrame = (byte)primaryRef;
        pp.OrderHint = (byte)orderHint;
        pp.StatusReportFeedbackNumber = 0;

        int outPool = AllocatePoolSlot();
        if (outPool < 0) return false;
        pp.CurrPicTextureIndex = (byte)outPool;
        for (int i = 0; i < RefSlotCount; i++)
            pp.RefFrameMapTextureIndex[i] = _dpb[i].Valid ? (byte)_dpb[i].PoolIndex : (byte)0xFF;

        if (refreshFlags != 0)
        {
            for (int i = 0; i < RefSlotCount; i++)
            {
                if ((refreshFlags & (1 << i)) == 0) continue;
                if (_dpb[i].Valid) ReleasePoolSlot(_dpb[i].PoolIndex);
                RetainPoolSlot(outPool);
                _dpb[i] = new DpbSlot
                {
                    Valid = true, PoolIndex = outPool, Width = frameW, UpscaledWidth = upscaledW, Height = frameH,
                    OrderHint = orderHint, FrameType = frameType, FrameId = frameId, ShowableFrame = showableFrame,
                    LfRefDeltas = refDeltas, LfModeDeltas = modeDeltas, SegFeatureMask = segMasks, SegFeatureData = segData, GmM = gmStore,
                    FilmGrain = pp.FilmGrain
                };
            }
        }

        pf.OutputPoolIndex = outPool; pf.ShowFrame = showFrame; pf.RefreshFrameFlags = refreshFlags;
        pf.Width = upscaledW; pf.Height = frameH; pf.MatrixCoefficients = _seq.MatrixCoefficients; pf.FullRange = _seq.ColorRange != 0;
        bytesRead = (br.BitPosition + 7) >> 3;
        return true;
    }

    private void ReadFrameSize(ref BitReader br, bool useRef, scoped Span<int> refIdx, bool overrideSz, out int upW, out int fw, out int fh, out bool useSr, out int srDenom)
    {
        upW = _seq.MaxFrameWidth; fh = _seq.MaxFrameHeight;
        bool found = false;
        if (useRef)
        {
            for (int i = 0; i < 7; i++)
            {
                if (br.ReadBit() != 0) { var r = _dpb[refIdx[i]]; upW = r.UpscaledWidth; fh = r.Height; found = true; break; }
            }
        }
        if (!found && overrideSz) { upW = (int)br.ReadBits(_seq.FrameWidthBits) + 1; fh = (int)br.ReadBits(_seq.FrameHeightBits) + 1; }
        useSr = _seq.EnableSuperres && br.ReadBit() != 0;
        if (useSr) { srDenom = 9 + (int)br.ReadBits(3); fw = Math.Max(((upW * 8) + (srDenom >> 1)) / srDenom, Math.Min(16, upW)); }
        else { srDenom = 8; fw = upW; }
        if (!found && br.ReadBit() != 0) { br.ReadBits(16); br.ReadBits(16); }
    }
}
