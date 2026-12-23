using System.Buffers;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 事件驅動幀級平行解碼管線（Frame-Level DAG Multithreading）。
/// <para>
/// 主執行緒依位元串順序解析 OBU 標頭與邏輯 DPB 相依關係，立即建立 Pending <see cref="Av1ReferenceSlot"/>
/// 並提交幀工作至 <see cref="Av1WorkerPool"/>。無相依或參考已就緒的多張影格（如 SVT-AV1 金字塔 GOP、
/// 低 Tile 數 1080p）可跨核心同時執行 Init → Tiles → InLoop → Output，並於背景執行緒絕不阻塞等待。
/// </para>
/// </summary>
internal sealed unsafe class Av1FramePipeline : IDisposable
{
    private const int RefSlotCount = Av1DecoderSession.RefSlotCount;

    private readonly Av1ReferenceSlot?[] _refSlots = new Av1ReferenceSlot?[RefSlotCount];
    private readonly List<(int Idx, int Start, int Length)> _parseSlices = new(16);
    private readonly List<(Av1SequenceHeader Seq, Av1FrameHeader Fh, (int Idx, int Start, int Length)[] Slices, int Count, Av1ReferenceSlot?[] Captured, Av1ReferenceSlot? OutSlot)> _pendingFrames = new(2);
    private readonly Queue<IPipelineOutput> _outputQueue = new();
    private int _inFlightCount;
    private bool _disposed;

    public bool PreconvertRgba { get; set; }
    public int MatrixCoefficients { get; set; } = 6;
    public bool FullRange { get; set; } = true;
    public bool HasColorInfo { get; set; }

    public Av1SequenceHeader? SequenceHeader { get; private set; }

    private interface IPipelineOutput
    {
        bool IsReady { get; }
        bool TryTakeFrame(out Av1DecodedFrame? frame, out RgbaImage? preconverted);
        void Discard();
    }

    private sealed class ShowExistingOutput : IPipelineOutput
    {
        private Av1ReferenceSlot? _slot;

        public ShowExistingOutput(Av1ReferenceSlot slot)
        {
            slot.Retain();
            _slot = slot;
        }

        public bool IsReady => _slot is null || _slot.IsReady;

        public bool TryTakeFrame(out Av1DecodedFrame? frame, out RgbaImage? preconverted)
        {
            frame = null;
            preconverted = null;
            Av1ReferenceSlot? slot = _slot;
            _slot = null;
            if (slot is null) return false;
            try
            {
                if (!slot.Succeeded) return false;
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
            finally
            {
                slot.Release();
            }
        }

        public void Discard()
        {
            Av1ReferenceSlot? slot = _slot;
            _slot = null;
            slot?.Release();
        }
    }

    private abstract class FrameJobBase : IAv1FrameDependency, IPipelineOutput
    {
        public readonly Av1FramePipeline Pipeline;
        public readonly Av1SequenceHeader Seq;
        public readonly Av1FrameHeader Fh;
        public readonly ReadOnlyMemory<byte> PacketMemory;
        public readonly (int Idx, int Start, int Length)[] TileSlices;
        public readonly int TileCount;
        public readonly Av1ReferenceSlot?[] CapturedRefs; // length 8, retained
        public readonly Av1ReferenceSlot? OutSlot; // retained if non-null
        public readonly bool NeedsOutput;

        private int _remainingDeps;
        private int _depFailed;
        private int _outputState; // 0 = pending, 1 = ready, -1 = failed
        private int _outputClaimed;
        private Av1DecodedFrame? _decodedFrame;
        private RgbaImage? _preconvertedRgba;

