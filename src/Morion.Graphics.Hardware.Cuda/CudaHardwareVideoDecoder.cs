using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// NVIDIA CUDA NVDEC 硬體視訊軌解碼器（實作 <see cref="IVideoTrackDecoder"/>，支援 <c>avc1</c>、<c>hvc1</c>、<c>av01</c>）。
/// 自動處理 AVCC/HVCC 長度前綴至 Annex-B 轉換，支援共用或外部掛載 <c>CUcontext</c>，並採 <c>GCHandleType.Normal</c> 搭配安全生命週期釋放。
/// </summary>
public sealed unsafe class CudaHardwareVideoDecoder : IVideoTrackDecoder
{
    private readonly CudaSharedVideoContext? _externalOrSharedCtx;
    private readonly bool _ownsContext;
    private readonly INvdecBridge _bridge;
    private readonly Lock _sync = new();
    private readonly Queue<CuvidParserDispInfo> _displayQueue = new(16);

    private CudaSharedVideoContext? _context;
    private GCHandle _selfHandle;
    private nint _parser;
    private nint _decoder;
    private byte[]? _parameterSetsAnnexB;
    private int _nalLengthSize = 4;
    private bool _parameterSetsSent;
    private int _codedWidth;
    private int _codedHeight;
    private int _displayWidth;
    private int _displayHeight;
    private int _surfaceHeight;
    private bool _configured;
    private bool _eosReached;
    private int _disposed;
    private VideoTrackConfig _config;

    /// <summary>建立綁定預設共用 CUDA 主上下文之硬體 NVDEC 解碼器。</summary>
    public CudaHardwareVideoDecoder(string codecFourCc)
        : this(codecFourCc, externalCudaContext: 0, new LiveNvdecBridge())
    {
    }

    /// <summary>建立附掛既有外部 <c>CUcontext</c> 之硬體 NVDEC 解碼器（不接管外部上下文生命週期）。</summary>
    public CudaHardwareVideoDecoder(string codecFourCc, nint externalCudaContext)
        : this(codecFourCc, externalCudaContext, new LiveNvdecBridge())
    {
    }

    internal CudaHardwareVideoDecoder(string codecFourCc, nint externalCudaContext, INvdecBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        Codec = MapCodec(codecFourCc);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
        if (externalCudaContext != 0)
        {
            _externalOrSharedCtx = bridge is LiveNvdecBridge
                ? CudaSharedVideoContext.FromExternalContext(externalCudaContext)
                : CudaSharedVideoContext.FromExternalContextForTest(externalCudaContext);
            _ownsContext = false;
        }
    }

    /// <inheritdoc />
    public string CodecFourCc { get; }

    /// <summary>本解碼器使用之 CUDA 視訊標準。</summary>
    public CudaHardwareVideoCodec Codec { get; }

    /// <summary>解碼輸出色彩矩陣（依軌道中繼資訊自動推斷，亦可供覆寫）。</summary>
    public YuvColorMatrix ColorMatrix { get; set; } = YuvColorMatrix.Bt709Limited;

    /// <summary>已偵測之顯示寬度。</summary>
    public int Width => Volatile.Read(ref _displayWidth);

    /// <summary>已偵測之顯示高度。</summary>
    public int Height => Volatile.Read(ref _displayHeight);

