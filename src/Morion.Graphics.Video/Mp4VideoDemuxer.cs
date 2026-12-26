using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Video;

/// <summary>
/// 純託管 MP4 / AVIS / ISOBMFF 視訊軌解封裝器（復用 <see cref="IsoBmffTrackParser"/>，支援輔助 Alpha 軌道與 Sync Sample Seek）。
/// </summary>
public sealed class Mp4VideoDemuxer : IVideoDemuxer
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly IsoBmffTrackInfo _primary;
    private readonly IsoBmffTrackInfo? _alpha;
    private readonly uint _timescale;
    private readonly long _minCtsOffset;
    private int _cursor;
    private bool _disposed;

    private Mp4VideoDemuxer(
        ReadOnlyMemory<byte> data,
        VideoStreamInfo info,
        IsoBmffTrackInfo primary,
        IsoBmffTrackInfo? alpha)
    {
        _data = data;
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

    /// <summary>嘗試開啟並解析含 <c>moov</c> 之 MP4 / AVIS 容器。</summary>
    public static bool TryOpen(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out Mp4VideoDemuxer? demuxer,
        out string? error)
    {
        demuxer = null;
        error = null;

        if (!IsoBmffTrackParser.TryParse(data.Span, out IsoBmffMovieInfo? movie) ||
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

        int reorderDepth = ComputeReorderWindowDepth(primary);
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

        demuxer = new Mp4VideoDemuxer(data, info, primary, movie.AlphaTrack);
        return true;
    }

    internal static int ComputeReorderWindowDepth(IsoBmffTrackInfo track)
    {
        IReadOnlyList<int> order = track.DisplayOrderIndices;
        int n = track.Samples.Count;
        if (order.Count != n || n <= 1) return 0;
        int maxDepth = 0;
        for (int d = 0; d < n; d++)
        {
            int lag = order[d] - d;
            if (lag > maxDepth) maxDepth = lag;
        }
        return Math.Min(maxDepth, 16);
    }

    public bool TryReadNextPacket([NotNullWhen(true)] out VideoPacket? packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cursor >= _primary.Samples.Count)
        {
            packet = null;
            return false;
        }

        int idx = _cursor++;
        IsoBmffTrackSample s = _primary.Samples[idx];
        if (s.FileOffset < 0 || s.Length < 0 || s.Length > _data.Length || s.FileOffset > _data.Length - s.Length)
        {
            packet = null;
            return false;
        }

        ReadOnlyMemory<byte> alphaPayload = default;
        if (_alpha is not null && idx < _alpha.Samples.Count)
        {
            IsoBmffTrackSample a = _alpha.Samples[idx];
            if (a.FileOffset >= 0 && a.Length > 0 && a.Length <= _data.Length && a.FileOffset <= _data.Length - a.Length)
                alphaPayload = _data.Slice((int)a.FileOffset, a.Length);
        }

        TimeSpan pts = IvfDemuxer.SafeSecondsToTimeSpan((double)(s.CompositionTimestamp + _minCtsOffset) / _timescale);
        TimeSpan dur = IvfDemuxer.SafeSecondsToTimeSpan((double)s.Duration / _timescale);
        packet = new VideoPacket(idx, _data.Slice((int)s.FileOffset, s.Length), pts, dur, s.IsSyncSample, alphaPayload);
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

    public void Dispose() => _disposed = true;
}
