using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Morion.Graphics.Video;

/// <summary>
/// 純託管 IVF（<c>DKIF</c>）容器解封裝器：支援 AV1（<c>AV01</c> → <c>av01</c>）與其他 FourCC 之時間軸索引與關鍵影格定位。
/// </summary>
public sealed class IvfDemuxer : IVideoDemuxer
{
    private const int FileHeaderSize = 32;
    private const int FrameHeaderSize = 12;
    private static readonly uint MagicDkif = BinaryPrimitives.ReadUInt32LittleEndian("DKIF"u8);

    private readonly ReadOnlyMemory<byte> _data;
    private readonly List<FrameEntry> _frames;
    private readonly uint _tbNum;
    private readonly uint _tbDen;
    private int _cursor;
    private bool _disposed;

    private readonly record struct FrameEntry(int Offset, int Length, ulong Pts, bool IsKeyFrame);

    private IvfDemuxer(ReadOnlyMemory<byte> data, VideoStreamInfo info, List<FrameEntry> frames, uint tbNum, uint tbDen)
    {
        _data = data;
        StreamInfo = info;
        _frames = frames;
        _tbNum = tbNum;
        _tbDen = tbDen;
    }

    public VideoStreamInfo StreamInfo { get; }
    public int CurrentFrameIndex => _cursor;

    /// <summary>判斷輸入資料是否具備 IVF 容器標頭簽章（<c>DKIF</c>）。</summary>
    public static bool IsIvf(ReadOnlySpan<byte> data) =>
        data.Length >= FileHeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(data) == MagicDkif;

    /// <summary>嘗試開啟並索引 IVF 容器位元組資料。</summary>
    public static bool TryOpen(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out IvfDemuxer? demuxer,
        out string? error)
    {
        demuxer = null;
        error = null;
        ReadOnlySpan<byte> span = data.Span;
        if (span.Length < FileHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(span) != MagicDkif)
        {
            error = "IVF_INVALID_HEADER: Missing DKIF signature or truncated 32-byte header.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
        ushort headerLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
        if (version != 0 || headerLen < FileHeaderSize || headerLen > span.Length)
        {
            error = "IVF_UNSUPPORTED_VERSION: Unsupported IVF version or invalid header length.";
            return false;
        }

        string rawFourCc = Encoding.ASCII.GetString(span.Slice(8, 4));
        string codecFourCc = NormalizeFourCc(rawFourCc);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(12, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(14, 2));
        uint tbDen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(16, 4)); // rate
        uint tbNum = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(20, 4)); // scale
        if (tbNum == 0 || tbDen == 0) { tbNum = 1; tbDen = 30; }

