using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>ISOBMFF 軌道內單一媒體樣本（Sample）之檔案偏移與時間資訊。</summary>
public readonly record struct IsoBmffTrackSample(
    long FileOffset,
    int Length,
    long DecodeTimestamp,
    long CompositionTimestamp,
    uint Duration,
    bool IsSyncSample);

/// <summary>ISOBMFF 單一軌道（<c>trak</c>）解析結果。</summary>
public sealed class IsoBmffTrackInfo
{
    public uint TrackId { get; init; }
    public string HandlerType { get; init; } = string.Empty;
    public string CodecFourCc { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public uint Timescale { get; init; }
    public ulong Duration { get; init; }
    public byte[]? CodecConfig { get; init; }
    public IsoBmffCleanAperture? CleanAperture { get; init; }
    public int RotationDegrees { get; init; }
    public int? MirrorAxis { get; init; }
    public bool HasColr { get; init; }
    public int MatrixCoefficients { get; init; } = 6;
    public bool FullRange { get; init; } = true;
    public string? AuxiliaryTypeUrn { get; init; }
    public uint? ReferencedTrackId { get; init; }
    public bool HasEditList { get; init; }
    public bool EditListRepeats { get; init; }
    public ulong EditSegmentDuration { get; init; }
    public ulong TrackHeaderDuration { get; init; }
    public bool TrackHeaderDurationInfinite { get; init; }
    public IReadOnlyList<IsoBmffTrackSample> Samples { get; init; } = [];
    public IReadOnlyList<int> DisplayOrderIndices { get; init; } = [];
}

/// <summary>ISOBMFF 動態序列／影片容器（<c>moov</c>）解析結果。</summary>
public sealed class IsoBmffMovieInfo
{
    public string MajorBrand { get; init; } = string.Empty;
    public IReadOnlyList<string> CompatibleBrands { get; init; } = [];
    public uint MovieTimescale { get; init; }
    public ulong MovieDuration { get; init; }

    /// <summary>循環播放次數（沿用 <see cref="AnimatedImage"/> 慣例：<c>0</c> = 無限循環，<c>&gt;= 1</c> = 有限播放次數）。</summary>
    public int LoopCount { get; init; }

    public IReadOnlyList<IsoBmffTrackInfo> Tracks { get; init; } = [];
    public IsoBmffTrackInfo? PrimaryVisualTrack { get; init; }
    public IsoBmffTrackInfo? AlphaTrack { get; init; }
}

/// <summary>
/// 純託管 ISO/IEC 14496-12 軌道解析器（涵蓋 <c>avis</c> 影像序列與 <c>mp4</c> 視訊軌）：
/// 支援 <c>moov</c>/<c>mvhd</c>/<c>trak</c>/<c>tkhd</c>/<c>edts</c>/<c>elst</c>/<c>tref(auxl)</c>/<c>mdia</c>/<c>mdhd</c>/<c>hdlr</c>/<c>stbl</c>
/// （<c>stsd</c>、<c>stts</c>、<c>ctts</c>、<c>stss</c>、<c>stsc</c>、<c>stsz</c>、<c>stco</c>/<c>co64</c>）。
/// 僅解析容器結構與時間表，不解碼像素。
/// </summary>
public static partial class IsoBmffTrackParser
{
    private const int VisualSampleEntryHeaderSize = 78;
    private const int MaxSamplesPerTrack = 1_000_000;

    private readonly record struct BoxSlice(uint Tag, int PayloadStart, int PayloadLength);
    private readonly record struct StscEntry(uint FirstChunk, uint SamplesPerChunk);

    /// <summary>解析含 <c>moov</c> 之 ISOBMFF 容器（允許存在或不存在靜態 <c>meta</c> box）。</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IsoBmffMovieInfo? movie)
    {
        movie = null;
        if (data.Length < 16) return false;

        int pos = 0;
        bool hasFtyp = false;
        string majorBrand = string.Empty;
        var compatBrands = new List<string>();
        BoxSlice moovBox = default;
        bool hasMoov = false;
        List<(long BoxStart, BoxSlice Slice)>? moofs = null;

        while (TryReadBox(data, ref pos, data.Length, out BoxSlice box))
        {
            if (box.Tag == TagFtyp && !hasFtyp && box.PayloadLength >= 4)
            {
                hasFtyp = true;
                majorBrand = ReadFourCc(data, box.PayloadStart);
                for (int off = 8; off + 4 <= box.PayloadLength; off += 4)
                    compatBrands.Add(ReadFourCc(data, box.PayloadStart + off));
            }
            else if (box.Tag == TagMoov && !hasMoov)
            {
                hasMoov = true;
                moovBox = box;
            }
            else if (box.Tag == TagMoof)
            {
                long boxStart = box.PayloadStart - 8L;
                (moofs ??= []).Add((boxStart, box));
            }
        }

        if (!hasFtyp || !hasMoov) return false;

        return TryParseFromBoxes(
            data, majorBrand, compatBrands, moovBox, data.Length, 0L, moofs, out movie);
    }