    /// <summary>是否已完成釋放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public bool TryConfigure(in VideoTrackConfig config)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (!CudaVideoFeatureSwitches.EnableCudaVideo || !_bridge.IsRuntimeAvailable) return false;
        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal)) return false;

        lock (_sync)
        {
            if (_disposed != 0) return false;
            ResetLocked(releaseParser: true);

            CudaSharedVideoContext? ctx = _externalOrSharedCtx;
            bool ownsCtx = false;
            if (ctx is null)
            {
                if (!CudaSharedVideoContext.TryAcquireShared(0, out ctx))
                    return false;
                ownsCtx = true;
            }

            GCHandle selfHandle = default;
            nint parser = 0;
            try
            {
                lock (ctx.SyncLock)
                {
                    if (ctx.DriverApi is not null && !ctx.MakeCurrent())
                    {
                        if (ownsCtx) ctx.Dispose();
                        return false;
                    }

                    if (!_bridge.QuerySupported(Codec, out int maxW, out int maxH))
                    {
                        if (ownsCtx) ctx.Dispose();
                        return false;
                    }
                    if (config.Width > 0 && maxW > 0 && config.Width > maxW ||
                        config.Height > 0 && maxH > 0 && config.Height > maxH)
                    {
                        if (ownsCtx) ctx.Dispose();
                        return false;
                    }
                }

                selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
                CuvidParserParams parserParams = default;
                parserParams.CodecType = NvdecConstants.ToNativeCodec(Codec);
                parserParams.MaxNumDecodeSurfaces = 16u;
                parserParams.ClockRate = 10_000_000u;
                parserParams.ErrorThreshold = 100u;
                parserParams.MaxDisplayDelay = 0u;
                parserParams.BitFlags = Codec == CudaHardwareVideoCodec.Av1 ? 1u : 0u;
                parserParams.UserData = GCHandle.ToIntPtr(selfHandle);
                parserParams.SequenceCallback = &OnSequenceCallback;
                parserParams.DecodePictureCallback = &OnDecodePictureCallback;
                parserParams.DisplayPictureCallback = &OnDisplayPictureCallback;

                if (!_bridge.CreateVideoParser(ref parserParams, out parser))
                {
                    if (ownsCtx) ctx.Dispose();
                    return false;
                }

                _context = ctx;
                _selfHandle = selfHandle;
                _parser = parser;
                _config = config;
                _displayWidth = config.Width;
                _displayHeight = config.Height;
                ColorMatrix = ResolveColorMatrix(in config);
                _parameterSetsAnnexB = CudaVideoBitstreamHelper.ExtractParameterSetsAnnexB(CodecFourCc, config.CodecConfiguration.Span, out _nalLengthSize);
                _parameterSetsSent = false;
                _configured = true;
                _eosReached = false;
                parser = 0;
                selfHandle = default;
                return true;
            }
            finally
            {
                if (parser != 0) _bridge.DestroyVideoParser(parser);
                if (selfHandle.IsAllocated) selfHandle.Free();
            }
        }
    }

    /// <inheritdoc />
    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        frame = null;
        if (!TryDecodeFramePixmapInto(packetBytes, Span<byte>.Empty, PixelFormat.Rgba8888, 0, out PixmapInfo info, probeOnly: true))
            return false;

        int w = info.Width > 0 ? info.Width : _displayWidth;
        int h = info.Height > 0 ? info.Height : _displayHeight;
        if (w <= 0 || h <= 0) return false;
        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
        if (!TryDequeueConvertedFrame(pixels, PixelFormat.Rgba8888, w * 4, out _))
            return false;

        frame = new RgbaImage(w, h, pixels, hasNonOpaqueAlpha: false);
        return true;
    }

    /// <inheritdoc />
    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int rowBytes = checked(destination.Width * 4);
        return TryDecodeFramePixmapInto(packetBytes, destination.RgbaPixels.AsSpan(0, checked(rowBytes * destination.Height)), PixelFormat.Rgba8888, rowBytes, out _);
    }

    /// <inheritdoc />
    public bool TryDecodeFramePixmapInto(
        ReadOnlySpan<byte> packetBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info) =>
        TryDecodeFramePixmapInto(packetBytes, destination, targetFormat, destinationRowBytes, out info, probeOnly: false);

    /// <inheritdoc />
    public bool SupportsAlphaPlane => true;
    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    /// <inheritdoc />
    public void Reset()
    {
        lock (_sync)
        {
            if (_disposed != 0) return;
            ResetLocked(releaseParser: false);
            _parameterSetsSent = false;
            _eosReached = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        nint parser;
        nint decoder;
        GCHandle handle;
        CudaSharedVideoContext? ctx;
        bool ownsCtx;

        lock (_sync)
        {
            parser = _parser;
            decoder = _decoder;
            handle = _selfHandle;
            ctx = _context;
            ownsCtx = _ownsContext || (_externalOrSharedCtx is null && ctx is not null);
            _parser = 0;
            _decoder = 0;
            _selfHandle = default;
            _context = null;
            _displayQueue.Clear();
            _configured = false;
        }

        try
        {
            if (ctx is not null)
            {
                lock (ctx.SyncLock) _ = ctx.MakeCurrent();
            }
            if (parser != 0) _bridge.DestroyVideoParser(parser);
        }
        finally
        {
            try
            {
                if (decoder != 0) _bridge.DestroyDecoder(decoder);
            }
            finally
            {
                try
                {
                    if (handle.IsAllocated) handle.Free();
                }
                finally
                {
                    if (ownsCtx) ctx?.Dispose();
                    GC.SuppressFinalize(this);
                }
            }
        }
    }

    private bool TryDecodeFramePixmapInto(
        ReadOnlySpan<byte> packetBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        bool probeOnly)
    {
        info = default;
        if (Volatile.Read(ref _disposed) != 0 || !_configured || packetBytes.IsEmpty) return false;

        lock (_sync)
        {
            if (_disposed != 0 || !_configured || _parser == 0 || _context is null) return false;
            if (_context.DriverApi is not null)
            {
                lock (_context.SyncLock)
                {
                    if (!_context.MakeCurrent()) return false;
                }
            }

            if (!_parameterSetsSent && _parameterSetsAnnexB is { Length: > 0 })
            {
                if (!FeedAnnexBPacket(_parameterSetsAnnexB, endOfPicture: false))
                    return false;
                _parameterSetsSent = true;
            }

            if (CodecFourCc == "av01" || CudaVideoBitstreamHelper.StartsWithAnnexBStartCode(packetBytes))
            {
                if (!FeedAnnexBPacket(packetBytes, endOfPicture: true)) return false;
            }
            else
            {
                int scratchCap = checked(packetBytes.Length + 64);
                byte[] rented = ArrayPool<byte>.Shared.Rent(scratchCap);
                try
                {
                    int written = CudaVideoBitstreamHelper.ConvertLengthPrefixedToAnnexBInto(packetBytes, _nalLengthSize, rented);
                    if (written < 0)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                        rented = ArrayPool<byte>.Shared.Rent(checked(packetBytes.Length * 2 + 64));
                        written = CudaVideoBitstreamHelper.ConvertLengthPrefixedToAnnexBInto(packetBytes, _nalLengthSize, rented);
                    }
                    if (written <= 0 || !FeedAnnexBPacket(rented.AsSpan(0, written), endOfPicture: true))
                        return false;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            if (_displayQueue.Count == 0 || _decoder == 0)
            {
                if (_eosReached) return false;
                return false;
            }

            PixelFormat fmt = targetFormat ?? PixelFormat.Rgba8888;
            info = new PixmapInfo(_displayWidth, _displayHeight, fmt, AlphaType.Opaque, ColorSpace.Srgb);
            if (probeOnly) return true;

            int stride = destinationRowBytes > 0 ? destinationRowBytes : info.MinimumRowBytes;
            return TryDequeueConvertedFrameLocked(destination, fmt, stride, out info);
        }
    }

    private bool TryDequeueConvertedFrame(Span<byte> destination, PixelFormat format, int rowBytes, out PixmapInfo info)
    {
        lock (_sync)
        {
            return TryDequeueConvertedFrameLocked(destination, format, rowBytes, out info);
        }
    }

    private bool TryDequeueConvertedFrameLocked(Span<byte> destination, PixelFormat format, int rowBytes, out PixmapInfo info)
    {
        info = default;
        if (_displayQueue.Count == 0 || _decoder == 0 || _context is null) return false;

        CuvidParserDispInfo disp = _displayQueue.Dequeue();
        int w = _displayWidth;
        int h = _displayHeight;
        int surfH = _surfaceHeight > 0 ? _surfaceHeight : ((h + 1) & ~1);
        info = new PixmapInfo(w, h, format, AlphaType.Opaque, ColorSpace.Srgb);
        if (!YuvPixelConverter.IsSupportedPackedFormat(format)) return false;

        CuvidProcParams procParams = default;
        procParams.ProgressiveFrame = disp.ProgressiveFrame;
        if (!_bridge.MapVideoFrame64(_decoder, disp.PictureIndex, out ulong nv12Ptr, out uint nv12Pitch, ref procParams))
            return false;

        try
        {
            int yBytes = checked((int)nv12Pitch * h);
            int uvHeight = (h + 1) >> 1;
            int uvBytes = checked((int)nv12Pitch * uvHeight);
            byte[] yBuf = ArrayPool<byte>.Shared.Rent(yBytes);
            byte[] uvBuf = ArrayPool<byte>.Shared.Rent(uvBytes);
            try
            {
                if (_context.DriverApi is not null)
                {
                    lock (_context.SyncLock)
                    {
                        if (!_context.MakeCurrent()) return false;
                        fixed (byte* pY = yBuf)
                        fixed (byte* pUv = uvBuf)
                        {
                            ulong uvDevPtr = nv12Ptr + ((ulong)nv12Pitch * (ulong)surfH);
                            if (_context.DriverApi.CuMemcpyDtoH(pY, nv12Ptr, (nuint)yBytes) != CudaVideoDriverApi.CudaSuccess)
                                return false;
                            if (_context.DriverApi.CuMemcpyDtoH(pUv, uvDevPtr, (nuint)uvBytes) != CudaVideoDriverApi.CudaSuccess)
                                return false;
                        }
                    }
                }
                else
                {
                    return false;
                }

                return YuvPixelConverter.TryConvertToPackedInto(
                    yBuf.AsSpan(0, yBytes), (int)nv12Pitch,
                    uvBuf.AsSpan(0, uvBytes), (int)nv12Pitch,
                    ReadOnlySpan<byte>.Empty, 0,
                    YuvPixelFormat.Nv12,
                    destination, in info, rowBytes, ColorMatrix);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(uvBuf);
                ArrayPool<byte>.Shared.Return(yBuf);
            }
        }
        finally
        {
            _bridge.UnmapVideoFrame64(_decoder, nv12Ptr);
        }
    }

    private bool FeedAnnexBPacket(ReadOnlySpan<byte> annexB, bool endOfPicture)
    {
        fixed (byte* pData = annexB)
        {
            CuvidSourceDataPacket pkt = default;
            pkt.Flags = new CULong(NvdecConstants.PktTimestamp | (endOfPicture ? NvdecConstants.PktEndOfPicture : 0u));
            pkt.PayloadSize = new CULong((nuint)annexB.Length);
            pkt.Payload = pData;
            return _bridge.ParseVideoData(_parser, ref pkt);
        }
    }

    private void ResetLocked(bool releaseParser)
    {
        _displayQueue.Clear();
        if (releaseParser && _parser != 0)
        {
            _bridge.DestroyVideoParser(_parser);
            _parser = 0;
        }
        if (releaseParser && _decoder != 0)
        {
            _bridge.DestroyDecoder(_decoder);
            _decoder = 0;
        }
        if (releaseParser && _selfHandle.IsAllocated)
        {
            _selfHandle.Free();
            _selfHandle = default;
        }
        if (releaseParser && _ownsContext && _context is not null)
        {
            _context.Dispose();
            _context = null;
        }
    }

    internal int HandleSequence(CuvidVideoFormat* format)
    {
        if (format == null || Volatile.Read(ref _disposed) != 0) return 0;

        int codedW = (int)format->CodedWidth;
        int codedH = (int)format->CodedHeight;
        int dispW = format->DisplayRight > format->DisplayLeft ? format->DisplayRight - format->DisplayLeft : codedW;
        int dispH = format->DisplayBottom > format->DisplayTop ? format->DisplayBottom - format->DisplayTop : codedH;
        if (codedW <= 0 || codedH <= 0 || dispW <= 0 || dispH <= 0) return 0;

        int targetW = (dispW + 1) & ~1;
        int targetH = (dispH + 1) & ~1;
        int numSurfaces = Math.Max((int)format->MinNumDecodeSurfaces + 2, 8);

        if (_decoder != 0 && codedW == _codedWidth && codedH == _codedHeight && dispW == _displayWidth && dispH == _displayHeight)
            return numSurfaces;

        if (_decoder != 0)
        {
            _bridge.DestroyDecoder(_decoder);
            _decoder = 0;
        }

        if (_context is not null)
        {
            lock (_context.SyncLock) _ = _context.MakeCurrent();
        }

        CuvidDecodeCreateInfo createInfo = default;
        createInfo.Width = new CULong((nuint)codedW);
        createInfo.Height = new CULong((nuint)codedH);
        createInfo.NumDecodeSurfaces = new CULong((nuint)numSurfaces);
        createInfo.CodecType = format->Codec;
        createInfo.ChromaFormat = format->ChromaFormat;
        createInfo.CreationFlags = new CULong(NvdecConstants.CreatePreferCuvid);
        createInfo.BitDepthMinus8 = new CULong(format->BitDepthLumaMinus8);
        createInfo.MaxWidth = new CULong((nuint)codedW);
        createInfo.MaxHeight = new CULong((nuint)codedH);
        createInfo.DisplayArea = new CudaCodecColorHelper.DisplayRect(
            (short)format->DisplayLeft,
            (short)format->DisplayTop,
            (short)(format->DisplayLeft + dispW),
            (short)(format->DisplayTop + dispH));
        createInfo.OutputFormat = NvdecConstants.SurfaceNv12;
        createInfo.DeinterlaceMode = NvdecConstants.DeinterlaceWeave;
        createInfo.TargetWidth = new CULong((nuint)targetW);
        createInfo.TargetHeight = new CULong((nuint)targetH);
        createInfo.NumOutputSurfaces = new CULong(4u);

        if (!_bridge.CreateDecoder(ref createInfo, out nint newDecoder)) return 0;

        _decoder = newDecoder;
        _codedWidth = codedW;
        _codedHeight = codedH;
        _displayWidth = dispW;
        _displayHeight = dispH;
        _surfaceHeight = targetH;
        return numSurfaces;
    }

    internal int HandleDecodePicture(nint picParams) =>
        _decoder != 0 && picParams != 0 && Volatile.Read(ref _disposed) == 0 && _bridge.DecodePicture(_decoder, picParams) ? 1 : 0;

    internal int HandleDisplayPicture(CuvidParserDispInfo* dispInfo)
    {
        if (Volatile.Read(ref _disposed) != 0) return 0;
        if (dispInfo == null)
        {
            Volatile.Write(ref _eosReached, true);
            return 1;
        }
        _displayQueue.Enqueue(*dispInfo);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnSequenceCallback(nint userData, CuvidVideoFormat* format)
    {
        try
        {
            return userData != 0 && GCHandle.FromIntPtr(userData).Target is CudaHardwareVideoDecoder self ? self.HandleSequence(format) : 0;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnDecodePictureCallback(nint userData, nint picParams)
    {
        try
        {
            return userData != 0 && GCHandle.FromIntPtr(userData).Target is CudaHardwareVideoDecoder self ? self.HandleDecodePicture(picParams) : 0;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnDisplayPictureCallback(nint userData, CuvidParserDispInfo* dispInfo)
    {
        try
        {
            return userData != 0 && GCHandle.FromIntPtr(userData).Target is CudaHardwareVideoDecoder self ? self.HandleDisplayPicture(dispInfo) : 0;
        }
        catch { return 0; }
    }

    private static CudaHardwareVideoCodec MapCodec(string codecFourCc) => codecFourCc switch
    {
        "avc1" => CudaHardwareVideoCodec.H264,
        "hvc1" => CudaHardwareVideoCodec.Hevc,
        "av01" => CudaHardwareVideoCodec.Av1,
        _ => throw new NotSupportedException($"Unsupported CUDA hardware video decoder codec: '{codecFourCc}'.")
    };

    private static YuvColorMatrix ResolveColorMatrix(in VideoTrackConfig config)
    {
        if (!config.HasColorInfo) return YuvColorMatrix.Bt709Limited;
        bool isBt601 = config.MatrixCoefficients is 5 or 6;
        return (isBt601, config.FullRange) switch
        {
            (true, true) => YuvColorMatrix.Bt601Full,
            (true, false) => YuvColorMatrix.Bt601Limited,
            (false, true) => YuvColorMatrix.Bt709Full,
            _ => YuvColorMatrix.Bt709Limited
        };
    }
}

/// <summary>建立 <see cref="CudaHardwareVideoDecoder"/> 之工廠類別。</summary>
public sealed class CudaHardwareVideoDecoderFactory : IVideoTrackDecoderFactory
{
    private readonly nint _externalCudaContext;

    /// <summary>建立使用共用預設 CUDA 上下文之解碼器工廠。</summary>
    public CudaHardwareVideoDecoderFactory(string codecFourCc, nint externalCudaContext = 0)
    {
        if (codecFourCc is not ("avc1" or "hvc1" or "av01"))
            throw new NotSupportedException($"Unsupported CUDA hardware video decoder codec: '{codecFourCc}'.");
        CodecFourCc = codecFourCc;
        _externalCudaContext = externalCudaContext;
    }

    /// <inheritdoc />
    public string CodecFourCc { get; }

    /// <inheritdoc />
    public IVideoTrackDecoder CreateDecoder() => new CudaHardwareVideoDecoder(CodecFourCc, _externalCudaContext);
}