        var frames = new List<FrameEntry>();
        int pos = headerLen;
        while (pos < span.Length)
        {
            if (pos + FrameHeaderSize > span.Length)
            {
                error = "IVF_TRUNCATED_FRAME_HEADER: Unexpected end of IVF stream.";
                return false;
            }
            uint frameSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));
            ulong pts = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos + 4, 8));
            pos += FrameHeaderSize;
            if (frameSize > (uint)(span.Length - pos))
            {
                error = "IVF_TRUNCATED_FRAME_PAYLOAD: Frame payload extends beyond IVF buffer.";
                return false;
            }

            bool isKey = frames.Count == 0 || (codecFourCc == "av01" && LooksLikeAv1KeyFrame(span.Slice(pos, (int)frameSize)));
            frames.Add(new FrameEntry(pos, (int)frameSize, pts, isKey));
            pos += (int)frameSize;
        }

        if (frames.Count == 0)
        {
            error = "IVF_EMPTY: IVF container contains zero frames.";
            return false;
        }

        TimeSpan totalDuration = ComputeDuration(frames, tbNum, tbDen);
        byte[] codecConfig = codecFourCc == "av01" && frames.Count > 0
            ? TrySynthesizeAv1C(span.Slice(frames[0].Offset, frames[0].Length))
            : [];
        var info = new VideoStreamInfo
        {
            CodecFourCc = codecFourCc,
            Width = width,
            Height = height,
            TimebaseNumerator = tbNum,
            TimebaseDenominator = tbDen,
            FrameCount = frames.Count,
            Duration = totalDuration,
            CodecConfiguration = codecConfig
        };

        demuxer = new IvfDemuxer(data, info, frames, tbNum, tbDen);
        return true;
    }

    // AV1 ISO BMFF §2.3.3: Profile 0 4:2:0 sets subsampling_x=1, subsampling_y=1 (0x0C)
    private static readonly byte[] Av1CProfile0_8Bit = [0x81, 0x00, 0x0C, 0x00];
    private static readonly byte[] Av1CProfile0_10Bit = [0x81, 0x00, 0x4C, 0x00];
    private static readonly byte[] Av1CProfile0_8BitMono = [0x81, 0x00, 0x1C, 0x00];

    internal static byte[] TrySynthesizeAv1C(ReadOnlySpan<byte> firstPacket)
    {
        int pos = 0;
        while (pos < firstPacket.Length)
        {
            byte hdr = firstPacket[pos++];
            int obuType = (hdr >> 3) & 0x0F;
            bool hasExt = (hdr & 0x04) != 0;
            bool hasSize = (hdr & 0x02) != 0;
            if (hasExt && pos < firstPacket.Length) pos++;
            int size = firstPacket.Length - pos;
            if (hasSize)
            {
                ulong leb = 0;
                int shift = 0;
                bool ok = false;
                for (int i = 0; i < 8 && pos < firstPacket.Length; i++)
                {
                    byte b = firstPacket[pos++];
                    leb |= (ulong)(b & 0x7F) << shift;
                    shift += 7;
                    if ((b & 0x80) == 0) { ok = true; break; }
                }
                if (!ok || leb > (ulong)(firstPacket.Length - pos)) break;
                size = (int)leb;
            }
            if (obuType == 1 && size >= 4) // OBU_SEQUENCE_HEADER
            {
                ReadOnlySpan<byte> seq = firstPacket.Slice(pos, size);
                int bitPos = 0;
                static int ReadBits(ReadOnlySpan<byte> s, ref int bp, int n)
                {
                    int byteIdx = bp >> 3;
                    int bitOff = bp & 7;
                    bp += n;
                    if (byteIdx >= s.Length) return 0;
                    int acc = s[byteIdx];
                    int rem = bitOff + n;
                    if (rem <= 8)
                        return (acc >> (8 - rem)) & ((1 << n) - 1);
                    acc = (acc << 8) | (byteIdx + 1 < s.Length ? s[byteIdx + 1] : 0);
                    return (acc >> (16 - rem)) & ((1 << n) - 1);
                }
                int seqProfile = ReadBits(seq, ref bitPos, 3);
                int stillPic = ReadBits(seq, ref bitPos, 1);
                int reducedHdr = ReadBits(seq, ref bitPos, 1);
                if (stillPic == 0 && reducedHdr != 0)
                    return [];
                int seqLevelIdx0 = 0;
                if (reducedHdr != 0)
                {
                    seqLevelIdx0 = ReadBits(seq, ref bitPos, 5); // seq_level_idx[0]
                }
                else
                {
                    int timingInfo = ReadBits(seq, ref bitPos, 1);
                    int decModel = 0;
                    int bufDelayBits = 0;
                    if (timingInfo != 0)
                    {
                        bitPos += 64; // num_units_in_display_tick + time_scale
                        int equalPic = ReadBits(seq, ref bitPos, 1);
                        if (equalPic != 0)
                        {
                            int leading = 0;
                            while (ReadBits(seq, ref bitPos, 1) == 0 && leading < 32) leading++;
                            if (leading > 0 && leading < 32) bitPos += leading;
                        }
                        decModel = ReadBits(seq, ref bitPos, 1);
                        if (decModel != 0)
                        {
                            bufDelayBits = ReadBits(seq, ref bitPos, 5) + 1;
                            bitPos += 42; // 32 + 10
                        }
                    }
                    int initDelay = ReadBits(seq, ref bitPos, 1);
                    int opCnt = ReadBits(seq, ref bitPos, 5) + 1;
                    for (int i = 0; i < opCnt; i++)
                    {
                        bitPos += 12;
                        int lvl = ReadBits(seq, ref bitPos, 5);
                        if (i == 0) seqLevelIdx0 = lvl;
                        if (lvl > 7) bitPos += 1;
                        if (decModel != 0 && ReadBits(seq, ref bitPos, 1) != 0)
                            bitPos += (bufDelayBits * 2) + 1;
                        if (initDelay != 0 && ReadBits(seq, ref bitPos, 1) != 0)
                            bitPos += 4;
                    }
                }
                int fwBits = ReadBits(seq, ref bitPos, 4) + 1;
                int fhBits = ReadBits(seq, ref bitPos, 4) + 1;
                bitPos += fwBits + fhBits;
                if (reducedHdr == 0 && ReadBits(seq, ref bitPos, 1) != 0)
                    bitPos += 7;
                bitPos += 3; // use_128, filter_intra, edge_filter
                if (reducedHdr == 0)
                {
                    bitPos += 4; // interintra, masked, warped, dual_filter
                    int orderHint = ReadBits(seq, ref bitPos, 1);
                    if (orderHint != 0) bitPos += 2;
                    int chooseScreen = ReadBits(seq, ref bitPos, 1);
                    int forceScreen = chooseScreen != 0 ? 2 : ReadBits(seq, ref bitPos, 1);
                    if (forceScreen > 0 && ReadBits(seq, ref bitPos, 1) == 0)
                        bitPos += 1;
                    if (orderHint != 0) bitPos += 3;
                }
                bitPos += 3; // superres, cdef, restoration
                int highBitdepth = ReadBits(seq, ref bitPos, 1);
                int twelveBit = (seqProfile == 2 && highBitdepth != 0) ? ReadBits(seq, ref bitPos, 1) : 0;
                int mono = seqProfile != 1 ? ReadBits(seq, ref bitPos, 1) : 0;
                byte subX = seqProfile == 1 ? (byte)0 : (byte)(mono == 0 ? 1 : 1);
                byte subY = seqProfile == 1 ? (byte)0 : (byte)(mono == 0 ? 1 : 1);
                if (seqProfile == 0 && twelveBit == 0)
                {
                    if (mono == 0)
                    {
                        byte[] tmpl = highBitdepth == 0 ? Av1CProfile0_8Bit : Av1CProfile0_10Bit;
                        return [tmpl[0], (byte)(seqLevelIdx0 & 0x1F), tmpl[2], tmpl[3]];
                    }
                    if (highBitdepth == 0)
                        return [Av1CProfile0_8BitMono[0], (byte)(seqLevelIdx0 & 0x1F), Av1CProfile0_8BitMono[2], Av1CProfile0_8BitMono[3]];
                }
                byte b1 = (byte)(((seqProfile << 5) & 0xE0) | (seqLevelIdx0 & 0x1F));
                byte b2 = (byte)(((highBitdepth & 1) << 6) | ((twelveBit & 1) << 5) | ((mono & 1) << 4) | (subX << 3) | (subY << 2));
                return [0x81, b1, b2, 0x00];
            }
            pos += size;
        }
        return [];
    }

    public bool TryReadNextPacket([NotNullWhen(true)] out VideoPacket? packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cursor >= _frames.Count)
        {
            packet = null;
            return false;
        }

        int idx = _cursor++;
        FrameEntry entry = _frames[idx];
        TimeSpan pts = TicksToTimeSpan(entry.Pts, _tbNum, _tbDen);
        ulong fallbackDelta = _frames.Count >= 2 && _frames[^1].Pts > _frames[^2].Pts ? _frames[^1].Pts - _frames[^2].Pts : 1UL;
        TimeSpan dur = idx + 1 < _frames.Count && _frames[idx + 1].Pts > entry.Pts
            ? TicksToTimeSpan(_frames[idx + 1].Pts - entry.Pts, _tbNum, _tbDen)
            : TicksToTimeSpan(fallbackDelta, _tbNum, _tbDen);

        packet = new VideoPacket(idx, _data.Slice(entry.Offset, entry.Length), pts, dur, entry.IsKeyFrame);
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

    public void Dispose() => _disposed = true;

    private static string NormalizeFourCc(string raw) =>
        string.Equals(raw, "AV01", StringComparison.OrdinalIgnoreCase) ? "av01" : raw.ToLowerInvariant();

    internal static TimeSpan SafeSecondsToTimeSpan(double seconds)
    {
        if (double.IsNaN(seconds) || seconds <= 0.0) return TimeSpan.Zero;
        double maxSec = TimeSpan.MaxValue.TotalSeconds - 1.0;
        return seconds >= maxSec ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
    }

    private static TimeSpan TicksToTimeSpan(ulong ticks, uint num, uint den) =>
        SafeSecondsToTimeSpan((double)ticks * num / den);

    private static TimeSpan ComputeDuration(List<FrameEntry> frames, uint num, uint den)
    {
        if (frames.Count == 1) return TicksToTimeSpan(1, num, den);
        ulong lastDelta = frames[^1].Pts > frames[^2].Pts ? frames[^1].Pts - frames[^2].Pts : 1UL;
        ulong spanTicks = frames[^1].Pts > frames[0].Pts ? (frames[^1].Pts - frames[0].Pts) + lastDelta : (ulong)frames.Count;
        return TicksToTimeSpan(spanTicks, num, den);
    }

    internal static bool LooksLikeKeyFrame(string codecFourCc, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return false;
        if (codecFourCc == "av01") return LooksLikeAv1KeyFrame(payload);
        if (codecFourCc is "vp80" or "vp08") return (payload[0] & 0x01) == 0;
        if (codecFourCc is "vp90" or "vp09")
        {
            // VP9 uncompressed header: frame_marker(2 bits = 0b10), profile(2 bits), show_existing(1 bit), frame_type(1 bit = 0 key)
            int b0 = payload[0];
            if ((b0 & 0xC0) != 0x80) return false;
            int profile = (b0 >> 4) & 0x03;
            int shift = profile == 3 ? 1 : 0;
            bool showExisting = ((b0 >> (3 - shift)) & 1) != 0;
            if (showExisting) return false;
            return ((b0 >> (2 - shift)) & 1) == 0;
        }
        return false;
    }

    internal static bool LooksLikeAv1KeyFrame(ReadOnlySpan<byte> obu)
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
                ulong val = 0;
                int shift = 0;
                bool ok = false;
                for (int i = 0; i < 8 && pos < obu.Length; i++)
                {
                    byte b = obu[pos++];
                    val |= (ulong)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) { ok = true; break; }
                    shift += 7;
                }
                if (!ok) break;
                payloadLen = (int)Math.Min(val, (ulong)(obu.Length - pos));
            }
            if ((type == 3 || type == 6) && payloadLen > 0 && pos < obu.Length)
            {
                // Frame header: show_existing_frame = 0 (bit 7), frame_type = 0 (KEY_FRAME, bits 6..5)
                byte b0 = obu[pos];
                if ((b0 & 0xE0) == 0) return true;
            }
            pos += payloadLen;
        }
        return false;
    }
}