    internal static bool TryParseMoovPayload(
        string majorBrand,
        List<string> compatBrands,
        ReadOnlySpan<byte> moovPayload,
        long availableLength,
        long baseOffset,
        [NotNullWhen(true)] out IsoBmffMovieInfo? movie,
        List<(long MoofStart, byte[] Payload)>? streamMoofs = null)
    {
        return TryParseFromBoxes(
            moovPayload, majorBrand, compatBrands,
            new BoxSlice(TagMoov, 0, moovPayload.Length),
            availableLength, baseOffset, null, out movie, streamMoofs);
    }

    private static bool TryParseFromBoxes(
        ReadOnlySpan<byte> data,
        string majorBrand,
        List<string> compatBrands,
        BoxSlice moovBox,
        long availableLength,
        long baseOffset,
        List<(long BoxStart, BoxSlice Slice)>? inMemoryMoofs,
        [NotNullWhen(true)] out IsoBmffMovieInfo? movie,
        List<(long MoofStart, byte[] Payload)>? streamMoofs = null)
    {
        movie = null;
        uint movieTimescale = 1000;
        ulong movieDuration = 0;
        var tracks = new List<IsoBmffTrackInfo>();
        Dictionary<uint, TrexDefaults> trexMap = [];
        bool hasFragments = (inMemoryMoofs is { Count: > 0 }) || (streamMoofs is { Count: > 0 });
        long fileEnd = baseOffset + availableLength;

        int mPos = moovBox.PayloadStart;
        int mEnd = moovBox.PayloadStart + moovBox.PayloadLength;
        while (TryReadBox(data, ref mPos, mEnd, out BoxSlice child))
        {
            if (child.Tag == TagMvhd)
            {
                ParseMvhd(data.Slice(child.PayloadStart, child.PayloadLength), out movieTimescale, out movieDuration);
            }
            else if (child.Tag == TagMvex)
            {
                trexMap = ParseMvex(data, child);
            }
            else if (child.Tag == TagTrak)
            {
                if (TryParseTrack(data, child, availableLength, baseOffset, hasFragments, out IsoBmffTrackInfo? track))
                    tracks.Add(track);
            }
        }

        if (tracks.Count == 0) return false;

        if (hasFragments)
        {
            var fragSamples = new Dictionary<uint, List<IsoBmffTrackSample>>();
            var nextDts = new Dictionary<uint, long>();
            foreach (IsoBmffTrackInfo t in tracks)
            {
                if (t.Samples.Count > 0)
                {
                    IsoBmffTrackSample last = t.Samples[^1];
                    nextDts[t.TrackId] = last.DecodeTimestamp + last.Duration;
                }
            }
            if (inMemoryMoofs is not null)
            {
                foreach ((long boxStart, BoxSlice slice) in inMemoryMoofs)
                    ParseAndAppendMoof(data.Slice(slice.PayloadStart, slice.PayloadLength), boxStart, fileEnd, trexMap, fragSamples, nextDts);
            }
            if (streamMoofs is not null)
            {
                foreach ((long moofStart, byte[] payload) in streamMoofs)
                    ParseAndAppendMoof(payload, moofStart, fileEnd, trexMap, fragSamples, nextDts);
            }
            for (int i = 0; i < tracks.Count; i++)
            {
                if (fragSamples.TryGetValue(tracks[i].TrackId, out List<IsoBmffTrackSample>? extras) && extras.Count > 0)
                    tracks[i] = RebuildTrackWithSamples(tracks[i], extras);
            }
        }

        IsoBmffTrackInfo? primary = SelectPrimaryVisualTrack(tracks);
        IsoBmffTrackInfo? alpha = primary is not null ? SelectAlphaTrack(tracks, primary.TrackId) : null;
        int loopCount = primary is not null ? ComputeLoopCount(primary) : 0;

        movie = new IsoBmffMovieInfo
        {
            MajorBrand = majorBrand,
            CompatibleBrands = compatBrands,
            MovieTimescale = movieTimescale,
            MovieDuration = movieDuration,
            LoopCount = loopCount,
            Tracks = tracks,
            PrimaryVisualTrack = primary,
            AlphaTrack = alpha
        };
        return true;
    }

