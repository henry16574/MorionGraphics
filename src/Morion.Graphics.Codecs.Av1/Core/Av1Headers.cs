using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 規格 <c>sequence_header_obu()</c>（§5.5 / <c>dav1d/src/obu.c</c>）解析結果。</summary>
internal sealed class Av1SequenceHeader
{
    public int Profile { get; init; }
    public bool StillPicture { get; init; }
    public bool ReducedStillPictureHeader { get; init; }
    public int OperatingPointsCount { get; init; } = 1;
    public int SeqLevelIdx0 { get; init; }
    public bool TimingInfoPresent { get; init; }
    public uint NumUnitsInDisplayTick { get; init; }
    public uint TimeScale { get; init; }
    public bool EqualPictureInterval { get; init; }
    public uint NumTicksPerPictureMinus1 { get; init; }
    public bool DecoderModelInfoPresent { get; init; }
    public int FramePresentationTimeLength { get; init; }
    public int BufferRemovalTimeLength { get; init; }
    public bool FrameIdNumbersPresent { get; init; }
    public int FrameIdLength { get; init; }
    public int DeltaFrameIdLength { get; init; }
    public int WidthBits { get; init; } = 16;
    public int HeightBits { get; init; } = 16;
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Use128x128Superblock { get; init; }
    public bool EnableFilterIntra { get; init; }
    public bool EnableIntraEdgeFilter { get; init; }
    public bool EnableInterIntraCompound { get; init; }
    public bool EnableMaskedCompound { get; init; }
    public bool EnableWarpedMotion { get; init; }
    public bool EnableDualFilter { get; init; }
    public bool EnableOrderHint { get; init; }
    public bool EnableJntComp { get; init; }
    public bool EnableRefFrameMvs { get; init; }
    public int OrderHintBits { get; init; }
    public int SeqForceScreenContentTools { get; init; } = 2; // 2 = SELECT
    public int SeqForceIntegerMv { get; init; } = 2;          // 2 = SELECT
    public bool EnableSuperres { get; init; }
    public bool EnableCdef { get; init; }
    public bool EnableRestoration { get; init; }
    public int BitDepth { get; init; } = 8;
    public bool Monochrome { get; init; }
    public bool ColorDescriptionPresent { get; init; }
    public int SubsamplingX { get; init; }
    public int SubsamplingY { get; init; }
    public int ColorPrimaries { get; init; } = 2;
    public int TransferCharacteristics { get; init; } = 2;
    public int MatrixCoefficients { get; init; } = 2;
    public bool FullRange { get; init; }
    public int ChromaSamplePosition { get; init; }
    public bool SeparateUvDeltaQ { get; init; }
    public bool FilmGrainParamsPresent { get; init; }
    public int[] OperatingPointIdc { get; init; } = [0];
    public bool[] OpDecoderModelPresent { get; init; } = [false];
    public int MaxSample => (1 << BitDepth) - 1;
}

/// <summary>AV1 每個 Segment 的特徵資料。</summary>
internal struct Av1SegmentData
{
    public short DeltaQ;
    public sbyte DeltaLfYV;
    public sbyte DeltaLfYH;
    public sbyte DeltaLfU;
    public sbyte DeltaLfV;
    public sbyte RefFrame;
    public bool Skip;
    public bool GlobalMv;
}

/// <summary>AV1 Film Grain 合成參數（§5.9.30）。</summary>
internal sealed class Av1FilmGrainParams
{
    public static Av1FilmGrainParams None { get; } = new();

    public bool ApplyGrain { get; set; }
    public ushort Seed { get; set; }
    public int NumYPoints { get; set; }
    public byte[] YPointsX { get; } = new byte[14];
    public byte[] YPointsY { get; } = new byte[14];
    public bool ChromaScalingFromLuma { get; set; }
    public int NumCbPoints { get; set; }
    public byte[] CbPointsX { get; } = new byte[10];
    public byte[] CbPointsY { get; } = new byte[10];
    public int NumCrPoints { get; set; }
    public byte[] CrPointsX { get; } = new byte[10];
    public byte[] CrPointsY { get; } = new byte[10];
    public int ScalingShift { get; set; } = 8;
    public int ArCoeffLag { get; set; }
    public sbyte[] ArCoeffsY { get; } = new sbyte[24];
    public sbyte[] ArCoeffsCb { get; } = new sbyte[25];
    public sbyte[] ArCoeffsCr { get; } = new sbyte[25];
    public int ArCoeffShift { get; set; } = 6;
    public int GrainScaleShift { get; set; }
    public int CbMult { get; set; }
    public int CbLumaMult { get; set; }
    public int CbOffset { get; set; }
    public int CrMult { get; set; }
    public int CrLumaMult { get; set; }
    public int CrOffset { get; set; }
    public bool OverlapFlag { get; set; }
    public bool ClipToRestrictedRange { get; set; }
}

/// <summary>AV1 規格 Keyframe / Intra-Only <c>frame_header_obu()</c> 解析結果。</summary>
internal sealed partial class Av1FrameHeader
{
    public bool ShowExistingFrame { get; set; }
    public int FrameToShowMapIdx { get; set; }
    public int FrameId { get; set; }
    public Av1FrameType FrameType { get; set; }
    public bool IsKeyOrIntra => FrameType is Av1FrameType.KeyFrame or Av1FrameType.IntraOnlyFrame;
    public bool IsInterOrSwitch => FrameType is Av1FrameType.InterFrame or Av1FrameType.SwitchFrame;
    public bool ShowFrame { get; set; }
    public bool ShowableFrame { get; set; }
    public bool ErrorResilientMode { get; set; }
    public bool DisableCdfUpdate { get; set; }
    public bool AllowScreenContentTools { get; set; }
    public bool ForceIntegerMv { get; set; }
    public bool FrameSizeOverride { get; set; }
    public int OrderHint { get; set; }
    public int PrimaryRefFrame { get; set; } = Av1Constants.PrimaryRefNone;
    public bool AllowIntraBc { get; set; }
    public bool AllowHighPrecisionMv { get; set; }
    public Av1FilterMode SubpelFilterMode { get; set; } = Av1FilterMode.Regular;
    public bool IsMotionModeSwitchable { get; set; }
    public bool UseRefFrameMvs { get; set; }
    public bool FrameRefsShortSignaling { get; set; }
    public sbyte[] RefFrameIdx { get; } = new sbyte[7];
    public bool ReferenceSelect { get; set; }
    public bool SkipModeAllowed { get; set; }
    public bool SkipModePresent { get; set; }
    public sbyte[] SkipModeRefs { get; } = new sbyte[2];
    public bool AllowWarpedMotion { get; set; }
    public Av1WarpParams[] GlobalMotion { get; } = new Av1WarpParams[7];
    public bool RefreshContext { get; set; }
    public byte RefreshFrameFlags { get; set; } = 0xFF;

