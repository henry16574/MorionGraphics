using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Video;

/// <summary>
/// 串流視訊讀取器：自動偵測 IVF / MP4 / AVIS 容器，並透過 <see cref="VideoCodecRegistry"/> 解耦具體編解碼器。
/// 支援循序解碼、精確關鍵影格預熱之 <see cref="TrySeek"/> / <see cref="TrySeekToFrame"/> 與選擇性 Alpha 軌道合成。
/// </summary>
public sealed partial class VideoReader : IDisposable
{
    private readonly IVideoDemuxer _demuxer;
    private readonly IVideoTrackDecoder _decoder;
    private readonly IVideoTrackDecoder? _alphaDecoder;
    private readonly bool _ownsDemuxer;
    private readonly bool _hasTransforms;
    private readonly int _reorderDepth;
    private readonly bool _usePipeline;
    private readonly Queue<VideoPacket> _prefetchedPackets = new();
    private readonly List<VideoFrame> _reorderFrames = [];
    private readonly List<VideoPixmapFrame> _reorderPixmaps = [];
    private VideoPacket? _pendingSubmitPacket;
    private bool _prefetchEos;
    private bool _reorderEos;
    private int _deliveredFrameIndex;
    private bool _disposed;

    /// <summary>以自訂解封裝器與解碼器建立串流讀取器（適合依賴注入與單元測試）。</summary>
    public VideoReader(
        IVideoDemuxer demuxer,
        IVideoTrackDecoder decoder,
        IVideoTrackDecoder? alphaDecoder = null,
        bool ownsDemuxer = true)
    {
        _demuxer = demuxer ?? throw new ArgumentNullException(nameof(demuxer));
        _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        _alphaDecoder = alphaDecoder;
        _ownsDemuxer = ownsDemuxer;
        VideoStreamInfo info = demuxer.StreamInfo;
        _hasTransforms = info.CleanAperture is not null || info.RotationDegrees != 0 || info.MirrorAxis is not null;
        _reorderDepth = Math.Clamp(info.ReorderWindowDepth, 0, 16);
        _usePipeline = decoder.SupportsPipelinedDecoding && alphaDecoder is null && _reorderDepth == 0;
    }

    public VideoStreamInfo StreamInfo => _demuxer.StreamInfo;
    public int CurrentFrameIndex => (_usePipeline || _reorderDepth > 0) ? _deliveredFrameIndex : _demuxer.CurrentFrameIndex;

    /// <summary>自動辨識 IVF 或 ISOBMFF 容器並透過 <see cref="VideoCodecRegistry"/> 建立解碼器。</summary>
    public static bool TryOpen(
        ReadOnlyMemory<byte> containerBytes,
        [NotNullWhen(true)] out VideoReader? reader,
        out string? error)
    {
        reader = null;
        IVideoDemuxer? demuxer;
        if (IvfDemuxer.IsIvf(containerBytes.Span))
        {
            if (!IvfDemuxer.TryOpen(containerBytes, out IvfDemuxer? ivf, out error))
                return false;
            demuxer = ivf;
        }
        else if (Mp4VideoDemuxer.TryOpen(containerBytes, out Mp4VideoDemuxer? mp4, out error))
        {
            demuxer = mp4;
        }
        else
        {
            error ??= "VIDEO_UNSUPPORTED_CONTAINER: Input is neither a valid IVF nor an ISOBMFF MP4/AVIS container.";
            return false;
        }

        return TryOpenWithDemuxer(demuxer, ownsDemuxer: true, out reader, out error);
    }

    /// <summary>從可搜尋之 <see cref="Stream"/> 串流開啟 IVF 或 MP4/AVIS 視訊讀取器（支援 >2GB／>4GB 大檔）。</summary>
    public static bool TryOpen(
        Stream stream,
        [NotNullWhen(true)] out VideoReader? reader,
        out string? error,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        reader = null;
        if (!stream.CanRead || !stream.CanSeek)
        {
            error = "VIDEO_STREAM_UNSEEKABLE: Stream must be readable and seekable.";
            return false;
        }

        long startPos = stream.Position;
        Span<byte> peek = stackalloc byte[32];
        int read = 0;
        while (read < peek.Length)
        {
            int n = stream.Read(peek[read..]);
            if (n <= 0) break;
            read += n;
        }
        stream.Position = startPos;

        IVideoDemuxer? demuxer;
        if (IvfDemuxer.IsIvf(peek[..read]))
        {
            if (!StreamIvfDemuxer.TryOpen(stream, out StreamIvfDemuxer? ivf, out error, leaveOpen))
                return false;
            demuxer = ivf;
        }
        else if (StreamMp4VideoDemuxer.TryOpen(stream, out StreamMp4VideoDemuxer? mp4, out error, leaveOpen))
        {
            demuxer = mp4;
        }
        else
        {
            error ??= "VIDEO_UNSUPPORTED_CONTAINER: Stream is neither a valid IVF nor an ISOBMFF MP4/AVIS container.";
            return false;
        }

        return TryOpenWithDemuxer(demuxer, ownsDemuxer: true, out reader, out error);
    }

