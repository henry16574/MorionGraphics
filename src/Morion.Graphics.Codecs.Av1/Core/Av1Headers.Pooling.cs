using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Codecs.Av1;

internal sealed partial class Av1FrameHeader
{
    [ThreadStatic]
    private static Av1FrameHeader? t_pooled;

    internal static Av1FrameHeader Rent()
    {
        if (t_pooled is not { } fh) return new Av1FrameHeader();
        t_pooled = null;
        fh.ResetForReuse();
        return fh;
    }

    private void ResetForReuse()
    {
        ShowExistingFrame = false; FrameToShowMapIdx = 0; FrameId = 0;
        FrameType = default; ShowFrame = false; ShowableFrame = false;
        ErrorResilientMode = false; DisableCdfUpdate = false;
        AllowScreenContentTools = false; ForceIntegerMv = false;
        FrameSizeOverride = false; OrderHint = 0;
        PrimaryRefFrame = Av1Constants.PrimaryRefNone;
        AllowIntraBc = false; AllowHighPrecisionMv = false;
        SubpelFilterMode = Av1FilterMode.Regular;
        IsMotionModeSwitchable = false; UseRefFrameMvs = false;
        FrameRefsShortSignaling = false;
        Array.Clear(RefFrameIdx);
        ReferenceSelect = false; SkipModeAllowed = false; SkipModePresent = false;
        Array.Clear(SkipModeRefs);
        AllowWarpedMotion = false;
        Array.Clear(GlobalMotion);
        RefreshContext = false; RefreshFrameFlags = 0xFF;
        FrameWidth = 0; UpscaledWidth = 0; FrameHeight = 0;
        RenderWidth = 0; RenderHeight = 0;
        SuperresEnabled = false; SuperresDenom = 8;
        MiCols = 0; MiRows = 0; UpscaledMiCols = 0;
        UniformTiling = false; TileColsLog2 = 0; TileRowsLog2 = 0;
        TileCols = 0; TileRows = 0;
        Array.Clear(TileColStartSb);
        Array.Clear(TileRowStartSb);
        ContextUpdateTileId = 0; TileSizeBytes = 0;
        BaseQIdx = 0; DeltaQYDc = 0; DeltaQUDc = 0; DeltaQUAc = 0;
        DeltaQVDc = 0; DeltaQVAc = 0; UsingQMatrix = false;
        QmY = 0; QmU = 0; QmV = 0;
        SegEnabled = false; SegUpdateMap = false; SegTemporal = false;
        SegUpdateData = false; SegPreSkip = false; SegLastActiveId = -1;
        Array.Clear(SegData);
        Array.Clear(SegQIdx);
        Array.Clear(SegLossless);
        AllLossless = false;
        DeltaQPresent = false; DeltaQResLog2 = 0;
        DeltaLfPresent = false; DeltaLfResLog2 = 0; DeltaLfMulti = false;
        Array.Clear(LfLevel);
        LfSharpness = 0; LfDeltaEnabled = false;
        LfRefDeltas[0] = 1; LfRefDeltas[1] = 0; LfRefDeltas[2] = 0; LfRefDeltas[3] = 0;
        LfRefDeltas[4] = -1; LfRefDeltas[5] = 0; LfRefDeltas[6] = -1; LfRefDeltas[7] = -1;
        LfModeDeltas[0] = 0; LfModeDeltas[1] = 0;
        CdefDamping = 0; CdefBits = 0;
        Array.Clear(CdefYStrength);
        Array.Clear(CdefUvStrength);
        Array.Clear(RestorationType);
        RestorationUnitSizeLog2[0] = 8; RestorationUnitSizeLog2[1] = 8; RestorationUnitSizeLog2[2] = 8;
        TxMode = default; ReducedTxSet = false;
        FilmGrain = Av1FilmGrainParams.None;
    }
    internal void ReleaseToPool() => t_pooled ??= this;
}

internal static partial class Av1HeadersParser
{
    [ThreadStatic] private static byte[]? t_seqKey;
    [ThreadStatic] private static int t_seqKeyLen;
    [ThreadStatic] private static Av1SequenceHeader? t_cachedSeq;

    public static bool TryParseSequenceHeaderCached(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out Av1SequenceHeader? header)
    {
        if (payload.Length is > 0 and <= 64 && t_cachedSeq is not null && t_seqKeyLen == payload.Length && t_seqKey.AsSpan(0, t_seqKeyLen).SequenceEqual(payload))
        {
            header = t_cachedSeq;
            return true;
        }
        if (!TryParseSequenceHeader(payload, out header)) return false;
        if (payload.Length is > 0 and <= 64)
        {
            t_seqKey ??= new byte[64];
            payload.CopyTo(t_seqKey);
            t_seqKeyLen = payload.Length;
            t_cachedSeq = header;
        }
        return true;
    }
}

internal sealed partial class Av1DecodedFrame
{
    [ThreadStatic] private static Av1DecodedFrame? t_pooled;
    private Av1DecodedFrame() { }

    internal static Av1DecodedFrame RentSingleFrame(
        Av1SequenceHeader seq, Av1FrameHeader fh, object recon, object? disp, bool ownsPooledHeader)
    {
        Av1DecodedFrame f = t_pooled ?? new Av1DecodedFrame();
        t_pooled = null;
        f.SequenceHeader = seq; f.FrameHeader = fh;
        f.ReconstructedBuffer = recon; f.DisplayBuffer = disp ?? recon;
        f._ownsDisplayCopy = disp is not null && !ReferenceEquals(disp, recon);
        f._ownsReconstructed = true; f._ownsPooledHeader = ownsPooledHeader;
        f._pooledInstance = true; f._retainedSlot = null; f._disposed = false;
        return f;
    }
    private void ReleasePooledOnDispose()
    {
        if (_ownsPooledHeader)
        {
            _ownsPooledHeader = false;
            FrameHeader.ReleaseToPool();
        }
        SequenceHeader = null!; FrameHeader = null!;
        ReconstructedBuffer = null!; DisplayBuffer = null!;
        if (_pooledInstance) { _pooledInstance = false; t_pooled ??= this; }
    }
}
