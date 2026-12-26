using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Video;

/// <summary>視訊串流中繼資訊（與具體解碼器實作解耦）。</summary>
public sealed class VideoStreamInfo
{
    public string CodecFourCc { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public uint TimebaseNumerator { get; init; } = 1;
    public uint TimebaseDenominator { get; init; } = 30;
    public int FrameCount { get; init; }
    public int LoopCount { get; init; }
    public TimeSpan Duration { get; init; }
    public bool HasAlphaTrack { get; init; }
    public int MatrixCoefficients { get; init; } = 6;
    public bool FullRange { get; init; } = true;
    public bool HasColorInfo { get; init; }
    public byte[] CodecConfiguration { get; init; } = [];
    public string AlphaCodecFourCc { get; init; } = string.Empty;
    public byte[] AlphaCodecConfiguration { get; init; } = [];
    public int ReorderWindowDepth { get; init; }
    public IsoBmffCleanAperture? CleanAperture { get; init; }
    public int RotationDegrees { get; init; }
    public int? MirrorAxis { get; init; }
}

/// <summary>從容器解封裝出之單一視訊封包。</summary>
public sealed record VideoPacket(
    int FrameIndex,
    ReadOnlyMemory<byte> Payload,
    TimeSpan Pts,
    TimeSpan Duration,
    bool IsKeyFrame,
    ReadOnlyMemory<byte> AlphaPayload = default);

/// <summary>由 <see cref="VideoReader"/> 解碼輸出之單一視訊影格。</summary>
public sealed record VideoFrame(
    RgbaImage Image,
    TimeSpan Pts,
    TimeSpan Duration,
    int FrameIndex,
    bool IsKeyFrame);

/// <summary>由 <see cref="VideoReader"/> 解碼輸出之單一高位深視訊影格（<see cref="Pixmap"/>）。</summary>
public sealed record VideoPixmapFrame(
    Pixmap Pixmap,
    TimeSpan Pts,
    TimeSpan Duration,
    int FrameIndex,
    bool IsKeyFrame);

/// <summary>視訊容器解封裝器契約（供 <see cref="VideoReader"/> 與 IVF/MP4/AVIS 容器解耦）。</summary>
public interface IVideoDemuxer : IDisposable
{
    VideoStreamInfo StreamInfo { get; }
    int CurrentFrameIndex { get; }

    /// <summary>讀取下一個解碼順序封包；若已到達串流結尾則回傳 <c>false</c>。</summary>
    bool TryReadNextPacket(out VideoPacket? packet);

    /// <summary>將讀取游標重設至串流開頭。</summary>
    void Reset();

    /// <summary>找出目標影格索引之前（含）最近之關鍵影格（Sync Sample）索引。</summary>
    int FindPrecedingKeyFrameIndex(int targetFrameIndex);

    /// <summary>將讀取游標直接移動至指定影格索引（應由呼叫端保證位於關鍵影格或自行預熱解碼）。</summary>
    bool SeekToFrameIndex(int frameIndex);

    /// <summary>依目標時間戳記二分搜尋對應之影格索引（支援 VFR 與非零起始 PTS）。</summary>
    int FindFrameIndexByTimestamp(TimeSpan timestamp)
    {
        VideoStreamInfo info = StreamInfo;
        if (info.FrameCount <= 0) return 0;
        if (timestamp <= TimeSpan.Zero) return 0;
        if (info.Duration <= TimeSpan.Zero || timestamp >= info.Duration) return Math.Max(0, info.FrameCount - 1);
        double ratio = timestamp.TotalSeconds / info.Duration.TotalSeconds;
        return Math.Clamp((int)Math.Floor(ratio * info.FrameCount), 0, info.FrameCount - 1);
    }
}