    public int FrameWidth { get; set; }       // coded width (before superres)
    public int UpscaledWidth { get; set; }    // width after superres
    public int FrameHeight { get; set; }
    public int RenderWidth { get; set; }
    public int RenderHeight { get; set; }
    public bool SuperresEnabled { get; set; }
    public int SuperresDenom { get; set; } = 8;
    public int MiCols { get; set; }           // coded width aligned to 8px / 4
    public int MiRows { get; set; }           // height aligned to 8px / 4
    public int UpscaledMiCols { get; set; }

    // Tiling
    public bool UniformTiling { get; set; }
    public int TileColsLog2 { get; set; }
    public int TileRowsLog2 { get; set; }
    public int TileCols { get; set; }
    public int TileRows { get; set; }
    public int[] TileColStartSb { get; } = new int[Av1Constants.MaxTileCols + 1];
    public int[] TileRowStartSb { get; } = new int[Av1Constants.MaxTileRows + 1];
    public int ContextUpdateTileId { get; set; }
    public int TileSizeBytes { get; set; }

    // Quantization
    public int BaseQIdx { get; set; }
    public int DeltaQYDc { get; set; }
    public int DeltaQUDc { get; set; }
    public int DeltaQUAc { get; set; }
    public int DeltaQVDc { get; set; }
    public int DeltaQVAc { get; set; }
    public bool UsingQMatrix { get; set; }
    public int QmY { get; set; }
    public int QmU { get; set; }
    public int QmV { get; set; }

    // Segmentation
    public bool SegEnabled { get; set; }
    public bool SegUpdateMap { get; set; }
    public bool SegTemporal { get; set; }
    public bool SegUpdateData { get; set; }
    public bool SegPreSkip { get; set; }
    public int SegLastActiveId { get; set; } = -1;
    public Av1SegmentData[] SegData { get; } = new Av1SegmentData[Av1Constants.MaxSegments];
    public int[] SegQIdx { get; } = new int[Av1Constants.MaxSegments];
    public bool[] SegLossless { get; } = new bool[Av1Constants.MaxSegments];
    public bool AllLossless { get; set; }

    // Delta Q / LF
    public bool DeltaQPresent { get; set; }
    public int DeltaQResLog2 { get; set; }
    public bool DeltaLfPresent { get; set; }
    public int DeltaLfResLog2 { get; set; }
    public bool DeltaLfMulti { get; set; }

    // Loop filter
    public int[] LfLevel { get; } = new int[4]; // [0]=Y_V, [1]=Y_H, [2]=U, [3]=V
    public int LfSharpness { get; set; }
    public bool LfDeltaEnabled { get; set; }
    public sbyte[] LfRefDeltas { get; } = [1, 0, 0, 0, -1, 0, -1, -1];
    public sbyte[] LfModeDeltas { get; } = [0, 0];

    // CDEF
    public int CdefDamping { get; set; }
    public int CdefBits { get; set; }
    public int[] CdefYStrength { get; } = new int[8];
    public int[] CdefUvStrength { get; } = new int[8];

    // Loop Restoration
    public Av1RestorationType[] RestorationType { get; } = new Av1RestorationType[3];
    public int[] RestorationUnitSizeLog2 { get; } = [8, 8, 8];

    // Transform & misc
    public Av1TxMode TxMode { get; set; }
    public bool ReducedTxSet { get; set; }

    public Av1FilmGrainParams FilmGrain { get; set; } = Av1FilmGrainParams.None;
}

/// <summary>AV1 <c>sequence_header_obu()</c> 與完整 <c>frame_header_obu()</c> 解析器（支援 Key / Intra-Only / Inter / Switch / ShowExistingFrame）。</summary>
internal static partial class Av1HeadersParser
{
    internal const int MaxPixelCount = 64_000_000;
    private const int ColorPrimariesBt709 = 1;
    private const int TransferSrgb = 13;
    private const int MatrixIdentity = 0;