        protected FrameJobBase(
            Av1FramePipeline pipeline,
            Av1SequenceHeader seq,
            Av1FrameHeader fh,
            ReadOnlyMemory<byte> packetMemory,
            (int Idx, int Start, int Length)[] tileSlices,
            int tileCount,
            Av1ReferenceSlot?[] capturedRefs,
            Av1ReferenceSlot? outSlot,
            bool needsOutput)
        {
            Pipeline = pipeline;
            Seq = seq;
            Fh = fh;
            PacketMemory = packetMemory;
            TileSlices = tileSlices;
            TileCount = tileCount;
            CapturedRefs = capturedRefs;
            OutSlot = outSlot;
            NeedsOutput = needsOutput;
            OutSlot?.Retain();
            Interlocked.Increment(ref pipeline._inFlightCount);
        }

        public bool IsReady => Volatile.Read(ref _outputState) != 0;

        public void ArmAndMaybeStart()
        {
            // Use +1 sentinel while registering so concurrent completions cannot double-start.
            _remainingDeps = 1;
            for (int i = 0; i < 8; i++)
            {
                Av1ReferenceSlot? r = CapturedRefs[i];
                if (r is null) continue;
                bool dup = false;
                for (int j = 0; j < i; j++)
                {
                    if (ReferenceEquals(CapturedRefs[j], r)) { dup = true; break; }
                }
                if (dup) continue;

                Interlocked.Increment(ref _remainingDeps);
                if (!r.TryRegisterDependent(this, out bool ok))
                {
                    if (!ok) Interlocked.Exchange(ref _depFailed, 1);
                    Interlocked.Decrement(ref _remainingDeps);
                }
            }

            if (Interlocked.Decrement(ref _remainingDeps) == 0)
                StartOrFail();
        }

        public void OnDependencyReady(bool succeeded)
        {
            if (!succeeded) Interlocked.Exchange(ref _depFailed, 1);
            if (Interlocked.Decrement(ref _remainingDeps) == 0)
                StartOrFail();
        }

        private void StartOrFail()
        {
            if (Volatile.Read(ref _depFailed) != 0)
            {
                CompleteFailure();
                return;
            }
            ScheduleInit();
        }

        protected abstract void ScheduleInit();

        protected void CompleteSuccess(Av1DecodedFrame? frame, RgbaImage? preconvertedRgba = null)
        {
            if (NeedsOutput && frame is not null)
            {
                _decodedFrame = frame;
                _preconvertedRgba = preconvertedRgba;
                Volatile.Write(ref _outputState, 1);
                if (Volatile.Read(ref _outputClaimed) == -1)
                {
                    // Already discarded before completion.
                    Av1DecodedFrame? d = Interlocked.Exchange(ref _decodedFrame, null);
                    _preconvertedRgba = null;
                    d?.Dispose();
                }
            }
            else
            {
                frame?.Dispose();
                Volatile.Write(ref _outputState, 1);
            }
            ReleaseResources();
            Interlocked.Decrement(ref Pipeline._inFlightCount);
        }

        protected void CompleteFailure()
        {
            OutSlot?.Fail();
            Volatile.Write(ref _outputState, -1);
            ReleaseResources();
            Interlocked.Decrement(ref Pipeline._inFlightCount);
        }

        private void ReleaseResources()
        {
            ArrayPool<(int Idx, int Start, int Length)>.Shared.Return(TileSlices);
            OutSlot?.Release();
            for (int i = 0; i < 8; i++)
            {
                Av1ReferenceSlot? r = CapturedRefs[i];
                if (r is not null)
                {
                    CapturedRefs[i] = null;
                    r.Release();
                }
            }
            ArrayPool<Av1ReferenceSlot?>.Shared.Return(CapturedRefs);
        }

        public bool TryTakeFrame(out Av1DecodedFrame? frame, out RgbaImage? preconverted)
        {
            frame = null;
            preconverted = null;
            if (Interlocked.Exchange(ref _outputClaimed, 1) != 0) return false;
            if (Volatile.Read(ref _outputState) != 1) return false;
            preconverted = Interlocked.Exchange(ref _preconvertedRgba, null);
            frame = Interlocked.Exchange(ref _decodedFrame, null);
            return frame is not null;
        }

