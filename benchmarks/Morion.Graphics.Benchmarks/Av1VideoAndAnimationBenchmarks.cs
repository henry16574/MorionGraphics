using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Video;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// AV1 Inter-frame 動畫、視訊解封裝（IVF / MP4 / AVIS）與多解析度純託管解碼之時間與記憶體基準測試。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class Av1VideoAndAnimationBenchmarks
{
    private byte[] _aomPFrameIvf = [];
    private byte[] _aomPFrameMp4 = [];
    private byte[] _aomAltRefMp4 = [];
    private byte[] _aom10BitIvf = [];
    private byte[] _svtInterMp4 = [];
    private byte[] _rav1eInterIvf = [];
    private byte[] _aomAlphaAvis = [];
    private byte[] _qvgaSvtMp4 = [];
    private byte[] _p360Aom1TMp4 = [];
    private byte[] _p360Aom4TMp4 = [];
    private byte[] _fhdSvt4TMp4 = [];
    private byte[] _uhdSvt16TMp4 = [];
    private int _expectedLargeFrames = 30;
    private int _expectedUhdFrames = 15;

    [GlobalSetup]
    public void Setup()
    {
        Av1CodecBootstrap.Register();
        string animDir = Path.Combine(Vp8DeblockingBenchmarks.FindFixturesDir(), "Av1Anim");
        _aomPFrameIvf = File.ReadAllBytes(Path.Combine(animDir, "aom_inter_pframe.ivf"));
        _aomPFrameMp4 = File.ReadAllBytes(Path.Combine(animDir, "aom_inter_pframe.mp4"));
        _aomAltRefMp4 = File.ReadAllBytes(Path.Combine(animDir, "aom_inter_altref_tools.mp4"));
        _aom10BitIvf = File.ReadAllBytes(Path.Combine(animDir, "aom_inter_10bit.ivf"));
        _svtInterMp4 = File.ReadAllBytes(Path.Combine(animDir, "svt_inter.mp4"));
        _rav1eInterIvf = File.ReadAllBytes(Path.Combine(animDir, "rav1e_inter.ivf"));
        _aomAlphaAvis = File.ReadAllBytes(Path.Combine(animDir, "aom_inter_alpha.avif"));

        string? benchDir = Environment.GetEnvironmentVariable("MORION_AV1_BENCH_DIR");
        if (!string.IsNullOrWhiteSpace(benchDir) && Directory.Exists(benchDir))
        {
            _qvgaSvtMp4 = ReadOptional(Path.Combine(benchDir, "qvga_320x240_30f_svt.mp4"));
            _p360Aom1TMp4 = ReadOptional(Path.Combine(benchDir, "p360_640x360_30f_aom_1t.mp4"));
            _p360Aom4TMp4 = ReadOptional(Path.Combine(benchDir, "p360_640x360_30f_aom_4t.mp4"));
            _fhdSvt4TMp4 = ReadOptional(Path.Combine(benchDir, "fhd_1920x1080_30f_svt_4t.mp4"));
            _uhdSvt16TMp4 = ReadOptional(Path.Combine(benchDir, "uhd_3840x2160_15f_svt_16t.mp4"));
            _expectedLargeFrames = 30;
            _expectedUhdFrames = 15;
        }
        else
        {
            _qvgaSvtMp4 = [];
            _p360Aom1TMp4 = [];
            _p360Aom4TMp4 = [];
            _fhdSvt4TMp4 = [];
            _uhdSvt16TMp4 = [];
            _expectedLargeFrames = 0;
            _expectedUhdFrames = 0;
        }

        // Sanity checks: every clip present must decode its full expected frame count
        EnsureVideoFrames(_aomPFrameIvf, 8, "aom_inter_pframe.ivf");
        EnsureVideoFrames(_aomPFrameMp4, 8, "aom_inter_pframe.mp4");
        EnsureVideoFrames(_aomAltRefMp4, 8, "aom_inter_altref_tools.mp4");
        EnsureVideoFrames(_aom10BitIvf, 8, "aom_inter_10bit.ivf");
        EnsureVideoFrames(_svtInterMp4, 8, "svt_inter.mp4");
        EnsureVideoFrames(_rav1eInterIvf, 8, "rav1e_inter.ivf");
        if (_qvgaSvtMp4.Length > 0) EnsureVideoFrames(_qvgaSvtMp4, _expectedLargeFrames, "qvga_320x240_30f_svt.mp4");
        if (_p360Aom1TMp4.Length > 0) EnsureVideoFrames(_p360Aom1TMp4, _expectedLargeFrames, "p360_640x360_30f_aom_1t.mp4");
        if (_p360Aom4TMp4.Length > 0) EnsureVideoFrames(_p360Aom4TMp4, _expectedLargeFrames, "p360_640x360_30f_aom_4t.mp4");
        if (_fhdSvt4TMp4.Length > 0) EnsureVideoFrames(_fhdSvt4TMp4, 30, "fhd_1920x1080_30f_svt_4t.mp4");
        if (_uhdSvt16TMp4.Length > 0) EnsureVideoFrames(_uhdSvt16TMp4, _expectedUhdFrames, "uhd_3840x2160_15f_svt_16t.mp4");
        if (!Av1SoftwareImageCodec.Instance.TryDecodeAnimated(_aomAlphaAvis, out AnimatedImage? anim, out string? err) || anim.Frames.Count != 8)
            throw new InvalidOperationException($"Sanity check failed on aom_inter_alpha.avif: {err}");
    }

    [BenchmarkCategory("AV1_Demux_64x48_8f")]
    [Benchmark]
    public int Demux_Ivf_8f()
    {
        if (!IvfDemuxer.TryOpen(_aomPFrameIvf, out IvfDemuxer? d, out _)) return 0;
        using (d)
        {
            int total = 0;
            while (d.TryReadNextPacket(out VideoPacket? p)) total += p.Payload.Length;
            return total;
        }
    }

    [BenchmarkCategory("AV1_Demux_64x48_8f")]
    [Benchmark]
    public int Demux_Mp4_8f()
    {
        if (!Mp4VideoDemuxer.TryOpen(_aomPFrameMp4, out Mp4VideoDemuxer? d, out _)) return 0;
        using (d)
        {
            int total = 0;
            while (d.TryReadNextPacket(out VideoPacket? p)) total += p.Payload.Length;
            return total;
        }
    }

    [BenchmarkCategory("AV1_Demux_64x48_8f")]
    [Benchmark]
    public int Demux_Avis_8f() =>
        IsoBmffTrackParser.TryParse(_aomAlphaAvis, out IsoBmffMovieInfo? m) && m?.PrimaryVisualTrack is not null
            ? m.PrimaryVisualTrack.Samples.Count
            : 0;

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_AomPFrame_Ivf_8f() => DecodeAllViaVideoReader(_aomPFrameIvf);

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_AomAltRef_Mp4_8f() => DecodeAllViaVideoReader(_aomAltRefMp4);

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_Aom10Bit_Ivf_8f() => DecodeAllViaVideoReader(_aom10BitIvf);

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_SvtPyramid_Mp4_8f() => DecodeAllViaVideoReader(_svtInterMp4);

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_Rav1eSeg_Ivf_8f() => DecodeAllViaVideoReader(_rav1eInterIvf);

    [BenchmarkCategory("AV1_Decode_Fixtures_8f")]
    [Benchmark]
    public int Decode_AomAlpha_Avis_8f() =>
        Av1SoftwareImageCodec.Instance.TryDecodeAnimated(_aomAlphaAvis, out AnimatedImage? anim, out _)
            ? anim.Frames.Count
            : 0;

    private static byte[] ReadOptional(string path) => File.Exists(path) ? File.ReadAllBytes(path) : [];

    private static byte[] RequireBenchClip(byte[] data, string name)
    {
        if (data.Length == 0)
            throw new InvalidOperationException($"Missing AV1 benchmark clip '{name}'. Set MORION_AV1_BENCH_DIR to the directory containing real high-resolution video fixtures.");
        return data;
    }

    [BenchmarkCategory("AV1_Decode_320x240_30f")]
    [Benchmark]
    public int Decode_320x240_Svt_VideoReader_Rgba() => DecodeAllViaVideoReader(RequireBenchClip(_qvgaSvtMp4, "qvga_320x240_30f_svt.mp4"));

    [BenchmarkCategory("AV1_Decode_640x360_30f")]
    [Benchmark]
    public int Decode_640x360_1Tile_VideoReader_Rgba() => DecodeAllViaVideoReader(RequireBenchClip(_p360Aom1TMp4, "p360_640x360_30f_aom_1t.mp4"));

    [BenchmarkCategory("AV1_Decode_640x360_30f")]
    [Benchmark]
    public int Decode_640x360_4Tile_VideoReader_Rgba_Parallel() => DecodeAllViaVideoReader(RequireBenchClip(_p360Aom4TMp4, "p360_640x360_30f_aom_4t.mp4"));

    [BenchmarkCategory("AV1_Decode_640x360_30f")]
    [Benchmark]
    public int Decode_640x360_4Tile_VideoReader_ReusedBuffer() => DecodeAllReusingBuffer(RequireBenchClip(_p360Aom4TMp4, "p360_640x360_30f_aom_4t.mp4"));

    [BenchmarkCategory("AV1_Decode_1080p_30f")]
    [Benchmark]
    public int Decode_1080p_Svt_4Tile_VideoReader_Rgba() => DecodeAllViaVideoReader(RequireBenchClip(_fhdSvt4TMp4, "fhd_1920x1080_30f_svt_4t.mp4"));

    [BenchmarkCategory("AV1_Decode_1080p_30f")]
    [Benchmark]
    public int Decode_1080p_Svt_4Tile_VideoReader_ReusedBuffer() => DecodeAllReusingBuffer(RequireBenchClip(_fhdSvt4TMp4, "fhd_1920x1080_30f_svt_4t.mp4"));

    [BenchmarkCategory("AV1_Decode_4K_15f")]
    [Benchmark]
    public int Decode_4K_Svt_16Tile_VideoReader_Rgba() => DecodeAllViaVideoReader(RequireBenchClip(_uhdSvt16TMp4, "uhd_3840x2160_15f_svt_16t.mp4"));

    [BenchmarkCategory("AV1_Decode_4K_15f")]
    [Benchmark]
    public int Decode_4K_Svt_16Tile_VideoReader_ReusedBuffer() => DecodeAllReusingBuffer(RequireBenchClip(_uhdSvt16TMp4, "uhd_3840x2160_15f_svt_16t.mp4"));

    private static int DecodeAllViaVideoReader(byte[] data)
    {
        if (!VideoReader.TryOpen(data, out VideoReader? reader, out _)) return 0;
        using (reader)
        {
            int checksum = 0;
            while (reader.TryReadNextFrame(out VideoFrame? f))
                checksum += f.Image.Width;
            return checksum;
        }
    }

    private static int DecodeAllReusingBuffer(byte[] data)
    {
        if (!VideoReader.TryOpen(data, out VideoReader? reader, out _)) return 0;
        using (reader)
        {
            var reusable = new RgbaImage(
                reader.StreamInfo.Width,
                reader.StreamInfo.Height,
                new byte[reader.StreamInfo.Width * reader.StreamInfo.Height * 4]);
            int checksum = 0;
            while (reader.TryReadNextFrameInto(reusable, out VideoFrame? f))
                checksum += f.Image.Width;
            return checksum;
        }
    }

    private static void EnsureVideoFrames(byte[] data, int expectedFrames, string label)
    {
        if (!VideoReader.TryOpen(data, out VideoReader? reader, out string? error))
            throw new InvalidOperationException($"Sanity open failed on {label}: {error}");
        using (reader)
        {
            int count = 0;
            while (reader.TryReadNextFrame(out _)) count++;
            if (count != expectedFrames)
                throw new InvalidOperationException($"Sanity frame count mismatch on {label}: expected {expectedFrames}, got {count}.");
        }
    }

    private readonly byte[] _streamDst = new byte[65536];

    [BenchmarkCategory("AV1_Streaming_PixmapInto_8f")]
    [Benchmark]
    public int Decode_Aom10Bit_Ivf_8f_Pixmap() { if (!VideoReader.TryOpen(_aom10BitIvf, out VideoReader? r, out _)) return 0; using (r) { int n = 0; while (r.TryReadNextFramePixmap(out _)) n++; return n; } }
    [BenchmarkCategory("AV1_Streaming_PixmapInto_8f")]
    [Benchmark]
    public int Decode_Aom10Bit_Ivf_8f_PixmapInto_Rgba16() { if (!VideoReader.TryOpen(_aom10BitIvf, out VideoReader? r, out _)) return 0; using (r) { int n = 0; while (r.TryReadNextFramePixmapInto(_streamDst, out _)) n++; return n; } }
    [BenchmarkCategory("AV1_Streaming_PixmapInto_8f")]
    [Benchmark]
    public int Decode_AomAlpha_Avis_8f_PixmapInto_Bgra8() { if (!NextGenImageCodec.TryOpenAvifAnimation(_aomAlphaAvis, out IAnimatedImageDecoder? d) || d is null) return 0; using (d) { int n = 0; while (d.TryReadNextFramePixmapInto(_streamDst, out _, out _, PixelFormat.Bgra8888)) n++; return n; } }
}
