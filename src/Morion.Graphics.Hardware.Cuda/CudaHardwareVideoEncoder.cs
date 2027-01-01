using System.Buffers;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// NVIDIA CUDA NVENC 硬體視訊影格編碼器（實作 <see cref="IVideoFrameEncoder"/>，支援 <c>avc1</c>、<c>hvc1</c>）。
/// 透過 <see cref="YuvPixelConverter"/> 轉換輸入像素為 NV12，上傳至已註冊之 CUDA NV12 緩衝區並輸出 MP4 相容長度前綴封包。
/// </summary>
public sealed unsafe class CudaHardwareVideoEncoder : IVideoFrameEncoder
{
    private readonly CudaSharedVideoContext? _externalOrSharedCtx;
    private readonly bool _ownsContext;
    private readonly INvencBridge _bridge;
    private readonly Lock _sync = new();

    private CudaSharedVideoContext? _context;
    private nint _encoder;
    private nint _bitstreamBuffer;
    private nint _registeredResource;
    private ulong _nv12DevPtr;
    private uint _nv12Pitch;
    private int _width;
    private int _height;
    private uint _frameIndex;
    private int _pendingOutputFrames;
    private bool _eosSent;
    private bool _configured;
    private int _disposed;
    private VideoEncodeConfig _config;
    private byte[]? _codecConfigBytes;
    private byte[]? _nv12HostScratch;
    private YuvColorMatrix _colorMatrix = YuvColorMatrix.Bt709Limited;

    /// <summary>建立綁定預設共用 CUDA 主上下文之硬體 NVENC 編碼器。</summary>
    public CudaHardwareVideoEncoder(string codecFourCc)
        : this(codecFourCc, externalCudaContext: 0, new LiveNvencBridge())
    {
    }

    /// <summary>建立附掛既有外部 <c>CUcontext</c> 之硬體 NVENC 編碼器（不接管外部上下文生命週期）。</summary>
    public CudaHardwareVideoEncoder(string codecFourCc, nint externalCudaContext)
        : this(codecFourCc, externalCudaContext, new LiveNvencBridge())
    {
    }

    internal CudaHardwareVideoEncoder(string codecFourCc, nint externalCudaContext, INvencBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        Codec = MapCodec(codecFourCc);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
        if (externalCudaContext != 0)
        {
            _externalOrSharedCtx = bridge is LiveNvencBridge
                ? CudaSharedVideoContext.FromExternalContext(externalCudaContext)
                : CudaSharedVideoContext.FromExternalContextForTest(externalCudaContext);
            _ownsContext = false;
        }
    }

    /// <inheritdoc />
    public string CodecFourCc { get; }

    /// <summary>本編碼器使用之 CUDA 視訊標準。</summary>
    public CudaHardwareVideoCodec Codec { get; }