        public void Discard()
        {
            if (Interlocked.Exchange(ref _outputClaimed, -1) != 0) return;
            _preconvertedRgba = null;
            Av1DecodedFrame? d = Interlocked.Exchange(ref _decodedFrame, null);
            d?.Dispose();
        }
    }

    private sealed class TypedFrameJob<TPixel> : FrameJobBase, IDisposable where TPixel : unmanaged
    {
        private Av1FrameState<TPixel>? _state;
        private Av1WavefrontScheduler<TPixel>? _wavefront;
        private Av1CdfContext? _inCdf;
        private int _tileFailed;
        private readonly Av1TileScratchPool<TPixel> _scratchPool;

        public void Dispose()
        {
            _wavefront?.Dispose();
            _wavefront = null;
            _state?.Dispose();
            _state = null;
        }

        public TypedFrameJob(
            Av1FramePipeline pipeline,
            Av1SequenceHeader seq,
            Av1FrameHeader fh,
            ReadOnlyMemory<byte> packetMemory,
            (int Idx, int Start, int Length)[] tileSlices,
            int tileCount,
            Av1ReferenceSlot?[] capturedRefs,
            Av1ReferenceSlot? outSlot,
            bool needsOutput,
            Av1TileScratchPool<TPixel> scratchPool)
            : base(pipeline, seq, fh, packetMemory, tileSlices, tileCount, capturedRefs, outSlot, needsOutput)
        {
            _scratchPool = scratchPool;
        }

        protected override void ScheduleInit()
        {
            Av1WorkerPool.Shared.SubmitGroup(1, &RunInit, this, 0, &OnInitComplete);
        }

        private static void RunInit(int _, object? ctx, nint __)
        {
            var job = (TypedFrameJob<TPixel>)ctx!;
            try
            {
                Av1ReferenceSlot?[]? dpbView = job.Fh.IsInterOrSwitch ? job.CapturedRefs : null;
                Av1ReferenceSlot? pri = null;
                if (dpbView is not null && job.Fh.PrimaryRefFrame != Av1Constants.PrimaryRefNone)
                {
                    int priSlot = job.Fh.RefFrameIdx[job.Fh.PrimaryRefFrame];
                    if ((uint)priSlot < RefSlotCount)
                        pri = dpbView[priSlot];
                }
                job._inCdf = pri?.SavedCdf;
                job._state = new Av1FrameState<TPixel>(job.Seq, job.Fh, dpbView, job._inCdf);
                if (Av1WavefrontScheduler<TPixel>.CanUse(job._state))
                    job._wavefront = new Av1WavefrontScheduler<TPixel>(job._state);
            }
            catch
            {
                job._wavefront?.Dispose();
                job._wavefront = null;
                job._state?.Dispose();
                job._state = null;
            }
        }

        private static void OnInitComplete(object? ctx)
        {
            var job = (TypedFrameJob<TPixel>)ctx!;
            if (job._state is null)
            {
                job.CompleteFailure();
                return;
            }
            Av1WorkerPool.Shared.SubmitGroup(job.TileCount, &RunTile, job, 0, &OnTilesComplete);
        }

        private static void RunTile(int i, object? ctx, nint __)
        {
            var job = (TypedFrameJob<TPixel>)ctx!;
            if (Volatile.Read(ref job._tileFailed) != 0) return;
            Av1FrameState<TPixel> st = job._state!;
            int cols = job.Fh.TileCols;
            (int idx, int start, int len) = job.TileSlices[i];
            Av1TileScratch<TPixel> scratch = job._scratchPool.Rent();
            try
            {
                using var td = new Av1TileDecoder<TPixel>(st, idx / cols, idx % cols, scratch);
                if (!td.Decode(job.PacketMemory.Span.Slice(start, len), job._wavefront))
                    Interlocked.Exchange(ref job._tileFailed, 1);
            }
            catch
            {
                Interlocked.Exchange(ref job._tileFailed, 1);
            }
            finally
            {
                job._scratchPool.Return(scratch);
            }
        }

