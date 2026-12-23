using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 固定於記憶體中之零開銷 CDF 指標存取器（避免每個熵符號建立 <see cref="Span{T}"/> 與邊界檢查）。
/// </summary>
internal readonly unsafe struct Av1CdfPtr
{
    public readonly ushort* Base;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Av1CdfPtr(ushort* basePtr) => Base = basePtr;

    private const int MvCompStride = Av1CdfContext.MvCompStrideConst;
    private const int MvJointLen = Av1CdfContext.MvJointLenConst;
    private const int CoefStart = Av1CdfContext.CoefStartConst;
    private const int InterStart = Av1CdfContext.InterStartConst;
    private const int DmvComp1Start = Av1CdfContext.DmvComp1StartConst;
    private const int NmvStart = Av1CdfContext.NmvStartConst;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CoefSkip(int txSizeCtx, int ctx) =>
        Base + CoefStart + Av1CdfTables.CoefSkipOffset + (((txSizeCtx * 13) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* DcSign(int isChroma, int ctx) =>
        Base + CoefStart + Av1CdfTables.DcSignOffset + (((isChroma * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin16(int isChroma, int isMulti) =>
        Base + CoefStart + Av1CdfTables.EobBin16Offset + (((isChroma * 2) + isMulti) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin32(int isChroma, int isMulti) =>
        Base + CoefStart + Av1CdfTables.EobBin32Offset + (((isChroma * 2) + isMulti) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin64(int isChroma, int isMulti) =>
        Base + CoefStart + Av1CdfTables.EobBin64Offset + (((isChroma * 2) + isMulti) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin128(int isChroma, int isMulti) =>
        Base + CoefStart + Av1CdfTables.EobBin128Offset + (((isChroma * 2) + isMulti) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin256(int isChroma, int isMulti) =>
        Base + CoefStart + Av1CdfTables.EobBin256Offset + (((isChroma * 2) + isMulti) * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin512(int isChroma) =>
        Base + CoefStart + Av1CdfTables.EobBin512Offset + (isChroma * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBin1024(int isChroma) =>
        Base + CoefStart + Av1CdfTables.EobBin1024Offset + (isChroma * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobHiBit(int txSizeCtx, int isChroma, int eobBin) =>
        Base + CoefStart + Av1CdfTables.EobHiBitOffset + (((((txSizeCtx * 2) + isChroma) * 11) + eobBin) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* EobBaseTok(int txSizeCtx, int isChroma, int ctx) =>
        Base + CoefStart + Av1CdfTables.EobBaseTokOffset + (((((txSizeCtx * 2) + isChroma) * 4) + ctx) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* BaseTok(int txSizeCtx, int isChroma, int ctx) =>
        Base + CoefStart + Av1CdfTables.BaseTokOffset + (((((txSizeCtx * 2) + isChroma) * 41) + ctx) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* BrTok(int txSizeCtx, int isChroma, int ctx) =>
        Base + CoefStart + Av1CdfTables.BrTokOffset + (((((Math.Min(txSizeCtx, 3) * 2) + isChroma) * 21) + ctx) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxtpIntra1(int txSizeCtx, int yMode) =>
        Base + Av1CdfTables.TxtpIntra1Offset + (((txSizeCtx * 13) + yMode) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxtpIntra2(int txSizeCtx, int yMode) =>
        Base + Av1CdfTables.TxtpIntra2Offset + (((txSizeCtx * 13) + yMode) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxtpInter1(int minTx) =>
        Base + Av1CdfTables.TxtpInter1Offset + (minTx * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxtpInter2() =>
        Base + Av1CdfTables.TxtpInter2Offset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxtpInter3(int minTx) =>
        Base + Av1CdfTables.TxtpInter3Offset + (minTx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvJoint() => Base + NmvStart;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Partition(int bl, int ctx) =>
        Base + Av1CdfTables.PartitionOffset + (((bl * 4) + ctx) * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxPart(int txSizeCtx, int ctx) =>
        Base + Av1CdfTables.TxPartOffset + (((txSizeCtx * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Filter(int dir, int ctx) =>
        Base + InterStart + Av1CdfTables.FilterOffset + (((dir * 8) + ctx) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CompInterMode(int ctx) =>
        Base + InterStart + Av1CdfTables.CompInterModeOffset + (ctx * 8);

    // ─────────────── Mode / Partition / Intra ───────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* KfYMode(int aboveCtx, int leftCtx) =>
        Base + Av1CdfTables.KfYModeOffset + (((aboveCtx * 5) + leftCtx) * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* YMode(int sizeCtx) =>
        Base + Av1CdfTables.YModeOffset + (sizeCtx * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* UvMode(int cflAllowed, int yMode) =>
        Base + Av1CdfTables.UvModeOffset + (((cflAllowed * 13) + yMode) * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* AngleDelta(int modeIdx) =>
        Base + Av1CdfTables.AngleDeltaOffset + (modeIdx * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CflSign() => Base + Av1CdfTables.CflSignOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CflAlpha(int signCtx) =>
        Base + Av1CdfTables.CflAlphaOffset + (signCtx * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* UseFilterIntra(int bs) =>
        Base + Av1CdfTables.UseFilterIntraOffset + (bs * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* FilterIntra() => Base + Av1CdfTables.FilterIntraOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* SegId(int ctx) => Base + Av1CdfTables.SegIdOffset + (ctx * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Skip(int ctx) => Base + Av1CdfTables.SkipOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* TxSz(int maxTxCtx, int depthCtx) =>
        Base + Av1CdfTables.TxSzOffset + (((maxTxCtx * 3) + depthCtx) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* DeltaQ() => Base + Av1CdfTables.DeltaQOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* DeltaLf(int ctx) => Base + Av1CdfTables.DeltaLfOffset + (ctx * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* RestoreSwitchable() => Base + Av1CdfTables.RestoreSwitchableOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* RestoreWiener() => Base + Av1CdfTables.RestoreWienerOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* RestoreSgrproj() => Base + Av1CdfTables.RestoreSgrprojOffset;

    // ─────────────── Screen Content (Palette & IntraBC) ───────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* IntraBc() => Base + Av1CdfTables.IntraBcOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* PalY(int bsizeCtx, int palCtx) =>
        Base + Av1CdfTables.PalYOffset + (((bsizeCtx * 3) + palCtx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* PalUv(int ctx) => Base + Av1CdfTables.PalUvOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* PalSz(int plane, int bsizeCtx) =>
        Base + Av1CdfTables.PalSzOffset + (((plane * 7) + bsizeCtx) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* ColorMap(int plane, int palSizeMinus2, int ctx) =>
        Base + Av1CdfTables.ColorMapOffset + (((((plane * 7) + palSizeMinus2) * 5) + ctx) * 8);

    // ─────────────── IntraBC Differential Motion Vector (dmv) ───────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MvJoint() => Base + Av1CdfTables.MvJointOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvCompOffset(int comp, int baseOffset) =>
        comp == 0 ? baseOffset : (DmvComp1Start + (baseOffset - Av1CdfTables.MvClassesOffset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MvClasses(int comp) => Base + MvCompOffset(comp, Av1CdfTables.MvClassesOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MvClass0(int comp) => Base + MvCompOffset(comp, Av1CdfTables.MvClass0Offset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MvClassN(int comp, int bit) => Base + MvCompOffset(comp, Av1CdfTables.MvClassNOffset) + (bit * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MvSign(int comp) => Base + MvCompOffset(comp, Av1CdfTables.MvSignOffset);

    // ─────────────── Inter Prediction Modes / Refs / Filters ───────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* WedgeIdx(int ctx) => Base + InterStart + Av1CdfTables.WedgeIdxOffset + (ctx * 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MotionMode(int bs) => Base + InterStart + Av1CdfTables.MotionModeOffset + (bs * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* InterIntraMode(int szCtx) => Base + InterStart + Av1CdfTables.InterIntraModeOffset + (szCtx * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* InterIntra(int szCtx) => Base + InterStart + Av1CdfTables.InterIntraOffset + (szCtx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* InterIntraWedge(int bsCtx) => Base + InterStart + Av1CdfTables.InterIntraWedgeOffset + (bsCtx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NewMvMode(int ctx) => Base + InterStart + Av1CdfTables.NewMvModeOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* GlobalMvMode(int ctx) => Base + InterStart + Av1CdfTables.GlobalMvModeOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* RefMvMode(int ctx) => Base + InterStart + Av1CdfTables.RefMvModeOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* DrlBit(int ctx) => Base + InterStart + Av1CdfTables.DrlBitOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Intra(int ctx) => Base + InterStart + Av1CdfTables.IntraOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Comp(int ctx) => Base + InterStart + Av1CdfTables.CompOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CompDir(int ctx) => Base + InterStart + Av1CdfTables.CompDirOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* JntComp(int ctx) => Base + InterStart + Av1CdfTables.JntCompOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* MaskComp(int ctx) => Base + InterStart + Av1CdfTables.MaskCompOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* WedgeComp(int ctx) => Base + InterStart + Av1CdfTables.WedgeCompOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* SingleRef(int idx, int ctx) => Base + InterStart + Av1CdfTables.RefOffset + (((idx * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CompFwdRef(int idx, int ctx) => Base + InterStart + Av1CdfTables.CompFwdRefOffset + (((idx * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CompBwdRef(int idx, int ctx) => Base + InterStart + Av1CdfTables.CompBwdRefOffset + (((idx * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* CompUniRef(int idx, int ctx) => Base + InterStart + Av1CdfTables.CompUniRefOffset + (((idx * 3) + ctx) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* SkipMode(int ctx) => Base + InterStart + Av1CdfTables.SkipModeOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* SegPred(int ctx) => Base + InterStart + Av1CdfTables.SegPredOffset + (ctx * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* Obmc(int bs) => Base + InterStart + Av1CdfTables.ObmcOffset + (bs * 2);

    // ─────────────── Inter Motion Vector (nmv) ───────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int NmvCompOffset(int comp, int baseOffset) =>
        NmvStart + MvJointLen + (comp * MvCompStride) + (baseOffset - Av1CdfTables.MvClassesOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClasses(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvClassesOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClass0(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvClass0Offset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClassN(int comp, int bit) => Base + NmvCompOffset(comp, Av1CdfTables.MvClassNOffset) + (bit * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClass0Fp(int comp, int cls0) => Base + NmvCompOffset(comp, Av1CdfTables.MvClass0FpOffset) + (cls0 * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClassNFp(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvClassNFpOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClass0Hp(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvClass0HpOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvClassNHp(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvClassNHpOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort* NmvSign(int comp) => Base + NmvCompOffset(comp, Av1CdfTables.MvSignOffset);
}
