using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// Windows Direct3D 12 Video AV1（Profile 0 / 8-bit NV12）三引擎非同步硬體解碼器：
/// 獨立 <c>VIDEO_DECODE</c> ∥ <c>COMPUTE</c>（16-bit 定點數雙線性 NV12→RGBA8）∥ <c>COPY</c>（DMA Readback）佇列與共享 Fence 同步。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class D3D12Av1VideoTrackDecoder : IVideoTrackDecoder, IVisibilityReportingVideoTrackDecoder
{
    private const int PoolSize = 16;
    private const int RingSize = 3;
    private const uint MaxBitstreamBytes = 4 * 1024 * 1024;

    private sealed class PendingReadback
    {
        public int RingIdx;
        public ulong FenceValue;
        public int Width;
        public int Height;
    }

    private readonly Av1DxvaBitstreamParser _parser = new();
    private readonly List<Av1DxvaBitstreamParser.ParsedFrame> _parsedBatch = new(4);
    private readonly Queue<PendingReadback> _pendingQueue = new(RingSize + 1);
    private readonly nint[] _nv12Pool = new nint[PoolSize];
    private readonly nint[] _displayNv12Pool = new nint[PoolSize];
    private readonly nint[] _decAlloc = new nint[RingSize];
    private readonly nint[] _csAlloc = new nint[RingSize];
    private readonly nint[] _copyAlloc = new nint[RingSize];
    private readonly nint[] _bsUpload = new nint[RingSize];
    private readonly nint[] _rgbaTex = new nint[RingSize];
    private readonly nint[] _rgbaReadback = new nint[RingSize];
    private readonly ulong[] _ringDecFence = new ulong[RingSize];
    private readonly ulong[] _ringCsFence = new ulong[RingSize];
    private readonly ulong[] _ringCopyFence = new ulong[RingSize];
    private readonly ulong[] _poolCsFence = new ulong[PoolSize];

    private VideoTrackConfig _config;
    private D3D12SharedVideoContext? _shared;
    private nint _device, _videoDevice, _decoder, _decoderHeap;
    private nint _decQueue, _csQueue, _copyQueue, _decList, _csList, _copyList;
    private nint _rootSig, _csPso, _descHeap;
    private uint _descInc;
    private ulong _gpuDescStart;
    private nint _decFence, _csFence, _copyFence, _fenceEvent;
    private ulong _decFenceNext = 1, _csFenceNext = 1, _copyFenceNext = 1;
    private ulong _lastDecodeFence;
    private int _allocW, _allocH, _ringCursor;
    private uint _rgbaRowPitch, _nv12RowPitchY, _nv12RowPitchUv;
    private ulong _nv12UvOffset;
    private bool _refOnlyRequired;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    internal string? LastError { get; private set; }

    public string CodecFourCc => "av01";
    public bool SupportsPipelinedDecoding => true;
    public int PreferredPrefetchDepth => RingSize;

    public static bool IsHardwareSupported() =>
        OperatingSystem.IsWindows() && Environment.Is64BitProcess && D3D12SharedVideoContext.TryGet(out _, out _);

    public bool TryConfigure(in VideoTrackConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal)) return false;
        if (!Av1DxvaBitstreamParser.IsProfile0EightBitConfig(config.CodecConfiguration.Span))
        {
            LastError = "D3D12 AV1 VLD Profile 0 supports 8-bit 4:2:0 / monochrome only";
            return false;
        }
        _config = config;
        _parser.Reset();
        _pendingQueue.Clear();
        _ringCursor = 0;
        if (!EnsureDevice()) return false;
        if (config.Width > 0 && config.Height > 0)
            return EnsureResources(config.Width, config.Height);
        return true;
    }

    public bool TrySubmitPacket(ReadOnlyMemory<byte> packetBytes) { bool ok = TrySubmitPacket(packetBytes, out bool vis); LastSubmitProducedVisibleFrame = vis; return ok; } public bool LastSubmitProducedVisibleFrame { get; private set; } = true;

    public bool TrySubmitPacket(ReadOnlyMemory<byte> packetBytes, out bool producedVisibleFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        producedVisibleFrame = false;
        if (packetBytes.IsEmpty) return false;
        if (_pendingQueue.Count >= RingSize)
        {
            LastError = "PIPELINE_QUEUE_FULL";
            return false;
        }
        if (!DecodePacketInternal(packetBytes.Span, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis))
            return false;
        if (!hasVis) return true;

        int rIdx = _ringCursor++ % RingSize;
        if (!ConvertAndEnqueueCopy(vis, rIdx, out ulong copyVal))
        {
            _parser.ReleasePoolSlot(vis.OutputPoolIndex);
            return false;
        }
        _parser.ReleasePoolSlot(vis.OutputPoolIndex);
        _pendingQueue.Enqueue(new PendingReadback { RingIdx = rIdx, FenceValue = copyVal, Width = vis.Width, Height = vis.Height });
        producedVisibleFrame = true;
        return true;
    }

    public bool TryReceiveFrame([NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (_pendingQueue.Count == 0) return false;
        PendingReadback pr = _pendingQueue.Dequeue();
        byte[] px = new byte[pr.Width * pr.Height * 4];
        if (!ReadbackRgba(pr.RingIdx, pr.FenceValue, pr.Width, pr.Height, px)) return false;
        frame = new RgbaImage(pr.Width, pr.Height, px, hasNonOpaqueAlpha: false);
        return true;
    }

    public bool TryReceiveFrameInto(RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (_pendingQueue.Count == 0) return false;
        PendingReadback pr = _pendingQueue.Peek();
        if (destination.Width != pr.Width || destination.Height != pr.Height) return false;
        _pendingQueue.Dequeue();
        return ReadbackRgba(pr.RingIdx, pr.FenceValue, pr.Width, pr.Height, destination.RgbaPixels);
    }

    public bool TryReceiveFramePixmapInto(Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        info = default;
        if (_pendingQueue.Count == 0) return false;
        PendingReadback pr = _pendingQueue.Peek();
        PixelFormat fmt = targetFormat ?? PixelFormat.Rgba8888;
        var sInfo = new PixmapInfo(pr.Width, pr.Height, PixelFormat.Rgba8888, AlphaType.Opaque);
        var dInfo = sInfo with { Format = fmt };
        if (!PixelConverter.TryValidateSpan(in dInfo, destinationRowBytes, destination.Length, true, out int dStr, out _)) return false;
        _pendingQueue.Dequeue();
        int len = checked(pr.Width * pr.Height * 4);
        if (fmt == PixelFormat.Rgba8888 && dStr == pr.Width * 4)
        {
            if (!ReadbackRgba(pr.RingIdx, pr.FenceValue, pr.Width, pr.Height, destination[..len])) return false;
            info = dInfo;
            return true;
        }
        byte[] tmp = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (!ReadbackRgba(pr.RingIdx, pr.FenceValue, pr.Width, pr.Height, tmp.AsSpan(0, len))) return false;
            PixelConverter.Convert(tmp.AsSpan(0, len), in sInfo, destination, in dInfo, pr.Width * 4, dStr);
            info = dInfo;
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(tmp); }
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (!DecodePacketInternal(packetBytes, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis) || !hasVis)
            return false;
        try
        {
            int rIdx = _ringCursor++ % RingSize;
            if (!ConvertAndEnqueueCopy(vis, rIdx, out ulong copyVal)) return false;
            byte[] px = new byte[vis.Width * vis.Height * 4];
            if (!ReadbackRgba(rIdx, copyVal, vis.Width, vis.Height, px)) return false;
            frame = new RgbaImage(vis.Width, vis.Height, px, hasNonOpaqueAlpha: false);
            return true;
        }
        finally { _parser.ReleasePoolSlot(vis.OutputPoolIndex); }
    }

    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (!DecodePacketInternal(packetBytes, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis) || !hasVis)
            return false;
        try
        {
            if (destination.Width != vis.Width || destination.Height != vis.Height) return false;
            int rIdx = _ringCursor++ % RingSize;
            if (!ConvertAndEnqueueCopy(vis, rIdx, out ulong copyVal)) return false;
            return ReadbackRgba(rIdx, copyVal, vis.Width, vis.Height, destination.RgbaPixels);
        }
        finally { _parser.ReleasePoolSlot(vis.OutputPoolIndex); }
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    /// <summary>解碼單一封包並透過 <c>COPY</c> 佇列讀回原始 NV12 平面（供 100% Bit-Exact SHA-256 驗證）。</summary>
    internal bool TryDecodeToNv12(ReadOnlySpan<byte> packetBytes, out byte[]? yPlane, out byte[]? uvPlane, out int width, out int height)
    {
        yPlane = uvPlane = null; width = height = 0;
        if (!DecodePacketInternal(packetBytes, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis) || !hasVis)
            return false;
        try
        {
            width = vis.Width; height = vis.Height;
            int rIdx = _ringCursor++ % RingSize;
            WaitFence(_decFence, _lastDecodeFence);
            WaitFence(_copyFence, _ringCopyFence[rIdx]);
            nint rbBuf = CreateReadbackBuffer(_nv12UvOffset + ((ulong)_nv12RowPitchUv * (uint)((_allocH + 1) >> 1)));
            if (rbBuf == 0) { LastError = "CreateReadbackBuffer(NV12) failed"; return false; }
            try
            {
                nint nv12Src = _refOnlyRequired ? _displayNv12Pool[vis.OutputPoolIndex] : _nv12Pool[vis.OutputPoolIndex];
                if (!CopyNv12ToReadback(nv12Src, rbBuf, rIdx, out ulong copyVal)) return false;
                WaitFence(_copyFence, copyVal);
                nint ptr = 0;
                nint* rv = *(nint**)rbBuf;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint, nint*, int>)rv[8])(rbBuf, 0, 0, &ptr) < 0) return false;
                try
                {
                    int cw = (width + 1) >> 1, ch = (height + 1) >> 1;
                    yPlane = new byte[width * height];
                    uvPlane = new byte[cw * ch * 2];
                    byte* basePtr = (byte*)ptr;
                    for (int y = 0; y < height; y++)
                        new ReadOnlySpan<byte>(basePtr + (y * (int)_nv12RowPitchY), width).CopyTo(yPlane.AsSpan(y * width, width));
                    byte* uvBase = basePtr + (long)_nv12UvOffset;
                    for (int y = 0; y < ch; y++)
                        new ReadOnlySpan<byte>(uvBase + (y * (int)_nv12RowPitchUv), cw * 2).CopyTo(uvPlane.AsSpan(y * cw * 2, cw * 2));
                    return true;
                }
                finally { ((delegate* unmanaged[Stdcall]<nint, uint, nint, void>)rv[9])(rbBuf, 0, 0); }
            }
            finally { ComNative.ComRelease(rbBuf); }
        }
        finally { _parser.ReleasePoolSlot(vis.OutputPoolIndex); }
    }

    private bool DecodePacketInternal(ReadOnlySpan<byte> packetBytes, out Av1DxvaBitstreamParser.ParsedFrame visible, out bool hasVisible)
    {
        visible = default; hasVisible = false;
        _parsedBatch.Clear();
        ReadOnlySpan<byte> cfgObus = _config.CodecConfiguration.Length > 4 ? _config.CodecConfiguration.Span[4..] : ReadOnlySpan<byte>.Empty;
        if (!_parser.TryParsePacket(packetBytes, cfgObus, _parsedBatch))
        {
            CleanupUnprocessedBatch(0);
            return false;
        }
        if (!EnsureDevice() || !EnsureResources(_parser.MaxWidth, _parser.MaxHeight))
        {
            CleanupUnprocessedBatch(0);
            return false;
        }

        int visIdx = -1;
        for (int i = 0; i < _parsedBatch.Count; i++)
            if (_parsedBatch[i].ShowFrame) visIdx = i;

        for (int i = 0; i < _parsedBatch.Count; i++)
        {
            var pf = _parsedBatch[i];
            if (!pf.ShowExistingFrame)
            {
                bool ok = SubmitDecodeFrame(ref pf, _ringCursor % RingSize);
                ArrayPool<byte>.Shared.Return(pf.Bitstream);
                ArrayPool<DXVA_Tile_AV1>.Shared.Return(pf.Tiles);
                if (!ok)
                {
                    _parser.ReleasePoolSlot(pf.OutputPoolIndex);
                    CleanupUnprocessedBatch(i + 1);
                    return false;
                }
            }
            if (i == visIdx) { visible = pf; hasVisible = true; }
            else _parser.ReleasePoolSlot(pf.OutputPoolIndex);
        }
        return true;
    }

    private void CleanupUnprocessedBatch(int startIndex)
    {
        for (int i = startIndex; i < _parsedBatch.Count; i++)
        {
            var pf = _parsedBatch[i];
            if (!pf.ShowExistingFrame)
            {
                if (pf.Bitstream is not null) ArrayPool<byte>.Shared.Return(pf.Bitstream);
                if (pf.Tiles is not null) ArrayPool<DXVA_Tile_AV1>.Shared.Return(pf.Tiles);
            }
            _parser.ReleasePoolSlot(pf.OutputPoolIndex);
        }
        _parsedBatch.Clear();
    }

    private bool SubmitDecodeFrame(ref Av1DxvaBitstreamParser.ParsedFrame pf, int rIdx)
    {
        if ((uint)pf.BitstreamLength > MaxBitstreamBytes) { LastError = "Bitstream exceeds MaxBitstreamBytes"; return false; }
        WaitFence(_decFence, _ringDecFence[rIdx]);
        WaitFence(_csFence, _poolCsFence[pf.OutputPoolIndex]);
        // Wait for COMPUTE queue to finish reading/transitioning any active reference frame before VIDEO_DECODE_READ.
        for (int s = 0; s < 8; s++)
        {
            byte refPoolIdx = pf.PicParams.RefFrameMapTextureIndex[s];
            if (refPoolIdx < PoolSize) WaitFence(_csFence, _poolCsFence[refPoolIdx]);
        }

        nint upPtr = 0;
        nint upBuf = _bsUpload[rIdx];
        nint* uv = *(nint**)upBuf;
        int hrMap = ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint*, int>)uv[8])(upBuf, 0, 0, &upPtr);
        if (hrMap < 0) { LastError = $"BitstreamUpload::Map hr=0x{hrMap:X8}"; return false; }
        fixed (byte* srcBs = pf.Bitstream)
            Unsafe.CopyBlockUnaligned((void*)upPtr, srcBs, (uint)pf.BitstreamLength);
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, void>)uv[9])(upBuf, 0, 0);

        // Keep stable 16-slot pool indices matching ID3D12VideoDecoderHeap internal DPB buffers (no compact/remap).
        nint* refTex = stackalloc nint[PoolSize];
        uint* refSub = stackalloc uint[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            refTex[i] = _nv12Pool[i];
            refSub[i] = 0;
        }

        nint outTex = _nv12Pool[pf.OutputPoolIndex];
        nint alloc = _decAlloc[rIdx];
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)alloc)[8]))(alloc);
        nint* dlv = *(nint**)_decList;
        int hrReset = ((delegate* unmanaged[Stdcall]<nint, nint, int>)dlv[10])(_decList, alloc);
        if (hrReset < 0) { LastError = $"DecodeList::Reset hr=0x{hrReset:X8}"; return false; }

        // Deduplicated barriers: outTex (and displayTex if REFERENCE_ONLY) -> WRITE, unique active reference textures -> READ.
        var barriers = stackalloc D3D12VideoInterop.D3D12_RESOURCE_BARRIER[10];
        int bCount = 0;
        barriers[bCount++] = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(outTex, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_VIDEO_DECODE_WRITE);
        nint dispTex = _refOnlyRequired ? _displayNv12Pool[pf.OutputPoolIndex] : 0;
        if (dispTex != 0 && dispTex != outTex)
            barriers[bCount++] = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(dispTex, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_VIDEO_DECODE_WRITE);
        uint refMask = 0;
        for (int s = 0; s < 8; s++)
        {
            byte poolIdx = pf.PicParams.RefFrameMapTextureIndex[s];
            if (poolIdx >= PoolSize || poolIdx == pf.OutputPoolIndex) continue;
            uint bit = 1u << poolIdx;
            if ((refMask & bit) != 0) continue;
            refMask |= bit;
            barriers[bCount++] = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(_nv12Pool[poolIdx], D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_VIDEO_DECODE_READ);
        }
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)dlv[12])(_decList, (uint)bCount, barriers);

        fixed (DXVA_PicParams_AV1* pPp = &pf.PicParams)
        fixed (DXVA_Tile_AV1* pTl = pf.Tiles)
        {
            D3D12VideoInterop.D3D12_VIDEO_DECODE_INPUT_STREAM_ARGUMENTS_RAW inArgs = default;
            inArgs.NumFrameArguments = 2;
            var fa = (D3D12VideoInterop.D3D12_VIDEO_DECODE_FRAME_ARGUMENT*)inArgs.FrameArgumentsRaw;
            fa[0] = new D3D12VideoInterop.D3D12_VIDEO_DECODE_FRAME_ARGUMENT { Type = D3D12VideoInterop.D3D12_VIDEO_DECODE_ARGUMENT_TYPE_PICTURE_PARAMETERS, Size = (uint)sizeof(DXVA_PicParams_AV1), pData = (nint)pPp };
            fa[1] = new D3D12VideoInterop.D3D12_VIDEO_DECODE_FRAME_ARGUMENT { Type = D3D12VideoInterop.D3D12_VIDEO_DECODE_ARGUMENT_TYPE_SLICE_CONTROL, Size = (uint)(pf.TileCount * sizeof(DXVA_Tile_AV1)), pData = (nint)pTl };
            inArgs.ReferenceFrames = new D3D12VideoInterop.D3D12_VIDEO_DECODE_REFERENCE_FRAMES { NumTexture2Ds = PoolSize, ppTexture2Ds = (nint)refTex, pSubresources = (nint)refSub, ppHeaps = 0 };
            inArgs.CompressedBitstream = new D3D12VideoInterop.D3D12_VIDEO_DECODE_COMPRESSED_BITSTREAM { pBuffer = upBuf, Offset = 0, Size = (ulong)pf.BitstreamLength };
            inArgs.pHeap = _decoderHeap;

            int mc = _config.HasColorInfo ? _config.MatrixCoefficients : pf.MatrixCoefficients;
            bool full = _config.HasColorInfo ? _config.FullRange : pf.FullRange;
            uint nv12Cs = Av1DxvaStructs.SelectNv12ColorSpace(mc, full);
            var outArgs = dispTex != 0
                ? new D3D12VideoInterop.D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS
                {
                    pOutputTexture2D = dispTex,
                    OutputSubresource = 0,
                    ConversionArguments = new D3D12VideoInterop.D3D12_VIDEO_DECODE_CONVERSION_ARGUMENTS
                    {
                        Enable = 1,
                        pReferenceTexture2D = outTex,
                        ReferenceSubresource = 0,
                        OutputColorSpace = nv12Cs,
                        DecodeColorSpace = nv12Cs
                    }
                }
                : new D3D12VideoInterop.D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS { pOutputTexture2D = outTex, OutputSubresource = 0 };
            ((delegate* unmanaged[Stdcall]<nint, nint, D3D12VideoInterop.D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS*, D3D12VideoInterop.D3D12_VIDEO_DECODE_INPUT_STREAM_ARGUMENTS_RAW*, void>)dlv[21])(_decList, _decoder, &outArgs, &inArgs);
        }

        for (int i = 0; i < bCount; i++)
            (barriers[i].StateBefore, barriers[i].StateAfter) = (barriers[i].StateAfter, barriers[i].StateBefore);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)dlv[12])(_decList, (uint)bCount, barriers);
        int hrClose = ((delegate* unmanaged[Stdcall]<nint, int>)dlv[9])(_decList);
        if (hrClose < 0) { LastError = $"DecodeList::Close hr=0x{hrClose:X8}"; return false; }

        nint cmd = _decList;
        nint* dqv = *(nint**)_decQueue;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)dqv[10])(_decQueue, 1, &cmd);
        ulong sig = _decFenceNext++;
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)dqv[14])(_decQueue, _decFence, sig);
        _ringDecFence[rIdx] = sig;
        _lastDecodeFence = sig;
        return true;
    }

    private bool ConvertAndEnqueueCopy(in Av1DxvaBitstreamParser.ParsedFrame pf, int rIdx, out ulong copyVal)
    {
        copyVal = 0;
        int poolIdx = pf.OutputPoolIndex;
        nint nv12Tex = _refOnlyRequired ? _displayNv12Pool[poolIdx] : _nv12Pool[poolIdx];
        int mc = _config.HasColorInfo ? _config.MatrixCoefficients : pf.MatrixCoefficients;
        bool full = _config.HasColorInfo ? _config.FullRange : pf.FullRange;

        WaitFence(_csFence, _ringCsFence[rIdx]);
        WaitFence(_copyFence, _ringCopyFence[rIdx]);

        // 1. COMPUTE queue waits for VIDEO_DECODE fence on GPU.
        nint* csv = *(nint**)_csQueue;
        if (_lastDecodeFence != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)csv[15])(_csQueue, _decFence, _lastDecodeFence);
        nint csAlloc = _csAlloc[rIdx];
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)csAlloc)[8]))(csAlloc);
        nint* clv = *(nint**)_csList;
        int hrCsReset = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)clv[10])(_csList, csAlloc, _csPso);
        if (hrCsReset < 0) { LastError = $"ComputeList::Reset hr=0x{hrCsReset:X8}"; return false; }

        var bs = stackalloc D3D12VideoInterop.D3D12_RESOURCE_BARRIER[2];
        bs[0] = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(nv12Tex, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        bs[1] = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(_rgbaTex[rIdx], D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)clv[26])(_csList, 2, bs);

        nint heap = _descHeap;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)clv[28])(_csList, 1, &heap);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)clv[29])(_csList, _rootSig);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)clv[25])(_csList, _csPso);

        float* consts = stackalloc float[20];
        Nv12ToRgbaColorShader.FillColorConstants(consts, (uint)pf.Width, (uint)pf.Height, 0, mc, full);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void*, uint, void>)clv[35])(_csList, 0, 20, consts, 0);

        var setTbl = (delegate* unmanaged[Stdcall]<nint, uint, ulong, void>)clv[31];
        setTbl(_csList, 1, _gpuDescStart + ((ulong)poolIdx * _descInc));
        setTbl(_csList, 2, _gpuDescStart + ((ulong)(PoolSize + poolIdx) * _descInc));
        setTbl(_csList, 3, _gpuDescStart + ((ulong)((PoolSize * 2) + rIdx) * _descInc));
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)clv[14])(_csList, (uint)((pf.Width + 7) >> 3), (uint)((pf.Height + 7) >> 3), 1);

        (bs[0].StateBefore, bs[0].StateAfter) = (bs[0].StateAfter, bs[0].StateBefore);
        (bs[1].StateBefore, bs[1].StateAfter) = (bs[1].StateAfter, bs[1].StateBefore);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)clv[26])(_csList, 2, bs);
        int hrCsClose = ((delegate* unmanaged[Stdcall]<nint, int>)clv[9])(_csList);
        if (hrCsClose < 0) { LastError = $"ComputeList::Close hr=0x{hrCsClose:X8}"; return false; }

        nint csCmd = _csList;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)csv[10])(_csQueue, 1, &csCmd);
        ulong csSig = _csFenceNext++;
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)csv[14])(_csQueue, _csFence, csSig);
        _ringCsFence[rIdx] = csSig;
        _poolCsFence[poolIdx] = csSig;

        // 2. COPY queue waits for COMPUTE fence on GPU and performs DMA readback.
        nint* cqv = *(nint**)_copyQueue;
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)cqv[15])(_copyQueue, _csFence, csSig);
        nint cAlloc = _copyAlloc[rIdx];
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)cAlloc)[8]))(cAlloc);
        nint* cpv = *(nint**)_copyList;
        int hrCpReset = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)cpv[10])(_copyList, cAlloc, 0);
        if (hrCpReset < 0) { LastError = $"CopyList::Reset hr=0x{hrCpReset:X8}"; return false; }
        var cb = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(_rgbaTex[rIdx], D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_COPY_SOURCE);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)cpv[26])(_copyList, 1, &cb);
        var dstLoc = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = _rgbaReadback[rIdx], Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, PlacedFootprint = new D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT { Footprint = new D3D12VideoInterop.D3D12_SUBRESOURCE_FOOTPRINT { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8B8A8_UNORM, Width = (uint)_allocW, Height = (uint)_allocH, Depth = 1, RowPitch = _rgbaRowPitch } } };
        var srcLoc = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = _rgbaTex[rIdx], Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, SubresourceIndex = 0 };
        ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION*, uint, uint, uint, D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION*, nint, void>)cpv[16])(_copyList, &dstLoc, 0, 0, 0, &srcLoc, 0);
        (cb.StateBefore, cb.StateAfter) = (cb.StateAfter, cb.StateBefore);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)cpv[26])(_copyList, 1, &cb);
        int hrCpClose = ((delegate* unmanaged[Stdcall]<nint, int>)cpv[9])(_copyList);
        if (hrCpClose < 0) { LastError = $"CopyList::Close hr=0x{hrCpClose:X8}"; return false; }

        nint cCmd = _copyList;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)cqv[10])(_copyQueue, 1, &cCmd);
        copyVal = _copyFenceNext++;
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)cqv[14])(_copyQueue, _copyFence, copyVal);
        _ringCopyFence[rIdx] = copyVal;
        return true;
    }

    private bool CopyNv12ToReadback(nint nv12Tex, nint dstBuf, int rIdx, out ulong copyVal)
    {
        copyVal = 0;
        nint* cqv = *(nint**)_copyQueue;
        if (_lastDecodeFence != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)cqv[15])(_copyQueue, _decFence, _lastDecodeFence);
        nint cAlloc = _copyAlloc[rIdx];
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)cAlloc)[8]))(cAlloc);
        nint* clv = *(nint**)_copyList;
        if (((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)clv[10])(_copyList, cAlloc, 0) < 0) return false;
        var b = D3D12VideoInterop.D3D12_RESOURCE_BARRIER.Transition(nv12Tex, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, D3D12VideoInterop.D3D12_RESOURCE_STATE_COPY_SOURCE);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)clv[26])(_copyList, 1, &b);
        var dY = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = dstBuf, Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, PlacedFootprint = new D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT { Footprint = new D3D12VideoInterop.D3D12_SUBRESOURCE_FOOTPRINT { Format = Av1DxvaStructs.DXGI_FORMAT_R8_UNORM, Width = (uint)_allocW, Height = (uint)_allocH, Depth = 1, RowPitch = _nv12RowPitchY } } };
        var sY = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = nv12Tex, Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, SubresourceIndex = 0 };
        var dUv = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = dstBuf, Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, PlacedFootprint = new D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT { Offset = _nv12UvOffset, Footprint = new D3D12VideoInterop.D3D12_SUBRESOURCE_FOOTPRINT { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8_UNORM, Width = (uint)((_allocW + 1) >> 1), Height = (uint)((_allocH + 1) >> 1), Depth = 1, RowPitch = _nv12RowPitchUv } } };
        var sUv = new D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION { pResource = nv12Tex, Type = D3D12VideoInterop.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, SubresourceIndex = 1 };
        var copyTex = (delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION*, uint, uint, uint, D3D12VideoInterop.D3D12_TEXTURE_COPY_LOCATION*, nint, void>)clv[16];
        copyTex(_copyList, &dY, 0, 0, 0, &sY, 0);
        copyTex(_copyList, &dUv, 0, 0, 0, &sUv, 0);
        (b.StateBefore, b.StateAfter) = (b.StateAfter, b.StateBefore);
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12VideoInterop.D3D12_RESOURCE_BARRIER*, void>)clv[26])(_copyList, 1, &b);
        if (((delegate* unmanaged[Stdcall]<nint, int>)clv[9])(_copyList) < 0) return false;
        nint cCmd = _copyList;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)cqv[10])(_copyQueue, 1, &cCmd);
        copyVal = _copyFenceNext++;
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)cqv[14])(_copyQueue, _copyFence, copyVal);
        _ringCopyFence[rIdx] = copyVal;
        return true;
    }

    private bool ReadbackRgba(int rIdx, ulong fenceVal, int w, int h, Span<byte> dst)
    {
        WaitFence(_copyFence, fenceVal);
        nint rb = _rgbaReadback[rIdx];
        nint* rv = *(nint**)rb;
        nint ptr = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint, nint, nint*, int>)rv[8])(rb, 0, 0, &ptr) < 0) return false;
        try
        {
            int rowBytes = w * 4;
            byte* src = (byte*)ptr;
            for (int y = 0; y < h; y++)
                new ReadOnlySpan<byte>(src + (y * (int)_rgbaRowPitch), rowBytes).CopyTo(dst.Slice(y * rowBytes, rowBytes));
            return true;
        }
        finally { ((delegate* unmanaged[Stdcall]<nint, uint, nint, void>)rv[9])(rb, 0, 0); }
    }

    private void WaitFence(nint fence, ulong val)
    {
        if (val == 0 || fence == 0) return;
        nint* fv = *(nint**)fence;
        if (((delegate* unmanaged[Stdcall]<nint, ulong>)fv[8])(fence) >= val) return;
        ((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)fv[9])(fence, val, _fenceEvent);
        _ = D3D12VideoInterop.WaitForSingleObject(_fenceEvent, D3D12VideoInterop.INFINITE);
    }

    private bool EnsureDevice()
    {
        if (_shared is not null) return true;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return false;
        if (!D3D12SharedVideoContext.TryGet(out D3D12SharedVideoContext? shared, out string? err) || shared is null)
        {
            LastError = err;
            return false;
        }
        _shared = shared;
        _device = shared.Device;
        _videoDevice = shared.VideoDevice;
        _rootSig = shared.RootSig;
        _csPso = shared.CsPso;
        _descInc = shared.DescInc;
        _refOnlyRequired = shared.RefOnlyRequired;
        if (!CreateQueuesFenceAndPipeline())
        {
            ReleaseQueuesFenceAndPipeline();
            _shared = null;
            _device = 0;
            _videoDevice = 0;
            _rootSig = 0;
            _csPso = 0;
            _descInc = 0;
            return false;
        }
        return true;
    }

    private bool CreateQueuesFenceAndPipeline()
    {
        nint* dv = *(nint**)_device;
        var createQ = (delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_COMMAND_QUEUE_DESC*, Guid*, nint*, int>)dv[8];
        var createA = (delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)dv[9];
        var createL = (delegate* unmanaged[Stdcall]<nint, uint, int, nint, nint, Guid*, nint*, int>)dv[12];
        Guid qIid = D3D12VideoInterop.CommandQueueIid, aIid = D3D12VideoInterop.CommandAllocatorIid;
        Guid decListIid = D3D12VideoInterop.VideoDecodeCommandListIid, gfxListIid = D3D12VideoInterop.GraphicsCommandListIid;
        Guid fIid = D3D12VideoInterop.FenceIid;
        nint tmp = 0;

        D3D12VideoInterop.D3D12_COMMAND_QUEUE_DESC qd = new() { Type = D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE };
        if (createQ(_device, &qd, &qIid, &tmp) < 0) { LastError = "CreateCommandQueue(VIDEO_DECODE) failed"; return false; }
        _decQueue = tmp;
        qd.Type = D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COMPUTE;
        if (createQ(_device, &qd, &qIid, &tmp) < 0) { LastError = "CreateCommandQueue(COMPUTE) failed"; return false; }
        _csQueue = tmp;
        qd.Type = D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COPY;
        if (createQ(_device, &qd, &qIid, &tmp) < 0) { LastError = "CreateCommandQueue(COPY) failed"; return false; }
        _copyQueue = tmp;

        for (int i = 0; i < RingSize; i++)
        {
            if (createA(_device, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE, &aIid, &tmp) < 0) return false;
            _decAlloc[i] = tmp;
            if (createA(_device, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COMPUTE, &aIid, &tmp) < 0) return false;
            _csAlloc[i] = tmp;
            if (createA(_device, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COPY, &aIid, &tmp) < 0) return false;
            _copyAlloc[i] = tmp;
        }
        if (createL(_device, 0, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE, _decAlloc[0], 0, &decListIid, &tmp) < 0) return false;
        _decList = tmp;
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)_decList)[9]))(_decList);
        if (createL(_device, 0, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COMPUTE, _csAlloc[0], 0, &gfxListIid, &tmp) < 0) return false;
        _csList = tmp;
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)_csList)[9]))(_csList);
        if (createL(_device, 0, D3D12VideoInterop.D3D12_COMMAND_LIST_TYPE_COPY, _copyAlloc[0], 0, &gfxListIid, &tmp) < 0) return false;
        _copyList = tmp;
        ((delegate* unmanaged[Stdcall]<nint, int>)((*(nint**)_copyList)[9]))(_copyList);
        if (((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)dv[36])(_device, 0, 0, &fIid, &tmp) < 0) return false;
        _decFence = tmp;
        if (((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)dv[36])(_device, 0, 0, &fIid, &tmp) < 0) return false;
        _csFence = tmp;
        if (((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)dv[36])(_device, 0, 0, &fIid, &tmp) < 0) return false;
        _copyFence = tmp;
        _fenceEvent = D3D12VideoInterop.CreateEventW(0, 0, 0, 0);
        if (_fenceEvent == 0) { LastError = "CreateEventW failed"; return false; }

        return CreateComputePipeline();
    }

    private bool CreateComputePipeline()
    {
        nint* dv = *(nint**)_device;
        var hd = new D3D12VideoInterop.D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12VideoInterop.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
            NumDescriptors = (PoolSize * 2) + RingSize,
            Flags = D3D12VideoInterop.D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE
        };
        Guid dhIid = D3D12VideoInterop.DescriptorHeapIid;
        nint dh = 0;
        int hrDh = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_DESCRIPTOR_HEAP_DESC*, Guid*, nint*, int>)dv[14])(_device, &hd, &dhIid, &dh);
        if (hrDh < 0) { LastError = $"CreateDescriptorHeap hr=0x{hrDh:X8}"; return false; }
        _descHeap = dh;
        ulong gpuStart = 0;
        nint* dhv = *(nint**)_descHeap;
        _ = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*>)dhv[10])(_descHeap, &gpuStart);
        _gpuDescStart = gpuStart;
        return true;
    }

    private bool EnsureResources(int w, int h)
    {
        int aw = (w + 15) & ~15, ah = (h + 31) & ~31;
        if (_decoder != 0 && aw <= _allocW && ah <= _allocH) return true;
        WaitAllPending(); ReleaseResources();
        _allocW = aw; _allocH = ah;
        nint* dv = *(nint**)_device; nint* vv = *(nint**)_videoDevice;

        Guid decIid = D3D12VideoInterop.VideoDecoderIid, heapIid = D3D12VideoInterop.VideoDecoderHeapIid, resIid = D3D12VideoInterop.ResourceIid;
        nint tmp = 0;

        var decCfg = new D3D12VideoInterop.D3D12_VIDEO_DECODE_CONFIGURATION { DecodeProfile = Av1DxvaStructs.Av1VldProfile0Guid };
        var decDesc = new D3D12VideoInterop.D3D12_VIDEO_DECODER_DESC { Configuration = decCfg };
        int hr = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_VIDEO_DECODER_DESC*, Guid*, nint*, int>)vv[4])(_videoDevice, &decDesc, &decIid, &tmp);
        if (hr < 0) { LastError = $"CreateVideoDecoder hr=0x{hr:X8}"; return false; }
        _decoder = tmp;
        var heapDesc = new D3D12VideoInterop.D3D12_VIDEO_DECODER_HEAP_DESC { Configuration = decCfg, DecodeWidth = (uint)aw, DecodeHeight = (uint)ah, Format = Av1DxvaStructs.DXGI_FORMAT_NV12, MaxDecodePictureBufferCount = PoolSize };
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_VIDEO_DECODER_HEAP_DESC*, Guid*, nint*, int>)vv[5])(_videoDevice, &heapDesc, &heapIid, &tmp);
        if (hr < 0) { LastError = $"CreateVideoDecoderHeap hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _decoderHeap = tmp;

        var hpDef = D3D12VideoInterop.D3D12_HEAP_PROPERTIES.For(D3D12VideoInterop.D3D12_HEAP_TYPE_DEFAULT);
        var nv12Desc = D3D12VideoInterop.D3D12_RESOURCE_DESC.Texture2D((uint)aw, (uint)ah, Av1DxvaStructs.DXGI_FORMAT_NV12, _refOnlyRequired ? D3D12VideoInterop.D3D12_RESOURCE_FLAG_VIDEO_DECODE_REFERENCE_ONLY : 0);
        var displayNv12Desc = D3D12VideoInterop.D3D12_RESOURCE_DESC.Texture2D((uint)aw, (uint)ah, Av1DxvaStructs.DXGI_FORMAT_NV12, D3D12VideoInterop.D3D12_RESOURCE_FLAG_NONE);
        for (int i = 0; i < PoolSize; i++)
        {
            hr = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_HEAP_PROPERTIES*, uint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, nint, Guid*, nint*, int>)dv[27])(
                _device, &hpDef, 0, &nv12Desc, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, 0, &resIid, &tmp);
            if (hr < 0) { LastError = $"CreateCommittedResource(NV12[{i}]) hr=0x{hr:X8}"; ReleaseResources(); return false; }
            _nv12Pool[i] = tmp;

            if (_refOnlyRequired)
            {
                hr = ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_HEAP_PROPERTIES*, uint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, nint, Guid*, nint*, int>)dv[27])(
                    _device, &hpDef, 0, &displayNv12Desc, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, 0, &resIid, &tmp);
                if (hr < 0) { LastError = $"CreateCommittedResource(DisplayNV12[{i}]) hr=0x{hr:X8}"; ReleaseResources(); return false; }
                _displayNv12Pool[i] = tmp;
            }
        }

        D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT* fp = stackalloc D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT[2];
        ulong totalNv12 = 0;
        ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, uint, ulong, D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT*, nint, nint, ulong*, void>)dv[38])(_device, &nv12Desc, 0, 2, 0, fp, 0, 0, &totalNv12);
        _nv12RowPitchY = fp[0].Footprint.RowPitch; _nv12UvOffset = fp[1].Offset; _nv12RowPitchUv = fp[1].Footprint.RowPitch;
        _memoryPressure.Update(((long)totalNv12 * PoolSize) + ((long)aw * ah * 4 * RingSize * 2));

        var rgbaDesc = D3D12VideoInterop.D3D12_RESOURCE_DESC.Texture2D((uint)aw, (uint)ah, Av1DxvaStructs.DXGI_FORMAT_R8G8B8A8_UNORM, D3D12VideoInterop.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        ulong totalRgba = 0;
        ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, uint, ulong, D3D12VideoInterop.D3D12_PLACED_SUBRESOURCE_FOOTPRINT*, nint, nint, ulong*, void>)dv[38])(_device, &rgbaDesc, 0, 1, 0, fp, 0, 0, &totalRgba);
        _rgbaRowPitch = fp[0].Footprint.RowPitch;

        var hpUp = D3D12VideoInterop.D3D12_HEAP_PROPERTIES.For(D3D12VideoInterop.D3D12_HEAP_TYPE_UPLOAD);
        var bsDesc = D3D12VideoInterop.D3D12_RESOURCE_DESC.Buffer(MaxBitstreamBytes);
        for (int i = 0; i < RingSize; i++)
        {
            if (((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_HEAP_PROPERTIES*, uint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, nint, Guid*, nint*, int>)dv[27])(_device, &hpUp, 0, &bsDesc, D3D12VideoInterop.D3D12_RESOURCE_STATE_GENERIC_READ, 0, &resIid, &tmp) < 0) { ReleaseResources(); return false; }
            _bsUpload[i] = tmp;
            if (((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_HEAP_PROPERTIES*, uint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, nint, Guid*, nint*, int>)dv[27])(_device, &hpDef, 0, &rgbaDesc, D3D12VideoInterop.D3D12_RESOURCE_STATE_COMMON, 0, &resIid, &tmp) < 0) { ReleaseResources(); return false; }
            _rgbaTex[i] = tmp;
            _rgbaReadback[i] = CreateReadbackBuffer(Math.Max(totalRgba, totalNv12));
            if (_rgbaReadback[i] == 0) { ReleaseResources(); return false; }
        }

        // Populate SRV/UAV descriptor heap: [0..15]=Y SRV, [16..31]=UV SRV, [32..34]=RGBA UAV.
        ulong cpuStart = 0;
        nint* dhv = *(nint**)_descHeap;
        _ = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*>)dhv[9])(_descHeap, &cpuStart);
        var createSrv = (delegate* unmanaged[Stdcall]<nint, nint, D3D12VideoInterop.D3D12_SHADER_RESOURCE_VIEW_DESC_TEX2D*, ulong, void>)dv[18];
        var createUav = (delegate* unmanaged[Stdcall]<nint, nint, nint, D3D12VideoInterop.D3D12_UNORDERED_ACCESS_VIEW_DESC_TEX2D*, ulong, void>)dv[19];
        var ySrv = new D3D12VideoInterop.D3D12_SHADER_RESOURCE_VIEW_DESC_TEX2D { Format = Av1DxvaStructs.DXGI_FORMAT_R8_UNORM, ViewDimension = D3D12VideoInterop.D3D12_SRV_DIMENSION_TEXTURE2D, Shader4ComponentMapping = D3D12VideoInterop.D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING, MipLevels = 1, PlaneSlice = 0 };
        var uvSrv = new D3D12VideoInterop.D3D12_SHADER_RESOURCE_VIEW_DESC_TEX2D { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8_UNORM, ViewDimension = D3D12VideoInterop.D3D12_SRV_DIMENSION_TEXTURE2D, Shader4ComponentMapping = D3D12VideoInterop.D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING, MipLevels = 1, PlaneSlice = 1 };
        for (int i = 0; i < PoolSize; i++)
        {
            nint srvTex = _refOnlyRequired ? _displayNv12Pool[i] : _nv12Pool[i];
            createSrv(_device, srvTex, &ySrv, cpuStart + ((ulong)i * _descInc));
            createSrv(_device, srvTex, &uvSrv, cpuStart + ((ulong)(PoolSize + i) * _descInc));
        }
        var uav = new D3D12VideoInterop.D3D12_UNORDERED_ACCESS_VIEW_DESC_TEX2D { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8B8A8_UNORM, ViewDimension = D3D12VideoInterop.D3D12_UAV_DIMENSION_TEXTURE2D, MipSlice = 0, PlaneSlice = 0 };
        for (int i = 0; i < RingSize; i++)
            createUav(_device, _rgbaTex[i], 0, &uav, cpuStart + ((ulong)((PoolSize * 2) + i) * _descInc));

        LastError = null;
        return true;
    }

    private nint CreateReadbackBuffer(ulong sizeBytes)
    {
        var hp = D3D12VideoInterop.D3D12_HEAP_PROPERTIES.For(D3D12VideoInterop.D3D12_HEAP_TYPE_READBACK);
        var bd = D3D12VideoInterop.D3D12_RESOURCE_DESC.Buffer(sizeBytes);
        Guid resIid = D3D12VideoInterop.ResourceIid;
        nint buf = 0;
        nint* dv = *(nint**)_device;
        return ((delegate* unmanaged[Stdcall]<nint, D3D12VideoInterop.D3D12_HEAP_PROPERTIES*, uint, D3D12VideoInterop.D3D12_RESOURCE_DESC*, uint, nint, Guid*, nint*, int>)dv[27])(_device, &hp, 0, &bd, D3D12VideoInterop.D3D12_RESOURCE_STATE_COPY_DEST, 0, &resIid, &buf) >= 0 ? buf : 0;
    }

    private void WaitAllPending()
    {
        if (_decFenceNext > 1) WaitFence(_decFence, _decFenceNext - 1);
        if (_csFenceNext > 1) WaitFence(_csFence, _csFenceNext - 1);
        if (_copyFenceNext > 1) WaitFence(_copyFence, _copyFenceNext - 1);
    }

    private void ReleaseResources()
    {
        for (int i = 0; i < PoolSize; i++)
        {
            ComNative.ComRelease(Interlocked.Exchange(ref _displayNv12Pool[i], 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _nv12Pool[i], 0));
            _poolCsFence[i] = 0;
        }
        for (int i = 0; i < RingSize; i++)
        {
            ComNative.ComRelease(Interlocked.Exchange(ref _bsUpload[i], 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _rgbaTex[i], 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _rgbaReadback[i], 0));
            _ringDecFence[i] = _ringCsFence[i] = _ringCopyFence[i] = 0;
        }
        ComNative.ComRelease(Interlocked.Exchange(ref _decoderHeap, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _decoder, 0));
        _lastDecodeFence = 0;
        _memoryPressure.Release();
    }

    public void Reset() { WaitAllPending(); _parser.Reset(); _pendingQueue.Clear(); _ringCursor = 0; _lastDecodeFence = 0; }

    ~D3D12Av1VideoTrackDecoder() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void ReleaseQueuesFenceAndPipeline()
    {
        ComNative.ComRelease(Interlocked.Exchange(ref _descHeap, 0));
        for (int i = 0; i < RingSize; i++)
        {
            ComNative.ComRelease(Interlocked.Exchange(ref _decAlloc[i], 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _csAlloc[i], 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _copyAlloc[i], 0));
        }
        ComNative.ComRelease(Interlocked.Exchange(ref _decList, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _csList, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _copyList, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _decQueue, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _csQueue, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _copyQueue, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _decFence, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _csFence, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _copyFence, 0));
        nint fenceEvent = Interlocked.Exchange(ref _fenceEvent, 0);
        if (fenceEvent != 0) _ = D3D12VideoInterop.CloseHandle(fenceEvent);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        try
        {
            if (disposing)
            {
                WaitAllPending();
            }
            ReleaseResources();
            ReleaseQueuesFenceAndPipeline();
        }
        catch when (!disposing)
        {
            // Finalizer 路徑禁止拋出例外
        }

        // Device / VideoDevice / RootSig / CsPso are owned by D3D12SharedVideoContext.
        _csPso = _rootSig = _videoDevice = _device = 0;
        if (disposing)
        {
            _shared = null;
        }
    }
}

/// <summary>建立 <see cref="D3D12Av1VideoTrackDecoder"/> 之工廠實作。</summary>
[SupportedOSPlatform("windows")]
public sealed class D3D12Av1VideoTrackDecoderFactory : IVideoTrackDecoderFactory
{
    public static D3D12Av1VideoTrackDecoderFactory Instance { get; } = new();
    private D3D12Av1VideoTrackDecoderFactory() { }
    public string CodecFourCc => "av01";
    public IVideoTrackDecoder CreateDecoder() => new D3D12Av1VideoTrackDecoder();
}