        private static void OnTilesComplete(object? ctx)
        {
            var job = (TypedFrameJob<TPixel>)ctx!;
            if (Volatile.Read(ref job._tileFailed) != 0)
            {
                job._wavefront?.Dispose();
                job._wavefront = null;
                job._state?.Dispose();
                job._state = null;
                job.CompleteFailure();
                return;
            }
            Av1WorkerPool.Shared.SubmitGroup(1, &RunInLoopAndFinish, job, 0, &OnNoOp);
        }

        private static void OnNoOp(object? _) { }

        private static void RunInLoopAndFinish(int _, object? ctx, nint __)
        {
            var job = (TypedFrameJob<TPixel>)ctx!;
            Av1FrameState<TPixel> st = job._state!;
            Av1FrameHeader fh = job.Fh;
            Av1SequenceHeader seq = job.Seq;
            Av1DecodedFrame? outFrame = null;
            try
            {
                Av1FrameBuffer<TPixel>? recon = null;
                Av1FrameBuffer<TPixel>? displayCopy = null;
                byte[]? savedSeg = null;
                bool pooledSeg = false;
                Av1TemporalMv[]? savedMvs = null;
                int[]? savedRefOh = null;
                Av1CdfContext? slotCdf = null;
                bool slotOwnsAssets = false;
                bool outFrameOwnsRecon = false;
                try
                {
                    Av1DecoderSession.RunInLoopPipeline(st, job._wavefront);
                    job._wavefront?.Dispose();
                    job._wavefront = null;
                    recon = st.DetachFrameBuffer();
                    recon.ExtendAllBorders();

                    if (job.NeedsOutput && fh.FilmGrain.ApplyGrain)
                        displayCopy = Av1FilmGrainSynthesis.SynthesizeOnCopy(recon, fh.FilmGrain, isIdentityRgb: seq.MatrixCoefficients == 0);

                    if (job.OutSlot is not null)
                    {
                        if (fh.SegEnabled)
                        {
                            int nBlocks = st.Bw4 * st.Bh4;
                            savedSeg = Av1PinnedPool<byte>.Rent(nBlocks);
                            pooledSeg = true;
                            if (fh.SegUpdateMap) st.SegMap.AsSpan(0, nBlocks).CopyTo(savedSeg);
                            else if (st.PrevSegMap is not null) st.PrevSegMap.AsSpan(0, nBlocks).CopyTo(savedSeg);
                            else savedSeg.AsSpan(0, nBlocks).Clear();
                        }

                        savedMvs = fh.AllowIntraBc ? null : st.RefMvs?.ExportTemporalMvs();
                        savedRefOh = Av1PinnedPool<int>.Rent(7);
                        st.SavedRefOrderHint.AsSpan(0, 7).CopyTo(savedRefOh);

                        slotCdf = st.DetachOutCdf();
                        if (slotCdf is null)
                        {
                            slotCdf = Av1CdfContext.Rent(fh.BaseQIdx, initialize: job._inCdf is null);
                            if (job._inCdf is not null) slotCdf.CopyFrom(job._inCdf);
                        }

                        job.OutSlot.Complete(recon, slotCdf, savedSeg, savedMvs, savedRefOh,
                            pooledSegMap: pooledSeg, pooledMvs: savedMvs is not null, pooledRefOh: true);
                        slotOwnsAssets = true;

                        if (job.NeedsOutput)
                            outFrame = new Av1DecodedFrame(seq, fh, recon, displayCopy, ownsReconstructed: false, retainedSlot: job.OutSlot);
                    }
                    else
                    {
                        st.DetachOutCdf()?.Dispose();
                        if (job.NeedsOutput)
                        {
                            outFrame = new Av1DecodedFrame(seq, fh, recon, displayCopy, ownsReconstructed: true);
                            outFrameOwnsRecon = true;
                        }
                        else
                        {
                            recon.Dispose();
                            recon = null;
                        }
                    }

                    RgbaImage? preconverted = null;
                    if (job.NeedsOutput && outFrame is not null && job.Pipeline.PreconvertRgba && typeof(TPixel) == typeof(byte))
                    {
                        preconverted = outFrame.ToRgba(job.Pipeline.MatrixCoefficients, job.Pipeline.FullRange, job.Pipeline.HasColorInfo);
                    }

                    st.Dispose();
                    job._state = null;
                    job.CompleteSuccess(outFrame, preconverted);
                }
                catch
                {
                    if (!slotOwnsAssets)
                    {
                        slotCdf?.Dispose();
                        if (savedRefOh is not null) Av1PinnedPool<int>.Return(savedRefOh);
                        if (pooledSeg && savedSeg is not null) Av1PinnedPool<byte>.Return(savedSeg);
                        if (savedMvs is not null) Av1PinnedPool<Av1TemporalMv>.Return(savedMvs);
                    }
                    if (outFrame is not null)
                    {
                        outFrame.Dispose();
                    }
                    else
                    {
                        displayCopy?.Dispose();
                        if (!slotOwnsAssets && !outFrameOwnsRecon) recon?.Dispose();
                    }
                    throw;
                }
            }
            catch
            {
                outFrame?.Dispose();
                job._wavefront?.Dispose();
                job._wavefront = null;
                st.Dispose();
                job._state = null;
                job.CompleteFailure();
            }
        }
    }

