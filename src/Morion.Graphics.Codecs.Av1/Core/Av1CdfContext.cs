using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 單一 Tile 專用的可變 CDF 狀態工作區（向 <see cref="Av1PinnedPool{T}"/> 租用單一扁平 POH 固定記憶體陣列，零熱路徑堆積配置）。
/// 支援多 Tile 平行解碼互不競爭。
/// </summary>
internal sealed class Av1CdfContext : IDisposable
{
    internal const int MvCompStrideConst = 56;
    internal const int MvJointLenConst = 4;
    internal const int CoefStartConst = Av1CdfTables.BaseTotalLength;
    internal const int InterStartConst = CoefStartConst + Av1CdfTables.CoefTotalLength;
    internal const int DmvComp1StartConst = InterStartConst + Av1CdfTables.InterTotalLength;
    internal const int NmvStartConst = DmvComp1StartConst + MvCompStrideConst;

    private const int MvCompStride = MvCompStrideConst;
    private const int MvJointLen = MvJointLenConst;
    private const int CoefStart = CoefStartConst;
    private const int InterStart = InterStartConst;
    private const int DmvComp1Start = DmvComp1StartConst;
    private const int NmvStart = NmvStartConst; // [joint(4), comp0(56), comp1(56)]
    private const int TotalLength = NmvStart + MvJointLen + (MvCompStride * 2);

    private const int MaxPooledContexts = 48;
    private static readonly Lock PoolSync = new();
    private static readonly Av1CdfContext?[] PoolItems = new Av1CdfContext?[MaxPooledContexts];
    private static int PoolCount;

    private ushort[]? _buffer;
    private int _qCat;
    private int _pooled; // 0 = live, 1 = returned/disposed

    /// <summary>向有界物件池租用 <see cref="Av1CdfContext"/>（底層表配置於 POH 固定記憶體）。</summary>
    public static Av1CdfContext Rent(int baseQIdx, bool initialize = true)
    {
        Av1CdfContext? ctx = null;
        lock (PoolSync)
        {
            if (PoolCount > 0)
            {
                int top = --PoolCount;
                ctx = PoolItems[top];
                PoolItems[top] = null;
            }
        }
        if (ctx is not null)
        {
            Volatile.Write(ref ctx._pooled, 0);
            if (initialize)
                ctx.Reset(baseQIdx);
            return ctx;
        }
        return new Av1CdfContext(baseQIdx, initialize);
    }

    public Av1CdfContext(int baseQIdx, bool initialize = true)
    {
        // Extra 16-ushort tail slack guarantees safe 256-bit SIMD reads/writes at the end of the table.
        _buffer = Av1PinnedPool<ushort>.Rent(TotalLength + 16);
        if (initialize)
            Reset(baseQIdx);
    }

    internal ushort[] RawBuffer => _buffer ?? throw new ObjectDisposedException(nameof(Av1CdfContext));

    public int QCat => _qCat;

    /// <summary>重設為 AV1 規格預設 CDF 狀態（支援 Intra-Only 跳過 Inter/Nmv 複製）。</summary>
    public void Reset(int baseQIdx) => Reset(baseQIdx, intraOnly: false, allowIntraBc: true);