    public static bool TryParseSequenceHeader(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out Av1SequenceHeader? header)
    {
        header = null;
        var br = new Av1BitReader(payload);
        int profile = (int)br.ReadBits(3);
        if (profile > 2) return false;
        bool still = br.ReadBit() == 1;
        bool reduced = br.ReadBit() == 1;
        bool timingPresent = false, eqInterval = false, decModelPresent = false;
        uint numUnitsInDisplayTick = 0, timeScale = 0, numTicksPerPictureMinus1 = 0;
        int fptLen = 0, brtLen = 0, opCount = 1, level0 = 0;
        int[] opIdc = [0];
        bool[] opDecModel = [false];

        if (reduced)
        {
            level0 = (int)br.ReadBits(5);
        }
        else
        {
            timingPresent = br.ReadBit() == 1;
            int bufDelayLen = 0;
            if (timingPresent)
            {
                numUnitsInDisplayTick = br.ReadBits(32);
                timeScale = br.ReadBits(32);
                eqInterval = br.ReadBit() == 1;
                if (eqInterval) numTicksPerPictureMinus1 = br.ReadUvlc();
                decModelPresent = br.ReadBit() == 1;
                if (decModelPresent)
                {
                    bufDelayLen = (int)br.ReadBits(5) + 1;
                    _ = br.ReadBits(32);
                    brtLen = (int)br.ReadBits(5) + 1;
                    fptLen = (int)br.ReadBits(5) + 1;
                }
            }
            bool initDispPresent = br.ReadBit() == 1;
            opCount = (int)br.ReadBits(5) + 1;
            opIdc = new int[opCount];
            opDecModel = new bool[opCount];
            for (int i = 0; i < opCount; i++)
            {
                opIdc[i] = (int)br.ReadBits(12);
                int lvl = (int)br.ReadBits(5);
                if (i == 0) level0 = lvl;
                if (lvl > 7) _ = br.ReadBit();
                if (decModelPresent && br.ReadBit() == 1)
                {
                    opDecModel[i] = true;
                    _ = br.ReadBits(bufDelayLen);
                    _ = br.ReadBits(bufDelayLen);
                    _ = br.ReadBit();
                }
                if (initDispPresent && br.ReadBit() == 1) _ = br.ReadBits(4);
            }
        }

        int wBits = (int)br.ReadBits(4) + 1;
        int hBits = (int)br.ReadBits(4) + 1;
        int width = (int)br.ReadBits(wBits) + 1;
        int height = (int)br.ReadBits(hBits) + 1;
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixelCount)
            return false;

        bool frameIdPresent = !reduced && br.ReadBit() == 1;
        int deltaFrameIdLen = 0, frameIdLen = 0;
        if (frameIdPresent)
        {
            deltaFrameIdLen = (int)br.ReadBits(4) + 2;
            frameIdLen = deltaFrameIdLen + (int)br.ReadBits(3) + 1;
        }

        bool sb128 = br.ReadBit() == 1;
        bool filterIntra = br.ReadBit() == 1;
        bool intraEdge = br.ReadBit() == 1;
        bool enableInterIntraCompound = false, enableMaskedCompound = false;
        bool enableWarpedMotion = false, enableDualFilter = false;
        bool enableOrderHint = false, enableJntComp = false, enableRefFrameMvs = false;
        int orderHintBits = 0, forceSct = 2, forceIntMv = 2;
        if (!reduced)
        {
            enableInterIntraCompound = br.ReadBit() == 1;
            enableMaskedCompound = br.ReadBit() == 1;
            enableWarpedMotion = br.ReadBit() == 1;
            enableDualFilter = br.ReadBit() == 1;
            enableOrderHint = br.ReadBit() == 1;
            if (enableOrderHint)
            {
                enableJntComp = br.ReadBit() == 1;
                enableRefFrameMvs = br.ReadBit() == 1;
            }
            forceSct = br.ReadBit() != 0 ? 2 : br.ReadBit();
            if (forceSct > 0)
                forceIntMv = br.ReadBit() != 0 ? 2 : br.ReadBit();
            if (enableOrderHint)
                orderHintBits = (int)br.ReadBits(3) + 1;
        }

        bool superres = br.ReadBit() == 1;
        bool cdef = br.ReadBit() == 1;
        bool restoration = br.ReadBit() == 1;

        bool highBitdepth = br.ReadBit() == 1;
        int bitDepth = profile == 2 && highBitdepth ? (br.ReadBit() == 1 ? 12 : 10) : (highBitdepth ? 10 : 8);
        bool mono = profile != 1 && br.ReadBit() == 1;
        int primaries = 2, transfer = 2, matrix = 2;
        bool colorDescPresent = br.ReadBit() == 1;
        if (colorDescPresent)
        {
            primaries = (int)br.ReadBits(8);
            transfer = (int)br.ReadBits(8);
            matrix = (int)br.ReadBits(8);
        }

        bool fullRange;
        int subX, subY, chromaPos = 0;
        bool separateUv = false;
        if (mono)
        {
            fullRange = br.ReadBit() == 1;
            subX = subY = 1;
        }
        else
        {
            if (primaries == ColorPrimariesBt709 && transfer == TransferSrgb && matrix == MatrixIdentity)
            {
                fullRange = true;
                subX = subY = 0;
            }
            else
            {
                fullRange = br.ReadBit() == 1;
                if (profile == 0) { subX = 1; subY = 1; }
                else if (profile == 1) { subX = 0; subY = 0; }
                else if (bitDepth == 12)
                {
                    subX = br.ReadBit();
                    subY = subX != 0 ? br.ReadBit() : 0;
                }
                else { subX = 1; subY = 0; }
                if (subX != 0 && subY != 0) chromaPos = (int)br.ReadBits(2);
            }
            separateUv = br.ReadBit() == 1;
        }

        bool filmGrain = br.ReadBit() == 1;
        if (br.BitsRemaining < 0) return false;