    public bool TrySubmitPacket(ReadOnlyMemory<byte> packetMemory, ReadOnlySpan<byte> configObus = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (SequenceHeader is null && !configObus.IsEmpty)
        {
            int cPos = 0;
            while (Av1ObuReader.TryRead(configObus, ref cPos, out int cType, out int cStart, out int cLen))
            {
                if (cType == Av1ObuReader.SequenceHeader &&
                    Av1HeadersParser.TryParseSequenceHeader(configObus.Slice(cStart, cLen), out Av1SequenceHeader? cfgSeq))
                {
                    SequenceHeader = cfgSeq;
                    break;
                }
            }
        }

        ReadOnlySpan<byte> obuBytes = packetMemory.Span;
        int pos = 0;
        Av1FrameHeader? pendingFh = null;
        _parseSlices.Clear();
        var pendingFrames = _pendingFrames;
        pendingFrames.Clear();
        int lastVisibleIdx = -1;
        IPipelineOutput? showExisting = null;
        Av1ReferenceSlot?[] savedRefSlots = new Av1ReferenceSlot?[RefSlotCount];
        Array.Copy(_refSlots, savedRefSlots, RefSlotCount);
        for (int r = 0; r < RefSlotCount; r++) savedRefSlots[r]?.Retain();

        void RestoreRefSlots()
        {
            for (int r = 0; r < RefSlotCount; r++)
            {
                if (!ReferenceEquals(_refSlots[r], savedRefSlots[r]))
                {
                    _refSlots[r]?.Release();
                    _refSlots[r] = savedRefSlots[r];
                }
                else
                {
                    savedRefSlots[r]?.Release();
                }
                savedRefSlots[r] = null;
            }
        }

        void ReleaseRefSlotBackup()
        {
            for (int r = 0; r < RefSlotCount; r++)
            {
                savedRefSlots[r]?.Release();
                savedRefSlots[r] = null;
            }
        }

        void CleanupPending()
        {
            for (int i = 0; i < pendingFrames.Count; i++)
            {
                var p = pendingFrames[i];
                ArrayPool<(int Idx, int Start, int Length)>.Shared.Return(p.Slices);
                for (int r = 0; r < RefSlotCount; r++)
                {
                    p.Captured[r]?.Release();
                    p.Captured[r] = null;
                }
                ArrayPool<Av1ReferenceSlot?>.Shared.Return(p.Captured);
                if (p.OutSlot is not null)
                {
                    p.OutSlot.Fail();
                    p.OutSlot.Release();
                }
            }
            pendingFrames.Clear();
            showExisting?.Discard();
            showExisting = null;
            RestoreRefSlots();
        }

        bool CollectPending()
        {
            if (pendingFh is null || SequenceHeader is null) return true;
            if (_parseSlices.Count != pendingFh.TileRows * pendingFh.TileCols)
            {
                _parseSlices.Clear();
                pendingFh = null;
                return false;
            }
            int cnt = _parseSlices.Count;
            var arr = ArrayPool<(int Idx, int Start, int Length)>.Shared.Rent(cnt);
            for (int i = 0; i < cnt; i++) arr[i] = _parseSlices[i];
            _parseSlices.Clear();

            // Snapshot DPB slots indexed by slot index (0..7) before advancing logical DPB state.
            Av1ReferenceSlot?[] captured = ArrayPool<Av1ReferenceSlot?>.Shared.Rent(RefSlotCount);
            Array.Clear(captured, 0, RefSlotCount);
            if (pendingFh.IsInterOrSwitch)
            {
                for (int r = 0; r < 7; r++)
                {
                    int slotIdx = pendingFh.RefFrameIdx[r];
                    if ((uint)slotIdx < RefSlotCount && captured[slotIdx] is null)
                    {
                        Av1ReferenceSlot? rs = _refSlots[slotIdx];
                        if (rs is not null)
                        {
                            rs.Retain();
                            captured[slotIdx] = rs;
                        }
                    }
                }
            }

            Av1ReferenceSlot? outSlot = null;
            if (pendingFh.RefreshFrameFlags != 0)
            {
                outSlot = new Av1ReferenceSlot(SequenceHeader, pendingFh, (pendingFh.FrameWidth + 7) >> 3, (pendingFh.FrameHeight + 7) >> 3);
                StoreSlot(outSlot, pendingFh.RefreshFrameFlags);
                // Creator ref (refCount started at 1) stays alive until TypedFrameJob takes ownership or CleanupPending releases it.
            }

            int idx = pendingFrames.Count;
            pendingFrames.Add((SequenceHeader, pendingFh, arr, cnt, captured, outSlot));
            if (pendingFh.ShowFrame)
            {
                showExisting?.Discard();
                showExisting = null;
                lastVisibleIdx = idx;
            }
            pendingFh = null;
            return true;
        }

        while (Av1ObuReader.TryRead(obuBytes, ref pos, out int obuType, out int pStart, out int pLen, out int tid, out int sid))
        {
            ReadOnlySpan<byte> payload = obuBytes.Slice(pStart, pLen);
            switch (obuType)
            {
                case Av1ObuReader.SequenceHeader:
                    if (!CollectPending())
                    {
                        CleanupPending();
                        return false;
                    }
                    if (!Av1HeadersParser.TryParseSequenceHeader(payload, out Av1SequenceHeader? newSeq))
                    {
                        CleanupPending();
                        return false;
                    }
                    SequenceHeader = newSeq;
                    break;
                case Av1ObuReader.FrameHeader:
                case Av1ObuReader.Frame:
                    if (!CollectPending())
                    {
                        CleanupPending();
                        return false;
                    }
                    if (SequenceHeader is null ||
                        !Av1HeadersParser.TryParseFrameHeader(payload, SequenceHeader, tid, sid, out Av1FrameHeader? fh, out int fhBytes, _refSlots))
                    {
                        CleanupPending();
                        return false;
                    }
                    if (fh.ShowExistingFrame)
                    {
                        Av1ReferenceSlot? slot = (uint)fh.FrameToShowMapIdx < RefSlotCount ? _refSlots[fh.FrameToShowMapIdx] : null;
                        if (slot is null)
                        {
                            CleanupPending();
                            return false;
                        }
                        if (slot.FrameHeader.FrameType == Av1FrameType.KeyFrame)
                            StoreSlot(slot, 0xFF);
                        showExisting?.Discard();
                        showExisting = new ShowExistingOutput(slot);
                        lastVisibleIdx = -1;
                        break;
                    }
                    pendingFh = fh;
                    if (obuType == Av1ObuReader.Frame && fhBytes < pLen &&
                        !Av1DecoderSession.ParseTileGroupOffsets(payload.Slice(fhBytes), pStart + fhBytes, fh.TileRows * fh.TileCols, fh.TileSizeBytes, _parseSlices))
                    {
                        CleanupPending();
                        return false;
                    }
                    break;
                case Av1ObuReader.TileGroup:
                    if (SequenceHeader is null || pendingFh is null ||
                        !Av1DecoderSession.ParseTileGroupOffsets(payload, pStart, pendingFh.TileRows * pendingFh.TileCols, pendingFh.TileSizeBytes, _parseSlices))
                    {
                        CleanupPending();
                        return false;
                    }
                    break;
            }
        }
        if (!CollectPending())
        {
            CleanupPending();
            return false;
        }

        if (pendingFrames.Count == 0 && showExisting is null)
        {
            ReleaseRefSlotBackup();
            return false;
        }

        ReleaseRefSlotBackup();
        int outputFrameIdx = showExisting is not null ? -1 : lastVisibleIdx;
        IPipelineOutput? packetOutput = showExisting;

        for (int i = 0; i < pendingFrames.Count; i++)
        {
            var (seq, fh, slices, cnt, captured, outSlot) = pendingFrames[i];
            bool needsOut = i == outputFrameIdx;

            FrameJobBase job = seq.BitDepth == 8
                ? new TypedFrameJob<byte>(this, seq, fh, packetMemory, slices, cnt, captured, outSlot, needsOut, Av1TileScratchPool<byte>.Shared)
                : new TypedFrameJob<ushort>(this, seq, fh, packetMemory, slices, cnt, captured, outSlot, needsOut, Av1TileScratchPool<ushort>.Shared);

            // FrameJobBase retained its own ref to outSlot; release the temporary creator ref from CollectPending.
            outSlot?.Release();

            if (needsOut) packetOutput = job;
            job.ArmAndMaybeStart();
        }
        pendingFrames.Clear();

        if (packetOutput is null) return false;
        _outputQueue.Enqueue(packetOutput);
        return true;
    }

    public bool TryReceiveDecodedFrame(out Av1DecodedFrame? frame) =>
        TryReceiveDecodedFrameWithRgba(out frame, out _);

    public bool TryReceiveDecodedFrameWithRgba(out Av1DecodedFrame? frame, out RgbaImage? preconverted)
    {
        frame = null;
        preconverted = null;
        if (_outputQueue.Count == 0) return false;
        IPipelineOutput item = _outputQueue.Dequeue();

        var spinner = new SpinWait();
        while (!item.IsReady)
        {
            if (!Av1WorkerPool.Shared.TryRunOneItem())
                spinner.SpinOnce(sleep1Threshold: -1);
        }

        return item.TryTakeFrame(out frame, out preconverted);
    }

    public void DrainAll()
    {
        while (_outputQueue.Count > 0)
            _outputQueue.Dequeue().Discard();

        var spinner = new SpinWait();
        while (Volatile.Read(ref _inFlightCount) != 0)
        {
            if (!Av1WorkerPool.Shared.TryRunOneItem())
                spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    public void Reset()
    {
        DrainAll();
        SequenceHeader = null;
        for (int i = 0; i < RefSlotCount; i++)
        {
            _refSlots[i]?.Release();
            _refSlots[i] = null;
        }
    }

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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
