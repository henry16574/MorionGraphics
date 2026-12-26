using System.Buffers;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 單一已解碼影格（分離 Film Grain 前的 <see cref="ReconstructedBuffer"/> 與輸出用 <see cref="DisplayBuffer"/>，
/// 並可引用計數持有 <see cref="Av1ReferenceSlot"/> 確保參考幀絕不被提前釋放或被 Film Grain 覆寫）。
/// </summary>
internal sealed partial class Av1DecodedFrame : IDisposable
{
    private bool _ownsDisplayCopy;
    private bool _ownsReconstructed;
    private bool _ownsPooledHeader;
    private bool _pooledInstance;
    private Av1ReferenceSlot? _retainedSlot;
    private bool _disposed;

    internal Av1DecodedFrame(
        Av1SequenceHeader sequenceHeader,
        Av1FrameHeader frameHeader,
        object reconstructedBuffer,
        object? displayBuffer,
        bool ownsReconstructed = false,
        Av1ReferenceSlot? retainedSlot = null)
    {
        SequenceHeader = sequenceHeader;
        FrameHeader = frameHeader;
        ReconstructedBuffer = reconstructedBuffer;
        DisplayBuffer = displayBuffer ?? reconstructedBuffer;
        _ownsDisplayCopy = displayBuffer is not null && !ReferenceEquals(displayBuffer, reconstructedBuffer);
        _ownsReconstructed = ownsReconstructed;
        _retainedSlot = retainedSlot;
        _retainedSlot?.Retain();
    }

    public Av1SequenceHeader SequenceHeader { get; private set; } = null!;
    public Av1FrameHeader FrameHeader { get; private set; } = null!;

    /// <summary>Film Grain 前的重建影格緩衝區（<see cref="Av1FrameBuffer{Byte}"/> 或 <see cref="Av1FrameBuffer{UInt16}"/>）。</summary>
    public object ReconstructedBuffer { get; private set; } = null!;

    /// <summary>供顯示／匯出的影格緩衝區（若啟用 Film Grain 則為獨立複本，否則與 <see cref="ReconstructedBuffer"/> 相同）。</summary>
    public object DisplayBuffer { get; private set; } = null!;

    public int Width => FrameHeader.UpscaledWidth;
    public int Height => FrameHeader.FrameHeight;

    /// <summary>將顯示緩衝區轉換為 8-bit <see cref="RgbaImage"/>。</summary>
    public RgbaImage ToRgba(int fallbackMatrixCoefficients = 6, bool fallbackFullRange = true, bool hasContainerColor = false)
    {
        Av1SequenceHeader seq = SequenceHeader;
        int mc = seq.ColorDescriptionPresent || !hasContainerColor ? seq.MatrixCoefficients : fallbackMatrixCoefficients;
        bool fullRange = seq.MatrixCoefficients == 0 || (seq.ColorDescriptionPresent || !hasContainerColor ? seq.FullRange : fallbackFullRange);

        if (DisplayBuffer is Av1FrameBuffer<byte> b8)
            return Av1ColorConverter.ConvertToRgba(b8, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition);
        if (DisplayBuffer is Av1FrameBuffer<ushort> b16)
            return Av1ColorConverter.ConvertToRgba(b16, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition);
        throw new InvalidOperationException("Unsupported AV1 pixel buffer type.");
    }

    /// <summary>將顯示緩衝區轉換為保留 10/12-bit 精度之 <see cref="Pixmap"/>。</summary>
    public Pixmap ToPixmap(int fallbackMatrixCoefficients = 6, bool fallbackFullRange = true, bool hasContainerColor = false, PixelFormat? targetFormat = null)
    {
        Av1SequenceHeader seq = SequenceHeader;
        int mc = seq.ColorDescriptionPresent || !hasContainerColor ? seq.MatrixCoefficients : fallbackMatrixCoefficients;
        bool fullRange = seq.MatrixCoefficients == 0 || (seq.ColorDescriptionPresent || !hasContainerColor ? seq.FullRange : fallbackFullRange);

        if (DisplayBuffer is Av1FrameBuffer<byte> b8)
            return Av1ColorConverter.ConvertToPixmap(b8, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition, targetFormat);
        if (DisplayBuffer is Av1FrameBuffer<ushort> b16)
            return Av1ColorConverter.ConvertToPixmap(b16, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition, targetFormat);
        throw new InvalidOperationException("Unsupported AV1 pixel buffer type.");
    }