    /// <summary>依幀類型重設 AV1 規格預設 CDF 狀態；<paramref name="intraOnly"/> 為 <c>true</c> 時跳過 Inter 與 Nmv 區段。</summary>
    public void Reset(int baseQIdx, bool intraOnly, bool allowIntraBc = false)
    {
        ushort[] buf = _buffer ?? throw new ObjectDisposedException(nameof(Av1CdfContext));
        _qCat = Av1Constants.GetQCatIndex(baseQIdx);
        Av1CdfTables.Base.CopyTo(buf.AsSpan(0, Av1CdfTables.BaseTotalLength));
        if (!intraOnly)
        {
            Av1CdfTables.Inter.CopyTo(buf.AsSpan(InterStart, Av1CdfTables.InterTotalLength));
            ReadOnlySpan<ushort> mvCompDefault = Av1CdfTables.Base.Slice(Av1CdfTables.MvClassesOffset, MvCompStride);
            mvCompDefault.CopyTo(buf.AsSpan(DmvComp1Start, MvCompStride));
            Av1CdfTables.Base.Slice(Av1CdfTables.MvJointOffset, MvJointLen).CopyTo(buf.AsSpan(NmvStart, MvJointLen));
            mvCompDefault.CopyTo(buf.AsSpan(NmvStart + MvJointLen, MvCompStride));
            mvCompDefault.CopyTo(buf.AsSpan(NmvStart + MvJointLen + MvCompStride, MvCompStride));
        }
        else if (allowIntraBc)
        {
            ReadOnlySpan<ushort> mvCompDefault = Av1CdfTables.Base.Slice(Av1CdfTables.MvClassesOffset, MvCompStride);
            mvCompDefault.CopyTo(buf.AsSpan(DmvComp1Start, MvCompStride));
        }
        ReadOnlySpan<ushort> coefSrc = _qCat switch
        {
            0 => Av1CdfTables.CoefQ0,
            1 => Av1CdfTables.CoefQ1,
            2 => Av1CdfTables.CoefQ2,
            _ => Av1CdfTables.CoefQ3
        };
        coefSrc.CopyTo(buf.AsSpan(CoefStart, Av1CdfTables.CoefTotalLength));
    }

    /// <summary>複製另一個 <see cref="Av1CdfContext"/> 的全部可變狀態。</summary>
    public void CopyFrom(Av1CdfContext source)
    {
        ushort[] dst = _buffer ?? throw new ObjectDisposedException(nameof(Av1CdfContext));
        ushort[] src = source._buffer ?? throw new ObjectDisposedException(nameof(source));
        src.AsSpan(0, TotalLength).CopyTo(dst.AsSpan(0, TotalLength));
        _qCat = source._qCat;
    }

