using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Video;

/// <summary>
/// 支援 >2GB／>4GB 大檔之串流式 MP4 / AVIS / ISOBMFF 解封裝器：
/// 透過 <see cref="IsoBmffStreamTrackParser"/> 僅載入 <c>moov</c> 索引，逐封包按 <c>long</c> 偏移按需 <c>Seek + Read</c>，絕不將整部影片讀入記憶體。
/// </summary>
public sealed class StreamMp4VideoDemuxer : IVideoDemuxer
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly IsoBmffTrackInfo _primary;
    private readonly IsoBmffTrackInfo? _alpha;
    private readonly uint _timescale;
    private readonly long _minCtsOffset;
    private int _cursor;
    private bool _disposed;

    private StreamMp4VideoDemuxer(
        Stream stream,
        bool leaveOpen,
        VideoStreamInfo info,
        IsoBmffTrackInfo primary,
        IsoBmffTrackInfo? alpha)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        StreamInfo = info;
        _primary = primary;
        _alpha = alpha;
        _timescale = primary.Timescale == 0 ? 1000 : primary.Timescale;
        long minCts = 0;
        for (int i = 0; i < primary.Samples.Count; i++)
            if (primary.Samples[i].CompositionTimestamp < minCts) minCts = primary.Samples[i].CompositionTimestamp;
        _minCtsOffset = minCts < 0 ? -minCts : 0;
    }

    public VideoStreamInfo StreamInfo { get; }
    public int CurrentFrameIndex => _cursor;

    public static bool TryOpen(
        Stream stream,
        [NotNullWhen(true)] out StreamMp4VideoDemuxer? demuxer,
        out string? error,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        demuxer = null;
        error = null;
        if (!stream.CanRead || !stream.CanSeek)
        {
            error = "MP4_STREAM_UNSEEKABLE: Stream must be readable and seekable.";
            return false;
        }

        if (!IsoBmffStreamTrackParser.TryParse(stream, out IsoBmffMovieInfo? movie) ||
            movie.PrimaryVisualTrack is null)
        {
            error = "MP4_INVALID_CONTAINER: Missing valid ISOBMFF moov/trak visual track.";
            return false;
        }

        IsoBmffTrackInfo primary = movie.PrimaryVisualTrack;
        if (primary.Samples.Count == 0)
        {
            error = "MP4_EMPTY_TRACK: Primary visual track contains zero samples.";
            return false;
        }

        uint ts = primary.Timescale == 0 ? 1000 : primary.Timescale;
        ulong durTicks = primary.Duration;
        if (durTicks == 0)
        {
            for (int i = 0; i < primary.Samples.Count; i++)
                durTicks += primary.Samples[i].Duration;
        }

        int reorderDepth = Mp4VideoDemuxer.ComputeReorderWindowDepth(primary);
        var info = new VideoStreamInfo
        {
            CodecFourCc = primary.CodecFourCc,
            Width = primary.Width,
            Height = primary.Height,
            TimebaseNumerator = 1,
            TimebaseDenominator = ts,
            FrameCount = primary.Samples.Count,
            LoopCount = movie.LoopCount,
            Duration = IvfDemuxer.SafeSecondsToTimeSpan((double)durTicks / ts),
            HasAlphaTrack = movie.AlphaTrack is not null && movie.AlphaTrack.Samples.Count > 0,
            MatrixCoefficients = primary.MatrixCoefficients,
            FullRange = primary.FullRange,
            HasColorInfo = primary.HasColr,
            CodecConfiguration = primary.CodecConfig ?? [],
            AlphaCodecFourCc = movie.AlphaTrack?.CodecFourCc ?? string.Empty,
            AlphaCodecConfiguration = movie.AlphaTrack?.CodecConfig ?? [],
            ReorderWindowDepth = reorderDepth,
            CleanAperture = primary.CleanAperture,
            RotationDegrees = primary.RotationDegrees,
            MirrorAxis = primary.MirrorAxis
        };

        demuxer = new StreamMp4VideoDemuxer(stream, leaveOpen, info, primary, movie.AlphaTrack);
        return true;
    }

    public bool TryReadNextPacket([NotNullWhen(true)] out VideoPacket? packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packet = null;
        if (_cursor >= _primary.Samples.Count) return false;

        int idx = _cursor++;
        IsoBmffTrackSample s = _primary.Samples[idx];
        if (s.FileOffset < 0 || s.Length <= 0 || s.Length > _stream.Length || s.FileOffset > _stream.Length - s.Length)
            return false;

        byte[] payload = new byte[s.Length];
        _stream.Position = s.FileOffset;
        if (!ReadExact(_stream, payload)) return false;

        ReadOnlyMemory<byte> alphaPayload = default;
        if (_alpha is not null && idx < _alpha.Samples.Count)
        {
            IsoBmffTrackSample a = _alpha.Samples[idx];
            if (a.FileOffset >= 0 && a.Length > 0 && a.Length <= _stream.Length && a.FileOffset <= _stream.Length - a.Length)
            {
                byte[] alphaBuf = new byte[a.Length];
                _stream.Position = a.FileOffset;
                if (ReadExact(_stream, alphaBuf))
                    alphaPayload = alphaBuf;
            }
        }

        TimeSpan pts = IvfDemuxer.SafeSecondsToTimeSpan((double)(s.CompositionTimestamp + _minCtsOffset) / _timescale);
        TimeSpan dur = IvfDemuxer.SafeSecondsToTimeSpan((double)s.Duration / _timescale);
        packet = new VideoPacket(idx, payload, pts, dur, s.IsSyncSample, alphaPayload);
        return true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cursor = 0;
    }

    public int FindPrecedingKeyFrameIndex(int targetFrameIndex)
    {
        int clamped = Math.Clamp(targetFrameIndex, 0, Math.Max(0, _primary.Samples.Count - 1));
        IReadOnlyList<int> order = _primary.DisplayOrderIndices;
        int decodeIdx = order.Count == _primary.Samples.Count ? order[clamped] : clamped;
        for (int i = decodeIdx; i >= 0; i--)
            if (_primary.Samples[i].IsSyncSample) return i;
        return 0;
    }

    public bool SeekToFrameIndex(int frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)frameIndex > (uint)_primary.Samples.Count) return false;
        _cursor = frameIndex;
        return true;
    }

    public int FindFrameIndexByTimestamp(TimeSpan timestamp)
    {
        IReadOnlyList<IsoBmffTrackSample> samples = _primary.Samples;
        if (samples.Count == 0 || timestamp <= TimeSpan.Zero) return 0;
        IReadOnlyList<int> order = _primary.DisplayOrderIndices;
        bool useOrder = order.Count == samples.Count;
        int lo = 0, hi = samples.Count - 1, best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int sIdx = useOrder ? order[mid] : mid;
            TimeSpan pts = IvfDemuxer.SafeSecondsToTimeSpan((double)(samples[sIdx].CompositionTimestamp + _minCtsOffset) / _timescale);
            if (pts <= timestamp) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_leaveOpen) _stream.Dispose();
    }

    private static bool ReadExact(Stream s, byte[] dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst, total, dst.Length - total);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }
}