    /// <summary>將此單色輔助幀的亮度平面以 16-bit 精度套用至 <see cref="Pixmap"/> 的 Alpha 通道。</summary>
    public Pixmap ApplyAsAlphaToPixmap(Pixmap target, bool fallbackFullRange = true)
    {
        bool fullRange = SequenceHeader.FullRange || fallbackFullRange;
        if (DisplayBuffer is Av1FrameBuffer<byte> b8)
            return Av1ColorConverter.ApplyAlphaPlaneToPixmap(target, b8, 0, 0, fullRange);
        if (DisplayBuffer is Av1FrameBuffer<ushort> b16)
            return Av1ColorConverter.ApplyAlphaPlaneToPixmap(target, b16, 0, 0, fullRange);
        return target;
    }

    /// <summary>將顯示緩衝區直接轉換並寫入既有之 <see cref="RgbaImage"/> 緩衝區（零 RGBA 配置）。</summary>
    public bool TryWriteRgbaInto(RgbaImage destination, int fallbackMatrixCoefficients = 6, bool fallbackFullRange = true, bool hasContainerColor = false) =>
        destination.Width == Width && destination.Height == Height &&
        TryWriteRgbaInto(destination.RgbaPixels, fallbackMatrixCoefficients, fallbackFullRange, hasContainerColor);

    /// <summary>將顯示緩衝區直接轉換並寫入呼叫端 <see cref="Span{Byte}"/>（零輸出像素陣列配置）。</summary>
    public bool TryWriteRgbaInto(Span<byte> destination, int fallbackMatrixCoefficients = 6, bool fallbackFullRange = true, bool hasContainerColor = false)
    {
        if (destination.Length < (long)Width * Height * 4L) return false;
        Av1SequenceHeader seq = SequenceHeader;
        int mc = seq.ColorDescriptionPresent || !hasContainerColor ? seq.MatrixCoefficients : fallbackMatrixCoefficients;
        bool fullRange = seq.MatrixCoefficients == 0 || (seq.ColorDescriptionPresent || !hasContainerColor ? seq.FullRange : fallbackFullRange);

        if (DisplayBuffer is Av1FrameBuffer<byte> b8)
            return Av1ColorConverter.ConvertToRgbaInto(b8, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition, destination);
        if (DisplayBuffer is Av1FrameBuffer<ushort> b16)
            return Av1ColorConverter.ConvertToRgbaInto(b16, 0, 0, Width, Height, seq.ColorPrimaries, seq.TransferCharacteristics, mc, fullRange, seq.ChromaSamplePosition, destination);
        return false;
    }

    /// <summary>將此單色輔助幀的亮度平面套用至目標影像的 Alpha 通道並更新 HasNonOpaqueAlpha。</summary>
    public RgbaImage ApplyAsAlphaTo(RgbaImage target, bool fallbackFullRange = true)
    {
        ApplyAsAlphaToSpan(target.RgbaPixels, target.Width, target.Height, out bool nonOpaque, fallbackFullRange);
        return nonOpaque != target.HasNonOpaqueAlpha
            ? new RgbaImage(target.Width, target.Height, target.RgbaPixels, nonOpaque)
            : target;
    }

    /// <summary>將此單色輔助幀的亮度平面套用至呼叫端 RGBA 緩衝區的 Alpha 通道。</summary>
    public void ApplyAsAlphaToSpan(Span<byte> targetRgba, int width, int height, out bool hasNonOpaqueAlpha, bool fallbackFullRange = true)
    {
        bool fullRange = SequenceHeader.FullRange || fallbackFullRange;
        if (DisplayBuffer is Av1FrameBuffer<byte> b8)
        {
            Av1ColorConverter.ApplyAlphaPlaneInto(targetRgba, width, height, b8, 0, 0, fullRange, out hasNonOpaqueAlpha);
            return;
        }
        if (DisplayBuffer is Av1FrameBuffer<ushort> b16)
        {
            Av1ColorConverter.ApplyAlphaPlaneInto(targetRgba, width, height, b16, 0, 0, fullRange, out hasNonOpaqueAlpha);
            return;
        }
        hasNonOpaqueAlpha = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsDisplayCopy && DisplayBuffer is IDisposable disp)
            disp.Dispose();
        if (_retainedSlot is not null)
            _retainedSlot.Release();
        else if (_ownsReconstructed && ReconstructedBuffer is IDisposable recon)
            recon.Dispose();
        ReleasePooledOnDispose();
    }
}