    /// <summary>
    /// 複製來源 CDF 並將所有符號群組尾端之自適應更新計數歸零（對標 <c>dav1d_cdf_thread_update</c>）。
    /// </summary>
    public void CopyAndResetCountsFrom(Av1CdfContext source, bool isKeyOrIntra = false)
    {
        CopyFrom(source);

        // Base CDF counts
        for (int i = 0; i < 22; i++) UseFilterIntra(i)[1] = 0;
        FilterIntra()[4] = 0;
        for (int cfl = 0; cfl < 2; cfl++)
            for (int ym = 0; ym < 13; ym++)
                UvMode(cfl, ym)[cfl == 0 ? 12 : 13] = 0;
        for (int m = 0; m < 8; m++) AngleDelta(m)[6] = 0;
        for (int tx = 0; tx < 4; tx++)
            for (int c = 0; c < 3; c++)
                TxSz(tx, c)[Math.Min(tx + 1, 2)] = 0;
        for (int tx = 0; tx < 2; tx++)
            for (int ym = 0; ym < 13; ym++)
                TxtpIntra1(tx, ym)[6] = 0;
        for (int tx = 0; tx < 3; tx++)
            for (int ym = 0; ym < 13; ym++)
                TxtpIntra2(tx, ym)[4] = 0;
        for (int c = 0; c < 3; c++) Skip(c)[1] = 0;
        ReadOnlySpan<byte> partCounts = Av1Tables.PartitionTypeCount;
        for (int bl = 0; bl < 5; bl++)
            for (int c = 0; c < 4; c++)
                Partition(bl, c)[partCounts[bl]] = 0;
        for (int c = 0; c < 3; c++) SegId(c)[7] = 0;
        CflSign()[7] = 0;
        for (int c = 0; c < 6; c++) CflAlpha(c)[15] = 0;
        RestoreWiener()[1] = 0;
        RestoreSgrproj()[1] = 0;
        RestoreSwitchable()[2] = 0;
        DeltaQ()[3] = 0;
        for (int c = 0; c < 5; c++) DeltaLf(c)[3] = 0;
        for (int s = 0; s < 7; s++)
            for (int c = 0; c < 3; c++)
                PalY(s, c)[1] = 0;
        for (int c = 0; c < 2; c++) PalUv(c)[1] = 0;
        for (int pl = 0; pl < 2; pl++)
            for (int s = 0; s < 7; s++)
            {
                PalSz(pl, s)[6] = 0;
                for (int k = 0; k < 5; k++)
                    ColorMap(pl, s, k)[s + 1] = 0;
            }
        for (int s = 0; s < 7; s++)
            for (int c = 0; c < 3; c++)
                TxPart(s, c)[1] = 0;
        for (int tx = 0; tx < 2; tx++) TxtpInter1(tx)[15] = 0;
        TxtpInter2()[11] = 0;
        for (int tx = 0; tx < 4; tx++) TxtpInter3(tx)[1] = 0;

        // Coef CDF counts
        for (int tx = 0; tx < 5; tx++)
            for (int c = 0; c < 13; c++)
                CoefSkip(tx, c)[1] = 0;
        for (int ch = 0; ch < 2; ch++)
            for (int m = 0; m < 2; m++)
            {
                EobBin16(ch, m)[4] = 0;
                EobBin32(ch, m)[5] = 0;
                EobBin64(ch, m)[6] = 0;
                EobBin128(ch, m)[7] = 0;
                EobBin256(ch, m)[8] = 0;
            }
        for (int ch = 0; ch < 2; ch++)
        {
            EobBin512(ch)[9] = 0;
            EobBin1024(ch)[10] = 0;
            for (int c = 0; c < 3; c++) DcSign(ch, c)[1] = 0;
        }
        for (int tx = 0; tx < 5; tx++)
            for (int ch = 0; ch < 2; ch++)
            {
                for (int b = 0; b < 11; b++) EobHiBit(tx, ch, b)[1] = 0;
                for (int c = 0; c < 4; c++) EobBaseTok(tx, ch, c)[2] = 0;
                for (int c = 0; c < 41; c++) BaseTok(tx, ch, c)[3] = 0;
            }
        for (int tx = 0; tx < 4; tx++)
            for (int ch = 0; ch < 2; ch++)
                for (int c = 0; c < 21; c++)
                    BrTok(tx, ch, c)[3] = 0;

        // Always reset IntraBC dmv counts for Key/Intra, Inter CDF + nmv counts for Inter/Switch
        if (isKeyOrIntra)
        {
            IntraBc()[1] = 0;
            MvJoint()[3] = 0;
            for (int k = 0; k < 2; k++)
            {
                MvClasses(k)[10] = 0;
                MvClass0(k)[1] = 0;
                for (int b = 0; b < 10; b++) MvClassN(k, b)[1] = 0;
                MvSign(k)[1] = 0;
            }
            return;
        }

        for (int c = 0; c < 3; c++) SkipMode(c)[1] = 0;
        for (int s = 0; s < 4; s++) YMode(s)[12] = 0;
        for (int d = 0; d < 2; d++)
            for (int c = 0; c < 8; c++)
                Filter(d, c)[2] = 0;
        for (int c = 0; c < 6; c++) NewMvMode(c)[1] = 0;
        for (int c = 0; c < 2; c++) GlobalMvMode(c)[1] = 0;
        for (int c = 0; c < 6; c++) RefMvMode(c)[1] = 0;
        for (int c = 0; c < 3; c++) DrlBit(c)[1] = 0;
        for (int c = 0; c < 8; c++) CompInterMode(c)[7] = 0;
        for (int c = 0; c < 4; c++) Intra(c)[1] = 0;
        for (int c = 0; c < 5; c++) Comp(c)[1] = 0;
        for (int c = 0; c < 5; c++) CompDir(c)[1] = 0;
        for (int c = 0; c < 6; c++) JntComp(c)[1] = 0;
        for (int c = 0; c < 6; c++) MaskComp(c)[1] = 0;
        for (int c = 0; c < 9; c++) WedgeComp(c)[1] = 0;
        for (int c = 0; c < 9; c++) WedgeIdx(c)[15] = 0;
        for (int i = 0; i < 6; i++)
            for (int c = 0; c < 3; c++)
                SingleRef(i, c)[1] = 0;
        for (int i = 0; i < 3; i++)
            for (int c = 0; c < 3; c++)
                CompFwdRef(i, c)[1] = 0;
        for (int i = 0; i < 2; i++)
            for (int c = 0; c < 3; c++)
                CompBwdRef(i, c)[1] = 0;
        for (int i = 0; i < 3; i++)
            for (int c = 0; c < 3; c++)
                CompUniRef(i, c)[1] = 0;
        for (int c = 0; c < 3; c++) SegPred(c)[1] = 0;
        for (int c = 0; c < 4; c++) InterIntra(c)[1] = 0;
        for (int c = 0; c < 7; c++) InterIntraWedge(c)[1] = 0;
        for (int c = 0; c < 4; c++) InterIntraMode(c)[3] = 0;
        for (int bs = 0; bs < 22; bs++)
        {
            MotionMode(bs)[2] = 0;
            Obmc(bs)[1] = 0;
        }

        NmvJoint()[3] = 0;
        for (int k = 0; k < 2; k++)
        {
            NmvClasses(k)[10] = 0;
            NmvClass0(k)[1] = 0;
            for (int b = 0; b < 10; b++) NmvClassN(k, b)[1] = 0;
            for (int c0 = 0; c0 < 2; c0++) NmvClass0Fp(k, c0)[3] = 0;
            NmvClassNFp(k)[3] = 0;
            NmvClass0Hp(k)[1] = 0;
            NmvClassNHp(k)[1] = 0;
            NmvSign(k)[1] = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<ushort> Slice(int offset, int length) => _buffer!.AsSpan(offset, length);

    // ─────────────── Mode / Partition / Intra ───────────────

    public Span<ushort> Partition(int bl, int ctx) =>
        Slice(Av1CdfTables.PartitionOffset + (((bl * 4) + ctx) * 16), 16);

    public Span<ushort> KfYMode(int aboveCtx, int leftCtx) =>
        Slice(Av1CdfTables.KfYModeOffset + (((aboveCtx * 5) + leftCtx) * 16), 16);

    public Span<ushort> YMode(int sizeCtx) =>
        Slice(Av1CdfTables.YModeOffset + (sizeCtx * 16), 16);

    public Span<ushort> UvMode(int cflAllowed, int yMode) =>
        Slice(Av1CdfTables.UvModeOffset + (((cflAllowed * 13) + yMode) * 16), 16);

    public Span<ushort> AngleDelta(int modeIdx) =>
        Slice(Av1CdfTables.AngleDeltaOffset + (modeIdx * 8), 8);

    public Span<ushort> CflSign() =>
        Slice(Av1CdfTables.CflSignOffset, 8);

    public Span<ushort> CflAlpha(int signCtx) =>
        Slice(Av1CdfTables.CflAlphaOffset + (signCtx * 16), 16);

    public Span<ushort> UseFilterIntra(int bs) =>
        Slice(Av1CdfTables.UseFilterIntraOffset + (bs * 2), 2);

    public Span<ushort> FilterIntra() =>
        Slice(Av1CdfTables.FilterIntraOffset, 8);

    public Span<ushort> TxtpIntra1(int txSizeCtx, int yMode) =>
        Slice(Av1CdfTables.TxtpIntra1Offset + (((txSizeCtx * 13) + yMode) * 8), 8);

    public Span<ushort> TxtpIntra2(int txSizeCtx, int yMode) =>
        Slice(Av1CdfTables.TxtpIntra2Offset + (((txSizeCtx * 13) + yMode) * 8), 8);

    public Span<ushort> TxtpInter1(int minTx) =>
        Slice(Av1CdfTables.TxtpInter1Offset + (minTx * 16), 16);

    public Span<ushort> TxtpInter2() =>
        Slice(Av1CdfTables.TxtpInter2Offset, 16);

    public Span<ushort> TxtpInter3(int minTx) =>
        Slice(Av1CdfTables.TxtpInter3Offset + (minTx * 2), 2);

    public Span<ushort> SegId(int ctx) =>
        Slice(Av1CdfTables.SegIdOffset + (ctx * 8), 8);

    public Span<ushort> Skip(int ctx) =>
        Slice(Av1CdfTables.SkipOffset + (ctx * 2), 2);

    public Span<ushort> TxSz(int maxTxCtx, int depthCtx) =>
        Slice(Av1CdfTables.TxSzOffset + (((maxTxCtx * 3) + depthCtx) * 4), 4);

    public Span<ushort> TxPart(int txSizeCtx, int ctx) =>
        Slice(Av1CdfTables.TxPartOffset + (((txSizeCtx * 3) + ctx) * 2), 2);

    public Span<ushort> DeltaQ() =>
        Slice(Av1CdfTables.DeltaQOffset, 4);

    public Span<ushort> DeltaLf(int ctx) =>
        Slice(Av1CdfTables.DeltaLfOffset + (ctx * 4), 4);

    public Span<ushort> RestoreSwitchable() =>
        Slice(Av1CdfTables.RestoreSwitchableOffset, 4);

    public Span<ushort> RestoreWiener() =>
        Slice(Av1CdfTables.RestoreWienerOffset, 2);

    public Span<ushort> RestoreSgrproj() =>
        Slice(Av1CdfTables.RestoreSgrprojOffset, 2);

    // ─────────────── Screen Content (Palette & IntraBC) ───────────────

    public Span<ushort> IntraBc() =>
        Slice(Av1CdfTables.IntraBcOffset, 2);

    public Span<ushort> PalY(int bsizeCtx, int palCtx) =>
        Slice(Av1CdfTables.PalYOffset + (((bsizeCtx * 3) + palCtx) * 2), 2);

    public Span<ushort> PalUv(int ctx) =>
        Slice(Av1CdfTables.PalUvOffset + (ctx * 2), 2);

    public Span<ushort> PalSz(int plane, int bsizeCtx) =>
        Slice(Av1CdfTables.PalSzOffset + (((plane * 7) + bsizeCtx) * 8), 8);

    public Span<ushort> ColorMap(int plane, int palSizeMinus2, int ctx) =>
        Slice(Av1CdfTables.ColorMapOffset + (((((plane * 7) + palSizeMinus2) * 5) + ctx) * 8), 8);

    // ─────────────── IntraBC Differential Motion Vector (dmv) ───────────────

    public Span<ushort> MvJoint() =>
        Slice(Av1CdfTables.MvJointOffset, 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvCompOffset(int comp, int baseOffset) =>
        comp == 0 ? baseOffset : (DmvComp1Start + (baseOffset - Av1CdfTables.MvClassesOffset));

    public Span<ushort> MvClasses(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvClassesOffset), 16);
    public Span<ushort> MvClass0(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvClass0Offset), 2);
    public Span<ushort> MvClassN(int comp, int bit) => Slice(MvCompOffset(comp, Av1CdfTables.MvClassNOffset) + (bit * 2), 2);
    public Span<ushort> MvClass0Fp(int comp, int cls0) => Slice(MvCompOffset(comp, Av1CdfTables.MvClass0FpOffset) + (cls0 * 4), 4);
    public Span<ushort> MvClassNFp(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvClassNFpOffset), 4);
    public Span<ushort> MvClass0Hp(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvClass0HpOffset), 2);
    public Span<ushort> MvClassNHp(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvClassNHpOffset), 2);
    public Span<ushort> MvSign(int comp) => Slice(MvCompOffset(comp, Av1CdfTables.MvSignOffset), 2);

    // ─────────────── Inter Prediction Modes / Refs / Filters ───────────────

    public Span<ushort> WedgeIdx(int ctx) => Slice(InterStart + Av1CdfTables.WedgeIdxOffset + (ctx * 16), 16);
    public Span<ushort> CompInterMode(int ctx) => Slice(InterStart + Av1CdfTables.CompInterModeOffset + (ctx * 8), 8);
    public Span<ushort> Filter(int dir, int ctx) => Slice(InterStart + Av1CdfTables.FilterOffset + (((dir * 8) + ctx) * 4), 4);
    public Span<ushort> MotionMode(int bs) => Slice(InterStart + Av1CdfTables.MotionModeOffset + (bs * 4), 4);
    public Span<ushort> InterIntraMode(int szCtx) => Slice(InterStart + Av1CdfTables.InterIntraModeOffset + (szCtx * 4), 4);
    public Span<ushort> InterIntra(int szCtx) => Slice(InterStart + Av1CdfTables.InterIntraOffset + (szCtx * 2), 2);
    public Span<ushort> InterIntraWedge(int bsCtx) => Slice(InterStart + Av1CdfTables.InterIntraWedgeOffset + (bsCtx * 2), 2);
    public Span<ushort> NewMvMode(int ctx) => Slice(InterStart + Av1CdfTables.NewMvModeOffset + (ctx * 2), 2);
    public Span<ushort> GlobalMvMode(int ctx) => Slice(InterStart + Av1CdfTables.GlobalMvModeOffset + (ctx * 2), 2);
    public Span<ushort> RefMvMode(int ctx) => Slice(InterStart + Av1CdfTables.RefMvModeOffset + (ctx * 2), 2);
    public Span<ushort> DrlBit(int ctx) => Slice(InterStart + Av1CdfTables.DrlBitOffset + (ctx * 2), 2);
    public Span<ushort> Intra(int ctx) => Slice(InterStart + Av1CdfTables.IntraOffset + (ctx * 2), 2);
    public Span<ushort> Comp(int ctx) => Slice(InterStart + Av1CdfTables.CompOffset + (ctx * 2), 2);
    public Span<ushort> CompDir(int ctx) => Slice(InterStart + Av1CdfTables.CompDirOffset + (ctx * 2), 2);
    public Span<ushort> JntComp(int ctx) => Slice(InterStart + Av1CdfTables.JntCompOffset + (ctx * 2), 2);
    public Span<ushort> MaskComp(int ctx) => Slice(InterStart + Av1CdfTables.MaskCompOffset + (ctx * 2), 2);
    public Span<ushort> WedgeComp(int ctx) => Slice(InterStart + Av1CdfTables.WedgeCompOffset + (ctx * 2), 2);
    public Span<ushort> SingleRef(int idx, int ctx) => Slice(InterStart + Av1CdfTables.RefOffset + (((idx * 3) + ctx) * 2), 2);
    public Span<ushort> CompFwdRef(int idx, int ctx) => Slice(InterStart + Av1CdfTables.CompFwdRefOffset + (((idx * 3) + ctx) * 2), 2);
    public Span<ushort> CompBwdRef(int idx, int ctx) => Slice(InterStart + Av1CdfTables.CompBwdRefOffset + (((idx * 3) + ctx) * 2), 2);
    public Span<ushort> CompUniRef(int idx, int ctx) => Slice(InterStart + Av1CdfTables.CompUniRefOffset + (((idx * 3) + ctx) * 2), 2);
    public Span<ushort> SkipMode(int ctx) => Slice(InterStart + Av1CdfTables.SkipModeOffset + (ctx * 2), 2);
    public Span<ushort> SegPred(int ctx) => Slice(InterStart + Av1CdfTables.SegPredOffset + (ctx * 2), 2);
    public Span<ushort> Obmc(int bs) => Slice(InterStart + Av1CdfTables.ObmcOffset + (bs * 2), 2);

    // ─────────────── Inter Motion Vector (nmv) ───────────────

    public Span<ushort> NmvJoint() => Slice(NmvStart, MvJointLen);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int NmvCompOffset(int comp, int baseOffset) =>
        NmvStart + MvJointLen + (comp * MvCompStride) + (baseOffset - Av1CdfTables.MvClassesOffset);

    public Span<ushort> NmvClasses(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClassesOffset), 16);
    public Span<ushort> NmvClass0(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClass0Offset), 2);
    public Span<ushort> NmvClassN(int comp, int bit) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClassNOffset) + (bit * 2), 2);
    public Span<ushort> NmvClass0Fp(int comp, int cls0) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClass0FpOffset) + (cls0 * 4), 4);
    public Span<ushort> NmvClassNFp(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClassNFpOffset), 4);
    public Span<ushort> NmvClass0Hp(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClass0HpOffset), 2);
    public Span<ushort> NmvClassNHp(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvClassNHpOffset), 2);
    public Span<ushort> NmvSign(int comp) => Slice(NmvCompOffset(comp, Av1CdfTables.MvSignOffset), 2);

    // ─────────────── Transform Coefficients ───────────────

    public Span<ushort> CoefSkip(int txSizeCtx, int ctx) =>
        Slice(CoefStart + Av1CdfTables.CoefSkipOffset + (((txSizeCtx * 13) + ctx) * 2), 2);

    public Span<ushort> DcSign(int isChroma, int ctx) =>
        Slice(CoefStart + Av1CdfTables.DcSignOffset + (((isChroma * 3) + ctx) * 2), 2);

    public Span<ushort> EobBin16(int isChroma, int isMulti) =>
        Slice(CoefStart + Av1CdfTables.EobBin16Offset + (((isChroma * 2) + isMulti) * 8), 8);

    public Span<ushort> EobBin32(int isChroma, int isMulti) =>
        Slice(CoefStart + Av1CdfTables.EobBin32Offset + (((isChroma * 2) + isMulti) * 8), 8);

    public Span<ushort> EobBin64(int isChroma, int isMulti) =>
        Slice(CoefStart + Av1CdfTables.EobBin64Offset + (((isChroma * 2) + isMulti) * 8), 8);

    public Span<ushort> EobBin128(int isChroma, int isMulti) =>
        Slice(CoefStart + Av1CdfTables.EobBin128Offset + (((isChroma * 2) + isMulti) * 8), 8);

    public Span<ushort> EobBin256(int isChroma, int isMulti) =>
        Slice(CoefStart + Av1CdfTables.EobBin256Offset + (((isChroma * 2) + isMulti) * 16), 16);

    public Span<ushort> EobBin512(int isChroma) =>
        Slice(CoefStart + Av1CdfTables.EobBin512Offset + (isChroma * 16), 16);

    public Span<ushort> EobBin1024(int isChroma) =>
        Slice(CoefStart + Av1CdfTables.EobBin1024Offset + (isChroma * 16), 16);

    public Span<ushort> EobHiBit(int txSizeCtx, int isChroma, int eobBin) =>
        Slice(CoefStart + Av1CdfTables.EobHiBitOffset + ((((txSizeCtx * 2) + isChroma) * 11 + eobBin) * 2), 2);

    public Span<ushort> EobBaseTok(int txSizeCtx, int isChroma, int ctx) =>
        Slice(CoefStart + Av1CdfTables.EobBaseTokOffset + ((((txSizeCtx * 2) + isChroma) * 4 + ctx) * 4), 4);

    public Span<ushort> BaseTok(int txSizeCtx, int isChroma, int ctx) =>
        Slice(CoefStart + Av1CdfTables.BaseTokOffset + ((((txSizeCtx * 2) + isChroma) * 41 + ctx) * 4), 4);

    public Span<ushort> BrTok(int txSizeCtx, int isChroma, int ctx) =>
        Slice(CoefStart + Av1CdfTables.BrTokOffset + ((((Math.Min(txSizeCtx, 3) * 2) + isChroma) * 21 + ctx) * 4), 4);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _pooled, 1) != 0)
            return;
        ushort[]? buf = _buffer;
        if (buf is null)
            return;

        lock (PoolSync)
        {
            if (PoolCount < MaxPooledContexts)
            {
                PoolItems[PoolCount++] = this;
                return;
            }
        }

        _buffer = null;
        Av1PinnedPool<ushort>.Return(buf);
    }
}