        header = new Av1SequenceHeader
        {
            Profile = profile, StillPicture = still, ReducedStillPictureHeader = reduced,
            OperatingPointsCount = opCount, SeqLevelIdx0 = level0,
            TimingInfoPresent = timingPresent,
            NumUnitsInDisplayTick = numUnitsInDisplayTick,
            TimeScale = timeScale,
            EqualPictureInterval = eqInterval,
            NumTicksPerPictureMinus1 = numTicksPerPictureMinus1,
            DecoderModelInfoPresent = decModelPresent, FramePresentationTimeLength = fptLen,
            BufferRemovalTimeLength = brtLen, FrameIdNumbersPresent = frameIdPresent,
            FrameIdLength = frameIdLen, DeltaFrameIdLength = deltaFrameIdLen,
            WidthBits = wBits, HeightBits = hBits, Width = width, Height = height,
            Use128x128Superblock = sb128, EnableFilterIntra = filterIntra, EnableIntraEdgeFilter = intraEdge,
            EnableInterIntraCompound = enableInterIntraCompound,
            EnableMaskedCompound = enableMaskedCompound,
            EnableWarpedMotion = enableWarpedMotion,
            EnableDualFilter = enableDualFilter,
            EnableOrderHint = enableOrderHint,
            EnableJntComp = enableJntComp,
            EnableRefFrameMvs = enableRefFrameMvs,
            OrderHintBits = orderHintBits,
            SeqForceScreenContentTools = forceSct, SeqForceIntegerMv = forceIntMv,
            EnableSuperres = superres, EnableCdef = cdef, EnableRestoration = restoration,
            BitDepth = bitDepth, Monochrome = mono, ColorDescriptionPresent = colorDescPresent,
            SubsamplingX = subX, SubsamplingY = subY,
            ColorPrimaries = primaries, TransferCharacteristics = transfer, MatrixCoefficients = matrix,
            FullRange = fullRange, ChromaSamplePosition = chromaPos, SeparateUvDeltaQ = separateUv,
            FilmGrainParamsPresent = filmGrain, OperatingPointIdc = opIdc, OpDecoderModelPresent = opDecModel
        };
        return true;
    }

    /// <summary>解析完整 <c>frame_header_obu()</c>，並回傳對齊後之位元組消耗位置（供合併 <c>OBU_FRAME</c> 接續 Tile Group）。</summary>
    public static bool TryParseFrameHeader(
        ReadOnlySpan<byte> payload,
        Av1SequenceHeader seq,
        int temporalId,
        int spatialId,
        [NotNullWhen(true)] out Av1FrameHeader? hdr,
        out int bytesConsumed,
        Av1ReferenceSlot?[]? refSlots = null,
        bool usePool = false)
    {
        hdr = null;
        bytesConsumed = 0;
        var br = new Av1BitReader(payload);
        var fh = usePool ? Av1FrameHeader.Rent() : new Av1FrameHeader();

        fh.ShowExistingFrame = !seq.ReducedStillPictureHeader && br.ReadBit() == 1;
        if (fh.ShowExistingFrame)
        {
            fh.FrameToShowMapIdx = (int)br.ReadBits(3);
            if (seq.DecoderModelInfoPresent && !seq.EqualPictureInterval)
                _ = br.ReadBits(seq.FramePresentationTimeLength);
            if (seq.FrameIdNumbersPresent)
            {
                fh.FrameId = (int)br.ReadBits(seq.FrameIdLength);
                Av1ReferenceSlot? refSlot = refSlots is not null ? refSlots[fh.FrameToShowMapIdx] : null;
                if (refSlot is null || refSlot.FrameHeader.FrameId != fh.FrameId)
                    return false;
            }
            if (br.BitsRemaining < 0) return false;
            br.ByteAlign();
            bytesConsumed = br.BytePosition;
            hdr = fh;
            return true;
        }

        fh.FrameType = seq.ReducedStillPictureHeader ? Av1FrameType.KeyFrame : (Av1FrameType)br.ReadBits(2);
        fh.ShowFrame = seq.ReducedStillPictureHeader || br.ReadBit() == 1;
        if (fh.ShowFrame)
        {
            if (seq.DecoderModelInfoPresent && !seq.EqualPictureInterval)
                _ = br.ReadBits(seq.FramePresentationTimeLength);
            fh.ShowableFrame = fh.FrameType != Av1FrameType.KeyFrame;
        }
        else
        {
            fh.ShowableFrame = br.ReadBit() == 1;
        }

        fh.ErrorResilientMode = (fh.FrameType == Av1FrameType.KeyFrame && fh.ShowFrame) ||
                                fh.FrameType == Av1FrameType.SwitchFrame ||
                                seq.ReducedStillPictureHeader || br.ReadBit() == 1;
        fh.DisableCdfUpdate = br.ReadBit() == 1;
        fh.AllowScreenContentTools = seq.SeqForceScreenContentTools == 2
            ? br.ReadBit() == 1
            : seq.SeqForceScreenContentTools != 0;
        if (fh.AllowScreenContentTools)
        {
            fh.ForceIntegerMv = seq.SeqForceIntegerMv == 2
                ? br.ReadBit() == 1
                : seq.SeqForceIntegerMv != 0;
        }
        else
        {
            fh.ForceIntegerMv = false;
        }
        if (fh.IsKeyOrIntra)
            fh.ForceIntegerMv = true;

        if (seq.FrameIdNumbersPresent)
            fh.FrameId = (int)br.ReadBits(seq.FrameIdLength);

        fh.FrameSizeOverride = seq.ReducedStillPictureHeader
            ? false
            : fh.FrameType == Av1FrameType.SwitchFrame || br.ReadBit() == 1;
        fh.OrderHint = seq.EnableOrderHint ? (int)br.ReadBits(seq.OrderHintBits) : 0;
        fh.PrimaryRefFrame = !fh.ErrorResilientMode && fh.IsInterOrSwitch
            ? (int)br.ReadBits(3)
            : Av1Constants.PrimaryRefNone;

        if (seq.DecoderModelInfoPresent && br.ReadBit() == 1)
        {
            for (int i = 0; i < seq.OperatingPointsCount; i++)
            {
                if (!seq.OpDecoderModelPresent[i]) continue;
                int idc = seq.OperatingPointIdc[i];
                bool inTemp = ((idc >> temporalId) & 1) != 0;
                bool inSpat = ((idc >> (spatialId + 8)) & 1) != 0;
                if (idc == 0 || (inTemp && inSpat)) _ = br.ReadBits(seq.BufferRemovalTimeLength);
            }
        }

        if (fh.IsKeyOrIntra)
        {
            fh.RefreshFrameFlags = fh.FrameType == Av1FrameType.KeyFrame && fh.ShowFrame
                ? (byte)0xFF
                : (byte)br.ReadBits(8);
            if (fh.RefreshFrameFlags != 0xFF && fh.ErrorResilientMode && seq.EnableOrderHint)
            {
                for (int i = 0; i < 8; i++) _ = br.ReadBits(seq.OrderHintBits);
            }
            if (!TryReadFrameSizeWithRefs(ref br, seq, fh, useRef: false, refSlots))
                return false;
            fh.AllowIntraBc = fh.AllowScreenContentTools && !fh.SuperresEnabled && br.ReadBit() == 1;
            fh.UseRefFrameMvs = false;
        }
        else
        {
            fh.AllowIntraBc = false;
            fh.RefreshFrameFlags = fh.FrameType == Av1FrameType.SwitchFrame
                ? (byte)0xFF
                : (byte)br.ReadBits(8);
            if (fh.ErrorResilientMode && seq.EnableOrderHint)
            {
                for (int i = 0; i < 8; i++) _ = br.ReadBits(seq.OrderHintBits);
            }
            fh.FrameRefsShortSignaling = seq.EnableOrderHint && br.ReadBit() == 1;
            if (fh.FrameRefsShortSignaling && !TryParseShortRefSignaling(ref br, seq, fh, refSlots))
                return false;
            for (int i = 0; i < 7; i++)
            {
                if (!fh.FrameRefsShortSignaling)
                    fh.RefFrameIdx[i] = (sbyte)br.ReadBits(3);
                if (seq.FrameIdNumbersPresent)
                {
                    int delta = (int)br.ReadBits(seq.DeltaFrameIdLength) + 1;
                    int mask = (1 << seq.FrameIdLength) - 1;
                    int expected = (fh.FrameId + (1 << seq.FrameIdLength) - delta) & mask;
                    Av1ReferenceSlot? slot = refSlots is not null ? refSlots[fh.RefFrameIdx[i]] : null;
                    if (slot is null || slot.FrameHeader.FrameId != expected)
                        return false;
                }
            }
            bool useRef = !fh.ErrorResilientMode && fh.FrameSizeOverride;
            if (!TryReadFrameSizeWithRefs(ref br, seq, fh, useRef, refSlots))
                return false;
            fh.AllowHighPrecisionMv = !fh.ForceIntegerMv && br.ReadBit() == 1;
            fh.SubpelFilterMode = br.ReadBit() == 1
                ? Av1FilterMode.Switchable
                : (Av1FilterMode)br.ReadBits(2);
            fh.IsMotionModeSwitchable = br.ReadBit() == 1;
            fh.UseRefFrameMvs = !fh.ErrorResilientMode && seq.EnableRefFrameMvs &&
                                seq.EnableOrderHint && fh.IsInterOrSwitch && br.ReadBit() == 1;
        }

        fh.MiCols = 2 * ((fh.FrameWidth + 7) >> 3);
        fh.MiRows = 2 * ((fh.FrameHeight + 7) >> 3);
        fh.UpscaledMiCols = 2 * ((fh.UpscaledWidth + 7) >> 3);
        fh.RefreshContext = !seq.ReducedStillPictureHeader && !fh.DisableCdfUpdate && br.ReadBit() == 0;

        if (!ParseTileInfo(ref br, seq, fh)) return false;
        if (!TryParseQuantAndSeg(ref br, seq, fh, refSlots)) return false;
        if (!TryParseFiltersAndTx(ref br, seq, fh, refSlots)) return false;
        if (!TryComputeSkipModeRefs(seq, fh, refSlots)) return false;
        fh.SkipModePresent = fh.SkipModeAllowed && br.ReadBit() == 1;
        fh.AllowWarpedMotion = !fh.ErrorResilientMode && fh.IsInterOrSwitch &&
                               seq.EnableWarpedMotion && br.ReadBit() == 1;
        fh.ReducedTxSet = br.ReadBit() == 1;
        if (!TryParseGlobalMotion(ref br, fh, refSlots)) return false;
        if (!ParseFilmGrain(ref br, seq, fh, refSlots)) return false;

        if (br.BitsRemaining < 0) return false;
        br.ByteAlign();
        bytesConsumed = br.BytePosition;
        hdr = fh;
        return true;
    }

    private static bool ParseTileInfo(ref Av1BitReader br, Av1SequenceHeader seq, Av1FrameHeader fh)
    {
        int sbShift = seq.Use128x128Superblock ? 5 : 4;
        int sbSize = sbShift + 2;
        int sbCols = (fh.MiCols + (1 << sbShift) - 1) >> sbShift;
        int sbRows = (fh.MiRows + (1 << sbShift) - 1) >> sbShift;
        int maxTileWidthSb = Av1Constants.MaxTileWidth >> sbSize;
        int maxTileAreaSb = Av1Constants.MaxTileArea >> (2 * sbSize);
        int minLog2Cols = Av1Constants.TileLog2(maxTileWidthSb, sbCols);
        int maxLog2Cols = Av1Constants.TileLog2(1, Math.Min(sbCols, Av1Constants.MaxTileCols));
        int maxLog2Rows = Av1Constants.TileLog2(1, Math.Min(sbRows, Av1Constants.MaxTileRows));
        int minLog2Tiles = Math.Max(minLog2Cols, Av1Constants.TileLog2(maxTileAreaSb, sbCols * sbRows));

        fh.UniformTiling = br.ReadBit() == 1;
        if (fh.UniformTiling)
        {
            int lc = minLog2Cols;
            while (lc < maxLog2Cols && br.ReadBit() == 1) lc++;
            fh.TileColsLog2 = lc;
            int tileW = 1 + ((sbCols - 1) >> lc);
            int cols = 0;
            for (int x = 0; x < sbCols; x += tileW) fh.TileColStartSb[cols++] = x;
            fh.TileCols = cols;

            int minLr = Math.Max(minLog2Tiles - lc, 0);
            int lr = minLr;
            while (lr < maxLog2Rows && br.ReadBit() == 1) lr++;
            fh.TileRowsLog2 = lr;
            int tileH = 1 + ((sbRows - 1) >> lr);
            int rows = 0;
            for (int y = 0; y < sbRows; y += tileH) fh.TileRowStartSb[rows++] = y;
            fh.TileRows = rows;
        }
        else
        {
            int widest = 0, cols = 0;
            for (int x = 0; x < sbCols && cols < Av1Constants.MaxTileCols;)
            {
                int wLim = Math.Min(sbCols - x, maxTileWidthSb);
                int tw = wLim > 1 ? 1 + (int)br.ReadNs((uint)wLim) : 1;
                fh.TileColStartSb[cols++] = x;
                x += tw;
                if (tw > widest) widest = tw;
            }
            fh.TileCols = cols;
            fh.TileColsLog2 = Av1Constants.TileLog2(1, cols);

            int area = sbCols * sbRows;
            if (minLog2Tiles > 0) area >>= minLog2Tiles + 1;
            int maxTileHeightSb = Math.Max(area / Math.Max(1, widest), 1);
            int rows = 0;
            for (int y = 0; y < sbRows && rows < Av1Constants.MaxTileRows;)
            {
                int hLim = Math.Min(sbRows - y, maxTileHeightSb);
                int th = hLim > 1 ? 1 + (int)br.ReadNs((uint)hLim) : 1;
                fh.TileRowStartSb[rows++] = y;
                y += th;
            }
            fh.TileRows = rows;
            fh.TileRowsLog2 = Av1Constants.TileLog2(1, rows);
        }

        fh.TileColStartSb[fh.TileCols] = sbCols;
        fh.TileRowStartSb[fh.TileRows] = sbRows;

        if (fh.TileColsLog2 > 0 || fh.TileRowsLog2 > 0)
        {
            fh.ContextUpdateTileId = (int)br.ReadBits(fh.TileColsLog2 + fh.TileRowsLog2);
            if (fh.ContextUpdateTileId >= fh.TileCols * fh.TileRows) return false;
            fh.TileSizeBytes = (int)br.ReadBits(2) + 1;
        }
        return true;
    }

    private static bool TryParseQuantAndSeg(
        ref Av1BitReader br,
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        fh.BaseQIdx = (int)br.ReadBits(8);
        fh.DeltaQYDc = br.ReadBit() == 1 ? br.ReadSu(7) : 0;
        if (!seq.Monochrome)
        {
            bool diffUv = seq.SeparateUvDeltaQ && br.ReadBit() == 1;
            fh.DeltaQUDc = br.ReadBit() == 1 ? br.ReadSu(7) : 0;
            fh.DeltaQUAc = br.ReadBit() == 1 ? br.ReadSu(7) : 0;
            if (diffUv)
            {
                fh.DeltaQVDc = br.ReadBit() == 1 ? br.ReadSu(7) : 0;
                fh.DeltaQVAc = br.ReadBit() == 1 ? br.ReadSu(7) : 0;
            }
            else
            {
                fh.DeltaQVDc = fh.DeltaQUDc;
                fh.DeltaQVAc = fh.DeltaQUAc;
            }
        }
        fh.UsingQMatrix = br.ReadBit() == 1;
        if (fh.UsingQMatrix)
        {
            fh.QmY = (int)br.ReadBits(4);
            fh.QmU = (int)br.ReadBits(4);
            fh.QmV = seq.SeparateUvDeltaQ ? (int)br.ReadBits(4) : fh.QmU;
        }

        fh.SegEnabled = br.ReadBit() == 1;
        if (fh.SegEnabled)
        {
            if (fh.PrimaryRefFrame == Av1Constants.PrimaryRefNone)
            {
                fh.SegUpdateMap = true;
                fh.SegTemporal = false;
                fh.SegUpdateData = true;
            }
            else
            {
                fh.SegUpdateMap = br.ReadBit() == 1;
                fh.SegTemporal = fh.SegUpdateMap && br.ReadBit() == 1;
                fh.SegUpdateData = br.ReadBit() == 1;
            }

            if (fh.SegUpdateData)
            {
                fh.SegPreSkip = false;
                fh.SegLastActiveId = -1;
                for (int i = 0; i < Av1Constants.MaxSegments; i++)
                {
                    ref Av1SegmentData s = ref fh.SegData[i];
                    if (br.ReadBit() == 1) { s.DeltaQ = (short)br.ReadSu(9); fh.SegLastActiveId = i; }
                    else s.DeltaQ = 0;
                    if (br.ReadBit() == 1) { s.DeltaLfYV = (sbyte)br.ReadSu(7); fh.SegLastActiveId = i; }
                    else s.DeltaLfYV = 0;
                    if (br.ReadBit() == 1) { s.DeltaLfYH = (sbyte)br.ReadSu(7); fh.SegLastActiveId = i; }
                    else s.DeltaLfYH = 0;
                    if (br.ReadBit() == 1) { s.DeltaLfU = (sbyte)br.ReadSu(7); fh.SegLastActiveId = i; }
                    else s.DeltaLfU = 0;
                    if (br.ReadBit() == 1) { s.DeltaLfV = (sbyte)br.ReadSu(7); fh.SegLastActiveId = i; }
                    else s.DeltaLfV = 0;
                    if (br.ReadBit() == 1) { s.RefFrame = (sbyte)br.ReadBits(3); fh.SegLastActiveId = i; fh.SegPreSkip = true; }
                    else s.RefFrame = -1;
                    if (br.ReadBit() == 1) { s.Skip = true; fh.SegLastActiveId = i; fh.SegPreSkip = true; }
                    else s.Skip = false;
                    if (br.ReadBit() == 1) { s.GlobalMv = true; fh.SegLastActiveId = i; fh.SegPreSkip = true; }
                    else s.GlobalMv = false;
                }
            }
            else
            {
                int slotIdx = fh.RefFrameIdx[fh.PrimaryRefFrame];
                Av1ReferenceSlot? slot = refSlots is not null && (uint)slotIdx < 8 ? refSlots[slotIdx] : null;
                if (slot is null) return false;
                Array.Copy(slot.FrameHeader.SegData, fh.SegData, Av1Constants.MaxSegments);
                fh.SegPreSkip = slot.FrameHeader.SegPreSkip;
                fh.SegLastActiveId = slot.FrameHeader.SegLastActiveId;
            }
        }
        else
        {
            for (int i = 0; i < Av1Constants.MaxSegments; i++) fh.SegData[i].RefFrame = -1;
        }

        fh.DeltaQPresent = fh.BaseQIdx != 0 && br.ReadBit() == 1;
        fh.DeltaQResLog2 = fh.DeltaQPresent ? (int)br.ReadBits(2) : 0;
        fh.DeltaLfPresent = fh.DeltaQPresent && !fh.AllowIntraBc && br.ReadBit() == 1;
        fh.DeltaLfResLog2 = fh.DeltaLfPresent ? (int)br.ReadBits(2) : 0;
        fh.DeltaLfMulti = fh.DeltaLfPresent && br.ReadBit() == 1;

        bool deltaLossless = fh.DeltaQYDc == 0 && fh.DeltaQUDc == 0 && fh.DeltaQUAc == 0 && fh.DeltaQVDc == 0 && fh.DeltaQVAc == 0;
        bool allLossless = true;
        for (int i = 0; i < Av1Constants.MaxSegments; i++)
        {
            int q = fh.SegEnabled ? Math.Clamp(fh.BaseQIdx + fh.SegData[i].DeltaQ, 0, 255) : fh.BaseQIdx;
            fh.SegQIdx[i] = q;
            fh.SegLossless[i] = q == 0 && deltaLossless;
            allLossless &= fh.SegLossless[i];
        }
        fh.AllLossless = allLossless;
        return true;
    }

    private static bool TryParseFiltersAndTx(
        ref Av1BitReader br,
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        if (fh.AllLossless || fh.AllowIntraBc)
        {
            fh.LfDeltaEnabled = true;
        }
        else
        {
            fh.LfLevel[0] = (int)br.ReadBits(6);
            fh.LfLevel[1] = (int)br.ReadBits(6);
            if (!seq.Monochrome && (fh.LfLevel[0] != 0 || fh.LfLevel[1] != 0))
            {
                fh.LfLevel[2] = (int)br.ReadBits(6);
                fh.LfLevel[3] = (int)br.ReadBits(6);
            }
            fh.LfSharpness = (int)br.ReadBits(3);
            if (fh.PrimaryRefFrame != Av1Constants.PrimaryRefNone)
            {
                int slotIdx = fh.RefFrameIdx[fh.PrimaryRefFrame];
                Av1ReferenceSlot? slot = refSlots is not null && (uint)slotIdx < 8 ? refSlots[slotIdx] : null;
                if (slot is null) return false;
                Array.Copy(slot.FrameHeader.LfRefDeltas, fh.LfRefDeltas, 8);
                Array.Copy(slot.FrameHeader.LfModeDeltas, fh.LfModeDeltas, 2);
            }
            fh.LfDeltaEnabled = br.ReadBit() == 1;
            if (fh.LfDeltaEnabled && br.ReadBit() == 1)
            {
                for (int i = 0; i < 8; i++)
                    if (br.ReadBit() == 1) fh.LfRefDeltas[i] = (sbyte)br.ReadSu(7);
                for (int i = 0; i < 2; i++)
                    if (br.ReadBit() == 1) fh.LfModeDeltas[i] = (sbyte)br.ReadSu(7);
            }
        }

        if (!fh.AllLossless && seq.EnableCdef && !fh.AllowIntraBc)
        {
            fh.CdefDamping = (int)br.ReadBits(2) + 3;
            fh.CdefBits = (int)br.ReadBits(2);
            int cnt = 1 << fh.CdefBits;
            for (int i = 0; i < cnt; i++)
            {
                fh.CdefYStrength[i] = (int)br.ReadBits(6);
                if (!seq.Monochrome) fh.CdefUvStrength[i] = (int)br.ReadBits(6);
            }
        }

        if ((!fh.AllLossless || fh.SuperresEnabled) && seq.EnableRestoration && !fh.AllowIntraBc)
        {
            fh.RestorationType[0] = (Av1RestorationType)br.ReadBits(2);
            if (!seq.Monochrome)
            {
                fh.RestorationType[1] = (Av1RestorationType)br.ReadBits(2);
                fh.RestorationType[2] = (Av1RestorationType)br.ReadBits(2);
            }
            if (fh.RestorationType[0] != 0 || fh.RestorationType[1] != 0 || fh.RestorationType[2] != 0)
            {
                int lumaLog2 = seq.Use128x128Superblock ? 7 : 6;
                if (br.ReadBit() == 1)
                {
                    lumaLog2++;
                    if (!seq.Use128x128Superblock) lumaLog2 += br.ReadBit();
                }
                int uvLog2 = lumaLog2;
                if ((fh.RestorationType[1] != 0 || fh.RestorationType[2] != 0) && seq.SubsamplingX == 1 && seq.SubsamplingY == 1)
                    uvLog2 -= br.ReadBit();
                fh.RestorationUnitSizeLog2[0] = lumaLog2;
                fh.RestorationUnitSizeLog2[1] = uvLog2;
                fh.RestorationUnitSizeLog2[2] = uvLog2;
            }
        }

        fh.TxMode = fh.AllLossless ? Av1TxMode.Only4x4 : (br.ReadBit() == 1 ? Av1TxMode.Select : Av1TxMode.Largest);
        fh.ReferenceSelect = fh.IsInterOrSwitch && br.ReadBit() == 1;
        return true;
    }

    private static bool ParseFilmGrain(
        ref Av1BitReader br,
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        if (!seq.FilmGrainParamsPresent || !(fh.ShowFrame || fh.ShowableFrame) || br.ReadBit() == 0)
            return true;

        var fg = new Av1FilmGrainParams { ApplyGrain = true };
        fh.FilmGrain = fg;
        ushort seed = (ushort)br.ReadBits(16);
        bool updateGrain = fh.FrameType != Av1FrameType.InterFrame || br.ReadBit() == 1;
        if (!updateGrain)
        {
            int slotIdx = (int)br.ReadBits(3);
            bool found = false;
            for (int i = 0; i < 7; i++)
                if (fh.RefFrameIdx[i] == slotIdx) { found = true; break; }
            Av1ReferenceSlot? refSlot = refSlots is not null && (uint)slotIdx < 8 ? refSlots[slotIdx] : null;
            if (!found || refSlot is null) return false;
            Av1FilmGrainParams src = refSlot.FrameHeader.FilmGrain;
            fg.Seed = seed;
            fg.NumYPoints = src.NumYPoints;
            Array.Copy(src.YPointsX, fg.YPointsX, 14);
            Array.Copy(src.YPointsY, fg.YPointsY, 14);
            fg.ChromaScalingFromLuma = src.ChromaScalingFromLuma;
            fg.NumCbPoints = src.NumCbPoints;
            Array.Copy(src.CbPointsX, fg.CbPointsX, 10);
            Array.Copy(src.CbPointsY, fg.CbPointsY, 10);
            fg.NumCrPoints = src.NumCrPoints;
            Array.Copy(src.CrPointsX, fg.CrPointsX, 10);
            Array.Copy(src.CrPointsY, fg.CrPointsY, 10);
            fg.ScalingShift = src.ScalingShift;
            fg.ArCoeffLag = src.ArCoeffLag;
            Array.Copy(src.ArCoeffsY, fg.ArCoeffsY, 24);
            Array.Copy(src.ArCoeffsCb, fg.ArCoeffsCb, 25);
            Array.Copy(src.ArCoeffsCr, fg.ArCoeffsCr, 25);
            fg.ArCoeffShift = src.ArCoeffShift;
            fg.GrainScaleShift = src.GrainScaleShift;
            fg.CbMult = src.CbMult;
            fg.CbLumaMult = src.CbLumaMult;
            fg.CbOffset = src.CbOffset;
            fg.CrMult = src.CrMult;
            fg.CrLumaMult = src.CrLumaMult;
            fg.CrOffset = src.CrOffset;
            fg.OverlapFlag = src.OverlapFlag;
            fg.ClipToRestrictedRange = src.ClipToRestrictedRange;
            return true;
        }
        fg.Seed = seed;
        fg.NumYPoints = (int)br.ReadBits(4);
        if (fg.NumYPoints > 14) return false;
        for (int i = 0; i < fg.NumYPoints; i++)
        {
            fg.YPointsX[i] = (byte)br.ReadBits(8);
            if (i > 0 && fg.YPointsX[i - 1] >= fg.YPointsX[i]) return false;
            fg.YPointsY[i] = (byte)br.ReadBits(8);
        }

        fg.ChromaScalingFromLuma = !seq.Monochrome && br.ReadBit() == 1;
        if (!seq.Monochrome && !fg.ChromaScalingFromLuma && !(seq.SubsamplingX == 1 && seq.SubsamplingY == 1 && fg.NumYPoints == 0))
        {
            fg.NumCbPoints = (int)br.ReadBits(4);
            if (fg.NumCbPoints > 10) return false;
            for (int i = 0; i < fg.NumCbPoints; i++)
            {
                fg.CbPointsX[i] = (byte)br.ReadBits(8);
                if (i > 0 && fg.CbPointsX[i - 1] >= fg.CbPointsX[i]) return false;
                fg.CbPointsY[i] = (byte)br.ReadBits(8);
            }
            fg.NumCrPoints = (int)br.ReadBits(4);
            if (fg.NumCrPoints > 10) return false;
            for (int i = 0; i < fg.NumCrPoints; i++)
            {
                fg.CrPointsX[i] = (byte)br.ReadBits(8);
                if (i > 0 && fg.CrPointsX[i - 1] >= fg.CrPointsX[i]) return false;
                fg.CrPointsY[i] = (byte)br.ReadBits(8);
            }
        }

        fg.ScalingShift = (int)br.ReadBits(2) + 8;
        fg.ArCoeffLag = (int)br.ReadBits(2);
        int numYPos = 2 * fg.ArCoeffLag * (fg.ArCoeffLag + 1);
        for (int i = 0; i < (fg.NumYPoints > 0 ? numYPos : 0); i++)
            fg.ArCoeffsY[i] = (sbyte)((int)br.ReadBits(8) - 128);
        int numUvPos = numYPos + (fg.NumYPoints > 0 ? 1 : 0);
        if (fg.NumCbPoints > 0 || fg.ChromaScalingFromLuma)
            for (int i = 0; i < numUvPos; i++) fg.ArCoeffsCb[i] = (sbyte)((int)br.ReadBits(8) - 128);
        if (fg.NumCrPoints > 0 || fg.ChromaScalingFromLuma)
            for (int i = 0; i < numUvPos; i++) fg.ArCoeffsCr[i] = (sbyte)((int)br.ReadBits(8) - 128);

        fg.ArCoeffShift = (int)br.ReadBits(2) + 6;
        fg.GrainScaleShift = (int)br.ReadBits(2);
        if (fg.NumCbPoints > 0)
        {
            fg.CbMult = (int)br.ReadBits(8) - 128;
            fg.CbLumaMult = (int)br.ReadBits(8) - 128;
            fg.CbOffset = (int)br.ReadBits(9) - 256;
        }
        if (fg.NumCrPoints > 0)
        {
            fg.CrMult = (int)br.ReadBits(8) - 128;
            fg.CrLumaMult = (int)br.ReadBits(8) - 128;
            fg.CrOffset = (int)br.ReadBits(9) - 256;
        }
        fg.OverlapFlag = br.ReadBit() == 1;
        fg.ClipToRestrictedRange = br.ReadBit() == 1;
        return true;
    }
}