    /// <inheritdoc />
    public bool IsHardwareAccelerated => true;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> CodecConfiguration => _codecConfigBytes ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>是否已完成釋放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public bool TryConfigure(in VideoEncodeConfig config)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (!CudaVideoFeatureSwitches.EnableCudaVideo || !_bridge.IsRuntimeAvailable) return false;
        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal)) return false;
        if (config.Width <= 0 || config.Height <= 0 || (config.Width & 1) != 0 || (config.Height & 1) != 0) return false;
        if (config.FpsNumerator <= 0 || config.FpsDenominator <= 0) return false;
        if (!YuvPixelConverter.IsSupportedPackedFormat(config.InputFormat)) return false;

        lock (_sync)
        {
            if (_disposed != 0) return false;
            ReleaseResourcesLocked();

            CudaSharedVideoContext? ctx = _externalOrSharedCtx;
            bool ownsCtx = false;
            if (ctx is null)
            {
                if (!CudaSharedVideoContext.TryAcquireShared(0, out ctx)) return false;
                ownsCtx = true;
            }

            nint enc = 0;
            nint bsBuf = 0;
            nint regRes = 0;
            ulong nv12Ptr = 0UL;
            bool ownsNv12Ptr = false;

            try
            {
                uint nv12Pitch = CudaCodecColorHelper.AlignPitch(config.Width, 64);
                int uvHeight = (config.Height + 1) >> 1;
                int nv12Bytes = checked((int)nv12Pitch * (config.Height + uvHeight));

                lock (ctx.SyncLock)
                {
                    if (ctx.DriverApi is not null)
                    {
                        if (!ctx.MakeCurrent()) return false;
                        if (ctx.DriverApi.CuMemAlloc(&nv12Ptr, (nuint)nv12Bytes) != CudaVideoDriverApi.CudaSuccess || nv12Ptr == 0UL)
                            return false;
                        ownsNv12Ptr = true;
                    }
                    else
                    {
                        nv12Ptr = 0x1000UL;
                    }
                }

                if (!_bridge.OpenSession(ctx.Context, out enc)) return false;

                Guid codecGuid = NvencConstants.ToCodecGuid(Codec);
                NvEncPresetConfig presetCfg = default;
                presetCfg.Version = NvencConstants.PresetConfigVer;
                presetCfg.PresetCfg.Version = NvencConstants.ConfigVer;
                if (!_bridge.GetPresetConfigEx(enc, codecGuid, NvencConstants.PresetP4Guid, NvencConstants.TuningLowLatency, ref presetCfg))
                    return false;

                NvEncConfig cfg = presetCfg.PresetCfg;
                cfg.Version = NvencConstants.ConfigVer;
                cfg.ProfileGuid = Codec == CudaHardwareVideoCodec.Hevc
                    ? NvencConstants.ProfileHevcMainGuid
                    : NvencConstants.ProfileH264HighGuid;
                cfg.GopLength = config.KeyFrameInterval > 0 ? (uint)config.KeyFrameInterval : 30u;
                cfg.FrameIntervalP = 1;
                cfg.FrameFieldMode = NvencConstants.FrameFieldModeFrame;
                cfg.RcParams.Version = NvencConstants.RcParamsVer;
                cfg.RcParams.BitFields |= NvencConstants.RcZeroReorderDelayBit;
                uint bitrate = config.BitrateBps > 0 ? (uint)config.BitrateBps : 4_000_000u;
                cfg.RcParams.RateControlMode = NvencConstants.RcModeVbr;
                cfg.RcParams.AverageBitRate = bitrate;
                cfg.RcParams.MaxBitRate = bitrate;

                CudaCodecColorHelper.GetVuiColorParams(CudaHardwareColorMatrix.Bt709Limited, out uint fullRange, out uint primaries, out uint transfer, out uint matrixCoeffs);
                NvEncVuiParameters vui = default;
                vui.VideoSignalTypePresentFlag = 1u;
                vui.VideoFormat = 5u;
                vui.VideoFullRangeFlag = fullRange;
                vui.ColourDescriptionPresentFlag = 1u;
                vui.ColourPrimaries = primaries;
                vui.TransferCharacteristics = transfer;
                vui.ColourMatrix = matrixCoeffs;

                if (Codec == CudaHardwareVideoCodec.Hevc)
                {
                    cfg.HevcConfig.BitFields |= NvencConstants.HevcChroma420Bits | NvencConstants.HevcRepeatSpsPpsBit;
                    cfg.HevcConfig.IdrPeriod = cfg.GopLength;
                    cfg.HevcConfig.VuiParameters = vui;
                    cfg.HevcConfig.InputBitDepth = NvencConstants.BitDepth8;
                    cfg.HevcConfig.OutputBitDepth = NvencConstants.BitDepth8;
                }
                else
                {
                    cfg.H264Config.BitFields |= NvencConstants.H264RepeatSpsPpsBit;
                    cfg.H264Config.IdrPeriod = cfg.GopLength;
                    cfg.H264Config.ChromaFormatIdc = 1u;
                    cfg.H264Config.VuiParameters = vui;
                    cfg.H264Config.InputBitDepth = NvencConstants.BitDepth8;
                    cfg.H264Config.OutputBitDepth = NvencConstants.BitDepth8;
                }

                NvEncInitializeParams initParams = default;
                initParams.Version = NvencConstants.InitializeParamsVer;
                initParams.EncodeGuid = codecGuid;
                initParams.PresetGuid = NvencConstants.PresetP4Guid;
                initParams.EncodeWidth = (uint)config.Width;
                initParams.EncodeHeight = (uint)config.Height;
                initParams.DarWidth = (uint)config.Width;
                initParams.DarHeight = (uint)config.Height;
                initParams.FrameRateNum = (uint)config.FpsNumerator;
                initParams.FrameRateDen = (uint)config.FpsDenominator;
                initParams.EnableEncodeAsync = 0u;
                initParams.EnablePtd = 1u;
                initParams.EncodeConfig = &cfg;
                initParams.MaxEncodeWidth = (uint)config.Width;
                initParams.MaxEncodeHeight = (uint)config.Height;
                initParams.TuningInfo = config.LowLatency ? NvencConstants.TuningLowLatency : NvencConstants.TuningHighQuality;

                if (!_bridge.InitializeEncoder(enc, ref initParams)) return false;
                if (!_bridge.CreateBitstreamBuffer(enc, out bsBuf)) return false;
                if (!_bridge.RegisterCudaDeviceResource(enc, nv12Ptr, (uint)config.Width, (uint)config.Height, nv12Pitch, NvencConstants.BufferFormatNv12, out regRes))
                    return false;

                _context = ctx;
                _encoder = enc;
                _bitstreamBuffer = bsBuf;
                _registeredResource = regRes;
                _nv12DevPtr = nv12Ptr;
                _nv12Pitch = nv12Pitch;
                _width = config.Width;
                _height = config.Height;
                _config = config;
                _frameIndex = 0u;
                _pendingOutputFrames = 0;
                _eosSent = false;
                _codecConfigBytes = null;
                _nv12HostScratch = new byte[nv12Bytes];
                _configured = true;

                enc = 0;
                bsBuf = 0;
                regRes = 0;
                ownsNv12Ptr = false;
                ownsCtx = false;
                return true;
            }
            finally
            {
                if (regRes != 0 && enc != 0) _bridge.UnregisterResource(enc, regRes);
                if (bsBuf != 0 && enc != 0) _bridge.DestroyBitstreamBuffer(enc, bsBuf);
                if (enc != 0) _bridge.DestroyEncoder(enc);
                if (ownsNv12Ptr && nv12Ptr != 0UL && ctx.DriverApi is not null)
                {
                    lock (ctx.SyncLock)
                    {
                        if (ctx.MakeCurrent()) _ = ctx.DriverApi.CuMemFree(nv12Ptr);
                    }
                }
                if (ownsCtx) ctx.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded)
    {
        encoded = default;
        if (Volatile.Read(ref _disposed) != 0 || !_configured || _eosSent) return false;
        if (!YuvPixelConverter.IsSupportedPackedFormat(format)) return false;

        lock (_sync)
        {
            if (_disposed != 0 || !_configured || _eosSent || _context is null || _nv12HostScratch is null)
                return false;

            int yBytes = checked((int)_nv12Pitch * _height);
            int uvHeight = (_height + 1) >> 1;
            int uvBytes = checked((int)_nv12Pitch * uvHeight);
            var srcInfo = new PixmapInfo(_width, _height, format, AlphaType.Opaque, ColorSpace.Srgb);

            if (!YuvPixelConverter.TryConvertPackedToYuv420Into(
                    pixels, in srcInfo, rowBytes,
                    _nv12HostScratch.AsSpan(0, yBytes), (int)_nv12Pitch,
                    _nv12HostScratch.AsSpan(yBytes, uvBytes), (int)_nv12Pitch,
                    Span<byte>.Empty, 0,
                    YuvPixelFormat.Nv12, _colorMatrix))
            {
                return false;
            }

            if (_context.DriverApi is not null)
            {
                lock (_context.SyncLock)
                {
                    if (!_context.MakeCurrent()) return false;
                    fixed (byte* pNv12 = _nv12HostScratch)
                    {
                        if (_context.DriverApi.CuMemcpyHtoD(_nv12DevPtr, pNv12, (nuint)_nv12HostScratch.Length) != CudaVideoDriverApi.CudaSuccess)
                            return false;
                    }
                }
            }

            if (!_bridge.MapInputResource(_encoder, _registeredResource, out nint mappedPtr, out uint mappedFmt))
                return false;

            try
            {
                NvEncPicParams pic = default;
                pic.Version = NvencConstants.PicParamsVer;
                pic.InputWidth = (uint)_width;
                pic.InputHeight = (uint)_height;
                pic.InputPitch = _nv12Pitch;
                pic.InputBuffer = mappedPtr;
                pic.OutputBitstream = _bitstreamBuffer;
                pic.BufferFmt = mappedFmt != 0u ? mappedFmt : NvencConstants.BufferFormatNv12;
                pic.PictureStruct = NvencConstants.PicStructFrame;
                pic.FrameIdx = _frameIndex;
                pic.InputTimeStamp = unchecked((ulong)pts);
                if (forceKeyFrame || _frameIndex == 0u)
                    pic.EncodePicFlags = NvencConstants.PicFlagForceIdr | NvencConstants.PicFlagOutputSpsPps;

                int status = _bridge.EncodePicture(_encoder, ref pic);
                if (status == NvencConstants.StatusNeedMoreInput)
                {
                    _frameIndex++;
                    _pendingOutputFrames++;
                    return false;
                }
                if (status != NvencConstants.StatusSuccess) return false;

                _frameIndex++;
                if (!TryLockAndPackage(pts, out encoded)) return false;
                if (_pendingOutputFrames > 0) _pendingOutputFrames--;
                return true;
            }
            finally
            {
                _bridge.UnmapInputResource(_encoder, mappedPtr);
            }
        }
    }

    /// <inheritdoc />
    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        encoded = default;
        if (Volatile.Read(ref _disposed) != 0 || !_configured) return false;

        lock (_sync)
        {
            if (_disposed != 0 || !_configured || _eosSent) return false;
            _eosSent = true;

            NvEncPicParams pic = default;
            pic.Version = NvencConstants.PicParamsVer;
            pic.EncodePicFlags = NvencConstants.PicFlagEos;
            bool hasPending = _pendingOutputFrames > 0;
            if (hasPending) pic.OutputBitstream = _bitstreamBuffer;

            int status = _bridge.EncodePicture(_encoder, ref pic);
            if (status != NvencConstants.StatusSuccess || !hasPending) return false;

            _pendingOutputFrames--;
            return TryLockAndPackage(0L, out encoded);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        lock (_sync)
        {
            ReleaseResourcesLocked();
        }
        GC.SuppressFinalize(this);
    }

    private bool TryLockAndPackage(long fallbackPts, out EncodedVideoFrame encoded)
    {
        encoded = default;
        NvEncLockBitstream lockBs = default;
        lockBs.Version = NvencConstants.LockBitstreamVer;
        lockBs.OutputBitstream = _bitstreamBuffer;

        if (!_bridge.LockBitstream(_encoder, ref lockBs)) return false;
        try
        {
            int size = checked((int)lockBs.BitstreamSizeInBytes);
            if (size == 0 || lockBs.BitstreamBufferPtr == null) return false;

            ReadOnlySpan<byte> annexB = new(lockBs.BitstreamBufferPtr, size);
            if (_codecConfigBytes is null)
                _codecConfigBytes = CudaVideoBitstreamHelper.TryBuildCodecConfigFromAnnexB(annexB, CodecFourCc);

            byte[] mp4Payload = CudaVideoBitstreamHelper.AnnexBToLengthPrefixed(annexB, CodecFourCc, out bool nalKey);
            bool isKey = nalKey || lockBs.PictureType is NvencConstants.PicTypeIdr or NvencConstants.PicTypeI;
            long pts = lockBs.OutputTimeStamp != 0UL ? unchecked((long)lockBs.OutputTimeStamp) : fallbackPts;
            encoded = new EncodedVideoFrame(mp4Payload, pts, pts, isKey, CodecConfiguration);
            return true;
        }
        finally
        {
            _bridge.UnlockBitstream(_encoder, _bitstreamBuffer);
        }
    }

    private void ReleaseResourcesLocked()
    {
        nint enc = _encoder;
        nint bsBuf = _bitstreamBuffer;
        nint regRes = _registeredResource;
        ulong nv12Ptr = _nv12DevPtr;
        CudaSharedVideoContext? ctx = _context;
        bool ownsCtx = _ownsContext || (_externalOrSharedCtx is null && ctx is not null);

        _encoder = 0;
        _bitstreamBuffer = 0;
        _registeredResource = 0;
        _nv12DevPtr = 0UL;
        _context = null;
        _configured = false;

        try
        {
            if (ctx is not null)
            {
                lock (ctx.SyncLock) _ = ctx.MakeCurrent();
            }
            if (enc != 0 && regRes != 0) _bridge.UnregisterResource(enc, regRes);
        }
        finally
        {
            try
            {
                if (enc != 0 && bsBuf != 0) _bridge.DestroyBitstreamBuffer(enc, bsBuf);
            }
            finally
            {
                try
                {
                    if (enc != 0) _bridge.DestroyEncoder(enc);
                }
                finally
                {
                    try
                    {
                        if (nv12Ptr != 0UL && ctx?.DriverApi is not null)
                        {
                            lock (ctx.SyncLock)
                            {
                                if (ctx.MakeCurrent()) _ = ctx.DriverApi.CuMemFree(nv12Ptr);
                            }
                        }
                    }
                    finally
                    {
                        if (ownsCtx) ctx?.Dispose();
                    }
                }
            }
        }
    }

    private static CudaHardwareVideoCodec MapCodec(string codecFourCc) => codecFourCc switch
    {
        "avc1" => CudaHardwareVideoCodec.H264,
        "hvc1" => CudaHardwareVideoCodec.Hevc,
        _ => throw new NotSupportedException($"Unsupported CUDA hardware video encoder codec: '{codecFourCc}'.")
    };
}

/// <summary>建立 <see cref="CudaHardwareVideoEncoder"/> 之工廠類別。</summary>
public sealed class CudaHardwareVideoEncoderFactory : IVideoFrameEncoderFactory
{
    private readonly nint _externalCudaContext;

    /// <summary>建立使用共用預設 CUDA 上下文之編碼器工廠。</summary>
    public CudaHardwareVideoEncoderFactory(string codecFourCc, nint externalCudaContext = 0)
    {
        if (codecFourCc is not ("avc1" or "hvc1"))
            throw new NotSupportedException($"Unsupported CUDA hardware video encoder codec: '{codecFourCc}'.");
        CodecFourCc = codecFourCc;
        _externalCudaContext = externalCudaContext;
    }

    /// <inheritdoc />
    public string CodecFourCc { get; }

    /// <inheritdoc />
    public bool IsHardwareAccelerated => true;

    /// <inheritdoc />
    public IVideoFrameEncoder CreateEncoder() => new CudaHardwareVideoEncoder(CodecFourCc, _externalCudaContext);
}
