using System.Buffers.Binary;

namespace Morion.Graphics.Imaging.NextGen;

public static partial class IsoBmffTrackParser
{
    private const uint TagMvex = 0x6D766578; // 'mvex'
    private const uint TagTrex = 0x74726578; // 'trex'
    private const uint TagMoof = 0x6D6F6F66; // 'moof'
    private const uint TagTraf = 0x74726166; // 'traf'
    private const uint TagTfhd = 0x74666864; // 'tfhd'
    private const uint TagTfdt = 0x74666474; // 'tfdt'
    private const uint TagTrun = 0x7472756E; // 'trun'
    private const uint TagAvcC = 0x61766343; // 'avcC'
    private const uint TagVpcC = 0x76706343; // 'vpcC'
    private const uint TagEsds = 0x65736473; // 'esds'

    private readonly record struct TrexDefaults(
        uint TrackId,
        uint DefaultSampleDuration,
        uint DefaultSampleSize,
        uint DefaultSampleFlags);

    private static Dictionary<uint, TrexDefaults> ParseMvex(ReadOnlySpan<byte> data, BoxSlice mvexBox)
    {
        var map = new Dictionary<uint, TrexDefaults>();
        int pos = mvexBox.PayloadStart;
        int end = mvexBox.PayloadStart + mvexBox.PayloadLength;
        while (TryReadBox(data, ref pos, end, out BoxSlice child))
        {
            if (child.Tag != TagTrex || child.PayloadLength < 24) continue;
            ReadOnlySpan<byte> p = data.Slice(child.PayloadStart, child.PayloadLength);
            uint trackId = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
            uint defDur = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(12, 4));
            uint defSize = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(16, 4));
            uint defFlags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(20, 4));
            map[trackId] = new TrexDefaults(trackId, defDur, defSize, defFlags);
        }
        return map;
    }

    private static void ParseAndAppendMoof(
        ReadOnlySpan<byte> moofPayload,
        long moofStartOffset,
        long fileEndOffset,
        Dictionary<uint, TrexDefaults> trexMap,
        Dictionary<uint, List<IsoBmffTrackSample>> trackSamples,
        Dictionary<uint, long> nextDtsByTrack)
    {
        int pos = 0;
        int end = moofPayload.Length;
        while (TryReadBox(moofPayload, ref pos, end, out BoxSlice child))
        {
            if (child.Tag != TagTraf) continue;
            ParseTraf(moofPayload, child, moofStartOffset, fileEndOffset, trexMap, trackSamples, nextDtsByTrack);
        }
    }

    private static void ParseTraf(
        ReadOnlySpan<byte> moofPayload,
        BoxSlice trafBox,
        long moofStartOffset,
        long fileEndOffset,
        Dictionary<uint, TrexDefaults> trexMap,
        Dictionary<uint, List<IsoBmffTrackSample>> trackSamples,
        Dictionary<uint, long> nextDtsByTrack)
    {
        uint trackId = 0;
        bool hasTfhd = false;
        long baseDataOffset = moofStartOffset;
        uint defDur = 0, defSize = 0, defFlags = 0;
        bool hasTfdt = false;
        long baseMediaDecodeTime = 0;
        var truns = new List<BoxSlice>();

        int pos = trafBox.PayloadStart;
        int end = trafBox.PayloadStart + trafBox.PayloadLength;
        while (TryReadBox(moofPayload, ref pos, end, out BoxSlice child))
        {
            ReadOnlySpan<byte> p = moofPayload.Slice(child.PayloadStart, child.PayloadLength);
            switch (child.Tag)
            {
                case TagTfhd when p.Length >= 8:
                {
                    uint flags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(0, 4)) & 0x00FFFFFFu;
                    trackId = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
                    hasTfhd = true;
                    if (trexMap.TryGetValue(trackId, out TrexDefaults td))
                    {
                        defDur = td.DefaultSampleDuration;
                        defSize = td.DefaultSampleSize;
                        defFlags = td.DefaultSampleFlags;
                    }
                    int off = 8;
                    if ((flags & 0x000001u) != 0 && off + 8 <= p.Length)
                    {
                        ulong bdo = BinaryPrimitives.ReadUInt64BigEndian(p.Slice(off, 8));
                        if (bdo <= long.MaxValue) baseDataOffset = (long)bdo;
                        off += 8;
                    }
                    if ((flags & 0x000002u) != 0 && off + 4 <= p.Length) off += 4; // sample_description_index
                    if ((flags & 0x000008u) != 0 && off + 4 <= p.Length) { defDur = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); off += 4; }
                    if ((flags & 0x000010u) != 0 && off + 4 <= p.Length) { defSize = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); off += 4; }
                    if ((flags & 0x000020u) != 0 && off + 4 <= p.Length) { defFlags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); }
                    break;
                }
                case TagTfdt when p.Length >= 8:
                {
                    byte ver = p[0];
                    if (ver == 1 && p.Length >= 12)
                    {
                        ulong t = BinaryPrimitives.ReadUInt64BigEndian(p.Slice(4, 8));
                        baseMediaDecodeTime = t <= long.MaxValue ? (long)t : 0;
                        hasTfdt = true;
                    }
                    else if (ver == 0)
                    {
                        baseMediaDecodeTime = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
                        hasTfdt = true;
                    }
                    break;
                }
                case TagTrun:
                    truns.Add(child);
                    break;
            }
        }

        if (!hasTfhd || truns.Count == 0) return;
        if (!trackSamples.TryGetValue(trackId, out List<IsoBmffTrackSample>? list))
        {
            list = [];
            trackSamples[trackId] = list;
        }
        long dts = hasTfdt ? baseMediaDecodeTime : nextDtsByTrack.GetValueOrDefault(trackId, 0L);

        foreach (BoxSlice trun in truns)
        {
            ReadOnlySpan<byte> p = moofPayload.Slice(trun.PayloadStart, trun.PayloadLength);
            if (p.Length < 8) continue;
            byte ver = p[0];
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(0, 4)) & 0x00FFFFFFu;
            uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(4, 4));
            if (sampleCount == 0 || list.Count + sampleCount > MaxSamplesPerTrack) continue;

            int off = 8;
            long dataOffset = baseDataOffset;
            if ((flags & 0x000001u) != 0)
            {
                if (off + 4 > p.Length) continue;
                dataOffset = baseDataOffset + BinaryPrimitives.ReadInt32BigEndian(p.Slice(off, 4));
                off += 4;
            }
            bool hasFirstFlags = (flags & 0x000004u) != 0;
            uint firstSampleFlags = defFlags;
            if (hasFirstFlags)
            {
                if (off + 4 > p.Length) continue;
                firstSampleFlags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4));
                off += 4;
            }
            bool hasDur = (flags & 0x000100u) != 0;
            bool hasSize = (flags & 0x000200u) != 0;
            bool hasFlags = (flags & 0x000400u) != 0;
            bool hasCto = (flags & 0x000800u) != 0;
            int entryBytes = (hasDur ? 4 : 0) + (hasSize ? 4 : 0) + (hasFlags ? 4 : 0) + (hasCto ? 4 : 0);

            long curOff = dataOffset;
            for (uint i = 0; i < sampleCount && off + entryBytes <= p.Length; i++)
            {
                uint dur = defDur;
                uint size = defSize;
                uint sFlags = (i == 0 && hasFirstFlags) ? firstSampleFlags : defFlags;
                long cto = 0;

                if (hasDur) { dur = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); off += 4; }
                if (hasSize) { size = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); off += 4; }
                if (hasFlags) { sFlags = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4)); off += 4; }
                if (hasCto)
                {
                    cto = ver == 0
                        ? BinaryPrimitives.ReadUInt32BigEndian(p.Slice(off, 4))
                        : BinaryPrimitives.ReadInt32BigEndian(p.Slice(off, 4));
                    off += 4;
                }

                if (size == 0 || size > int.MaxValue || curOff < 0 || curOff > fileEndOffset - size) break;
                // ISO 14496-12 sample_is_non_sync_sample is bit 16 (0x00010000)
                bool isSync = (sFlags & 0x00010000u) == 0;
                list.Add(new IsoBmffTrackSample(curOff, (int)size, dts, dts + cto, dur, isSync));
                curOff += size;
                dts += dur;
            }
        }
        nextDtsByTrack[trackId] = dts;
    }

    private static IsoBmffTrackInfo RebuildTrackWithSamples(IsoBmffTrackInfo orig, List<IsoBmffTrackSample> extraSamples)
    {
        var merged = new IsoBmffTrackSample[orig.Samples.Count + extraSamples.Count];
        for (int i = 0; i < orig.Samples.Count; i++) merged[i] = orig.Samples[i];
        for (int i = 0; i < extraSamples.Count; i++) merged[orig.Samples.Count + i] = extraSamples[i];

        int n = merged.Length;
        var displayOrder = new int[n];
        for (int i = 0; i < n; i++) displayOrder[i] = i;
        if (n > 1)
        {
            Array.Sort(displayOrder, (a, b) =>
            {
                int cmp = merged[a].CompositionTimestamp.CompareTo(merged[b].CompositionTimestamp);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        return new IsoBmffTrackInfo
        {
            TrackId = orig.TrackId,
            HandlerType = orig.HandlerType,
            CodecFourCc = orig.CodecFourCc,
            Width = orig.Width,
            Height = orig.Height,
            Timescale = orig.Timescale,
            Duration = orig.Duration,
            CodecConfig = orig.CodecConfig,
            CleanAperture = orig.CleanAperture,
            RotationDegrees = orig.RotationDegrees,
            MirrorAxis = orig.MirrorAxis,
            HasColr = orig.HasColr,
            MatrixCoefficients = orig.MatrixCoefficients,
            FullRange = orig.FullRange,
            AuxiliaryTypeUrn = orig.AuxiliaryTypeUrn,
            ReferencedTrackId = orig.ReferencedTrackId,
            HasEditList = orig.HasEditList,
            EditListRepeats = orig.EditListRepeats,
            EditSegmentDuration = orig.EditSegmentDuration,
            TrackHeaderDuration = orig.TrackHeaderDuration,
            TrackHeaderDurationInfinite = orig.TrackHeaderDurationInfinite,
            Samples = merged,
            DisplayOrderIndices = displayOrder
        };
    }

    private static int ExtractTkhdRotationDegrees(ReadOnlySpan<byte> p, int matrixOffset)
    {
        if (matrixOffset + 16 > p.Length) return 0;
        // Fixed 16.16 matrix [a, b, u, c, d, v, x, y, w]
        double a = BinaryPrimitives.ReadInt32BigEndian(p.Slice(matrixOffset, 4)) / 65536.0;
        double b = BinaryPrimitives.ReadInt32BigEndian(p.Slice(matrixOffset + 4, 4)) / 65536.0;
        double c = BinaryPrimitives.ReadInt32BigEndian(p.Slice(matrixOffset + 12, 4)) / 65536.0;
        double d = BinaryPrimitives.ReadInt32BigEndian(p.Slice(matrixOffset + 16, 4)) / 65536.0;
        if (Math.Abs(a) < 0.01 && Math.Abs(d) < 0.01)
        {
            if (b > 0.5 && c < -0.5) return 90;
            if (b < -0.5 && c > 0.5) return 270;
        }
        else if (a < -0.5 && d < -0.5)
        {
            return 180;
        }
        return 0;
    }
}
