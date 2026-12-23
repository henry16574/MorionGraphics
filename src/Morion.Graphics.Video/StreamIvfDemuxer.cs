using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Morion.Graphics.Video;

/// <summary>
/// 支援 >2GB 大檔之串流式 IVF（<c>DKIF</c>）解封裝器：
/// 建立索引時以 <c>long</c> 偏移跳讀影格負載（僅預覽 AV1 OBU 標頭以標記關鍵影格），
/// 播放時再按需 <c>Seek + Read</c> 單一影格封包。
/// </summary>
public sealed class StreamIvfDemuxer : IVideoDemuxer
{
    private const int FileHeaderSize = 32;
    private const int FrameHeaderSize = 12;
    private static readonly uint MagicDkif = BinaryPrimitives.ReadUInt32LittleEndian("DKIF"u8);

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<FrameEntry> _frames;
    private readonly uint _tbNum;
    private readonly uint _tbDen;
    private int _cursor;
    private bool _disposed;

    private readonly record struct FrameEntry(long Offset, int Length, ulong Pts, bool IsKeyFrame);

    private StreamIvfDemuxer(Stream stream, bool leaveOpen, VideoStreamInfo info, List<FrameEntry> frames, uint tbNum, uint tbDen)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        StreamInfo = info;
        _frames = frames;
        _tbNum = tbNum;
        _tbDen = tbDen;
    }

    public VideoStreamInfo StreamInfo { get; }
    public int CurrentFrameIndex => _cursor;

    public static bool TryOpen(
        Stream stream,
        [NotNullWhen(true)] out StreamIvfDemuxer? demuxer,
        out string? error,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        demuxer = null;
        error = null;
        if (!stream.CanRead || !stream.CanSeek)
        {
            error = "IVF_STREAM_UNSEEKABLE: Stream must be readable and seekable.";
            return false;
        }

        long basePos = stream.Position;
        long totalLen = stream.Length;
        if (totalLen - basePos < FileHeaderSize)
        {
            error = "IVF_INVALID_HEADER: Missing DKIF signature or truncated 32-byte header.";
            return false;
        }

        Span<byte> hdr = stackalloc byte[FileHeaderSize];
        if (!ReadExact(stream, hdr) || BinaryPrimitives.ReadUInt32LittleEndian(hdr) != MagicDkif)
        {
            error = "IVF_INVALID_HEADER: Missing DKIF signature.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
        ushort headerLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(6, 2));
        if (version != 0 || headerLen < FileHeaderSize || basePos + headerLen > totalLen)
        {
            error = "IVF_UNSUPPORTED_VERSION: Unsupported IVF version or invalid header length.";
            return false;
        }

        string rawFourCc = Encoding.ASCII.GetString(hdr.Slice(8, 4));
        string codecFourCc = string.Equals(rawFourCc, "AV01", StringComparison.OrdinalIgnoreCase)
            ? "av01"
            : rawFourCc.ToLowerInvariant();
        int width = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(12, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(14, 2));
        uint tbDen = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
        uint tbNum = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
        if (tbNum == 0 || tbDen == 0) { tbNum = 1; tbDen = 30; }

        var frames = new List<FrameEntry>();
        Span<byte> fHdr = stackalloc byte[FrameHeaderSize];
        byte[] peekRented = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
        byte[] codecConfig = [];
        long pos = basePos + headerLen;

        try
        {
            while (pos < totalLen)
            {
                if (pos + FrameHeaderSize > totalLen)
                {
                    error = "IVF_TRUNCATED_FRAME_HEADER: Unexpected end of IVF stream.";
                    return false;
                }
                stream.Position = pos;
                if (!ReadExact(stream, fHdr))
                {
                    error = "IVF_TRUNCATED_FRAME_HEADER: Failed reading IVF frame header.";
                    return false;
                }

                uint frameSize = BinaryPrimitives.ReadUInt32LittleEndian(fHdr[..4]);
                ulong pts = BinaryPrimitives.ReadUInt64LittleEndian(fHdr.Slice(4, 8));
                pos += FrameHeaderSize;
                if (frameSize > int.MaxValue || (long)frameSize > totalLen - pos)
                {
                    error = "IVF_TRUNCATED_FRAME_PAYLOAD: Frame payload extends beyond IVF stream.";
                    return false;
                }

                bool isKey = frames.Count == 0;
                int peekLen = (int)Math.Min(frameSize, (uint)peekRented.Length);
                if ((isKey && codecFourCc == "av01" && peekLen > 0) || (!isKey && peekLen > 0))
                {
                    if (ReadExact(stream, peekRented.AsSpan(0, peekLen)))
                    {
                        if (isKey && codecFourCc == "av01" && codecConfig.Length == 0)
                            codecConfig = IvfDemuxer.TrySynthesizeAv1C(peekRented.AsSpan(0, peekLen));
                        if (!isKey)
                            isKey = IvfDemuxer.LooksLikeKeyFrame(codecFourCc, peekRented.AsSpan(0, peekLen));
                    }
                }

                frames.Add(new FrameEntry(pos, (int)frameSize, pts, isKey));
                pos += frameSize;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(peekRented);
        }

        if (frames.Count == 0)
        {
            error = "IVF_EMPTY: IVF stream contains zero frames.";
            return false;
        }

        ulong lastDelta = frames.Count >= 2 && frames[^1].Pts > frames[^2].Pts ? frames[^1].Pts - frames[^2].Pts : 1UL;
        ulong spanTicks = frames.Count == 1
            ? 1UL
            : (frames[^1].Pts > frames[0].Pts ? (frames[^1].Pts - frames[0].Pts) + lastDelta : (ulong)frames.Count);
        var info = new VideoStreamInfo
        {
            CodecFourCc = codecFourCc,
            Width = width,
            Height = height,
            TimebaseNumerator = tbNum,
            TimebaseDenominator = tbDen,
            FrameCount = frames.Count,
            Duration = TicksToTimeSpan(spanTicks, tbNum, tbDen),
            CodecConfiguration = codecConfig
        };

        demuxer = new StreamIvfDemuxer(stream, leaveOpen, info, frames, tbNum, tbDen);
        return true;
    }

    public bool TryReadNextPacket([NotNullWhen(true)] out VideoPacket? packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packet = null;
        if (_cursor >= _frames.Count) return false;

        int idx = _cursor++;
        FrameEntry entry = _frames[idx];
        byte[] payload = new byte[entry.Length];
        _stream.Position = entry.Offset;
        if (!ReadExact(_stream, payload)) return false;

        TimeSpan pts = TicksToTimeSpan(entry.Pts, _tbNum, _tbDen);
        ulong fallbackDelta = _frames.Count >= 2 && _frames[^1].Pts > _frames[^2].Pts ? _frames[^1].Pts - _frames[^2].Pts : 1UL;
        TimeSpan dur = idx + 1 < _frames.Count && _frames[idx + 1].Pts > entry.Pts
            ? TicksToTimeSpan(_frames[idx + 1].Pts - entry.Pts, _tbNum, _tbDen)
            : TicksToTimeSpan(fallbackDelta, _tbNum, _tbDen);

        packet = new VideoPacket(idx, payload, pts, dur, entry.IsKeyFrame);
        return true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cursor = 0;
    }

    public int FindPrecedingKeyFrameIndex(int targetFrameIndex)
    {
        int clamped = Math.Clamp(targetFrameIndex, 0, Math.Max(0, _frames.Count - 1));
        for (int i = clamped; i >= 0; i--)
            if (_frames[i].IsKeyFrame) return i;
        return 0;
    }

    public bool SeekToFrameIndex(int frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)frameIndex > (uint)_frames.Count) return false;
        _cursor = frameIndex;
        return true;
    }

    public int FindFrameIndexByTimestamp(TimeSpan timestamp)
    {
        if (_frames.Count == 0 || timestamp <= TimeSpan.Zero) return 0;
        int lo = 0, hi = _frames.Count - 1, best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            TimeSpan pts = TicksToTimeSpan(_frames[mid].Pts, _tbNum, _tbDen);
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

    private static TimeSpan TicksToTimeSpan(ulong ticks, uint num, uint den) =>
        IvfDemuxer.SafeSecondsToTimeSpan((double)ticks * num / den);

    private static bool ReadExact(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst[total..]);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    private static bool LooksLikeAv1KeyFrame(ReadOnlySpan<byte> obu)
    {
        int pos = 0;
        while (pos < obu.Length)
        {
            byte hdr = obu[pos++];
            int type = (hdr >> 3) & 0x0F;
            bool hasExt = (hdr & 0x04) != 0;
            bool hasLen = (hdr & 0x02) != 0;
            if (hasExt && pos < obu.Length) pos++;
            int payloadLen = obu.Length - pos;
            if (hasLen)
            {
                uint val = 0;
                int shift = 0;
                while (pos < obu.Length && shift < 35)
                {
                    byte b = obu[pos++];
                    val |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                }
                payloadLen = (int)Math.Min(val, (uint)(obu.Length - pos));
            }
            if ((type == 3 || type == 6) && payloadLen > 0 && pos < obu.Length)
            {
                if ((obu[pos] & 0xE0) == 0) return true;
            }
            pos += payloadLen;
        }
        return false;
    }
}