/// <summary>純託管 IVF 容器寫入器（供測試產生、轉封裝與匯出使用）。</summary>
public static class IvfWriter
{
    /// <summary>將影格封包序列封裝為完整 IVF 位元組陣列。</summary>
    public static byte[] Write(
        string codecFourCc,
        int width,
        int height,
        uint timebaseNum,
        uint timebaseDen,
        IReadOnlyList<(byte[] Payload, ulong Pts)> frames)
    {
        ArgumentNullException.ThrowIfNull(codecFourCc);
        ArgumentNullException.ThrowIfNull(frames);
        if (codecFourCc.Length != 4)
            throw new ArgumentException("Codec FourCC must be exactly 4 ASCII characters.", nameof(codecFourCc));
        if (timebaseNum == 0 || timebaseDen == 0)
            throw new ArgumentOutOfRangeException(nameof(timebaseNum), "Timebase values must be greater than zero.");

        if (width <= 0 || width > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), width, "IVF width must be in 1..65535.");
        if (height <= 0 || height > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(height), height, "IVF height must be in 1..65535.");

        long totalSizeLong = 32L;
        for (int i = 0; i < frames.Count; i++)
        {
            totalSizeLong += 12L + frames[i].Payload.Length;
            if (totalSizeLong > int.MaxValue)
                throw new InvalidOperationException("IVF output exceeds maximum 2GB byte array size.");
        }
        int totalSize = (int)totalSizeLong;

        var buf = new byte[totalSize];
        Span<byte> s = buf;
        "DKIF"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(6, 2), 32);
        string upper = codecFourCc.ToUpperInvariant();
        for (int i = 0; i < 4; i++) s[8 + i] = (byte)upper[i];
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(12, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(14, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16, 4), timebaseDen);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20, 4), timebaseNum);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24, 4), (uint)frames.Count);

        int pos = 32;
        for (int i = 0; i < frames.Count; i++)
        {
            byte[] payload = frames[i].Payload;
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos, 4), (uint)payload.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(s.Slice(pos + 4, 8), frames[i].Pts);
            payload.CopyTo(s.Slice(pos + 12, payload.Length));
            pos += 12 + payload.Length;
        }
        return buf;
    }
}