    /// <summary>快速判斷資料是否為含多幀視覺軌道之 ISOBMFF 動畫容器（例如 <c>avis</c>），並回傳輸出寬高與影格數。</summary>
    public static bool IsAnimatedBrandOrMultiFrame(
        ReadOnlySpan<byte> data, out int width, out int height, out int frameCount)
    {
        width = height = frameCount = 0;
        if (!TryParse(data, out IsoBmffMovieInfo? movie) || movie.PrimaryVisualTrack is null)
            return false;

        IsoBmffTrackInfo track = movie.PrimaryVisualTrack;
        frameCount = track.Samples.Count;
        if (frameCount <= 1) return false;

        if (track.Width > 0 && track.Height > 0)
            IsoBmffGridHelper.ComputeOutputSize(track.Width, track.Height, track.CleanAperture, track.RotationDegrees, out width, out height);
        return true;
    }

    private static bool TryParseTrack(
        ReadOnlySpan<byte> data, BoxSlice trakBox, long availableLength, long baseOffset, bool allowEmptySamples, [NotNullWhen(true)] out IsoBmffTrackInfo? track)
    {
        track = null;
        uint trackId = 0;
        ulong tkhdDuration = 0;
        bool tkhdInfinite = false;
        int tkhdWidth = 0, tkhdHeight = 0, tkhdRotDeg = 0;
        bool hasEdts = false, elstRepeats = false;
        ulong elstSegmentDuration = 0;
        uint? refTrackId = null;
        uint mdhdTimescale = 1000;
        ulong mdhdDuration = 0;
        string handlerType = string.Empty;
        BoxSlice stblBox = default;
        bool hasStbl = false;

        int pos = trakBox.PayloadStart;
        int end = trakBox.PayloadStart + trakBox.PayloadLength;
        while (TryReadBox(data, ref pos, end, out BoxSlice child))
        {
            switch (child.Tag)
            {
                case TagTkhd:
                    ParseTkhd(data.Slice(child.PayloadStart, child.PayloadLength),
                        out trackId, out tkhdDuration, out tkhdInfinite, out tkhdWidth, out tkhdHeight, out tkhdRotDeg);
                    break;
                case TagEdts:
                    ParseEdts(data, child, out hasEdts, out elstRepeats, out elstSegmentDuration);
                    break;
                case TagTref:
                    refTrackId = ParseTrefAuxl(data, child);
                    break;
                case TagMdia:
                    ParseMdia(data, child, out mdhdTimescale, out mdhdDuration, out handlerType, out stblBox, out hasStbl);
                    break;
            }
        }

        if (!hasStbl) return false;

        string codecFourCc = string.Empty;
        int width = tkhdWidth, height = tkhdHeight;
        byte[]? codecConfig = null;
        IsoBmffCleanAperture? clap = null;
        int rotDeg = 0;
        int? mirrorAxis = null;
        bool hasColr = false;
        int matrixCoefficients = 6;
        bool fullRange = true;
        string? auxUrn = null;

        List<(uint Count, uint Delta)> stts = [];
        List<(uint Count, long Offset)> ctts = [];
        bool hasCtts = false;
        HashSet<uint>? syncSamples = null;
        List<StscEntry> stsc = [];
        uint uniformSampleSize = 0;
        List<uint>? sampleSizes = null;
        uint declaredSampleCount = 0;
        List<ulong> chunkOffsets = [];

        int sPos = stblBox.PayloadStart;
        int sEnd = stblBox.PayloadStart + stblBox.PayloadLength;
        while (TryReadBox(data, ref sPos, sEnd, out BoxSlice box))
        {
            ReadOnlySpan<byte> payload = data.Slice(box.PayloadStart, box.PayloadLength);
            switch (box.Tag)
            {
                case TagStsd:
                    ParseStsd(payload, out codecFourCc, out int sdW, out int sdH, out codecConfig,
                        out clap, out rotDeg, out mirrorAxis, out hasColr, out matrixCoefficients, out fullRange, out auxUrn);
                    if (sdW > 0 && sdH > 0) { width = sdW; height = sdH; }
                    break;
                case TagStts:
                    ParseStts(payload, stts);
                    break;
                case TagCtts:
                    hasCtts = ParseCtts(payload, ctts);
                    break;
                case TagStss:
                    syncSamples = ParseStss(payload);
                    break;
                case TagStsc:
                    ParseStsc(payload, stsc);
                    break;
                case TagStsz:
                    ParseStsz(payload, out uniformSampleSize, out declaredSampleCount, out sampleSizes);
                    break;
                case TagStco:
                    ParseStco(payload, chunkOffsets);
                    break;
                case TagCo64:
                    ParseCo64(payload, chunkOffsets);
                    break;
                case TagAuxi when payload.Length > 4:
                {
                    ReadOnlySpan<byte> urnBytes = payload[4..];
                    int nul = urnBytes.IndexOf((byte)0);
                    if (nul >= 0) urnBytes = urnBytes[..nul];
                    if (!urnBytes.IsEmpty)
                        auxUrn = Encoding.ASCII.GetString(urnBytes);
                    break;
                }
            }
        }

        bool okSamples = TryBuildSamples(
                availableLength, baseOffset, declaredSampleCount, uniformSampleSize, sampleSizes,
                stsc, chunkOffsets, stts, hasCtts ? ctts : null, syncSamples,
                out IsoBmffTrackSample[] samples, out int[] displayOrder);
        if (!okSamples && !allowEmptySamples)
            return false;
        if (rotDeg == 0 && tkhdRotDeg != 0) rotDeg = tkhdRotDeg;

        track = new IsoBmffTrackInfo
        {
            TrackId = trackId,
            HandlerType = handlerType,
            CodecFourCc = codecFourCc,
            Width = width,
            Height = height,
            Timescale = mdhdTimescale > 0 ? mdhdTimescale : 1000u,
            Duration = mdhdDuration,
            CodecConfig = codecConfig,
            CleanAperture = clap,
            RotationDegrees = rotDeg,
            MirrorAxis = mirrorAxis,
            HasColr = hasColr,
            MatrixCoefficients = matrixCoefficients,
            FullRange = fullRange,
            AuxiliaryTypeUrn = auxUrn,
            ReferencedTrackId = refTrackId,
            HasEditList = hasEdts,
            EditListRepeats = elstRepeats,
            EditSegmentDuration = elstSegmentDuration,
            TrackHeaderDuration = tkhdDuration,
            TrackHeaderDurationInfinite = tkhdInfinite,
            Samples = samples,
            DisplayOrderIndices = displayOrder
        };
        return true;
    }