    /// <summary>直接以串流模式開啟磁碟上的 IVF / MP4 / AVIS 視訊檔案（支援 >2GB 大檔）。</summary>
    public static bool TryOpenFile(
        string filePath,
        [NotNullWhen(true)] out VideoReader? reader,
        out string? error)
    {
        reader = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "VIDEO_FILE_NOT_FOUND: Specified video file does not exist.";
            return false;
        }

        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!TryOpen(fs, out reader, out error, leaveOpen: false))
            {
                fs.Dispose();
                return false;
            }
            return true;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>使用指定 <see cref="IVideoDemuxer"/> 與選填之 <see cref="IVideoTrackDecoderFactory"/> 開啟串流讀取器。</summary>
    public static bool TryOpenWithDemuxer(
        IVideoDemuxer demuxer,
        bool ownsDemuxer,
        [NotNullWhen(true)] out VideoReader? reader,
        out string? error,
        IVideoTrackDecoderFactory? decoderFactory = null)
    {
        ArgumentNullException.ThrowIfNull(demuxer);
        reader = null;
        error = null;
        VideoStreamInfo info = demuxer.StreamInfo;

        var cfg = new VideoTrackConfig(
            info.CodecFourCc, info.Width, info.Height, info.CodecConfiguration,
            info.MatrixCoefficients, info.FullRange, info.HasColorInfo);

        IVideoTrackDecoder? decoder;
        if (decoderFactory is not null)
        {
            decoder = decoderFactory.CreateDecoder();
            if (!decoder.TryConfigure(in cfg))
            {
                error = $"VIDEO_CODEC_CONFIG_FAILED: Decoder '{info.CodecFourCc}' rejected track configuration.";
                decoder.Dispose();
                if (ownsDemuxer) demuxer.Dispose();
                return false;
            }
        }
        else if (!VideoCodecRegistry.IsRegistered(info.CodecFourCc))
        {
            error = $"VIDEO_CODEC_UNREGISTERED: No IVideoTrackDecoder registered for FourCC '{info.CodecFourCc}'.";
            if (ownsDemuxer) demuxer.Dispose();
            return false;
        }
        else if (!VideoCodecRegistry.TryCreateConfiguredDecoder(in cfg, out decoder))
        {
            error = $"VIDEO_CODEC_CONFIG_FAILED: Decoder '{info.CodecFourCc}' rejected track configuration.";
            if (ownsDemuxer) demuxer.Dispose();
            return false;
        }

        IVideoTrackDecoder? alphaDecoder = null;
        if (info.HasAlphaTrack)
        {
            string alphaFourCc = string.IsNullOrWhiteSpace(info.AlphaCodecFourCc) ? info.CodecFourCc : info.AlphaCodecFourCc;
            ReadOnlyMemory<byte> alphaConfigBytes = info.AlphaCodecConfiguration.Length > 0
                ? info.AlphaCodecConfiguration
                : (string.IsNullOrWhiteSpace(info.AlphaCodecFourCc) ? info.CodecConfiguration : ReadOnlyMemory<byte>.Empty);
            var alphaCfg = new VideoTrackConfig(
                alphaFourCc, info.Width, info.Height, alphaConfigBytes,
                info.MatrixCoefficients, info.FullRange, info.HasColorInfo);

            if (decoderFactory is not null && string.Equals(decoderFactory.CodecFourCc, alphaFourCc, StringComparison.Ordinal))
            {
                alphaDecoder = decoderFactory.CreateDecoder();
                if (!alphaDecoder.TryConfigure(in alphaCfg))
                {
                    alphaDecoder.Dispose();
                    alphaDecoder = null;
                }
            }
            else
            {
                VideoCodecRegistry.TryCreateConfiguredDecoder(in alphaCfg, out alphaDecoder, requireAlpha: true);
            }
        }

        reader = new VideoReader(demuxer, decoder, alphaDecoder, ownsDemuxer);
        return true;
    }

    private void FillPrefetchQueue()
    {
        int depth = Math.Max(1, _decoder.PreferredPrefetchDepth);
        while (_prefetchedPackets.Count < depth)
        {
            VideoPacket? pkt = _pendingSubmitPacket;
            if (pkt is not null)
            {
                if (!_decoder.TrySubmitPacket(pkt.Payload))
                    break;
                _pendingSubmitPacket = null;
                if (_decoder is not IVisibilityReportingVideoTrackDecoder pvr || pvr.LastSubmitProducedVisibleFrame) _prefetchedPackets.Enqueue(pkt);
                continue;
            }
            if (_prefetchEos) break;
            if (!_demuxer.TryReadNextPacket(out pkt) || pkt is null)
            {
                _prefetchEos = true;
                break;
            }
            if (!_decoder.TrySubmitPacket(pkt.Payload))
            {
                _pendingSubmitPacket = pkt;
                break;
            }
            if (_decoder is not IVisibilityReportingVideoTrackDecoder vr || vr.LastSubmitProducedVisibleFrame) _prefetchedPackets.Enqueue(pkt);
        }
    }

    private bool DecodeSingleSyncFrame([NotNullWhen(true)] out VideoFrame? decodedFrame)
    {
        decodedFrame = null;
        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null)
            return false;
        if (!_decoder.TryDecodeFrame(pkt.Payload.Span, out RgbaImage? img))
            return false;
        if (_alphaDecoder is not null && !pkt.AlphaPayload.IsEmpty)
            _alphaDecoder.TryDecodeAlphaPlane(pkt.AlphaPayload.Span, img, StreamInfo.FullRange);
        if (_hasTransforms)
        {
            VideoStreamInfo info = StreamInfo;
            img = IsoBmffGridHelper.ApplyPostTransforms(img, info.CleanAperture, info.RotationDegrees, info.MirrorAxis);
        }
        decodedFrame = new VideoFrame(img, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }

    private bool TryReadReorderedFrame([NotNullWhen(true)] out VideoFrame? frame)
    {
        while (_pendingReorderSkip > 0)
        {
            _pendingReorderSkip--;
            if (!TryReadReorderedFrameCore(out _))
            {
                frame = null;
                return false;
            }
        }
        return TryReadReorderedFrameCore(out frame);
    }

    private bool TryReadReorderedFrameCore([NotNullWhen(true)] out VideoFrame? frame)
    {
        while (!_reorderEos && _reorderFrames.Count <= _reorderDepth)
        {
            if (!DecodeSingleSyncFrame(out VideoFrame? next) || next is null)
            {
                _reorderEos = true;
                break;
            }
            _reorderFrames.Add(next);
        }
        if (_reorderFrames.Count == 0)
        {
            frame = null;
            return false;
        }
        int bestIdx = 0;
        for (int i = 1; i < _reorderFrames.Count; i++)
        {
            if (_reorderFrames[i].Pts < _reorderFrames[bestIdx].Pts ||
                (_reorderFrames[i].Pts == _reorderFrames[bestIdx].Pts && _reorderFrames[i].FrameIndex < _reorderFrames[bestIdx].FrameIndex))
            {
                bestIdx = i;
            }
        }
        VideoFrame chosen = _reorderFrames[bestIdx];
        _reorderFrames.RemoveAt(bestIdx);
        int displayIdx = _deliveredFrameIndex++;
        frame = chosen with { FrameIndex = displayIdx };
        return true;
    }

    /// <summary>解碼並讀取下一個影格；若到達結尾或解碼失敗則回傳 <c>false</c>。</summary>
    public bool TryReadNextFrame([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (_reorderDepth > 0)
            return TryReadReorderedFrame(out frame);

        if (_usePipeline)
        {
            FillPrefetchQueue();
            if (_prefetchedPackets.Count == 0) return false;
            VideoPacket ppkt = _prefetchedPackets.Dequeue();
            if (!_decoder.TryReceiveFrame(out RgbaImage? pimg)) return false;
            if (_hasTransforms)
            {
                VideoStreamInfo info = StreamInfo;
                pimg = IsoBmffGridHelper.ApplyPostTransforms(pimg, info.CleanAperture, info.RotationDegrees, info.MirrorAxis);
            }
            int outIdx = _deliveredFrameIndex++;
            frame = new VideoFrame(pimg, ppkt.Pts, ppkt.Duration, outIdx, ppkt.IsKeyFrame);
            return true;
        }

        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null)
            return false;

        if (!_decoder.TryDecodeFrame(pkt.Payload.Span, out RgbaImage? img))
            return false;

        if (_alphaDecoder is not null && !pkt.AlphaPayload.IsEmpty)
            _alphaDecoder.TryDecodeAlphaPlane(pkt.AlphaPayload.Span, img, StreamInfo.FullRange);

        if (_hasTransforms)
        {
            VideoStreamInfo info = StreamInfo;
            img = IsoBmffGridHelper.ApplyPostTransforms(img, info.CleanAperture, info.RotationDegrees, info.MirrorAxis);
        }

        frame = new VideoFrame(img, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }

    /// <summary>
    /// 解碼並讀取下一個影格為高位深／指定格式 <see cref="Pixmap"/>（保留 AV1 / HEVC 10/12-bit 精度）。
    /// </summary>
    public bool TryReadNextFramePixmap([NotNullWhen(true)] out VideoPixmapFrame? frame, PixelFormat? targetFormat = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (_reorderDepth > 0)
            return TryReadReorderedPixmapFrame(targetFormat, out frame);

        if (_usePipeline && (_prefetchedPackets.Count > 0 || _pendingSubmitPacket is not null))
        {
            if (!TrySeekToFrame(_deliveredFrameIndex))
                return false;
        }
        if (!DecodeSingleSyncPixmapFrame(targetFormat, out frame))
            return false;
        _deliveredFrameIndex = frame.FrameIndex + 1;
        return true;
    }

    private int _pendingReorderSkip;

    private bool TryReadReorderedPixmapFrame(PixelFormat? targetFormat, [NotNullWhen(true)] out VideoPixmapFrame? frame)
    {
        while (_pendingReorderSkip > 0)
        {
            _pendingReorderSkip--;
            if (!TryReadReorderedPixmapFrameCore(targetFormat, out _))
            {
                frame = null;
                return false;
            }
        }
        return TryReadReorderedPixmapFrameCore(targetFormat, out frame);
    }

    private bool TryReadReorderedPixmapFrameCore(PixelFormat? targetFormat, [NotNullWhen(true)] out VideoPixmapFrame? frame)
    {
        while (!_reorderEos && _reorderPixmaps.Count <= _reorderDepth)
        {
            if (!DecodeSingleSyncPixmapFrame(targetFormat, out VideoPixmapFrame? next) || next is null)
            {
                _reorderEos = true;
                break;
            }
            _reorderPixmaps.Add(next);
        }
        if (_reorderPixmaps.Count == 0) { frame = null; return false; }
        int bestIdx = 0;
        for (int i = 1; i < _reorderPixmaps.Count; i++)
        {
            if (_reorderPixmaps[i].Pts < _reorderPixmaps[bestIdx].Pts ||
                (_reorderPixmaps[i].Pts == _reorderPixmaps[bestIdx].Pts && _reorderPixmaps[i].FrameIndex < _reorderPixmaps[bestIdx].FrameIndex))
            {
                bestIdx = i;
            }
        }
        VideoPixmapFrame chosen = _reorderPixmaps[bestIdx];
        _reorderPixmaps.RemoveAt(bestIdx);
        int displayIdx = _deliveredFrameIndex++;
        frame = chosen with { FrameIndex = displayIdx };
        return true;
    }

    private bool DecodeSingleSyncPixmapFrame(PixelFormat? targetFormat, [NotNullWhen(true)] out VideoPixmapFrame? frame)
    {
        frame = null;
        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null)
            return false;

        if (!_decoder.TryDecodeFramePixmap(pkt.Payload.Span, targetFormat, out Pixmap? pm) || pm is null)
            return false;

        if (_alphaDecoder is not null && !pkt.AlphaPayload.IsEmpty && (long)pm.Width * pm.Height * 4L <= int.MaxValue)
        {
            byte[] tempRgba = new byte[pm.Width * pm.Height * 4];
            var tempImg = new RgbaImage(pm.Width, pm.Height, tempRgba, hasNonOpaqueAlpha: false);
            if (_alphaDecoder.TryDecodeAlphaPlane(pkt.AlphaPayload.Span, tempImg, StreamInfo.FullRange))
            {
                bool hasAlpha = false;
                bool isPremul = pm.Info.AlphaType == AlphaType.Premultiplied;
                Span<byte> pmSpan = pm.Span;
                int bpp = pm.Info.BytesPerPixel;
                PixelFormat fmt = pm.Info.Format;
                for (int y = 0; y < pm.Height; y++)
                {
                    int rowOff = y * pm.Width * 4;
                    int dstRowOff = y * pm.RowBytes;
                    for (int x = 0; x < pm.Width; x++)
                    {
                        byte aByte = tempRgba[rowOff + (x * 4) + 3];
                        if (aByte < 255) hasAlpha = true;
                        int doff = dstRowOff + (x * bpp);
                        switch (fmt)
                        {
                            case PixelFormat.Rgba8888:
                            case PixelFormat.Bgra8888:
                                if (isPremul && aByte < 255)
                                {
                                    pmSpan[doff] = (byte)(((pmSpan[doff] * aByte) + 127) / 255);
                                    pmSpan[doff + 1] = (byte)(((pmSpan[doff + 1] * aByte) + 127) / 255);
                                    pmSpan[doff + 2] = (byte)(((pmSpan[doff + 2] * aByte) + 127) / 255);
                                }
                                pmSpan[doff + 3] = aByte;
                                break;
                            case PixelFormat.Rgba1010102:
                            {
                                uint packed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pmSpan[doff..]);
                                uint a2 = (uint)((aByte * 3 + 127) / 255) & 0x3u;
                                packed = (packed & 0x3FFFFFFFu) | (a2 << 30);
                                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pmSpan[doff..], packed);
                                break;
                            }
                            case PixelFormat.Rgba16161616:
                                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pmSpan[(doff + 6)..], (ushort)(aByte * 257));
                                break;
                            case PixelFormat.RgbaF16:
                                System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian(pmSpan[(doff + 6)..], (Half)(aByte / 255f));
                                break;
                            case PixelFormat.RgbaF32:
                                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(pmSpan[(doff + 12)..], aByte / 255f);
                                break;
                        }
                    }
                }
                if (hasAlpha && pm.Info.AlphaType == AlphaType.Opaque)
                {
                    pm = new Pixmap(pm.Info with { AlphaType = AlphaType.Unpremultiplied }, pm.Span.ToArray(), pm.RowBytes);
                }
            }
        }

        if (_hasTransforms)
        {
            VideoStreamInfo info = StreamInfo;
            pm = IsoBmffGridHelper.ApplyPostTransforms(pm, info.CleanAperture, info.RotationDegrees, info.MirrorAxis);
        }

        frame = new VideoPixmapFrame(pm, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }

    /// <summary>
    /// 解碼並讀取下一個影格至呼叫端提供之重用 <paramref name="reusableBuffer"/>（無後處理變換時零 RGBA 配置）。
    /// </summary>
    public bool TryReadNextFrameInto(RgbaImage reusableBuffer, [NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(reusableBuffer);
        frame = null;
        if (_reorderDepth > 0)
        {
            if (!TryReadReorderedFrame(out VideoFrame? ordered) || ordered is null) return false;
            if (ordered.Image.Width == reusableBuffer.Width && ordered.Image.Height == reusableBuffer.Height)
            {
                ordered.Image.Pixels.CopyTo(reusableBuffer.RgbaPixels);
                frame = ordered with { Image = reusableBuffer };
            }
            else
            {
                frame = ordered;
            }
            return true;
        }
        if (_usePipeline)
        {
            FillPrefetchQueue();
            if (_prefetchedPackets.Count == 0) return false;
            VideoPacket ppkt = _prefetchedPackets.Dequeue();
            RgbaImage pimg;
            if (!_hasTransforms && _decoder.TryReceiveFrameInto(reusableBuffer))
            {
                pimg = reusableBuffer;
            }
            else
            {
                if (!_decoder.TryReceiveFrame(out RgbaImage? decodedP)) return false;
                pimg = _hasTransforms
                    ? IsoBmffGridHelper.ApplyPostTransforms(decodedP, StreamInfo.CleanAperture, StreamInfo.RotationDegrees, StreamInfo.MirrorAxis)
                    : decodedP;
            }
            int outIdx = _deliveredFrameIndex++;
            frame = new VideoFrame(pimg, ppkt.Pts, ppkt.Duration, outIdx, ppkt.IsKeyFrame);
            return true;
        }

        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null)
            return false;

        RgbaImage img;
        bool dimsMatch = StreamInfo.Width > 0 && StreamInfo.Height > 0 &&
                         reusableBuffer.Width == StreamInfo.Width && reusableBuffer.Height == StreamInfo.Height;
        if (!_hasTransforms && dimsMatch && _decoder.TryDecodeFrameInto(pkt.Payload.Span, reusableBuffer))
        {
            img = reusableBuffer;
        }
        else
        {
            if (!_decoder.TryDecodeFrame(pkt.Payload.Span, out RgbaImage? decoded))
                return false;
            img = _hasTransforms
                ? IsoBmffGridHelper.ApplyPostTransforms(decoded, StreamInfo.CleanAperture, StreamInfo.RotationDegrees, StreamInfo.MirrorAxis)
                : decoded;
        }

        if (_alphaDecoder is not null && !pkt.AlphaPayload.IsEmpty)
            _alphaDecoder.TryDecodeAlphaPlane(pkt.AlphaPayload.Span, img, StreamInfo.FullRange);

        frame = new VideoFrame(img, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }

    /// <summary>
    /// 精確定位至目標影格索引：自動回到前方最近關鍵影格並靜默預熱 DPB 至 <c>targetFrameIndex - 1</c>，
    /// 使下一次 <see cref="TryReadNextFrame"/> 回傳完全一致之目標影格。
    /// </summary>
    public bool TrySeekToFrame(int targetFrameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (StreamInfo.FrameCount <= 0) return false;
        int clamped = Math.Clamp(targetFrameIndex, 0, StreamInfo.FrameCount - 1);
        int kfIdx = _demuxer.FindPrecedingKeyFrameIndex(clamped);

        _prefetchedPackets.Clear();
        _reorderFrames.Clear();
        _reorderPixmaps.Clear();
        _pendingSubmitPacket = null;
        _prefetchEos = false;
        _reorderEos = false;
        _deliveredFrameIndex = 0;
        _decoder.Reset();
        _alphaDecoder?.Reset();
        if (!_demuxer.SeekToFrameIndex(kfIdx))
            return false;

        if (_reorderDepth > 0)
        {
            _deliveredFrameIndex = kfIdx;
            _pendingReorderSkip = Math.Max(0, clamped - kfIdx);
            return true;
        }

        _deliveredFrameIndex = clamped;
        for (int i = kfIdx; i < clamped; i++)
        {
            if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null)
                return false;
            if (!_decoder.TryDecodeFrame(pkt.Payload.Span, out _))
                return false;
            if (_alphaDecoder is not null && !pkt.AlphaPayload.IsEmpty)
            {
                _ = _alphaDecoder.TryDecodeFrame(pkt.AlphaPayload.Span, out _);
            }
        }
        return true;
    }

    /// <summary>依目標時間戳記二分搜尋對應影格索引並執行精確定位（支援 VFR 變動影格率）。</summary>
    public bool TrySeek(TimeSpan timestamp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (StreamInfo.FrameCount <= 0) return false;
        if (timestamp <= TimeSpan.Zero) return TrySeekToFrame(0);
        if (StreamInfo.Duration > TimeSpan.Zero && timestamp >= StreamInfo.Duration)
            return TrySeekToFrame(StreamInfo.FrameCount - 1);

        int idx = _demuxer.FindFrameIndexByTimestamp(timestamp);
        return TrySeekToFrame(idx);
    }

    /// <summary>定位並直接解碼回傳指定索引之影格。</summary>
    public bool TryReadFrameAt(int frameIndex, [NotNullWhen(true)] out VideoFrame? frame)
    {
        frame = null;
        return TrySeekToFrame(frameIndex) && TryReadNextFrame(out frame);
    }

    /// <summary>重設解封裝游標與解碼器狀態。</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _prefetchedPackets.Clear();
        _reorderFrames.Clear();
        _reorderPixmaps.Clear();
        _pendingSubmitPacket = null;
        _prefetchEos = false;
        _reorderEos = false;
        _deliveredFrameIndex = 0;
        _demuxer.Reset();
        _decoder.Reset();
        _alphaDecoder?.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _alphaDecoder?.Dispose();
        _decoder.Dispose();
        if (_ownsDemuxer) _demuxer.Dispose();
    }
}