/// <summary>
/// AV1 純 OBU 解碼工作階段（完全與 ISOBMFF 容器解耦，支援多幀 Temporal Unit、Alt-Ref、<c>show_existing_frame</c> 與 8 槽位引用計數 DPB）。
/// </summary>
internal sealed class Av1DecoderSession : IDisposable
{
    public const int RefSlotCount = 8;

    private readonly Av1ReferenceSlot?[] _refSlots = new Av1ReferenceSlot?[RefSlotCount];
    private readonly List<(int Idx, int Start, int Length)> _tileSlices = new(16);
    private bool _disposed;

    public Av1SequenceHeader? SequenceHeader { get; private set; }
    public bool AllowParallelTiles { get; set; } = true;
    public bool SingleFrameMode { get; set; }

    /// <summary>取得指定槽位（0..7）的重建參考影格緩衝區（Film Grain 前）。</summary>
    public object? GetReferenceFrame(int slot) => (uint)slot < RefSlotCount ? _refSlots[slot]?.FrameBuffer : null;

    /// <summary>重設工作階段與所有參考影格槽位。</summary>
    public void Reset()
    {
        SequenceHeader = null;
        SingleFrameMode = false;
        for (int i = 0; i < RefSlotCount; i++)
        {
            _refSlots[i]?.Release();
            _refSlots[i] = null;
        }
    }

