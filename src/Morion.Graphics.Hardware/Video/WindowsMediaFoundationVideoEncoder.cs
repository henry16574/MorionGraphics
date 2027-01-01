using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.Video.MediaFoundationVideoInterop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// Windows Media Foundation 視訊影格編碼器（支援 <c>avc1</c> H.264、<c>hvc1</c> HEVC、<c>av01</c> AV1）。
/// 優先探測硬體加速 MFT（如 NVENC / QSV / AMF，支援非同步事件迴圈與 <c>MF_TRANSFORM_ASYNC_UNLOCK</c>），
/// 若不可用則退回同步軟體 MFT，並誠實回報 <see cref="IsHardwareAccelerated"/>。
/// 自動萃取 <c>avcC</c>/<c>hvcC</c>/<c>av1C</c> 並將 Annex-B 位元流轉為 MP4 相容之 4 位元組長度前綴（AVCC/HVCC）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsMediaFoundationVideoEncoder : IVideoFrameEncoder
{
    private const int MaxSyncOutputRetries = 8;

    private readonly Lock _gate = new();
    private readonly Guid _outputSubtype;
    private readonly Queue<EncodedVideoFrame> _readyOutputs = new(8);

    private nint _activate;
    private nint _mft;
    private nint _eventGen;
    private nint _codecApi;
    private uint _inStreamId;
    private uint _outStreamId;
    private bool _isAsync;
    private bool _mfProvidesOutputSamples;
    private bool _hasPendingNeedInput;
    private bool _drainStarted;
    private bool _streamingStarted;
    private bool _sessionAcquired;
    private bool _configured;
    private bool _disposed;

    private VideoEncodeConfig _config;
    private int _nv12Width;
    private int _nv12Height;
    private long _frameDurationHns = 333_333;
    private long _frameIndex;
    private byte[]? _nv12Scratch;
    private byte[]? _codecConfigBytes;
    private uint _outputSampleSize;

    public WindowsMediaFoundationVideoEncoder(string codecFourCc)
    {
        if (!TryMapCodecSubtype(codecFourCc, out _outputSubtype))
            throw new NotSupportedException($"Unsupported Media Foundation video encoder codec: '{codecFourCc}'.");

        CodecFourCc = codecFourCc;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated { get; private set; }
    public string FriendlyName { get; private set; } = string.Empty;
    public ReadOnlyMemory<byte> CodecConfiguration => _codecConfigBytes ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>探測目前 Windows 主機上是否存在指定 FourCC 之硬體編碼 MFT。</summary>
    public static bool IsHardwareSupported(string codecFourCc)
    {
        if (!OperatingSystem.IsWindows() || !TryMapCodecSubtype(codecFourCc, out Guid subtype))
            return false;

        if (!TryAcquireMfSession())
            return false;

        try
        {
            var list = EnumerateMfts(
                MFT_CATEGORY_VIDEO_ENCODER,
                MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                MFVideoFormat_NV12,
                subtype);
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

    /// <summary>探測目前 Windows 主機上是否存在指定 FourCC 之任何（硬體或軟體）編碼 MFT。</summary>
    public static bool IsCodecSupported(string codecFourCc)
    {
        if (!OperatingSystem.IsWindows() || !TryMapCodecSubtype(codecFourCc, out Guid subtype))
            return false;

        if (!TryAcquireMfSession())
            return false;

        try
        {
            uint flags = MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER;
            var list = EnumerateMfts(MFT_CATEGORY_VIDEO_ENCODER, flags, MFVideoFormat_NV12, subtype);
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

    public bool TryConfigure(in VideoEncodeConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleaseMftResources();

            if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal))
                return false;
            if (config.Width <= 0 || config.Height <= 0 || config.Width > 16384 || config.Height > 16384)
                return false;
            if (config.FpsNumerator <= 0 || config.FpsDenominator <= 0 || config.BitrateBps <= 0)
                return false;
            if (!Nv12ColorConverter.IsSupportedFormat(config.InputFormat))
                return false;

            if (!TryAcquireMfSession())
                return false;
            _sessionAcquired = true;

            bool success = false;
            try
            {
                if (config.PreferHardware)
                {
                    success = TryActivateAndConfigure(in config, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: true)
                           || TryActivateAndConfigure(in config, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: false)
                           || TryActivateAndConfigure(in config, MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: false);
                }
                else
                {
                    success = TryActivateAndConfigure(in config, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: false)
                           || TryActivateAndConfigure(in config, MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: false)
                           || TryActivateAndConfigure(in config, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, isHardware: true);
                }

                if (!success)
                {
                    ReleaseMftResources();
                    return false;
                }

                _config = config;
                _nv12Width = (config.Width + 1) & ~1;
                _nv12Height = (config.Height + 1) & ~1;
                _frameDurationHns = Math.Max(1L, (long)Math.Round(10_000_000.0 * config.FpsDenominator / config.FpsNumerator));
                _frameIndex = 0;
                _drainStarted = false;
                _hasPendingNeedInput = false;
                _readyOutputs.Clear();

                int nv12Bytes = _nv12Width * _nv12Height * 3 / 2;
                _nv12Scratch = new byte[nv12Bytes];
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

    private bool TryActivateAndConfigure(in VideoEncodeConfig config, uint enumFlags, bool isHardware)
    {
        var candidates = EnumerateMfts(MFT_CATEGORY_VIDEO_ENCODER, enumFlags, MFVideoFormat_NV12, _outputSubtype);
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                nint activate = candidates[i].Activate;
                string name = candidates[i].FriendlyName;
                if (TrySetupSingleMft(activate, name, in config, isHardware))
                {
                    // Take ownership of the chosen activate; release the rest in finally.
                    candidates[i] = (0, name);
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

    private bool TrySetupSingleMft(nint activate, string friendlyName, in VideoEncodeConfig config, bool isHardware)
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
                if (config.LowLatency)
                    _ = AttributesSetUInt32(attrs, MF_LOW_LATENCY, 1);
            }

            if (isAsync)
            {
                if (ComNative.ComQueryInterface(mft, IID_IMFMediaEventGenerator, out eventGen) < 0 || eventGen == 0)
                    return false;
            }

            QueryStreamIds(mft, out uint inStreamId, out uint outStreamId);

            if (ComNative.ComQueryInterface(mft, IID_ICodecAPI, out codecApi) >= 0 && codecApi != 0)
                ApplyCodecApiSettings(codecApi, in config);

            if (!TrySetEncoderOutputType(mft, outStreamId, in config))
                return false;

            if (!TrySetEncoderInputType(mft, inStreamId, in config))
                return false;

            TryReadOutputSequenceHeader(mft, outStreamId);

            bool providesSamples = false;
            uint outputSampleSize = 0;
            if (TransformGetOutputStreamInfo(mft, outStreamId, out MftOutputStreamInfo outInfo) >= 0)
            {
                providesSamples = (outInfo.Flags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                if (!providesSamples && outInfo.Size > 0)
                    outputSampleSize = Math.Max(outInfo.Size, 65536u);
            }

            int hrBegin = TransformProcessMessage(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            if (hrBegin < 0)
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
            _outputSampleSize = outputSampleSize;
            _streamingStarted = true;
            IsHardwareAccelerated = isHardware;
            FriendlyName = friendlyName;

            // Ownership moved to fields.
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
                _codecConfigBytes = null;
                _ = ShutdownActivateObject(activate);
            }
        }
    }

    private static void ApplyCodecApiSettings(nint codecApi, in VideoEncodeConfig config)
    {
        uint rcMode = config.LowLatency
            ? eAVEncCommonRateControlMode_CBR
            : eAVEncCommonRateControlMode_UnconstrainedVBR;
        if (CodecApiIsSupported(codecApi, CODECAPI_AVEncCommonRateControlMode) == S_OK)
            _ = CodecApiSetValue(codecApi, CODECAPI_AVEncCommonRateControlMode, CodecVariant.FromUInt32(rcMode));

        if (CodecApiIsSupported(codecApi, CODECAPI_AVEncCommonMeanBitRate) == S_OK)
            _ = CodecApiSetValue(codecApi, CODECAPI_AVEncCommonMeanBitRate, CodecVariant.FromUInt32((uint)config.BitrateBps));

        if (config.KeyFrameInterval > 0 && CodecApiIsSupported(codecApi, CODECAPI_AVEncMPVGOPSize) == S_OK)
            _ = CodecApiSetValue(codecApi, CODECAPI_AVEncMPVGOPSize, CodecVariant.FromUInt32((uint)config.KeyFrameInterval));

        if (config.Quality is > 0 and <= 100 && CodecApiIsSupported(codecApi, CODECAPI_AVEncCommonQuality) == S_OK)
            _ = CodecApiSetValue(codecApi, CODECAPI_AVEncCommonQuality, CodecVariant.FromUInt32((uint)config.Quality));

        if (CodecApiIsSupported(codecApi, CODECAPI_AVLowLatencyMode) == S_OK)
            _ = CodecApiSetValue(codecApi, CODECAPI_AVLowLatencyMode, CodecVariant.FromBool(config.LowLatency));
    }

    private bool TrySetEncoderOutputType(nint mft, uint outStreamId, in VideoEncodeConfig config)
    {
        if (MFCreateMediaType(out nint outType) < 0 || outType == 0)
            return false;
        try
        {
            uint encW = (uint)((config.Width + 1) & ~1);
            uint encH = (uint)((config.Height + 1) & ~1);
            _ = AttributesSetGuid(outType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            _ = AttributesSetGuid(outType, MF_MT_SUBTYPE, _outputSubtype);
            _ = AttributesSetUInt32(outType, MF_MT_AVG_BITRATE, (uint)config.BitrateBps);
            _ = AttributesSetUInt32(outType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            _ = AttributesSetUInt64(outType, MF_MT_FRAME_SIZE, PackTwoUInt32(encW, encH));
            _ = AttributesSetUInt64(outType, MF_MT_FRAME_RATE, PackTwoUInt32((uint)config.FpsNumerator, (uint)config.FpsDenominator));
            _ = AttributesSetUInt64(outType, MF_MT_PIXEL_ASPECT_RATIO, PackTwoUInt32(1, 1));
            return TransformSetOutputType(mft, outStreamId, outType, 0) >= 0;
        }
        finally
        {
            ComNative.ComRelease(outType);
        }
    }

    private static bool TrySetEncoderInputType(nint mft, uint inStreamId, in VideoEncodeConfig config)
    {
        uint encW = (uint)((config.Width + 1) & ~1);
        uint encH = (uint)((config.Height + 1) & ~1);
        ulong frameSize = PackTwoUInt32(encW, encH);
        ulong frameRate = PackTwoUInt32((uint)config.FpsNumerator, (uint)config.FpsDenominator);
        ulong par = PackTwoUInt32(1, 1);

        for (uint idx = 0; idx < 32; idx++)
        {
            int hr = TransformGetInputAvailableType(mft, inStreamId, idx, out nint candType);
            if (hr < 0 || candType == 0) break;
            try
            {
                if (AttributesGetGuid(candType, MF_MT_SUBTYPE, out Guid subtype) >= 0 && subtype == MFVideoFormat_NV12)
                {
                    _ = AttributesSetUInt32(candType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
                    _ = AttributesSetUInt64(candType, MF_MT_FRAME_SIZE, frameSize);
                    _ = AttributesSetUInt64(candType, MF_MT_FRAME_RATE, frameRate);
                    _ = AttributesSetUInt64(candType, MF_MT_PIXEL_ASPECT_RATIO, par);
                    _ = AttributesSetUInt32(candType, MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT601);
                    _ = AttributesSetUInt32(candType, MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
                    if (TransformSetInputType(mft, inStreamId, candType, 0) >= 0)
                        return true;
                }
            }
            finally
            {
                ComNative.ComRelease(candType);
            }
        }

        if (MFCreateMediaType(out nint inType) < 0 || inType == 0)
            return false;
        try
        {
            _ = AttributesSetGuid(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            _ = AttributesSetGuid(inType, MF_MT_SUBTYPE, MFVideoFormat_NV12);
            _ = AttributesSetUInt32(inType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            _ = AttributesSetUInt64(inType, MF_MT_FRAME_SIZE, frameSize);
            _ = AttributesSetUInt64(inType, MF_MT_FRAME_RATE, frameRate);
            _ = AttributesSetUInt64(inType, MF_MT_PIXEL_ASPECT_RATIO, par);
            _ = AttributesSetUInt32(inType, MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT601);
            _ = AttributesSetUInt32(inType, MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
            return TransformSetInputType(mft, inStreamId, inType, 0) >= 0;
        }
        finally
        {
            ComNative.ComRelease(inType);
        }
    }

    private void TryReadOutputSequenceHeader(nint mft, uint outStreamId)
    {
        if (TransformGetOutputCurrentType(mft, outStreamId, out nint currentOut) < 0 || currentOut == 0)
            return;
        try
        {
            byte[]? header = AttributesGetBlob(currentOut, MF_MT_MPEG_SEQUENCE_HEADER);
            if (header is not null && header.Length > 0)
                UpdateCodecConfigFromBitstream(header);
        }
        finally
        {
            ComNative.ComRelease(currentOut);
        }
    }

    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            if (!_configured || _mft == 0 || _nv12Scratch is null)
                return false;

            int ySize = _nv12Width * _nv12Height;
            Span<byte> dstY = _nv12Scratch.AsSpan(0, ySize);
            Span<byte> dstUv = _nv12Scratch.AsSpan(ySize);
            if (!Nv12ColorConverter.ConvertToNv12(
                    pixels, rowBytes, format,
                    _config.Width, _config.Height,
                    dstY, _nv12Width, dstUv, _nv12Width,
                    bt709: false, fullRange: false))
            {
                return false;
            }

            if (_nv12Width > _config.Width || _nv12Height > _config.Height)
                PadOddBorderLuma(dstY, _config.Width, _config.Height, _nv12Width, _nv12Height);

            if (forceKeyFrame && _codecApi != 0)
                _ = CodecApiSetValue(_codecApi, CODECAPI_AVEncVideoForceKeyFrame, CodecVariant.FromUInt32(1));

            if (_isAsync && !_hasPendingNeedInput)
            {
                if (!PumpAsyncEventsUntilNeedInput())
                    return false;
            }
            _hasPendingNeedInput = false;

            long hnsTime = pts >= 0 ? pts : _frameIndex * _frameDurationHns;
            if (!SubmitNv12InputSample(_nv12Scratch, hnsTime, _frameDurationHns))
                return false;
            _frameIndex++;

            if (_isAsync)
                DrainAsyncEventsNonBlocking();
            else
                DrainSyncOutputs();

            if (_readyOutputs.Count > 0)
                encoded = _readyOutputs.Dequeue();

            return true;
        }
    }

    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            if (!_configured || _mft == 0)
                return false;

            if (_readyOutputs.Count > 0)
            {
                encoded = _readyOutputs.Dequeue();
                return true;
            }

            if (!_drainStarted)
            {
                _drainStarted = true;
                _ = TransformProcessMessage(_mft, MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                _ = TransformProcessMessage(_mft, MFT_MESSAGE_COMMAND_DRAIN, 0);
            }

            if (_isAsync && _eventGen != 0)
            {
                while (_readyOutputs.Count == 0)
                {
                    if (EventGeneratorGetEvent(_eventGen, 0, out nint ev) < 0 || ev == 0)
                        break;
                    try
                    {
                        if (EventGetType(ev, out uint evType) < 0) break;
                        if (EventGetStatus(ev, out int evStatus) >= 0 && evStatus < 0) break;
                        if (evType == METransformHaveOutput)
                        {
                            _ = TryPullSingleOutput();
                        }
                        else if (evType == METransformDrainComplete)
                        {
                            break;
                        }
                    }
                    finally
                    {
                        ComNative.ComRelease(ev);
                    }
                }
            }
            else
            {
                DrainSyncOutputs();
            }

            if (_readyOutputs.Count > 0)
            {
                encoded = _readyOutputs.Dequeue();
                return true;
            }
            return false;
        }
    }

    private static void PadOddBorderLuma(Span<byte> yPlane, int width, int height, int nv12Width, int nv12Height)
    {
        if (nv12Width > width)
        {
            for (int y = 0; y < height; y++)
                yPlane[y * nv12Width + width] = yPlane[y * nv12Width + width - 1];
        }
        if (nv12Height > height)
        {
            yPlane.Slice((height - 1) * nv12Width, nv12Width).CopyTo(yPlane.Slice(height * nv12Width, nv12Width));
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
                    _ = TryPullSingleOutput();
                else if (evType == METransformDrainComplete)
                    return false;
            }
            finally
            {
                ComNative.ComRelease(ev);
            }
        }
    }

    private void DrainAsyncEventsNonBlocking()
    {
        while (true)
        {
            int hr = EventGeneratorGetEvent(_eventGen, MF_EVENT_FLAG_NO_WAIT, out nint ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE || hr < 0 || ev == 0)
                return;
            try
            {
                if (EventGetType(ev, out uint evType) < 0) return;
                if (EventGetStatus(ev, out int evStatus) >= 0 && evStatus < 0) return;
                if (evType == METransformNeedInput)
                    _hasPendingNeedInput = true;
                else if (evType == METransformHaveOutput)
                    _ = TryPullSingleOutput();
            }
            finally
            {
                ComNative.ComRelease(ev);
            }
        }
    }

    private void DrainSyncOutputs()
    {
        for (int i = 0; i < MaxSyncOutputRetries; i++)
        {
            int hr = TryPullSingleOutput();
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                break;
        }
    }

    private bool SubmitNv12InputSample(byte[] nv12Data, long sampleTimeHns, long sampleDurationHns)
    {
        nint sample = 0;
        nint buffer = 0;
        try
        {
            if (MFCreateMemoryBuffer((uint)nv12Data.Length, out buffer) < 0 || buffer == 0)
                return false;

            if (BufferLock(buffer, out byte* pDst, out uint maxLen, out _) < 0)
                return false;
            try
            {
                if (maxLen < (uint)nv12Data.Length)
                    return false;
                nv12Data.AsSpan().CopyTo(new Span<byte>(pDst, nv12Data.Length));
            }
            finally
            {
                _ = BufferUnlock(buffer);
            }

            if (BufferSetCurrentLength(buffer, (uint)nv12Data.Length) < 0)
                return false;

            if (MFCreateSample(out sample) < 0 || sample == 0)
                return false;
            if (SampleAddBuffer(sample, buffer) < 0)
                return false;

            _ = SampleSetTime(sample, sampleTimeHns);
            _ = SampleSetDuration(sample, sampleDurationHns);

            return TransformProcessInput(_mft, _inStreamId, sample, 0) >= 0;
        }
        finally
        {
            if (sample != 0) ComNative.ComRelease(sample);
            if (buffer != 0) ComNative.ComRelease(buffer);
        }
    }

    private int TryPullSingleOutput()
    {
        nint callerSample = 0;
        nint callerBuffer = 0;
        try
        {
            MftOutputDataBuffer outBuf = new() { StreamId = _outStreamId };
            if (!_mfProvidesOutputSamples)
            {
                uint cap = _outputSampleSize > 0 ? _outputSampleSize : 256 * 1024;
                if (MFCreateMemoryBuffer(cap, out callerBuffer) < 0 || callerBuffer == 0)
                    return E_POINTER;
                if (MFCreateSample(out callerSample) < 0 || callerSample == 0)
                    return E_POINTER;
                if (SampleAddBuffer(callerSample, callerBuffer) < 0)
                    return E_POINTER;
                outBuf.Sample = callerSample;
            }

            int hr = TransformProcessOutput(_mft, 0, 1, &outBuf, out _);
            if (outBuf.Events != 0)
                ComNative.ComRelease(outBuf.Events);

            if (hr < 0)
            {
                if (_mfProvidesOutputSamples && outBuf.Sample != 0)
                    ComNative.ComRelease(outBuf.Sample);
                return hr;
            }

            nint producedSample = outBuf.Sample;
            if (producedSample == 0)
                return MF_E_TRANSFORM_NEED_MORE_INPUT;

            try
            {
                ExtractAndEnqueueSample(producedSample);
            }
            finally
            {
                if (_mfProvidesOutputSamples)
                    ComNative.ComRelease(producedSample);
            }
            return S_OK;
        }
        finally
        {
            if (callerSample != 0) ComNative.ComRelease(callerSample);
            if (callerBuffer != 0) ComNative.ComRelease(callerBuffer);
        }
    }

    private void ExtractAndEnqueueSample(nint sample)
    {
        if (SampleConvertToContiguousBuffer(sample, out nint buf) < 0 || buf == 0)
            return;

        try
        {
            if (BufferLock(buf, out byte* pSrc, out _, out uint curLen) < 0)
                return;

            byte[] payload;
            bool detectedKey = false;
            try
            {
                if (curLen == 0 || curLen > int.MaxValue)
                    return;

                ReadOnlySpan<byte> srcSpan = new(pSrc, (int)curLen);
                if (_codecConfigBytes is null || _codecConfigBytes.Length == 0)
                    UpdateCodecConfigFromBitstream(srcSpan);

                if (CodecFourCc is "avc1" or "hvc1" && StartsWithAnnexBStartCode(srcSpan))
                {
                    payload = AnnexBToLengthPrefixed(srcSpan, out detectedKey, CodecFourCc);
                }
                else
                {
                    payload = GC.AllocateUninitializedArray<byte>((int)curLen);
                    srcSpan.CopyTo(payload);
                }
            }
            finally
            {
                _ = BufferUnlock(buf);
            }

            bool isKey = detectedKey || (AttributesGetUInt32(sample, MFSampleExtension_CleanPoint, out uint cleanPoint) >= 0 && cleanPoint != 0);
            _ = SampleGetTime(sample, out long sampleTime);

            _readyOutputs.Enqueue(new EncodedVideoFrame(
                Payload: payload,
                Pts: sampleTime,
                Dts: sampleTime,
                IsKeyFrame: isKey,
                CodecConfiguration: _codecConfigBytes ?? ReadOnlyMemory<byte>.Empty));
        }
        finally
        {
            ComNative.ComRelease(buf);
        }
    }

    private void UpdateCodecConfigFromBitstream(ReadOnlySpan<byte> data)
    {
        if (_codecConfigBytes is not null && _codecConfigBytes.Length > 0)
            return;

        byte[]? parsed = CodecFourCc switch
        {
            "avc1" => BuildAvcCFromAnnexB(data),
            "hvc1" => BuildHvcCFromAnnexB(data),
            "av01" => BuildAv1CFromObus(data),
            _ => null
        };
        if (parsed is not null && parsed.Length > 0)
            _codecConfigBytes = parsed;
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
        _drainStarted = false;
        _readyOutputs.Clear();
        _codecConfigBytes = null;
        _nv12Scratch = null;
        _outputSampleSize = 0;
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

/// <summary>建立 <see cref="WindowsMediaFoundationVideoEncoder"/> 之工廠實作。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMediaFoundationVideoEncoderFactory : IVideoFrameEncoderFactory
{
    public WindowsMediaFoundationVideoEncoderFactory(string codecFourCc, bool isHardwareAccelerated)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", nameof(codecFourCc));
        CodecFourCc = codecFourCc;
        IsHardwareAccelerated = isHardwareAccelerated;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated { get; }
    public IVideoFrameEncoder CreateEncoder() => new WindowsMediaFoundationVideoEncoder(CodecFourCc);
}
