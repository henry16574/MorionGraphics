using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.Video.MediaFoundationVideoInterop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// Windows Media Foundation 視訊軌解碼器（支援 <c>avc1</c> H.264、<c>hvc1</c> HEVC）。
/// 自動相容 AVCC/HVCC 長度前綴封包與 Annex-B 位元流，優先探測同步／硬體 MFT，
/// 並透過 <see cref="Nv12ColorConverter"/> 將 NV12 輸出轉為 RGBA/BGRA <see cref="RgbaImage"/> 或 <see cref="Pixmap"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsMediaFoundationVideoDecoder : IVideoTrackDecoder
{
    private const int MaxDecodePullRetries = 8;
    private const int MaxVideoDimension = 16384;

    private readonly Lock _gate = new();
    private readonly Guid _inputSubtype;

    private nint _activate;
    private nint _mft;
    private nint _eventGen;
    private nint _codecApi;
    private uint _inStreamId;
    private uint _outStreamId;
    private bool _isAsync;
    private bool _mfProvidesOutputSamples;
    private bool _hasPendingNeedInput;
    private bool _streamingStarted;
    private bool _sessionAcquired;
    private bool _configured;
    private bool _disposed;
    private bool _parameterSetsSent;

    private readonly Queue<(byte[] Buffer, int Length, int Width, int Height, int Stride)> _pendingDecodedFrames = new(4);
    private VideoTrackConfig _config;
    private byte[]? _parameterSetsAnnexB;
    private int _nalLengthSize = 4;
    private int _outputWidth;
    private int _outputHeight;
    private int _outputStride;
    private int _outputSampleBytes;

    public WindowsMediaFoundationVideoDecoder(string codecFourCc)
    {
        if (codecFourCc is not ("avc1" or "hvc1"))
            throw new NotSupportedException($"Unsupported Media Foundation video decoder codec: '{codecFourCc}'.");
        if (!TryMapCodecSubtype(codecFourCc, out _inputSubtype))
            throw new NotSupportedException($"Unsupported Media Foundation video decoder subtype: '{codecFourCc}'.");

        CodecFourCc = codecFourCc;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated { get; private set; }
    public string FriendlyName { get; private set; } = string.Empty;

    /// <summary>探測目前 Windows 主機是否存在指定 FourCC 之解碼 MFT。</summary>
    public static bool IsCodecSupported(string codecFourCc)
    {
        if (!OperatingSystem.IsWindows() || codecFourCc is not ("avc1" or "hvc1"))
            return false;
        if (!TryMapCodecSubtype(codecFourCc, out Guid subtype))
            return false;
        if (!TryAcquireMfSession())
            return false;

        try
        {
            uint flags = MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;
            var list = EnumerateMfts(MFT_CATEGORY_VIDEO_DECODER, flags, subtype, null);
            bool found = list.Count > 0;
            for (int i = 0; i < list.Count; i++)
                ComNative.ComRelease(list[i].Activate);
            return found;
        }
        finally
        {
            ReleaseMfSession();
        }
    }

    public bool TryConfigure(in VideoTrackConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleaseMftResources();

            if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal))
                return false;
            if (config.Width < 0 || config.Height < 0 || config.Width > 16384 || config.Height > 16384)
                return false;

            if (!TryAcquireMfSession())
                return false;
            _sessionAcquired = true;

            try
            {
                _parameterSetsAnnexB = ExtractParameterSetsAnnexBFromCodecConfig(CodecFourCc, config.CodecConfiguration.Span, out _nalLengthSize);
                _parameterSetsSent = false;

                // System-memory IMFSample decoding works most reliably on sync SW MFTs (Microsoft H264/HEVC Decoder);
                // also allow HW MFT fallback if no sync MFT is present.
                bool ok = TryActivateAndConfigure(in config, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: false)
                       || TryActivateAndConfigure(in config, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: true);

                if (!ok)
                {
                    ReleaseMftResources();
                    return false;
                }

                _config = config;
                _configured = true;
                return true;
            }
            catch
            {
                ReleaseMftResources();
                throw;
            }
        }
    }

    private bool TryActivateAndConfigure(in VideoTrackConfig config, uint enumFlags, bool isHardware)
    {
        var candidates = EnumerateMfts(MFT_CATEGORY_VIDEO_DECODER, enumFlags, _inputSubtype, null);
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (TrySetupSingleMft(candidates[i].Activate, candidates[i].FriendlyName, in config, isHardware))
                {
                    candidates[i] = (0, candidates[i].FriendlyName);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Activate != 0)
                    ComNative.ComRelease(candidates[i].Activate);
            }
        }
    }

    private bool TrySetupSingleMft(nint activate, string friendlyName, in VideoTrackConfig config, bool isHardware)
    {
        nint mft = 0;
        nint attrs = 0;
        nint eventGen = 0;
        nint codecApi = 0;
        bool activated = false;

        try
        {
            if (ActivateObject(activate, IID_IMFTransform, out mft) < 0 || mft == 0)
                return false;
            activated = true;

            bool isAsync = false;
            if (TransformGetAttributes(mft, out attrs) >= 0 && attrs != 0)
            {
                if (AttributesGetUInt32(attrs, MF_TRANSFORM_ASYNC, out uint asyncVal) >= 0 && asyncVal != 0)
                {
                    isAsync = true;
                    if (AttributesSetUInt32(attrs, MF_TRANSFORM_ASYNC_UNLOCK, 1) < 0)
                        return false;
                }
                // Force low-latency 1-in-1-out behavior when supported (crucial for Microsoft H.264 Decoder).
                _ = AttributesSetUInt32(attrs, MF_LOW_LATENCY, 1);
            }

            if (isAsync)
            {
                if (ComNative.ComQueryInterface(mft, IID_IMFMediaEventGenerator, out eventGen) < 0 || eventGen == 0)
                    return false;
            }

            QueryStreamIds(mft, out uint inStreamId, out uint outStreamId);

            if (ComNative.ComQueryInterface(mft, IID_ICodecAPI, out codecApi) >= 0 && codecApi != 0)
            {
                if (CodecApiIsSupported(codecApi, CODECAPI_AVLowLatencyMode) == S_OK)
                    _ = CodecApiSetValue(codecApi, CODECAPI_AVLowLatencyMode, CodecVariant.FromBool(true));
            }

            if (!TrySetDecoderInputType(mft, inStreamId, in config))
                return false;

            if (!TrySelectNv12OutputType(mft, outStreamId, config.Width, config.Height))
                return false;

            bool providesSamples = false;
            int outputSampleBytes = _outputSampleBytes;
            if (TransformGetOutputStreamInfo(mft, outStreamId, out MftOutputStreamInfo outInfo) >= 0)
            {
                providesSamples = (outInfo.Flags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                if (outInfo.Size > 0 && outInfo.Size <= int.MaxValue)
                    outputSampleBytes = Math.Max(outputSampleBytes, (int)outInfo.Size);
            }

            if (TransformProcessMessage(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0) < 0)
                return false;
            _ = TransformProcessMessage(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

            _activate = activate;
            _mft = mft;
            _eventGen = eventGen;
            _codecApi = codecApi;
            _inStreamId = inStreamId;
            _outStreamId = outStreamId;
            _isAsync = isAsync;
            _mfProvidesOutputSamples = providesSamples;
            _outputSampleBytes = outputSampleBytes;
            _hasPendingNeedInput = false;
            _streamingStarted = true;
            IsHardwareAccelerated = isHardware;
            FriendlyName = friendlyName;

            mft = eventGen = codecApi = 0;
            return true;
        }
        finally
        {
            if (codecApi != 0) ComNative.ComRelease(codecApi);
            if (eventGen != 0) ComNative.ComRelease(eventGen);
            if (attrs != 0) ComNative.ComRelease(attrs);
            if (mft != 0) ComNative.ComRelease(mft);
            if (activated && _mft == 0)
            {
                _outputWidth = 0;
                _outputHeight = 0;
                _outputStride = 0;
                _outputSampleBytes = 0;
                _mfProvidesOutputSamples = false;
                _hasPendingNeedInput = false;
                _ = ShutdownActivateObject(activate);
            }
        }
    }

    private bool TrySetDecoderInputType(nint mft, uint inStreamId, in VideoTrackConfig config)
    {
        if (MFCreateMediaType(out nint inType) < 0 || inType == 0)
            return false;
        try
        {
            _ = AttributesSetGuid(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            _ = AttributesSetGuid(inType, MF_MT_SUBTYPE, _inputSubtype);
            _ = AttributesSetUInt32(inType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            if (config.Width > 0 && config.Height > 0)
                _ = AttributesSetUInt64(inType, MF_MT_FRAME_SIZE, PackTwoUInt32((uint)config.Width, (uint)config.Height));
            if (_parameterSetsAnnexB is not null && _parameterSetsAnnexB.Length > 0)
                _ = AttributesSetBlob(inType, MF_MT_MPEG_SEQUENCE_HEADER, _parameterSetsAnnexB);
            return TransformSetInputType(mft, inStreamId, inType, 0) >= 0;
        }
        finally
        {
            ComNative.ComRelease(inType);
        }
    }

    private bool TrySelectNv12OutputType(nint mft, uint outStreamId, int fallbackWidth, int fallbackHeight)
    {
        for (uint idx = 0; idx < 32; idx++)
        {
            int hr = TransformGetOutputAvailableType(mft, outStreamId, idx, out nint outType);
            if (hr < 0 || outType == 0) break;
            try
            {
                if (AttributesGetGuid(outType, MF_MT_SUBTYPE, out Guid subtype) >= 0 && subtype == MFVideoFormat_NV12)
                {
                    if (TransformSetOutputType(mft, outStreamId, outType, 0) >= 0)
                    {
                        UpdateOutputGeometry(outType, fallbackWidth, fallbackHeight);
                        return true;
                    }
                }
            }
            finally
            {
                ComNative.ComRelease(outType);
            }
        }
        return false;
    }

    private void UpdateOutputGeometry(nint outType, int fallbackWidth, int fallbackHeight)
    {
        if (AttributesGetUInt64(outType, MF_MT_FRAME_SIZE, out ulong fs) >= 0)
        {
            UnpackTwoUInt32(fs, out uint w, out uint h);
            if (w > 0 && h > 0 && w <= MaxVideoDimension && h <= MaxVideoDimension)
            {
                _outputWidth = (int)w;
                _outputHeight = (int)h;
            }
        }
        if (_outputWidth <= 0) _outputWidth = fallbackWidth;
        if (_outputHeight <= 0) _outputHeight = fallbackHeight;

        if (AttributesGetUInt32(outType, MF_MT_DEFAULT_STRIDE, out uint strideU) >= 0 && strideU > 0)
        {
            int signedStride = unchecked((int)strideU);
            _outputStride = signedStride == int.MinValue
                ? _outputWidth
                : (signedStride < 0 ? -signedStride : signedStride);
        }
        else
        {
            _outputStride = _outputWidth;
        }

        long alignedH = (_outputHeight + 1) & ~1;
        long minBytesLong = (long)_outputStride * alignedH * 3 / 2;
        if (minBytesLong > 0 && minBytesLong <= int.MaxValue && _outputSampleBytes < (int)minBytesLong)
            _outputSampleBytes = (int)minBytesLong;
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        frame = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_configured || _mft == 0 || packetBytes.IsEmpty)
                return false;

            if (!SubmitPacket(packetBytes))
                return false;

            if (!TryPullDecodedNv12(out byte[]? nv12, out int nv12Len, out int width, out int height, out int stride))
                return false;

            try
            {
                int dispW = _config.Width > 0 ? Math.Min(_config.Width, width) : width;
                int dispH = _config.Height > 0 ? Math.Min(_config.Height, height) : height;
                long byteCount = (long)dispW * dispH * 4;
                if (dispW <= 0 || dispH <= 0 || byteCount > int.MaxValue)
                    return false;
                if (!TryComputeNv12Slices(nv12.AsSpan(0, nv12Len), stride, height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan))
                    return false;

                byte[] rgba = GC.AllocateUninitializedArray<byte>((int)byteCount);
                if (!Nv12ColorConverter.ConvertNv12ToPacked(
                        ySpan, stride,
                        uvSpan, stride,
                        dispW, dispH,
                        rgba, dispW * 4, PixelFormat.Rgba8888,
                        bt709: _config.HasColorInfo && _config.MatrixCoefficients == 1,
                        fullRange: _config.HasColorInfo && _config.FullRange))
                {
                    return false;
                }

                frame = new RgbaImage(dispW, dispH, rgba, hasNonOpaqueAlpha: false);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(nv12);
            }
        }
    }

    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_configured || _mft == 0 || packetBytes.IsEmpty)
                return false;

            if (!SubmitPacket(packetBytes))
                return false;

            return TryPullDecodedInto(
                destination.RgbaPixels, destination.Width, destination.Height,
                destination.Width * 4, PixelFormat.Rgba8888);
        }
    }

    public bool TryDecodeFramePixmap(ReadOnlySpan<byte> packetBytes, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? frame)
    {
        frame = null;
        PixelFormat fmt = targetFormat ?? PixelFormat.Rgba8888;
        if (!Nv12ColorConverter.IsSupportedFormat(fmt))
        {
            if (!TryDecodeFrame(packetBytes, out RgbaImage? rgba) || rgba is null)
                return false;
            Pixmap basePm = Pixmap.FromRgbaImage(rgba);
            frame = basePm.ConvertTo(basePm.Info with { Format = fmt });
            return true;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_configured || _mft == 0 || packetBytes.IsEmpty)
                return false;

            if (!SubmitPacket(packetBytes))
                return false;

            if (!TryPullDecodedNv12(out byte[]? nv12, out int nv12Len, out int width, out int height, out int stride))
                return false;

            try
            {
                int dispW = _config.Width > 0 ? Math.Min(_config.Width, width) : width;
                int dispH = _config.Height > 0 ? Math.Min(_config.Height, height) : height;
                int bpp = Nv12ColorConverter.GetBytesPerPixel(fmt);
                long rowBytesLong = (long)dispW * bpp;
                long totalBytesLong = rowBytesLong * dispH;
                if (dispW <= 0 || dispH <= 0 || rowBytesLong > int.MaxValue || totalBytesLong > int.MaxValue)
                    return false;
                if (!TryComputeNv12Slices(nv12.AsSpan(0, nv12Len), stride, height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan))
                    return false;

                int rowBytes = (int)rowBytesLong;
                byte[] dst = GC.AllocateUninitializedArray<byte>((int)totalBytesLong);
                if (!Nv12ColorConverter.ConvertNv12ToPacked(
                        ySpan, stride,
                        uvSpan, stride,
                        dispW, dispH,
                        dst, rowBytes, fmt,
                        bt709: _config.HasColorInfo && _config.MatrixCoefficients == 1,
                        fullRange: _config.HasColorInfo && _config.FullRange))
                {
                    return false;
                }

                frame = new Pixmap(new PixmapInfo(dispW, dispH, fmt, AlphaType.Opaque), dst, rowBytes);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(nv12);
            }
        }
    }

    internal static bool TryComputeNv12Slices(
        byte[] nv12, int stride, int height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan)
    {
        if (nv12 is null)
        {
            ySpan = default;
            uvSpan = default;
            return false;
        }
        return TryComputeNv12Slices(nv12.AsSpan(), stride, height, out ySpan, out uvSpan);
    }

    internal static bool TryComputeNv12Slices(
        ReadOnlySpan<byte> nv12, int stride, int height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan)
    {
        ySpan = default;
        uvSpan = default;
        if (nv12.IsEmpty || stride <= 0 || height <= 0)
            return false;

        long alignedHeight = (height + 1) & ~1;
        long yPlaneBytes = (long)stride * alignedHeight;
        if (yPlaneBytes > nv12.Length)
            yPlaneBytes = (long)stride * height;
        if (yPlaneBytes <= 0 || yPlaneBytes >= nv12.Length)
            return false;

        long uvHeight = (height + 1) >> 1;
        long minUvBytes = (long)stride * uvHeight;
        if (nv12.Length - yPlaneBytes < minUvBytes)
            return false;

        int yLen = (int)yPlaneBytes;
        ySpan = nv12.Slice(0, yLen);
        uvSpan = nv12.Slice(yLen);
        return true;
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    public void Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_configured || _mft == 0) return;
            _ = TransformProcessMessage(_mft, MFT_MESSAGE_COMMAND_FLUSH, 0);
            _parameterSetsSent = false;
            _hasPendingNeedInput = false;
            ReturnPendingPooledBuffers();
        }
    }

    private bool SubmitPacket(ReadOnlySpan<byte> packetBytes)
    {
        bool sendPrefix = !_parameterSetsSent && _parameterSetsAnnexB is { Length: > 0 };
        ReadOnlySpan<byte> prefix = sendPrefix ? _parameterSetsAnnexB : ReadOnlySpan<byte>.Empty;

        if (!TryComputeLengthPrefixedAnnexBLength(packetBytes, _nalLengthSize, prefix, out int annexBLen) || annexBLen <= 0)
            return false;

        nint sample = 0;
        nint buffer = 0;
        try
        {
            if (MFCreateMemoryBuffer((uint)annexBLen, out buffer) < 0 || buffer == 0)
                return false;
            if (BufferLock(buffer, out byte* pDst, out uint maxLen, out _) < 0)
                return false;
            bool wrote;
            try
            {
                if (maxLen < (uint)annexBLen)
                    return false;
                wrote = TryLengthPrefixedToAnnexBInto(packetBytes, _nalLengthSize, prefix, new Span<byte>(pDst, annexBLen), out int written)
                        && written == annexBLen;
            }
            finally
            {
                _ = BufferUnlock(buffer);
            }
            if (!wrote)
                return false;
            if (BufferSetCurrentLength(buffer, (uint)annexBLen) < 0)
                return false;
            if (MFCreateSample(out sample) < 0 || sample == 0)
                return false;
            if (SampleAddBuffer(sample, buffer) < 0)
                return false;

            if (_isAsync && _eventGen != 0 && !_hasPendingNeedInput)
            {
                if (!PumpAsyncEventsUntilNeedInput())
                    return false;
            }
            _hasPendingNeedInput = false;

            if (TransformProcessInput(_mft, _inStreamId, sample, 0) < 0)
                return false;

            if (sendPrefix)
                _parameterSetsSent = true;
            return true;
        }
        finally
        {
            if (sample != 0) ComNative.ComRelease(sample);
            if (buffer != 0) ComNative.ComRelease(buffer);
        }
    }

    private bool PumpAsyncEventsUntilNeedInput()
    {
        while (true)
        {
            int hr = EventGeneratorGetEvent(_eventGen, 0, out nint ev);
            if (hr < 0 || ev == 0)
                return false;
            try
            {
                if (EventGetType(ev, out uint evType) < 0)
                    return false;
                if (EventGetStatus(ev, out int evStatus) >= 0 && evStatus < 0)
                    return false;

                if (evType == METransformNeedInput)
                    return true;
                if (evType == METransformHaveOutput)
                {
                    if (TryPullSingleOutputCore(
                            directConvert: false, default, 0, 0, PixelFormat.Rgba8888, 0,
                            out byte[]? nv12, out int nv12Len, out int w, out int h, out int s)
                        && nv12 is not null)
                    {
                        _pendingDecodedFrames.Enqueue((nv12, nv12Len, w, h, s));
                    }
                }
                else if (evType == METransformDrainComplete)
                {
                    return false;
                }
            }
            finally
            {
                ComNative.ComRelease(ev);
            }
        }
    }

    private bool TryPullDecodedInto(Span<byte> destination, int dstWidth, int dstHeight, int dstRowBytes, PixelFormat format)
    {
        if (_pendingDecodedFrames.Count > 0)
        {
            var (nv12, nv12Len, width, height, stride) = _pendingDecodedFrames.Dequeue();
            try
            {
                int dispW = _config.Width > 0 ? Math.Min(_config.Width, width) : width;
                int dispH = _config.Height > 0 ? Math.Min(_config.Height, height) : height;
                if (dstWidth != dispW || dstHeight != dispH)
                    return false;
                if (!TryComputeNv12Slices(nv12.AsSpan(0, nv12Len), stride, height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan))
                    return false;
                return Nv12ColorConverter.ConvertNv12ToPacked(
                    ySpan, stride, uvSpan, stride, dispW, dispH, destination, dstRowBytes, format,
                    bt709: _config.HasColorInfo && _config.MatrixCoefficients == 1,
                    fullRange: _config.HasColorInfo && _config.FullRange);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(nv12);
            }
        }

        for (int attempt = 0; attempt < MaxDecodePullRetries; attempt++)
        {
            if (!PollAsyncEventForOutput(out bool abort))
                return false;
            if (abort)
                continue;

            if (TryPullSingleOutputCore(
                    directConvert: true, destination, dstWidth, dstHeight, format, dstRowBytes,
                    out _, out _, out _, out _, out _))
            {
                return true;
            }
        }
        return false;
    }

    private bool TryPullDecodedNv12(
        [NotNullWhen(true)] out byte[]? nv12, out int nv12Len, out int width, out int height, out int stride)
    {
        if (_pendingDecodedFrames.Count > 0)
        {
            (nv12, nv12Len, width, height, stride) = _pendingDecodedFrames.Dequeue();
            return true;
        }

        nv12 = null;
        nv12Len = 0;
        width = _outputWidth;
        height = _outputHeight;
        stride = _outputStride;

        for (int attempt = 0; attempt < MaxDecodePullRetries; attempt++)
        {
            if (!PollAsyncEventForOutput(out bool abort))
                return false;
            if (abort)
                continue;

            if (TryPullSingleOutputCore(
                    directConvert: false, default, 0, 0, PixelFormat.Rgba8888, 0,
                    out nv12, out nv12Len, out width, out height, out stride) && nv12 is not null)
            {
                return true;
            }
        }
        return false;
    }

    private bool PollAsyncEventForOutput(out bool skipPull)
    {
        skipPull = false;
        if (!_isAsync || _eventGen == 0)
            return true;

        int evHr = EventGeneratorGetEvent(_eventGen, MF_EVENT_FLAG_NO_WAIT, out nint ev);
        if (evHr < 0 || ev == 0)
            return true;

        try
        {
            if (EventGetStatus(ev, out int evStatus) >= 0 && evStatus < 0)
                return false;
            if (EventGetType(ev, out uint evType) >= 0)
            {
                if (evType == METransformNeedInput)
                {
                    _hasPendingNeedInput = true;
                    skipPull = true;
                }
                else if (evType != METransformHaveOutput)
                {
                    skipPull = true;
                }
            }
            return true;
        }
        finally
        {
            ComNative.ComRelease(ev);
        }
    }

    private bool TryPullSingleOutputCore(
        bool directConvert,
        Span<byte> directDst,
        int directDstW,
        int directDstH,
        PixelFormat directFormat,
        int directDstRowBytes,
        out byte[]? nv12,
        out int nv12Len,
        out int width,
        out int height,
        out int stride)
    {
        nv12 = null;
        nv12Len = 0;
        width = _outputWidth;
        height = _outputHeight;
        stride = _outputStride;

        for (int retry = 0; retry < MaxDecodePullRetries; retry++)
        {
            nint callerSample = 0;
            nint callerBuffer = 0;
            try
            {
                MftOutputDataBuffer outBuf = new() { StreamId = _outStreamId };
                if (!_mfProvidesOutputSamples)
                {
                    long estBytes = (long)_outputWidth * ((_outputHeight + 1) & ~1) * 3 / 2;
                    long capLong = Math.Max(_outputSampleBytes, Math.Max(1L, estBytes));
                    if (capLong > int.MaxValue)
                        return false;
                    uint cap = (uint)capLong;
                    if (MFCreateMemoryBuffer(cap, out callerBuffer) < 0 || callerBuffer == 0)
                        return false;
                    if (MFCreateSample(out callerSample) < 0 || callerSample == 0)
                        return false;
                    if (SampleAddBuffer(callerSample, callerBuffer) < 0)
                        return false;
                    outBuf.Sample = callerSample;
                }

                int hr = TransformProcessOutput(_mft, 0, 1, &outBuf, out _);
                if (outBuf.Events != 0)
                    ComNative.ComRelease(outBuf.Events);

                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (_mfProvidesOutputSamples && outBuf.Sample != 0)
                        ComNative.ComRelease(outBuf.Sample);
                    if (!TrySelectNv12OutputType(_mft, _outStreamId, _config.Width, _config.Height))
                        return false;
                    if (TransformGetOutputStreamInfo(_mft, _outStreamId, out MftOutputStreamInfo streamInfo) >= 0)
                    {
                        _mfProvidesOutputSamples = (streamInfo.Flags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                        if (streamInfo.Size > 0 && streamInfo.Size <= int.MaxValue)
                            _outputSampleBytes = Math.Max(_outputSampleBytes, (int)streamInfo.Size);
                    }
                    continue;
                }

                if (hr < 0 || outBuf.Sample == 0)
                {
                    if (_mfProvidesOutputSamples && outBuf.Sample != 0)
                        ComNative.ComRelease(outBuf.Sample);
                    return false;
                }

                nint produced = outBuf.Sample;
                bool ok = false;
                try
                {
                    if (SampleConvertToContiguousBuffer(produced, out nint buf) < 0 || buf == 0)
                        return false;
                    try
                    {
                        if (BufferLock(buf, out byte* pSrc, out _, out uint curLen) < 0)
                            return false;
                        try
                        {
                            if (curLen == 0 || curLen > int.MaxValue)
                                return false;

                            width = _outputWidth > 0 ? _outputWidth : _config.Width;
                            height = _outputHeight > 0 ? _outputHeight : _config.Height;
                            stride = _outputStride > 0 ? _outputStride : width;
                            if (width <= 0 || height <= 0)
                                return false;

                            ReadOnlySpan<byte> srcSpan = new(pSrc, (int)curLen);
                            if (directConvert)
                            {
                                int dispW = _config.Width > 0 ? Math.Min(_config.Width, width) : width;
                                int dispH = _config.Height > 0 ? Math.Min(_config.Height, height) : height;
                                if (directDstW != dispW || directDstH != dispH)
                                    return false;
                                if (!TryComputeNv12Slices(srcSpan, stride, height, out ReadOnlySpan<byte> ySpan, out ReadOnlySpan<byte> uvSpan))
                                    return false;
                                ok = Nv12ColorConverter.ConvertNv12ToPacked(
                                    ySpan, stride, uvSpan, stride, dispW, dispH,
                                    directDst, directDstRowBytes, directFormat,
                                    bt709: _config.HasColorInfo && _config.MatrixCoefficients == 1,
                                    fullRange: _config.HasColorInfo && _config.FullRange);
                            }
                            else
                            {
                                byte[] rented = ArrayPool<byte>.Shared.Rent((int)curLen);
                                srcSpan.CopyTo(rented);
                                nv12 = rented;
                                nv12Len = (int)curLen;
                                ok = true;
                            }
                        }
                        finally
                        {
                            _ = BufferUnlock(buf);
                        }
                    }
                    finally
                    {
                        ComNative.ComRelease(buf);
                    }
                }
                finally
                {
                    if (_mfProvidesOutputSamples)
                        ComNative.ComRelease(produced);
                }

                return ok;
            }
            finally
            {
                if (callerSample != 0) ComNative.ComRelease(callerSample);
                if (callerBuffer != 0) ComNative.ComRelease(callerBuffer);
            }
        }
        return false;
    }

    private void ReturnPendingPooledBuffers()
    {
        while (_pendingDecodedFrames.Count > 0)
        {
            var entry = _pendingDecodedFrames.Dequeue();
            ArrayPool<byte>.Shared.Return(entry.Buffer);
        }
    }

    private void ReleaseMftResources()
    {
        try
        {
            if (_streamingStarted && _mft != 0)
            {
                _streamingStarted = false;
                _ = TransformProcessMessage(_mft, MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            }
        }
        finally
        {
            if (_codecApi != 0) { ComNative.ComRelease(_codecApi); _codecApi = 0; }
            if (_eventGen != 0) { ComNative.ComRelease(_eventGen); _eventGen = 0; }
            if (_mft != 0) { ComNative.ComRelease(_mft); _mft = 0; }
            if (_activate != 0)
            {
                _ = ShutdownActivateObject(_activate);
                ComNative.ComRelease(_activate);
                _activate = 0;
            }
            if (_sessionAcquired)
            {
                _sessionAcquired = false;
                ReleaseMfSession();
            }
        }

        _configured = false;
        _isAsync = false;
        _mfProvidesOutputSamples = false;
        _hasPendingNeedInput = false;
        ReturnPendingPooledBuffers();
        _parameterSetsSent = false;
        _parameterSetsAnnexB = null;
        _outputWidth = 0;
        _outputHeight = 0;
        _outputStride = 0;
        _outputSampleBytes = 0;
        IsHardwareAccelerated = false;
        FriendlyName = string.Empty;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseMftResources();
        }
    }
}

/// <summary>建立 <see cref="WindowsMediaFoundationVideoDecoder"/> 之工廠實作。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMediaFoundationVideoDecoderFactory : IVideoTrackDecoderFactory
{
    public WindowsMediaFoundationVideoDecoderFactory(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", nameof(codecFourCc));
        CodecFourCc = codecFourCc;
    }

    public string CodecFourCc { get; }
    public IVideoTrackDecoder CreateDecoder() => new WindowsMediaFoundationVideoDecoder(CodecFourCc);
}