    /// <summary>
    /// 解碼一個 Temporal Unit 內的純 AV1 OBU 位元串（可含多個不可見參考幀與最終顯示幀／<c>show_existing_frame</c>）。
    /// </summary>
    public bool TryDecodeObuStream(
        ReadOnlySpan<byte> obuBytes,
        out Av1DecodedFrame? decodedFrame,
        ReadOnlySpan<byte> configObus = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        decodedFrame = null;

        if (SequenceHeader is null && !configObus.IsEmpty)
        {
            int cPos = 0;
            while (Av1ObuReader.TryRead(configObus, ref cPos, out int cType, out int cStart, out int cLen))
            {
                if (cType == Av1ObuReader.SequenceHeader &&
                    Av1HeadersParser.TryParseSequenceHeaderCached(configObus.Slice(cStart, cLen), out Av1SequenceHeader? cfgSeq))
                {
                    SequenceHeader = cfgSeq;
                    break;
                }
            }
        }

        int pos = 0;
        Av1FrameHeader? pendingFh = null;
        List<(int Idx, int Start, int Length)> tileSlices = _tileSlices;
        tileSlices.Clear();
        Av1DecodedFrame? lastVisible = null;
        Av1DecodedFrame? lastAny = null;

        bool FlushPending(ReadOnlySpan<byte> bytes)
        {
            if (pendingFh is null || SequenceHeader is null) return true;
            if (tileSlices.Count != pendingFh.TileRows * pendingFh.TileCols) { tileSlices.Clear(); pendingFh = null; return false; }
            bool ok = SequenceHeader.BitDepth == 8
                ? DecodeFrame<byte>(SequenceHeader, pendingFh, bytes, tileSlices, out Av1DecodedFrame? df)
                : DecodeFrame<ushort>(SequenceHeader, pendingFh, bytes, tileSlices, out df);
            tileSlices.Clear();
            Av1FrameHeader finishedFh = pendingFh;
            pendingFh = null;
            if (!ok || df is null) return false;

            if (finishedFh.ShowFrame)
            {
                lastVisible?.Dispose();
                lastVisible = df;
            }
            else
            {
                lastAny?.Dispose();
                lastAny = df;
            }
            return true;
        }

        while (Av1ObuReader.TryRead(obuBytes, ref pos, out int obuType, out int pStart, out int pLen, out int temporalId, out int spatialId))
        {
            ReadOnlySpan<byte> payload = obuBytes.Slice(pStart, pLen);
            switch (obuType)
            {
                case Av1ObuReader.SequenceHeader:
                    if (!FlushPending(obuBytes)) { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                    if (!Av1HeadersParser.TryParseSequenceHeaderCached(payload, out Av1SequenceHeader? newSeq))
                    { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                    SequenceHeader = newSeq;
                    break;
                case Av1ObuReader.TemporalDelimiter:
                case Av1ObuReader.Metadata:
                case Av1ObuReader.Padding:
                case Av1ObuReader.RedundantFrameHeader:
                    break;
                case Av1ObuReader.FrameHeader:
                case Av1ObuReader.Frame:
                {
                    if (!FlushPending(obuBytes)) { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                    if (SequenceHeader is null ||
                        !Av1HeadersParser.TryParseFrameHeader(payload, SequenceHeader, temporalId, spatialId, out Av1FrameHeader? fh, out int fhBytes, _refSlots, usePool: SingleFrameMode))
                    { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }

                    if (fh.ShowExistingFrame)
                    {
                        if (!EmitShowExistingFrame(fh.FrameToShowMapIdx, out Av1DecodedFrame? shown))
                        { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                        lastVisible?.Dispose();
                        lastVisible = shown;
                        break;
                    }

                    pendingFh = fh;
                    if (obuType == Av1ObuReader.Frame && fhBytes < pLen &&
                        !ParseTileGroupOffsets(payload.Slice(fhBytes), pStart + fhBytes, fh.TileRows * fh.TileCols, fh.TileSizeBytes, tileSlices))
                    { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                    break;
                }
                case Av1ObuReader.TileGroup:
                    if (SequenceHeader is null || pendingFh is null ||
                        !ParseTileGroupOffsets(payload, pStart, pendingFh.TileRows * pendingFh.TileCols, pendingFh.TileSizeBytes, tileSlices))
                    { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }
                    break;
            }
        }

        if (!FlushPending(obuBytes)) { lastVisible?.Dispose(); lastAny?.Dispose(); return false; }

        if (lastVisible is not null)
        {
            lastAny?.Dispose();
            decodedFrame = lastVisible;
            return true;
        }
        lastAny?.Dispose();
        return false;
    }

    private bool EmitShowExistingFrame(int mapIdx, out Av1DecodedFrame? frame)
    {
        frame = null;
        Av1ReferenceSlot? slot = (uint)mapIdx < RefSlotCount ? _refSlots[mapIdx] : null;
        if (slot is null) return false;

        // AV1 §7.20: Showing an existing KeyFrame refreshes all 8 DPB slots.
        if (slot.FrameHeader.FrameType == Av1FrameType.KeyFrame)
            StoreSlot(slot, 0xFF);

        object? displayCopy = null;
        if (slot.FrameHeader.FilmGrain.ApplyGrain)
        {
            bool isRgb = slot.SequenceHeader.MatrixCoefficients == 0;
            if (slot.FrameBuffer is Av1FrameBuffer<byte> b8)
                displayCopy = Av1FilmGrainSynthesis.SynthesizeOnCopy(b8, slot.FrameHeader.FilmGrain, isRgb);
            else if (slot.FrameBuffer is Av1FrameBuffer<ushort> b16)
                displayCopy = Av1FilmGrainSynthesis.SynthesizeOnCopy(b16, slot.FrameHeader.FilmGrain, isRgb);
        }

        frame = new Av1DecodedFrame(slot.SequenceHeader, slot.FrameHeader, slot.FrameBuffer, displayCopy, ownsReconstructed: false, retainedSlot: slot);
        return true;
    }

    private bool DecodeFrame<TPixel>(
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        ReadOnlySpan<byte> obuBytes,
        List<(int Idx, int Start, int Length)> tileSlices,
        out Av1DecodedFrame? decodedFrame)
        where TPixel : unmanaged
    {
        decodedFrame = null;
        Av1CdfContext? inCdf = fh.PrimaryRefFrame == Av1Constants.PrimaryRefNone
            ? null
            : _refSlots[fh.RefFrameIdx[fh.PrimaryRefFrame]]?.SavedCdf;

        using var st = new Av1FrameState<TPixel>(seq, fh, _refSlots, inCdf);
        Av1TileScratchPool<TPixel> scratchPool = GetScratchPool<TPixel>();
        if (!DecodeAllTiles(st, obuBytes, tileSlices, AllowParallelTiles, scratchPool))
            return false;

        RunInLoopPipeline(st);

        Av1FrameBuffer<TPixel> recon = st.DetachFrameBuffer();
        recon.ExtendAllBorders();

        Av1FrameBuffer<TPixel>? displayCopy = null;
        if (fh.FilmGrain.ApplyGrain)
            displayCopy = Av1FilmGrainSynthesis.SynthesizeOnCopy(recon, fh.FilmGrain, isIdentityRgb: seq.MatrixCoefficients == 0);

        Av1ReferenceSlot? slot = null;
        if (fh.RefreshFrameFlags != 0 && !(SingleFrameMode && fh.ShowFrame))
        {
            byte[]? savedSeg = null;
            bool pooledSeg = false;
            if (fh.SegEnabled)
            {
                int nBlocks = st.Bw4 * st.Bh4;
                savedSeg = Av1PinnedPool<byte>.Rent(nBlocks);
                pooledSeg = true;
                if (fh.SegUpdateMap)
                    st.SegMap.AsSpan(0, nBlocks).CopyTo(savedSeg);
                else if (st.PrevSegMap is not null)
                    st.PrevSegMap.AsSpan(0, nBlocks).CopyTo(savedSeg);
                else
                    savedSeg.AsSpan(0, nBlocks).Clear();
            }

            Av1TemporalMv[]? savedMvs = fh.AllowIntraBc ? null : st.RefMvs?.ExportTemporalMvs();
            int[] savedRefOh = Av1PinnedPool<int>.Rent(7);
            if (st.SavedRefOrderHint.Length >= 7)
                st.SavedRefOrderHint.AsSpan(0, 7).CopyTo(savedRefOh);
            else
                savedRefOh.AsSpan(0, 7).Clear();
            int mvCols8 = st.RefMvs?.Bw8 ?? ((fh.FrameWidth + 7) >> 3);
            int mvRows8 = st.RefMvs?.Bh8 ?? ((fh.FrameHeight + 7) >> 3);

            Av1CdfContext? slotCdf = st.DetachOutCdf();
            if (slotCdf is null)
            {
                slotCdf = Av1CdfContext.Rent(fh.BaseQIdx, initialize: inCdf is null);
                if (inCdf is not null)
                    slotCdf.CopyFrom(inCdf);
            }
            slot = new Av1ReferenceSlot(seq, fh, recon, slotCdf, savedSeg, savedMvs, savedRefOh, mvCols8, mvRows8,
                pooledSegMap: pooledSeg, pooledMvs: savedMvs is not null, pooledRefOh: true);
            StoreSlot(slot, fh.RefreshFrameFlags);
            // Slot owns the initial refCount=1; retain for the returned frame then drop the local creator ref.
            decodedFrame = new Av1DecodedFrame(seq, fh, recon, displayCopy, ownsReconstructed: false, retainedSlot: slot);
            slot.Release();
        }
        else
        {
            st.DetachOutCdf()?.Dispose();
            decodedFrame = Av1DecodedFrame.RentSingleFrame(seq, fh, recon, displayCopy, ownsPooledHeader: SingleFrameMode);
        }

        return true;
    }

    private static Av1TileScratchPool<TPixel> GetScratchPool<TPixel>() where TPixel : unmanaged =>
        Av1TileScratchPool<TPixel>.Shared;

    private void StoreSlot(Av1ReferenceSlot slot, byte refreshFlags)
    {
        for (int i = 0; i < RefSlotCount; i++)
        {
            if ((refreshFlags & (1 << i)) == 0) continue;
            if (ReferenceEquals(_refSlots[i], slot)) continue;
            slot.Retain();
            _refSlots[i]?.Release();
            _refSlots[i] = slot;
        }
    }

    internal static void RunInLoopPipeline<TPixel>(Av1FrameState<TPixel> st, Av1WavefrontScheduler<TPixel>? wavefront = null) where TPixel : unmanaged
    {
        FixCrossTileLoopFilterEdges(st, skipVerticalIfWavefront: wavefront is not null);
        Av1LoopFilter.Apply(st, wavefront);

        Av1PreCdefBoundaries<TPixel>? preCdef = null;
        if (st.RestorePlanes != 0)
            preCdef = Av1PreCdefBoundaries<TPixel>.Capture(st.FrameBuffer);
        try
        {
            Av1CdefFilter.Apply(st);
            Av1SuperresUpscaler.Apply(st, ref preCdef);
            Av1LoopRestoration.Apply(st, preCdef);
        }
        finally
        {
            preCdef?.Dispose();
        }
    }

    internal static void FixCrossTileVerticalEdgesRowBand<TPixel>(Av1FrameState<TPixel> st, int byStart, int byEnd) where TPixel : unmanaged
    {
        if (st.Fh.TileCols <= 1) return;
        int bw4 = st.Bw4;
        for (int tc = 1; tc < st.Fh.TileCols; tc++)
        {
            int bx = st.TileCols4[tc];
            if (bx <= 0 || bx >= bw4) continue;
            for (int by = byStart; by < byEnd; by++)
            {
                int lW = st.TxLpfY[(by * bw4) + bx - 1] & 0xF;
                int rW = st.TxLpfY[(by * bw4) + bx] & 0xF;
                st.LfMaskYV[(by * bw4) + bx] = (byte)(4 << Math.Min(lW, rW));
            }
        }
        if (!st.IsMono)
        {
            int ssX = st.SubX, ssY = st.SubY;
            int cbw4 = (bw4 + ssX) >> ssX;
            int cbh4 = (st.Bh4 + ssY) >> ssY;
            int cbyStart = byStart >> ssY;
            int cbyEnd = Math.Min(cbh4, (byEnd + ssY) >> ssY);
            for (int tc = 1; tc < st.Fh.TileCols; tc++)
            {
                int cbx = st.TileCols4[tc] >> ssX;
                if (cbx <= 0 || cbx >= cbw4) continue;
                for (int cby = cbyStart; cby < cbyEnd; cby++)
                {
                    int lW = st.TxLpfUv[(cby * cbw4) + cbx - 1] & 0xF;
                    int rW = st.TxLpfUv[(cby * cbw4) + cbx] & 0xF;
                    st.LfMaskUvV[(cby * cbw4) + cbx] = (byte)(4 + (2 * Math.Min(lW, rW)));
                }
            }
        }
    }

    private static void FixCrossTileLoopFilterEdges<TPixel>(Av1FrameState<TPixel> st, bool skipVerticalIfWavefront = false) where TPixel : unmanaged
    {
        if (st.Fh.TileCols <= 1 && st.Fh.TileRows <= 1) return;
        int bw4 = st.Bw4, bh4 = st.Bh4;
        if (!skipVerticalIfWavefront)
        {
            FixCrossTileVerticalEdgesRowBand(st, 0, bh4);
        }
        for (int tr = 1; tr < st.Fh.TileRows; tr++)
        {
            int by = st.TileRows4[tr];
            if (by <= 0 || by >= bh4) continue;
            for (int bx = 0; bx < bw4; bx++)
            {
                int aH = st.TxLpfY[((by - 1) * bw4) + bx] >> 4;
                int bH = st.TxLpfY[(by * bw4) + bx] >> 4;
                st.LfMaskYH[(by * bw4) + bx] = (byte)(4 << Math.Min(aH, bH));
            }
        }
        if (!st.IsMono)
        {
            int ssX = st.SubX, ssY = st.SubY;
            int cbw4 = (bw4 + ssX) >> ssX;
            int cbh4 = (bh4 + ssY) >> ssY;
            for (int tr = 1; tr < st.Fh.TileRows; tr++)
            {
                int cby = st.TileRows4[tr] >> ssY;
                if (cby <= 0 || cby >= cbh4) continue;
                for (int cbx = 0; cbx < cbw4; cbx++)
                {
                    int aH = st.TxLpfUv[((cby - 1) * cbw4) + cbx] >> 4;
                    int bH = st.TxLpfUv[(cby * cbw4) + cbx] >> 4;
                    st.LfMaskUvH[(cby * cbw4) + cbx] = (byte)(4 + (2 * Math.Min(aH, bH)));
                }
            }
        }
    }

    internal static bool ParseTileGroupOffsets(
        ReadOnlySpan<byte> tg,
        int baseOffset,
        int numTiles,
        int tileSizeBytes,
        List<(int Idx, int Start, int Length)> outList)
    {
        if (numTiles <= 0 || tg.IsEmpty) return false;
        int startTile = 0;
        int endTile = numTiles - 1;
        int cursor = 0;
        if (numTiles > 1)
        {
            var br = new Av1BitReader(tg);
            if (br.ReadBit() != 0)
            {
                int tileBits = Av1Constants.TileLog2(1, numTiles);
                startTile = (int)br.ReadBits(tileBits);
                endTile = (int)br.ReadBits(tileBits);
            }
            br.ByteAlign();
            cursor = br.BytePosition;
        }
        if ((uint)startTile >= (uint)numTiles || (uint)endTile >= (uint)numTiles || startTile > endTile)
            return false;

        int szBytes = Math.Clamp(tileSizeBytes, 1, 4);
        for (int t = startTile; t <= endTile; t++)
        {
            if (cursor >= tg.Length) return false;
            for (int k = 0; k < outList.Count; k++)
            {
                if (outList[k].Idx == t) return false;
            }
            if (t == endTile)
            {
                outList.Add((t, baseOffset + cursor, tg.Length - cursor));
                return true;
            }
            if (szBytes > tg.Length - cursor) return false;
            ulong sz = 0;
            for (int b = 0; b < szBytes; b++) sz |= (ulong)tg[cursor + b] << (b * 8);
            sz += 1UL;
            cursor += szBytes;
            if (sz > (ulong)(tg.Length - cursor)) return false;
            int szInt = (int)sz;
            outList.Add((t, baseOffset + cursor, szInt));
            cursor += szInt;
        }
        return true;
    }

    private unsafe struct TileDispatch
    {
        public byte* ObuPtr;
        public (int Idx, int Start, int Length)* Slices;
        public int Cols;
        public int Failed;
    }

    private sealed class TileDispatchContext<TPixel> where TPixel : unmanaged
    {
        public readonly Av1FrameState<TPixel> State;
        public readonly Av1TileScratchPool<TPixel> Pool;

        public TileDispatchContext(Av1FrameState<TPixel> state, Av1TileScratchPool<TPixel> pool)
        {
            State = state;
            Pool = pool;
        }
    }

    private static unsafe bool DecodeAllTiles<TPixel>(
        Av1FrameState<TPixel> st,
        ReadOnlySpan<byte> obuBytes,
        List<(int Idx, int Start, int Length)> tileSlices,
        bool allowParallel,
        Av1TileScratchPool<TPixel> scratchPool)
        where TPixel : unmanaged
    {
        int cols = st.Fh.TileCols;
        int tileCount = tileSlices.Count;
        if (!allowParallel || tileCount <= 1 || (st.Bw4 * st.Bh4 < 1024))
        {
            Av1TileScratch<TPixel> scratch = scratchPool.Rent();
            try
            {
                for (int i = 0; i < tileCount; i++)
                {
                    (int idx, int start, int len) = tileSlices[i];
                    using var td = new Av1TileDecoder<TPixel>(st, idx / cols, idx % cols, scratch);
                    if (!td.Decode(obuBytes.Slice(start, len))) return false;
                }
                return true;
            }
            finally
            {
                scratchPool.Return(scratch);
            }
        }

        Span<(int Idx, int Start, int Length)> sliceSpan = CollectionsMarshal.AsSpan(tileSlices);
        var ctx = new TileDispatchContext<TPixel>(st, scratchPool);
        fixed (byte* pObu = obuBytes)
        fixed ((int Idx, int Start, int Length)* pSlices = sliceSpan)
        {
            var disp = new TileDispatch
            {
                ObuPtr = pObu,
                Slices = pSlices,
                Cols = cols,
                Failed = 0
            };
            Av1WorkerPool.Shared.ParallelFor(tileCount, &RunTileWorker<TPixel>, ctx, (nint)(&disp));
            return disp.Failed == 0;
        }
    }

    private static unsafe void RunTileWorker<TPixel>(int i, object? ctxObj, nint statePtr) where TPixel : unmanaged
    {
        TileDispatch* d = (TileDispatch*)statePtr;
        if (Volatile.Read(ref d->Failed) != 0) return;
        var ctx = (TileDispatchContext<TPixel>)ctxObj!;
        (int idx, int start, int len) = d->Slices[i];
        Av1TileScratch<TPixel> scratch = ctx.Pool.Rent();
        try
        {
            using var td = new Av1TileDecoder<TPixel>(ctx.State, idx / d->Cols, idx % d->Cols, scratch);
            if (!td.Decode(new ReadOnlySpan<byte>(d->ObuPtr + start, len)))
                Interlocked.Exchange(ref d->Failed, 1);
        }
        finally
        {
            ctx.Pool.Return(scratch);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
