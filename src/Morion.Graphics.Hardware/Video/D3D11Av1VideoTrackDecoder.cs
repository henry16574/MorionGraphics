using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// Windows Direct3D 11 Video AV1（Profile 0 / 8-bit NV12）硬體加速解碼器，搭配 HLSL Compute Shader
/// 執行 GPU NV12 → RGBA8 色彩轉換與 3-slot 非同步 Staging 讀回環。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class D3D11Av1VideoTrackDecoder : IVideoTrackDecoder, IVisibilityReportingVideoTrackDecoder
{
    private const int PoolSize = 16;
    private const int StagingRingSize = 3;

    private sealed class PendingReadback
    {
        public int StagingIdx;
        public int Width;
        public int Height;
    }

    private readonly Av1DxvaBitstreamParser _parser = new();
    private readonly List<Av1DxvaBitstreamParser.ParsedFrame> _parsedBatch = new(4);
    private readonly Queue<PendingReadback> _pendingQueue = new(StagingRingSize + 1);
    private readonly nint[] _outputViews = new nint[PoolSize];
    private readonly nint[] _stagingRgba = new nint[StagingRingSize];

    private VideoTrackConfig _config;
    private D3D11SharedVideoContext? _shared;
    private nint _device, _context, _videoDevice, _videoContext, _decoder;
    private nint _nv12ArrayTex, _nv12CsTex, _nv12YView, _nv12UvView, _rgbaUavTex, _rgbaUav, _csShader, _cb;
    private int _allocW, _allocH, _ringCursor;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    internal string? LastError { get; private set; }

    public string CodecFourCc => "av01";
    public bool SupportsPipelinedDecoding => true;
    public int PreferredPrefetchDepth => StagingRingSize;

    public static bool IsHardwareSupported() =>
        OperatingSystem.IsWindows() && D3D11SharedVideoContext.TryGet(out _, out _);

    public bool TryConfigure(in VideoTrackConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal)) return false;
        if (!Av1DxvaBitstreamParser.IsProfile0EightBitConfig(config.CodecConfiguration.Span))
        {
            LastError = "D3D11 AV1 VLD Profile 0 supports 8-bit 4:2:0 / monochrome only";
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
        if (_pendingQueue.Count >= StagingRingSize)
        {
            LastError = "PIPELINE_QUEUE_FULL";
            return false;
        }
        if (!DecodePacketInternal(packetBytes.Span, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis))
            return false;
        if (!hasVis) return true;

        int stgIdx = _ringCursor++ % StagingRingSize;
        if (!DispatchNv12ToRgbaAndCopy(vis, _stagingRgba[stgIdx]))
        {
            _parser.ReleasePoolSlot(vis.OutputPoolIndex);
            return false;
        }
        _parser.ReleasePoolSlot(vis.OutputPoolIndex);
        _pendingQueue.Enqueue(new PendingReadback { StagingIdx = stgIdx, Width = vis.Width, Height = vis.Height });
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
        if (!MapStagingToRgba(_stagingRgba[pr.StagingIdx], pr.Width, pr.Height, px)) return false;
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
        return MapStagingToRgba(_stagingRgba[pr.StagingIdx], pr.Width, pr.Height, destination.RgbaPixels);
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
            if (!MapStagingToRgba(_stagingRgba[pr.StagingIdx], pr.Width, pr.Height, destination[..len])) return false;
            info = dInfo;
            return true;
        }
        byte[] tmp = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (!MapStagingToRgba(_stagingRgba[pr.StagingIdx], pr.Width, pr.Height, tmp.AsSpan(0, len))) return false;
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
            int stgIdx = _ringCursor++ % StagingRingSize;
            if (!DispatchNv12ToRgbaAndCopy(vis, _stagingRgba[stgIdx])) return false;
            byte[] px = new byte[vis.Width * vis.Height * 4];
            if (!MapStagingToRgba(_stagingRgba[stgIdx], vis.Width, vis.Height, px)) return false;
            frame = new RgbaImage(vis.Width, vis.Height, px, hasNonOpaqueAlpha: false);
            return true;
        }
        finally
        {
            _parser.ReleasePoolSlot(vis.OutputPoolIndex);
        }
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
            int stgIdx = _ringCursor++ % StagingRingSize;
            if (!DispatchNv12ToRgbaAndCopy(vis, _stagingRgba[stgIdx])) return false;
            return MapStagingToRgba(_stagingRgba[stgIdx], vis.Width, vis.Height, destination.RgbaPixels);
        }
        finally
        {
            _parser.ReleasePoolSlot(vis.OutputPoolIndex);
        }
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    /// <summary>解碼單一封包並讀回原始 NV12 平面（供 100% Bit-Exact SHA-256 驗證使用）。</summary>
    internal bool TryDecodeToNv12(ReadOnlySpan<byte> packetBytes, out byte[]? yPlane, out byte[]? uvPlane, out int width, out int height)
    {
        yPlane = uvPlane = null; width = height = 0;
        if (!DecodePacketInternal(packetBytes, out Av1DxvaBitstreamParser.ParsedFrame vis, out bool hasVis) || !hasVis)
            return false;
        try
        {
            width = vis.Width; height = vis.Height;
            var desc = new D3D11VideoInterop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_allocW, Height = (uint)_allocH, MipLevels = 1, ArraySize = 1,
                Format = Av1DxvaStructs.DXGI_FORMAT_NV12, SampleCount = 1,
                Usage = D3D11VideoInterop.D3D11_USAGE_STAGING, CPUAccessFlags = D3D11VideoInterop.D3D11_CPU_ACCESS_READ
            };
            nint* dv = *(nint**)_device;
            nint stg = 0;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_device, &desc, 0, &stg) < 0 || stg == 0)
                return false;
            try
            {
                lock (_shared!.ContextLock)
                {
                    nint* cv = *(nint**)_context;
                    // CopySubresourceRegion [46]
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)cv[46])(
                        _context, stg, 0, 0, 0, 0, _nv12ArrayTex, (uint)vis.OutputPoolIndex, 0);
                    D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE mapped = default;
                    if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
                        _context, stg, 0, D3D11VideoInterop.D3D11_MAP_READ, 0, &mapped) < 0)
                        return false;
                    try
                    {
                        int cw = (width + 1) >> 1, ch = (height + 1) >> 1;
                        yPlane = new byte[width * height];
                        uvPlane = new byte[cw * ch * 2];
                        byte* basePtr = (byte*)mapped.pData;
                        for (int y = 0; y < height; y++)
                            new ReadOnlySpan<byte>(basePtr + (y * (int)mapped.RowPitch), width).CopyTo(yPlane.AsSpan(y * width, width));
                        byte* uvBase = basePtr + (_allocH * (int)mapped.RowPitch);
                        for (int y = 0; y < ch; y++)
                            new ReadOnlySpan<byte>(uvBase + (y * (int)mapped.RowPitch), cw * 2).CopyTo(uvPlane.AsSpan(y * cw * 2, cw * 2));
                        return true;
                    }
                    finally
                    {
                        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(_context, stg, 0);
                    }
                }
            }
            finally
            {
                ComNative.ComRelease(stg);
            }
        }
        finally
        {
            _parser.ReleasePoolSlot(vis.OutputPoolIndex);
        }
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
                bool ok = SubmitFrameToHardware(in pf);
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

    private bool SubmitFrameToHardware(in Av1DxvaBitstreamParser.ParsedFrame pf)
    {
        lock (_shared!.ContextLock)
        {
            nint* vcv = *(nint**)_videoContext;
            nint view = _outputViews[pf.OutputPoolIndex];
            // DecoderBeginFrame [9]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, int>)vcv[9])(_videoContext, _decoder, view, 0, 0);
            if (hr < 0) { LastError = $"DecoderBeginFrame hr=0x{hr:X8}"; return false; }
            try
            {
                // GetDecoderBuffer [7], ReleaseDecoderBuffer [8]
                uint ppSz = 0, slSz = 0, bsSz = 0;
                nint ppPtr = 0, slPtr = 0, bsPtr = 0;
                var getBuf = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, nint*, int>)vcv[7];
                var relBuf = (delegate* unmanaged[Stdcall]<nint, nint, uint, int>)vcv[8];

                int hrPp = getBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_PICTURE_PARAMETERS, &ppSz, &ppPtr);
                if (hrPp < 0)
                { LastError = $"GetDecoderBuffer(PP) hr=0x{hrPp:X8} sz={ppSz}"; return false; }
                if (ppSz < sizeof(DXVA_PicParams_AV1))
                { _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_PICTURE_PARAMETERS); LastError = $"GetDecoderBuffer(PP) sz={ppSz}"; return false; }
                fixed (DXVA_PicParams_AV1* srcPp = &pf.PicParams)
                    Unsafe.CopyBlockUnaligned((void*)ppPtr, srcPp, (uint)sizeof(DXVA_PicParams_AV1));
                _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_PICTURE_PARAMETERS);

                uint tileBytes = (uint)(pf.TileCount * sizeof(DXVA_Tile_AV1));
                int hrSl = getBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_SLICE_CONTROL, &slSz, &slPtr);
                if (hrSl < 0)
                { LastError = $"GetDecoderBuffer(SL) hr=0x{hrSl:X8} sz={slSz} need={tileBytes}"; return false; }
                if (slSz < tileBytes)
                { _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_SLICE_CONTROL); LastError = $"GetDecoderBuffer(SL) sz={slSz} need={tileBytes}"; return false; }
                fixed (DXVA_Tile_AV1* srcTl = pf.Tiles)
                    Unsafe.CopyBlockUnaligned((void*)slPtr, srcTl, tileBytes);
                _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_SLICE_CONTROL);

                int hrBs = getBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_BITSTREAM, &bsSz, &bsPtr);
                if (hrBs < 0)
                { LastError = $"GetDecoderBuffer(BS) hr=0x{hrBs:X8} sz={bsSz} need={pf.BitstreamLength}"; return false; }
                if (bsSz < (uint)pf.BitstreamLength)
                { _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_BITSTREAM); LastError = $"GetDecoderBuffer(BS) sz={bsSz} need={pf.BitstreamLength}"; return false; }
                fixed (byte* srcBs = pf.Bitstream)
                    Unsafe.CopyBlockUnaligned((void*)bsPtr, srcBs, (uint)pf.BitstreamLength);
                _ = relBuf(_videoContext, _decoder, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_BITSTREAM);

                D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_DESC* descs = stackalloc D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_DESC[3];
                Unsafe.InitBlockUnaligned(descs, 0, (uint)(3 * sizeof(D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_DESC)));
                descs[0].BufferType = D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_PICTURE_PARAMETERS;
                descs[0].DataSize = (uint)sizeof(DXVA_PicParams_AV1);
                descs[1].BufferType = D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_SLICE_CONTROL;
                descs[1].DataSize = tileBytes;
                descs[2].BufferType = D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_BITSTREAM;
                descs[2].DataSize = (uint)pf.BitstreamLength;

                // SubmitDecoderBuffers [11]
                int hrSub = ((delegate* unmanaged[Stdcall]<nint, nint, uint, D3D11VideoInterop.D3D11_VIDEO_DECODER_BUFFER_DESC*, int>)vcv[11])(_videoContext, _decoder, 3, descs);
                if (hrSub < 0) { LastError = $"SubmitDecoderBuffers hr=0x{hrSub:X8}"; return false; }
                return true;
            }
            finally
            {
                // DecoderEndFrame [10]
                ((delegate* unmanaged[Stdcall]<nint, nint, int>)vcv[10])(_videoContext, _decoder);
            }
        }
    }

    private bool DispatchNv12ToRgbaAndCopy(in Av1DxvaBitstreamParser.ParsedFrame pf, nint dstStaging)
    {
        lock (_shared!.ContextLock)
        {
            nint* cv = *(nint**)_context;
            int mc = _config.HasColorInfo ? _config.MatrixCoefficients : pf.MatrixCoefficients;
            bool full = _config.HasColorInfo ? _config.FullRange : pf.FullRange;
            D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE mapped = default;
            int hrMap = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
                _context, _cb, 0, D3D11VideoInterop.D3D11_MAP_WRITE_DISCARD, 0, &mapped);
            if (hrMap < 0) { LastError = $"Map(CB) hr=0x{hrMap:X8}"; return false; }
            Nv12ToRgbaColorShader.FillColorConstants((float*)mapped.pData, (uint)pf.Width, (uint)pf.Height, (uint)pf.OutputPoolIndex, mc, full);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(_context, _cb, 0);

            // Copy decoded slice to dedicated ArraySize=1 NV12 SRV texture (avoids TEXTURE2DARRAY NV12 driver limits).
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)cv[46])(
                _context, _nv12CsTex, 0, 0, 0, 0, _nv12ArrayTex, (uint)pf.OutputPoolIndex, 0);

            nint* srvs = stackalloc nint[2] { _nv12YView, _nv12UvView };
            nint uav = _rgbaUav, cb = _cb;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)cv[67])(_context, 0, 2, srvs);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, nint, void>)cv[68])(_context, 0, 1, &uav, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)cv[71])(_context, 0, 1, &cb);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)cv[69])(_context, _csShader, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)cv[41])(_context, (uint)((pf.Width + 7) >> 3), (uint)((pf.Height + 7) >> 3), 1);

            // Unbind SRV/UAV before decoder reuses slice!
            nint* nulls = stackalloc nint[2];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)cv[67])(_context, 0, 2, nulls);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, nint, void>)cv[68])(_context, 0, 1, nulls, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)cv[46])(
                _context, dstStaging, 0, 0, 0, 0, _rgbaUavTex, 0, 0);
            return true;
        }
    }

    private bool MapStagingToRgba(nint stg, int w, int h, Span<byte> dst)
    {
        lock (_shared!.ContextLock)
        {
            nint* cv = *(nint**)_context;
            D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE mapped = default;
            if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11VideoInterop.D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
                _context, stg, 0, D3D11VideoInterop.D3D11_MAP_READ, 0, &mapped) < 0) return false;
            try
            {
                int rowBytes = w * 4;
                byte* src = (byte*)mapped.pData;
                for (int y = 0; y < h; y++)
                    new ReadOnlySpan<byte>(src + (y * (int)mapped.RowPitch), rowBytes).CopyTo(dst.Slice(y * rowBytes, rowBytes));
                return true;
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(_context, stg, 0);
            }
        }
    }

    private bool EnsureDevice()
    {
        if (_shared is not null) return true;
        if (!OperatingSystem.IsWindows()) return false;
        if (!D3D11SharedVideoContext.TryGet(out D3D11SharedVideoContext? shared, out string? err) || shared is null)
        {
            LastError = err;
            return false;
        }
        _shared = shared;
        _device = shared.Device;
        _context = shared.Context;
        _videoDevice = shared.VideoDevice;
        _videoContext = shared.VideoContext;
        _csShader = shared.CsShader;
        return true;
    }

    private bool EnsureResources(int w, int h)
    {
        int aw = (w + 15) & ~15, ah = (h + 15) & ~15;
        if (_decoder != 0 && aw <= _allocW && ah <= _allocH) return true;
        ReleaseResources();
        _allocW = aw; _allocH = ah;
        nint* dv = *(nint**)_device;
        nint* vv = *(nint**)_videoDevice;

        var decDesc = new D3D11VideoInterop.D3D11_VIDEO_DECODER_DESC { Guid = Av1DxvaStructs.Av1VldProfile0Guid, SampleWidth = (uint)aw, SampleHeight = (uint)ah, OutputFormat = Av1DxvaStructs.DXGI_FORMAT_NV12 };
        uint cfgCount = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_VIDEO_DECODER_DESC*, uint*, int>)vv[14])(_videoDevice, &decDesc, &cfgCount);
        if (hr < 0 || cfgCount == 0) { LastError = $"GetVideoDecoderConfigCount hr=0x{hr:X8} count={cfgCount}"; return false; }
        D3D11VideoInterop.D3D11_VIDEO_DECODER_CONFIG cfg = default;
        bool hasCfg = false;
        uint bestRaw = 0;
        for (uint i = 0; i < cfgCount; i++)
        {
            D3D11VideoInterop.D3D11_VIDEO_DECODER_CONFIG cand = default;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_VIDEO_DECODER_DESC*, uint, D3D11VideoInterop.D3D11_VIDEO_DECODER_CONFIG*, int>)vv[15])(_videoDevice, &decDesc, i, &cand) < 0)
                continue;
            if (cand.GuidConfigBitstreamEncryption != D3D11VideoInterop.DxvaNoEncryptGuid &&
                cand.GuidConfigBitstreamEncryption != Guid.Empty)
                continue;
            if (!hasCfg ||
                (cand.ConfigBitstreamRaw == 2 && bestRaw != 2) ||
                (cand.ConfigBitstreamRaw == 1 && bestRaw == 0))
            {
                cfg = cand;
                bestRaw = cand.ConfigBitstreamRaw;
                hasCfg = true;
            }
        }
        if (!hasCfg) { LastError = $"No unencrypted AV1 decoder config found (count={cfgCount})"; return false; }
        nint dec = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_VIDEO_DECODER_DESC*, D3D11VideoInterop.D3D11_VIDEO_DECODER_CONFIG*, nint*, int>)vv[3])(_videoDevice, &decDesc, &cfg, &dec);
        if (hr < 0) { LastError = $"CreateVideoDecoder hr=0x{hr:X8} raw={bestRaw}"; return false; }
        _decoder = dec;

        var nv12Desc = new D3D11VideoInterop.D3D11_TEXTURE2D_DESC
        {
            Width = (uint)aw, Height = (uint)ah, MipLevels = 1, ArraySize = PoolSize, Format = Av1DxvaStructs.DXGI_FORMAT_NV12,
            SampleCount = 1, Usage = D3D11VideoInterop.D3D11_USAGE_DEFAULT, BindFlags = D3D11VideoInterop.D3D11_BIND_DECODER
        };
        nint nv12Tex = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_device, &nv12Desc, 0, &nv12Tex);
        if (hr < 0) { LastError = $"CreateTexture2D(NV12Array) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _nv12ArrayTex = nv12Tex;

        for (uint i = 0; i < PoolSize; i++)
        {
            var vd = new D3D11VideoInterop.D3D11_VIDEO_DECODER_OUTPUT_VIEW_DESC { DecodeProfile = Av1DxvaStructs.Av1VldProfile0Guid, ViewDimension = D3D11VideoInterop.D3D11_VDOV_DIMENSION_TEXTURE2D, ArraySlice = i };
            nint view = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, D3D11VideoInterop.D3D11_VIDEO_DECODER_OUTPUT_VIEW_DESC*, nint*, int>)vv[7])(_videoDevice, _nv12ArrayTex, &vd, &view);
            if (hr < 0) { LastError = $"CreateVideoDecoderOutputView[{i}] hr=0x{hr:X8}"; ReleaseResources(); return false; }
            _outputViews[i] = view;
        }

        var nv12CsDesc = new D3D11VideoInterop.D3D11_TEXTURE2D_DESC
        {
            Width = (uint)aw, Height = (uint)ah, MipLevels = 1, ArraySize = 1, Format = Av1DxvaStructs.DXGI_FORMAT_NV12,
            SampleCount = 1, Usage = D3D11VideoInterop.D3D11_USAGE_DEFAULT, BindFlags = D3D11VideoInterop.D3D11_BIND_SHADER_RESOURCE
        };
        nint nv12CsTex = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_device, &nv12CsDesc, 0, &nv12CsTex);
        if (hr < 0) { LastError = $"CreateTexture2D(NV12Cs) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _nv12CsTex = nv12CsTex;

        var ySrv = new D3D11VideoInterop.D3D11_SHADER_RESOURCE_VIEW_DESC_TEX2DARRAY { Format = Av1DxvaStructs.DXGI_FORMAT_R8_UNORM, ViewDimension = D3D11VideoInterop.D3D11_SRV_DIMENSION_TEXTURE2D, MipLevels = 1 };
        var uvSrv = new D3D11VideoInterop.D3D11_SHADER_RESOURCE_VIEW_DESC_TEX2DARRAY { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8_UNORM, ViewDimension = D3D11VideoInterop.D3D11_SRV_DIMENSION_TEXTURE2D, MipLevels = 1 };
        nint yView = 0, uvView = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)dv[7])(_device, _nv12CsTex, &ySrv, &yView);
        if (hr < 0) { LastError = $"CreateSRV(Y) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        hr = ((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)dv[7])(_device, _nv12CsTex, &uvSrv, &uvView);
        if (hr < 0) { ComNative.ComRelease(yView); LastError = $"CreateSRV(UV) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _nv12YView = yView; _nv12UvView = uvView;

        var rgbaDesc = new D3D11VideoInterop.D3D11_TEXTURE2D_DESC
        {
            Width = (uint)aw, Height = (uint)ah, MipLevels = 1, ArraySize = 1, Format = Av1DxvaStructs.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleCount = 1, Usage = D3D11VideoInterop.D3D11_USAGE_DEFAULT, BindFlags = D3D11VideoInterop.D3D11_BIND_UNORDERED_ACCESS
        };
        nint rgbaTex = 0, rgbaUav = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_device, &rgbaDesc, 0, &rgbaTex);
        if (hr < 0) { LastError = $"CreateTexture2D(RgbaUav) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _rgbaUavTex = rgbaTex;
        var uavDesc = new D3D11VideoInterop.D3D11_UNORDERED_ACCESS_VIEW_DESC_TEX2D { Format = Av1DxvaStructs.DXGI_FORMAT_R8G8B8A8_UNORM, ViewDimension = D3D11VideoInterop.D3D11_UAV_DIMENSION_TEXTURE2D };
        hr = ((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)dv[8])(_device, _rgbaUavTex, &uavDesc, &rgbaUav);
        if (hr < 0) { LastError = $"CreateUAV(Rgba) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _rgbaUav = rgbaUav;

        rgbaDesc.Usage = D3D11VideoInterop.D3D11_USAGE_STAGING; rgbaDesc.BindFlags = 0; rgbaDesc.CPUAccessFlags = D3D11VideoInterop.D3D11_CPU_ACCESS_READ;
        for (int i = 0; i < StagingRingSize; i++)
        {
            nint stg = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_device, &rgbaDesc, 0, &stg);
            if (hr < 0) { LastError = $"CreateTexture2D(Staging[{i}]) hr=0x{hr:X8}"; ReleaseResources(); return false; }
            _stagingRgba[i] = stg;
        }

        var cbDesc = new D3D11VideoInterop.D3D11_BUFFER_DESC { ByteWidth = 80, Usage = D3D11VideoInterop.D3D11_USAGE_DYNAMIC, BindFlags = D3D11VideoInterop.D3D11_BIND_CONSTANT_BUFFER, CPUAccessFlags = D3D11VideoInterop.D3D11_CPU_ACCESS_WRITE };
        nint cb = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, D3D11VideoInterop.D3D11_BUFFER_DESC*, nint, nint*, int>)dv[3])(_device, &cbDesc, 0, &cb);
        if (hr < 0) { LastError = $"CreateBuffer(CB) hr=0x{hr:X8}"; ReleaseResources(); return false; }
        _cb = cb;
        _memoryPressure.Update(((long)aw * ah * 3 / 2 * PoolSize) + ((long)aw * ah * 4 * (StagingRingSize + 1)));
        LastError = null;
        return true;
    }

    private void ReleaseResources()
    {
        for (int i = 0; i < PoolSize; i++) ComNative.ComRelease(Interlocked.Exchange(ref _outputViews[i], 0));
        for (int i = 0; i < StagingRingSize; i++) ComNative.ComRelease(Interlocked.Exchange(ref _stagingRgba[i], 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _cb, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _rgbaUav, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _rgbaUavTex, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _nv12UvView, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _nv12YView, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _nv12CsTex, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _nv12ArrayTex, 0));
        ComNative.ComRelease(Interlocked.Exchange(ref _decoder, 0));
        _memoryPressure.Release();
    }

    public void Reset() { _parser.Reset(); _pendingQueue.Clear(); _ringCursor = 0; }

    ~D3D11Av1VideoTrackDecoder() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        try
        {
            ReleaseResources();
        }
        catch when (!disposing)
        {
            // Finalizer 路徑禁止拋出例外
        }
        // Device / context / shader are owned by D3D11SharedVideoContext.
        _csShader = _videoContext = _videoDevice = _context = _device = 0;
        if (disposing)
        {
            _shared = null;
        }
    }
}

/// <summary>建立 <see cref="D3D11Av1VideoTrackDecoder"/> 之工廠實作。</summary>
[SupportedOSPlatform("windows")]
public sealed class D3D11Av1VideoTrackDecoderFactory : IVideoTrackDecoderFactory
{
    public static D3D11Av1VideoTrackDecoderFactory Instance { get; } = new();
    private D3D11Av1VideoTrackDecoderFactory() { }
    public string CodecFourCc => "av01";
    public IVideoTrackDecoder CreateDecoder() => new D3D11Av1VideoTrackDecoder();
}