    private static IsoBmffTrackInfo? SelectPrimaryVisualTrack(List<IsoBmffTrackInfo> tracks)
    {
        IsoBmffTrackInfo? fallback = null;
        foreach (IsoBmffTrackInfo t in tracks)
        {
            if (t.Samples.Count == 0) continue;
            if (t.HandlerType is "pict" or "vide") return t;
            if (fallback is null && t.HandlerType != "auxv") fallback = t;
        }
        return fallback;
    }

    private static IsoBmffTrackInfo? SelectAlphaTrack(List<IsoBmffTrackInfo> tracks, uint primaryTrackId)
    {
        foreach (IsoBmffTrackInfo t in tracks)
        {
            if (t.HandlerType != "auxv" || t.ReferencedTrackId != primaryTrackId || t.Samples.Count == 0)
                continue;
            if (t.AuxiliaryTypeUrn is not null &&
                (t.AuxiliaryTypeUrn.Contains("alpha", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(t.AuxiliaryTypeUrn, "urn:mpeg:hevc:2015:auxid:1", StringComparison.OrdinalIgnoreCase)))
                return t;
        }
        return null;
    }

    private static int ComputeLoopCount(IsoBmffTrackInfo primary)
    {
        if (!primary.HasEditList) return 0;
        if (!primary.EditListRepeats) return 1;
        if (primary.TrackHeaderDurationInfinite || primary.EditSegmentDuration == 0) return 0;
        ulong div = primary.TrackHeaderDuration / primary.EditSegmentDuration;
        ulong rem = primary.TrackHeaderDuration % primary.EditSegmentDuration;
        ulong loops = rem != 0 && div < ulong.MaxValue ? div + 1UL : div;
        return (int)Math.Clamp(loops, 1UL, int.MaxValue);
    }

    private static void ParseMvhd(ReadOnlySpan<byte> p, out uint timescale, out ulong duration)
    {
        timescale = 1000;
        duration = 0;
        if (p.Length < 20) return;
        byte ver = p[0];
        if (ver == 0 && p.Length >= 20)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(16, 4));
        }
        else if (ver == 1 && p.Length >= 32)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(p.Slice(24, 8));
        }
        if (timescale == 0) timescale = 1000;
    }

    private static void ParseTkhd(
        ReadOnlySpan<byte> p, out uint trackId, out ulong duration, out bool isInfinite, out int width, out int height, out int rotationDeg)
    {
        trackId = 0;
        duration = 0;
        isInfinite = false;
        width = height = rotationDeg = 0;
        if (p.Length < 24) return;
        byte ver = p[0];
        if (ver == 0 && p.Length >= 24)
        {
            trackId = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(12, 4));
            uint dur32 = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(20, 4));
            isInfinite = dur32 == uint.MaxValue;
            duration = dur32;
            if (p.Length >= 56) rotationDeg = ExtractTkhdRotationDegrees(p, 40);
            if (p.Length >= 84)
            {
                width = (int)(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(76, 4)) >> 16);
                height = (int)(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(80, 4)) >> 16);
            }
        }
        else if (ver == 1 && p.Length >= 36)
        {
            trackId = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(p.Slice(28, 8));
            isInfinite = duration == ulong.MaxValue;
            if (p.Length >= 68) rotationDeg = ExtractTkhdRotationDegrees(p, 52);
            if (p.Length >= 96)
            {
                width = (int)(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(88, 4)) >> 16);
                height = (int)(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(92, 4)) >> 16);
            }
        }
    }

    private static void ParseEdts(
        ReadOnlySpan<byte> data, BoxSlice edtsBox, out bool hasEdts, out bool repeats, out ulong segmentDuration)
    {
        hasEdts = false;
        repeats = false;
        segmentDuration = 0;
        int pos = edtsBox.PayloadStart;
        int end = edtsBox.PayloadStart + edtsBox.PayloadLength;
        while (TryReadBox(data, ref pos, end, out BoxSlice child))
        {
            if (child.Tag != TagElst || child.PayloadLength < 8) continue;
            ReadOnlySpan<byte> p = data.Slice(child.PayloadStart, child.PayloadLength);
            byte ver = p[0];
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(0, 4)) & 0x00FFFFFFu;
            uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
            hasEdts = count > 0;
            repeats = (flags & 1u) != 0;

            int entryPos = 8;
            int entrySize = ver == 1 ? 20 : 12;
            for (uint i = 0; i < count && entryPos + entrySize <= p.Length; i++, entryPos += entrySize)
            {
                ulong segDur = ver == 1
                    ? BinaryPrimitives.ReadUInt64BigEndian(p.Slice(entryPos, 8))
                    : BinaryPrimitives.ReadUInt32BigEndian(p.Slice(entryPos, 4));
                long mediaTime = ver == 1
                    ? BinaryPrimitives.ReadInt64BigEndian(p.Slice(entryPos + 8, 8))
                    : BinaryPrimitives.ReadInt32BigEndian(p.Slice(entryPos + 4, 4));
                if (mediaTime >= 0)
                {
                    segmentDuration = segDur;
                    break;
                }
            }
            return;
        }
    }

    private static uint? ParseTrefAuxl(ReadOnlySpan<byte> data, BoxSlice trefBox)
    {
        int pos = trefBox.PayloadStart;
        int end = trefBox.PayloadStart + trefBox.PayloadLength;
        while (TryReadBox(data, ref pos, end, out BoxSlice child))
        {
            if (child.Tag == TagAuxl && child.PayloadLength >= 4)
                return BinaryPrimitives.ReadUInt32BigEndian(data.Slice(child.PayloadStart, 4));
        }
        return null;
    }

    private static void ParseMdia(
        ReadOnlySpan<byte> data, BoxSlice mdiaBox,
        out uint timescale, out ulong duration, out string handlerType,
        out BoxSlice stblBox, out bool hasStbl)
    {
        timescale = 1000;
        duration = 0;
        handlerType = string.Empty;
        stblBox = default;
        hasStbl = false;

        int pos = mdiaBox.PayloadStart;
        int end = mdiaBox.PayloadStart + mdiaBox.PayloadLength;
        while (TryReadBox(data, ref pos, end, out BoxSlice child))
        {
            if (child.Tag == TagMdhd)
            {
                ReadOnlySpan<byte> p = data.Slice(child.PayloadStart, child.PayloadLength);
                if (p.Length >= 20 && p[0] == 0)
                {
                    timescale = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(12, 4));
                    uint dur32 = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(16, 4));
                    duration = dur32 == uint.MaxValue ? 0UL : dur32;
                }
                else if (p.Length >= 32 && p[0] == 1)
                {
                    timescale = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(20, 4));
                    ulong dur64 = BinaryPrimitives.ReadUInt64BigEndian(p.Slice(24, 8));
                    duration = dur64 == ulong.MaxValue ? 0UL : dur64;
                }
            }
            else if (child.Tag == TagHdlr && child.PayloadLength >= 12)
            {
                handlerType = ReadFourCc(data, child.PayloadStart + 8);
            }
            else if (child.Tag == TagMinf)
            {
                int iPos = child.PayloadStart;
                int iEnd = child.PayloadStart + child.PayloadLength;
                while (TryReadBox(data, ref iPos, iEnd, out BoxSlice minfChild))
                {
                    if (minfChild.Tag == TagStbl)
                    {
                        stblBox = minfChild;
                        hasStbl = true;
                        break;
                    }
                }
            }
        }
    }

    private static void ParseStsd(
        ReadOnlySpan<byte> p,
        out string codecFourCc, out int width, out int height, out byte[]? codecConfig,
        out IsoBmffCleanAperture? clap, out int rotDeg, out int? mirrorAxis,
        out bool hasColr, out int mc, out bool fullRange, out string? auxUrn)
    {
        codecFourCc = string.Empty;
        width = height = rotDeg = 0;
        codecConfig = null;
        clap = null;
        mirrorAxis = null;
        hasColr = false;
        mc = 6;
        fullRange = true;
        auxUrn = null;

        if (p.Length < 16) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        if (count == 0) return;

        int pos = 8;
        if (!TryReadBox(p, ref pos, p.Length, out BoxSlice entry)) return;

        codecFourCc = FourCcToString(entry.Tag);
        if (entry.PayloadLength < VisualSampleEntryHeaderSize) return;

        ReadOnlySpan<byte> ep = p.Slice(entry.PayloadStart, entry.PayloadLength);
        width = BinaryPrimitives.ReadUInt16BigEndian(ep.Slice(24, 2));
        height = BinaryPrimitives.ReadUInt16BigEndian(ep.Slice(26, 2));

        int subPos = VisualSampleEntryHeaderSize;
        while (TryReadBox(ep, ref subPos, ep.Length, out BoxSlice sub))
        {
            ReadOnlySpan<byte> sp = ep.Slice(sub.PayloadStart, sub.PayloadLength);
            switch (sub.Tag)
            {
                case TagAv1C:
                case TagHvcC:
                case TagAvcC:
                case TagVpcC:
                case TagEsds:
                    codecConfig = sp.ToArray();
                    break;
                case TagClap:
                    clap = IsoBmffGridHelper.ParseClap(sp);
                    break;
                case TagIrot when sp.Length >= 1:
                    rotDeg = (sp[0] & 3) * 90;
                    break;
                case TagImir when sp.Length >= 1:
                    mirrorAxis = sp[0] & 1;
                    break;
                case TagColr when sp.Length >= 11 && BinaryPrimitives.ReadUInt32BigEndian(sp.Slice(0, 4)) == TagNclx:
                    mc = BinaryPrimitives.ReadUInt16BigEndian(sp.Slice(8, 2));
                    fullRange = (sp[10] & 0x80) != 0;
                    hasColr = true;
                    break;
                case TagAuxC when sp.Length > 4:
                case TagAuxi when sp.Length > 4:
                {
                    ReadOnlySpan<byte> urnBytes = sp[4..];
                    int nul = urnBytes.IndexOf((byte)0);
                    if (nul >= 0) urnBytes = urnBytes[..nul];
                    auxUrn = Encoding.ASCII.GetString(urnBytes);
                    break;
                }
            }
        }
    }

    private static void ParseStts(ReadOnlySpan<byte> p, List<(uint Count, uint Delta)> list)
    {
        if (p.Length < 8) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 8 <= p.Length; i++, pos += 8)
            list.Add((BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4)), BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos + 4, 4))));
    }

    private static bool ParseCtts(ReadOnlySpan<byte> p, List<(uint Count, long Offset)> list)
    {
        if (p.Length < 8) return false;
        byte ver = p[0];
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 8 <= p.Length; i++, pos += 8)
        {
            uint cnt = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4));
            long off = ver == 0
                ? BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos + 4, 4))
                : BinaryPrimitives.ReadInt32BigEndian(p.Slice(pos + 4, 4));
            list.Add((cnt, off));
        }
        return list.Count > 0;
    }

    private static HashSet<uint>? ParseStss(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8) return null;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        var set = new HashSet<uint>((int)Math.Min(count, 4096u));
        int pos = 8;
        for (uint i = 0; i < count && pos + 4 <= p.Length; i++, pos += 4)
            set.Add(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4)));
        return set;
    }

    private static void ParseStsc(ReadOnlySpan<byte> p, List<StscEntry> list)
    {
        if (p.Length < 8) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 12 <= p.Length; i++, pos += 12)
        {
            uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4));
            uint spc = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos + 4, 4));
            list.Add(new StscEntry(firstChunk, spc));
        }
    }

    private static void ParseStsz(ReadOnlySpan<byte> p, out uint uniformSize, out uint sampleCount, out List<uint>? sizes)
    {
        uniformSize = 0;
        sampleCount = 0;
        sizes = null;
        if (p.Length < 12) return;
        uniformSize = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        sampleCount = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(8, 4));
        if (uniformSize != 0 || sampleCount == 0 || sampleCount > MaxSamplesPerTrack) return;
        sizes = new List<uint>((int)Math.Min(sampleCount, 4096u));
        int pos = 12;
        for (uint i = 0; i < sampleCount && pos + 4 <= p.Length; i++, pos += 4)
            sizes.Add(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4)));
    }

    private static void ParseStco(ReadOnlySpan<byte> p, List<ulong> offsets)
    {
        if (p.Length < 8) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 4 <= p.Length; i++, pos += 4)
            offsets.Add(BinaryPrimitives.ReadUInt32BigEndian(p.Slice(pos, 4)));
    }

    private static void ParseCo64(ReadOnlySpan<byte> p, List<ulong> offsets)
    {
        if (p.Length < 8) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 8 <= p.Length; i++, pos += 8)
            offsets.Add(BinaryPrimitives.ReadUInt64BigEndian(p.Slice(pos, 8)));
    }

    private static bool TryBuildSamples(
        long availableLength,
        long baseOffset,
        uint declaredSampleCount,
        uint uniformSize,
        List<uint>? sampleSizes,
        List<StscEntry> stsc,
        List<ulong> chunkOffsets,
        List<(uint Count, uint Delta)> stts,
        List<(uint Count, long Offset)>? ctts,
        HashSet<uint>? syncSamples,
        out IsoBmffTrackSample[] samples,
        out int[] displayOrder)
    {
        samples = [];
        displayOrder = [];
        if (declaredSampleCount == 0 || declaredSampleCount > MaxSamplesPerTrack || stsc.Count == 0 || chunkOffsets.Count == 0)
            return false;
        if (uniformSize == 0 && (sampleSizes is null || sampleSizes.Count < declaredSampleCount))
            return false;

        int n = (int)declaredSampleCount;
        samples = new IsoBmffTrackSample[n];
        int sttsIdx = 0;
        uint sttsRem = stts.Count > 0 ? stts[0].Count : 0;
        int cttsIdx = 0;
        uint cttsRem = ctts is { Count: > 0 } ? ctts[0].Count : 0;
        long dts = 0;

        int sampleIdx = 0;
        int stscIdx = 0;
        for (int chunkIdx = 0; chunkIdx < chunkOffsets.Count && sampleIdx < n; chunkIdx++)
        {
            uint chunkNum = (uint)(chunkIdx + 1);
            while (stscIdx + 1 < stsc.Count && stsc[stscIdx + 1].FirstChunk <= chunkNum)
                stscIdx++;

            uint spc = stsc[stscIdx].SamplesPerChunk;
            if (spc == 0) return false;
            ulong curOff = chunkOffsets[chunkIdx];

            for (uint j = 0; j < spc && sampleIdx < n; j++)
            {
                uint len = uniformSize != 0 ? uniformSize : sampleSizes![sampleIdx];
                if (len == 0 || len > int.MaxValue || curOff > (ulong)availableLength || (ulong)len > (ulong)availableLength - curOff)
                    return false;

                uint delta = 0;
                while (sttsRem == 0 && sttsIdx + 1 < stts.Count)
                {
                    sttsIdx++;
                    sttsRem = stts[sttsIdx].Count;
                }
                if (sttsRem > 0) { delta = stts[sttsIdx].Delta; sttsRem--; }

                long ctsOffset = 0;
                if (ctts is not null)
                {
                    while (cttsRem == 0 && cttsIdx + 1 < ctts.Count)
                    {
                        cttsIdx++;
                        cttsRem = ctts[cttsIdx].Count;
                    }
                    if (cttsRem > 0) { ctsOffset = ctts[cttsIdx].Offset; cttsRem--; }
                }

                bool isSync = syncSamples is null || syncSamples.Contains((uint)(sampleIdx + 1));
                samples[sampleIdx] = new IsoBmffTrackSample(baseOffset + (long)curOff, (int)len, dts, dts + ctsOffset, delta, isSync);
                curOff += len;
                dts += delta;
                sampleIdx++;
            }
        }

        if (sampleIdx != n) return false;

        displayOrder = new int[n];
        for (int i = 0; i < n; i++) displayOrder[i] = i;
        if (ctts is not null && n > 1)
        {
            IsoBmffTrackSample[] localSamples = samples;
            Array.Sort(displayOrder, (a, b) =>
            {
                int cmp = localSamples[a].CompositionTimestamp.CompareTo(localSamples[b].CompositionTimestamp);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }
        return true;
    }

    private static bool TryReadBox(ReadOnlySpan<byte> data, ref int pos, int end, out BoxSlice box)
    {
        box = default;
        if (pos + 8 > end) return false;
        uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        ulong sz = sz32 == 0 ? (ulong)(end - pos) : sz32;
        int hdr = 8;
        if (sz32 == 1)
        {
            if (pos + 16 > end) return false;
            sz = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
            hdr = 16;
        }
        if (sz < (ulong)hdr || sz > (ulong)(end - pos)) return false;

        uint tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
        box = new BoxSlice(tag, pos + hdr, (int)sz - hdr);
        pos += (int)sz;
        return true;
    }

    private static string ReadFourCc(ReadOnlySpan<byte> data, int offset) =>
        Encoding.ASCII.GetString(data.Slice(offset, 4));

    private static string FourCcToString(uint tag)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, tag);
        return Encoding.ASCII.GetString(b);
    }

    private const uint TagFtyp = 0x66747970; // 'ftyp'
    private const uint TagMoov = 0x6D6F6F76; // 'moov'
    private const uint TagMvhd = 0x6D766864; // 'mvhd'
    private const uint TagTrak = 0x7472616B; // 'trak'
    private const uint TagTkhd = 0x746B6864; // 'tkhd'
    private const uint TagEdts = 0x65647473; // 'edts'
    private const uint TagElst = 0x656C7374; // 'elst'
    private const uint TagTref = 0x74726566; // 'tref'
    private const uint TagAuxl = 0x6175786C; // 'auxl'
    private const uint TagMdia = 0x6D646961; // 'mdia'
    private const uint TagMdhd = 0x6D646864; // 'mdhd'
    private const uint TagHdlr = 0x68646C72; // 'hdlr'
    private const uint TagMinf = 0x6D696E66; // 'minf'
    private const uint TagStbl = 0x7374626C; // 'stbl'
    private const uint TagStsd = 0x73747364; // 'stsd'
    private const uint TagStts = 0x73747473; // 'stts'
    private const uint TagCtts = 0x63747473; // 'ctts'
    private const uint TagStss = 0x73747373; // 'stss'
    private const uint TagStsc = 0x73747363; // 'stsc'
    private const uint TagStsz = 0x7374737A; // 'stsz'
    private const uint TagStco = 0x7374636F; // 'stco'
    private const uint TagCo64 = 0x636F3634; // 'co64'
    private const uint TagAv1C = 0x61763143; // 'av1C'
    private const uint TagHvcC = 0x68766343; // 'hvcC'
    private const uint TagClap = 0x636C6170; // 'clap'
    private const uint TagIrot = 0x69726F74; // 'irot'
    private const uint TagImir = 0x696D6972; // 'imir'
    private const uint TagColr = 0x636F6C72; // 'colr'
    private const uint TagNclx = 0x6E636C78; // 'nclx'
    private const uint TagAuxC = 0x61757843; // 'auxC'
    private const uint TagAuxi = 0x61757869; // 'auxi'
}
