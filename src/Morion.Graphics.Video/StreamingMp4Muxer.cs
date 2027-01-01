using System.Buffers;
using System.Buffers.Binary;

namespace Morion.Graphics.Video;

/// <summary>
/// 純託管 ISO BMFF（MP4）串流寫入器：
/// 寫出 <c>ftyp</c>（<c>isom</c>/<c>iso2</c>/<c>mp41</c>）與使用 64 位元 <c>largesize</c> 之串流 <c>mdat</c>，
/// 並於 <see cref="Flush"/>／<see cref="Dispose"/> 時產出與 <see cref="Mp4VideoDemuxer"/> 及 <see cref="StreamMp4VideoDemuxer"/>
/// 完全相容之 <c>moov</c>（<c>mvhd</c>/<c>trak</c>/<c>tkhd</c>/<c>mdia</c>/<c>mdhd</c>/<c>hdlr</c>/<c>minf</c>/<c>vmhd</c>/<c>dinf</c>/<c>stbl</c>），
/// 偏移超出 <c>uint.MaxValue</c> 時自動切換為 <c>co64</c>。
/// </summary>
public sealed class StreamingMp4Muxer : IDisposable
{
    private const int FtypBoxSize = 28;
    private const int MdatHeaderSize = 16;

    private readonly record struct SampleRecord(
        long FileOffset,
        uint Length,
        uint DurationTicks,
        bool IsKeyFrame,
        int CompositionTimeOffset);

    private static readonly uint[] IdentityMatrix =
    [
        0x00010000u, 0u, 0u,
        0u, 0x00010000u, 0u,
        0u, 0u, 0x40000000u
    ];

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly long _streamStartOffset;
    private readonly long _mdatStartOffset;
    private readonly string _codecFourCc;
    private readonly int _width;
    private readonly int _height;
    private readonly uint _timescale;
    private byte[] _codecConfigBox;
    private readonly List<SampleRecord> _samples = [];
    private readonly MoovBuffer _moovBuffer;

    private long _mdatPayloadBytes;
    private ulong _totalDurationTicks;
    private bool _hasNonKeyFrame;
    private bool _hasCompositionOffset;
    private bool _hasNegativeCompositionOffset;
    private bool _hasTempMoov;
    private bool _hasFlushed;
    private bool _disposed;

    /// <summary>
    /// 建立寫入指定串流之 MP4 串流寫入器。
    /// </summary>
    /// <param name="stream">目標可寫串流。</param>
    /// <param name="codecFourCc">支援之編解碼器 FourCC：<c>av01</c>、<c>hvc1</c>、<c>hev1</c>、<c>avc1</c>、<c>mp4v</c> 或 <c>mjpg</c>。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timescale">軌道時間尺度（每秒 ticks 數，必須大於 0）。</param>
    /// <param name="codecConfig">選填編解碼器組態資料（原始 payload 或完整 <c>av1C</c>/<c>hvcC</c>/<c>avcC</c>/<c>esds</c> box）。</param>
    /// <param name="leaveOpen">處置時是否保留底層串流開啟狀態。</param>
    public StreamingMp4Muxer(
        Stream stream,
        string codecFourCc,
        int width,
        int height,
        uint timescale,
        ReadOnlySpan<byte> codecConfig = default,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("Target stream must be writable.", nameof(stream));

        string normalizedCodec = NormalizeAndValidateCodec(codecFourCc);
        ValidateParameters(width, height, timescale);

        _stream = stream;
        _leaveOpen = leaveOpen;
        _codecFourCc = normalizedCodec;
        _width = width;
        _height = height;
        _timescale = timescale;
        _codecConfigBox = BuildCodecConfigBox(normalizedCodec, codecConfig);
        _moovBuffer = new MoovBuffer(4096);

        _streamStartOffset = stream.CanSeek ? stream.Position : 0L;
        _mdatStartOffset = _streamStartOffset + FtypBoxSize;
        try
        {
            WriteInitialHeader();
        }
        catch
        {
            _moovBuffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 建立寫入指定檔案路徑之 MP4 串流寫入器。
    /// </summary>
    /// <param name="filePath">輸出 MP4 檔案路徑。</param>
    /// <param name="codecFourCc">支援之編解碼器 FourCC：<c>av01</c>、<c>hvc1</c>、<c>hev1</c>、<c>avc1</c>、<c>mp4v</c> 或 <c>mjpg</c>。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timescale">軌道時間尺度（每秒 ticks 數，必須大於 0）。</param>
    /// <param name="codecConfig">選填編解碼器組態資料（原始 payload 或完整 <c>av1C</c>/<c>hvcC</c>/<c>avcC</c>/<c>esds</c> box）。</param>
    public StreamingMp4Muxer(
        string filePath,
        string codecFourCc,
        int width,
        int height,
        uint timescale,
        ReadOnlySpan<byte> codecConfig = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string normalizedCodec = NormalizeAndValidateCodec(codecFourCc);
        ValidateParameters(width, height, timescale);
        byte[] configBox = BuildCodecConfigBox(normalizedCodec, codecConfig);

        var fileStream = new FileStream(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 65536);
        try
        {
            _stream = fileStream;
            _leaveOpen = false;
            _codecFourCc = normalizedCodec;
            _width = width;
            _height = height;
            _timescale = timescale;
            _codecConfigBox = configBox;
            _moovBuffer = new MoovBuffer(4096);

            _streamStartOffset = fileStream.CanSeek ? fileStream.Position : 0L;
            _mdatStartOffset = _streamStartOffset + FtypBoxSize;
            WriteInitialHeader();
        }
        catch
        {
            _moovBuffer?.Dispose();
            fileStream.Dispose();
            throw;
        }
    }

    /// <summary>目前已寫入之樣本總數。</summary>
    public int SampleCount => _samples.Count;

    /// <summary>視訊編解碼器 FourCC。</summary>
    public string CodecFourCc => _codecFourCc;

    /// <summary>
    /// 立即將單一已編碼視訊樣本寫入 <c>mdat</c> 並記錄其索引資訊。
    /// </summary>
    /// <param name="sampleData">樣本位元組資料（不可為空）。</param>
    /// <param name="durationTicks">樣本持續時間（以 <c>timescale</c> 為單位）。</param>
    /// <param name="isKeyFrame">是否為關鍵影格（Sync Sample）。</param>
    /// <param name="compositionTimeOffset">顯示時間相對於解碼時間之偏移（支援正負值）。</param>
    public void WriteSample(
        ReadOnlySpan<byte> sampleData,
        uint durationTicks,
        bool isKeyFrame = true,
        int compositionTimeOffset = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sampleData.IsEmpty)
            throw new ArgumentException("MP4 sample data cannot be empty.", nameof(sampleData));
        if (durationTicks == 0)
            throw new ArgumentOutOfRangeException(nameof(durationTicks), durationTicks, "Sample duration ticks must be greater than zero.");

        if (_hasTempMoov && _stream.CanSeek)
        {
            _stream.Position = _mdatStartOffset + MdatHeaderSize + _mdatPayloadBytes;
            _hasTempMoov = false;
        }

        long relativeOffset = (_mdatStartOffset - _streamStartOffset) + MdatHeaderSize + _mdatPayloadBytes;
        _stream.Write(sampleData);

        _samples.Add(new SampleRecord(relativeOffset, (uint)sampleData.Length, durationTicks, isKeyFrame, compositionTimeOffset));
        _mdatPayloadBytes += sampleData.Length;
        _totalDurationTicks += durationTicks;
        if (!isKeyFrame) _hasNonKeyFrame = true;
        if (compositionTimeOffset != 0)
        {
            _hasCompositionOffset = true;
            if (compositionTimeOffset < 0) _hasNegativeCompositionOffset = true;
        }
    }

    /// <summary>
    /// 在尚未呼叫 <see cref="Flush"/> 或 <see cref="Dispose"/> 前，更新編解碼器組態資料
    /// （供於編碼第一幀後才產出 <c>avcC</c>/<c>hvcC</c>/<c>av1C</c> 之編碼器補齊 <c>moov</c> 取樣項目 box）。
    /// </summary>
    /// <param name="codecConfig">原始 payload 或完整 <c>av1C</c>/<c>hvcC</c>/<c>avcC</c>/<c>esds</c> box。</param>
    public void UpdateCodecConfig(ReadOnlySpan<byte> codecConfig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hasFlushed || _hasTempMoov)
            throw new InvalidOperationException("Cannot update codec configuration after Flush() has finalized container metadata.");

        _codecConfigBox = BuildCodecConfigBox(_codecFourCc, codecConfig);
    }

    /// <summary>
    /// 在可尋址串流上回填 <c>mdat</c> 64 位元大小並寫出 <c>moov</c>，
    /// 隨後將游標復原至 <c>mdat</c> 尾端以便後續繼續寫入樣本。
    /// </summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FinalizeContainer(finalClose: false);
        _hasFlushed = true;
        _stream.Flush();
    }

    /// <summary>
    /// 最終化 <c>mdat</c> 與 <c>moov</c> 並安全處置底層串流（除非 <c>leaveOpen</c> 為 <c>true</c>）。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            FinalizeContainer(finalClose: true);
            _stream.Flush();
        }
        finally
        {
            _moovBuffer.Dispose();
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    private void WriteInitialHeader()
    {
        Span<byte> init = stackalloc byte[FtypBoxSize + MdatHeaderSize];

        // ftyp (28 bytes): isom / 0x200 / isom iso2 mp41
        BinaryPrimitives.WriteUInt32BigEndian(init[..4], FtypBoxSize);
        "ftyp"u8.CopyTo(init.Slice(4, 4));
        "isom"u8.CopyTo(init.Slice(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(init.Slice(12, 4), 0x00000200u);
        "isom"u8.CopyTo(init.Slice(16, 4));
        "iso2"u8.CopyTo(init.Slice(20, 4));
        "mp41"u8.CopyTo(init.Slice(24, 4));

        // mdat largesize header (16 bytes)
        BinaryPrimitives.WriteUInt32BigEndian(init.Slice(28, 4), 1u);
        "mdat"u8.CopyTo(init.Slice(32, 4));
        BinaryPrimitives.WriteUInt64BigEndian(init.Slice(36, 8), MdatHeaderSize);

        _stream.Write(init);
    }

    private void FinalizeContainer(bool finalClose)
    {
        if (!_stream.CanSeek)
            return;

        if (_hasTempMoov && finalClose)
            return;

        long mdatEnd = _mdatStartOffset + MdatHeaderSize + _mdatPayloadBytes;
        ulong mdatTotalSize = (ulong)MdatHeaderSize + (ulong)_mdatPayloadBytes;

        Span<byte> size64 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(size64, mdatTotalSize);
        _stream.Position = _mdatStartOffset + 8;
        _stream.Write(size64);

        _stream.Position = mdatEnd;
        if (_samples.Count > 0)
        {
            BuildMoov();
            _stream.Write(_moovBuffer.WrittenSpan);
        }

        if (finalClose)
        {
            _hasTempMoov = false;
        }
        else
        {
            _hasTempMoov = _samples.Count > 0;
            _stream.Position = mdatEnd;
        }
    }

    private void BuildMoov()
    {
        _moovBuffer.Reset();
        bool useVersion1 = _totalDurationTicks > uint.MaxValue;

        int moovStart = _moovBuffer.BeginBox("moov"u8);

        WriteMvhd(useVersion1);

        int trakStart = _moovBuffer.BeginBox("trak"u8);
        WriteTkhd(useVersion1);

        int mdiaStart = _moovBuffer.BeginBox("mdia"u8);
        WriteMdhd(useVersion1);
        WriteHdlr();

        int minfStart = _moovBuffer.BeginBox("minf"u8);
        WriteVmhd();
        WriteDinf();

        int stblStart = _moovBuffer.BeginBox("stbl"u8);
        WriteStsd();
        WriteStts();
        if (_hasCompositionOffset) WriteCtts();
        if (_hasNonKeyFrame) WriteStss();
        WriteStsc();
        WriteStsz();
        WriteChunkOffsets();
        _moovBuffer.EndBox(stblStart);

        _moovBuffer.EndBox(minfStart);
        _moovBuffer.EndBox(mdiaStart);
        _moovBuffer.EndBox(trakStart);
        _moovBuffer.EndBox(moovStart);
    }

    private void WriteMvhd(bool useVersion1)
    {
        int start = _moovBuffer.BeginBox("mvhd"u8);
        if (!useVersion1)
        {
            _moovBuffer.WriteUInt32(0); // ver 0, flags 0
            _moovBuffer.WriteUInt32(0); // creation
            _moovBuffer.WriteUInt32(0); // modification
            _moovBuffer.WriteUInt32(_timescale);
            _moovBuffer.WriteUInt32((uint)_totalDurationTicks);
        }
        else
        {
            _moovBuffer.WriteUInt32(0x01000000u); // ver 1, flags 0
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt32(_timescale);
            _moovBuffer.WriteUInt64(_totalDurationTicks);
        }

        _moovBuffer.WriteUInt32(0x00010000u); // rate 1.0
        _moovBuffer.WriteUInt16(0x0100);      // volume 1.0
        _moovBuffer.WriteZeros(10);           // reserved
        WriteIdentityMatrix();
        _moovBuffer.WriteZeros(24);           // pre_defined
        _moovBuffer.WriteUInt32(2u);          // next_track_ID
        _moovBuffer.EndBox(start);
    }

    private void WriteTkhd(bool useVersion1)
    {
        int start = _moovBuffer.BeginBox("tkhd"u8);
        if (!useVersion1)
        {
            _moovBuffer.WriteUInt32(0x00000003u); // ver 0, enabled | in_movie
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32(1u); // track_ID
            _moovBuffer.WriteUInt32(0);  // reserved
            _moovBuffer.WriteUInt32((uint)_totalDurationTicks);
        }
        else
        {
            _moovBuffer.WriteUInt32(0x01000003u); // ver 1, enabled | in_movie
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt32(1u); // track_ID
            _moovBuffer.WriteUInt32(0);  // reserved
            _moovBuffer.WriteUInt64(_totalDurationTicks);
        }

        _moovBuffer.WriteZeros(16); // reserved(8), layer(2), alternate_group(2), volume(2), reserved(2)
        WriteIdentityMatrix();
        _moovBuffer.WriteUInt32((uint)_width << 16);
        _moovBuffer.WriteUInt32((uint)_height << 16);
        _moovBuffer.EndBox(start);
    }

    private void WriteMdhd(bool useVersion1)
    {
        int start = _moovBuffer.BeginBox("mdhd"u8);
        if (!useVersion1)
        {
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32(_timescale);
            _moovBuffer.WriteUInt32((uint)_totalDurationTicks);
        }
        else
        {
            _moovBuffer.WriteUInt32(0x01000000u);
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt64(0);
            _moovBuffer.WriteUInt32(_timescale);
            _moovBuffer.WriteUInt64(_totalDurationTicks);
        }

        _moovBuffer.WriteUInt16(0x55C4); // language = 'und'
        _moovBuffer.WriteUInt16(0);      // pre_defined
        _moovBuffer.EndBox(start);
    }

    private void WriteHdlr()
    {
        int start = _moovBuffer.BeginBox("hdlr"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        _moovBuffer.WriteUInt32(0); // pre_defined
        _moovBuffer.WriteBytes("vide"u8);
        _moovBuffer.WriteZeros(12);
        _moovBuffer.WriteBytes("VideoHandler\0"u8);
        _moovBuffer.EndBox(start);
    }

    private void WriteVmhd()
    {
        int start = _moovBuffer.BeginBox("vmhd"u8);
        _moovBuffer.WriteUInt32(0x00000001u); // ver 0, flags 1
        _moovBuffer.WriteZeros(8);            // graphicsmode + opcolor[3]
        _moovBuffer.EndBox(start);
    }

    private void WriteDinf()
    {
        int dinfStart = _moovBuffer.BeginBox("dinf"u8);
        int drefStart = _moovBuffer.BeginBox("dref"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        _moovBuffer.WriteUInt32(1); // entry_count
        int urlStart = _moovBuffer.BeginBox("url "u8);
        _moovBuffer.WriteUInt32(0x00000001u); // self-contained flag
        _moovBuffer.EndBox(urlStart);
        _moovBuffer.EndBox(drefStart);
        _moovBuffer.EndBox(dinfStart);
    }

    private void WriteStsd()
    {
        int stsdStart = _moovBuffer.BeginBox("stsd"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        _moovBuffer.WriteUInt32(1); // entry_count

        Span<byte> entryTag = stackalloc byte[4];
        for (int i = 0; i < 4; i++) entryTag[i] = (byte)_codecFourCc[i];
        int entryStart = _moovBuffer.BeginBox(entryTag);

        // VisualSampleEntry fixed 78-byte header
        _moovBuffer.WriteZeros(6);            // reserved
        _moovBuffer.WriteUInt16(1);           // data_reference_index
        _moovBuffer.WriteZeros(16);           // pre_defined / reserved
        _moovBuffer.WriteUInt16((ushort)_width);
        _moovBuffer.WriteUInt16((ushort)_height);
        _moovBuffer.WriteUInt32(0x00480000u); // horizresolution 72 dpi
        _moovBuffer.WriteUInt32(0x00480000u); // vertresolution 72 dpi
        _moovBuffer.WriteUInt32(0);           // reserved
        _moovBuffer.WriteUInt16(1);           // frame_count
        _moovBuffer.WriteZeros(32);           // compressorname
        _moovBuffer.WriteUInt16(0x0018);      // depth 24-bit
        _moovBuffer.WriteUInt16(0xFFFF);      // pre_defined = -1

        if (_codecConfigBox.Length > 0)
            _moovBuffer.WriteBytes(_codecConfigBox);

        _moovBuffer.EndBox(entryStart);
        _moovBuffer.EndBox(stsdStart);
    }

    private void WriteStts()
    {
        int start = _moovBuffer.BeginBox("stts"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        int countPos = _moovBuffer.ReserveUInt32();

        uint entryCount = 0;
        uint curDur = _samples[0].DurationTicks;
        uint curRun = 1;
        for (int i = 1; i < _samples.Count; i++)
        {
            uint d = _samples[i].DurationTicks;
            if (d == curDur)
            {
                curRun++;
            }
            else
            {
                _moovBuffer.WriteUInt32(curRun);
                _moovBuffer.WriteUInt32(curDur);
                entryCount++;
                curDur = d;
                curRun = 1;
            }
        }
        _moovBuffer.WriteUInt32(curRun);
        _moovBuffer.WriteUInt32(curDur);
        entryCount++;

        _moovBuffer.PatchUInt32(countPos, entryCount);
        _moovBuffer.EndBox(start);
    }

    private void WriteCtts()
    {
        int start = _moovBuffer.BeginBox("ctts"u8);
        _moovBuffer.WriteUInt32(_hasNegativeCompositionOffset ? 0x01000000u : 0u);
        int countPos = _moovBuffer.ReserveUInt32();

        uint entryCount = 0;
        int curOff = _samples[0].CompositionTimeOffset;
        uint curRun = 1;
        for (int i = 1; i < _samples.Count; i++)
        {
            int o = _samples[i].CompositionTimeOffset;
            if (o == curOff)
            {
                curRun++;
            }
            else
            {
                _moovBuffer.WriteUInt32(curRun);
                _moovBuffer.WriteUInt32((uint)curOff);
                entryCount++;
                curOff = o;
                curRun = 1;
            }
        }
        _moovBuffer.WriteUInt32(curRun);
        _moovBuffer.WriteUInt32((uint)curOff);
        entryCount++;

        _moovBuffer.PatchUInt32(countPos, entryCount);
        _moovBuffer.EndBox(start);
    }

    private void WriteStss()
    {
        int start = _moovBuffer.BeginBox("stss"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        int countPos = _moovBuffer.ReserveUInt32();

        uint syncCount = 0;
        for (int i = 0; i < _samples.Count; i++)
        {
            if (_samples[i].IsKeyFrame)
            {
                _moovBuffer.WriteUInt32((uint)(i + 1));
                syncCount++;
            }
        }

        _moovBuffer.PatchUInt32(countPos, syncCount);
        _moovBuffer.EndBox(start);
    }

    private void WriteStsc()
    {
        int start = _moovBuffer.BeginBox("stsc"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags
        _moovBuffer.WriteUInt32(1); // single chunk holds all contiguous samples
        _moovBuffer.WriteUInt32(1); // first_chunk (1-based)
        _moovBuffer.WriteUInt32((uint)_samples.Count); // samples_per_chunk
        _moovBuffer.WriteUInt32(1); // sample_description_index
        _moovBuffer.EndBox(start);
    }

    private void WriteStsz()
    {
        int start = _moovBuffer.BeginBox("stsz"u8);
        _moovBuffer.WriteUInt32(0); // ver/flags

        uint firstSize = _samples[0].Length;
        bool uniform = true;
        for (int i = 1; i < _samples.Count; i++)
        {
            if (_samples[i].Length != firstSize) { uniform = false; break; }
        }

        if (uniform)
        {
            _moovBuffer.WriteUInt32(firstSize);
            _moovBuffer.WriteUInt32((uint)_samples.Count);
        }
        else
        {
            _moovBuffer.WriteUInt32(0);
            _moovBuffer.WriteUInt32((uint)_samples.Count);
            for (int i = 0; i < _samples.Count; i++)
                _moovBuffer.WriteUInt32(_samples[i].Length);
        }

        _moovBuffer.EndBox(start);
    }

    private void WriteChunkOffsets()
    {
        long firstOffset = _samples[0].FileOffset;
        long lastOffset = _samples[^1].FileOffset;
        bool useCo64 = firstOffset > uint.MaxValue || lastOffset > uint.MaxValue;

        if (useCo64)
        {
            int start = _moovBuffer.BeginBox("co64"u8);
            _moovBuffer.WriteUInt32(0); // ver/flags
            _moovBuffer.WriteUInt32(1); // entry_count
            _moovBuffer.WriteUInt64((ulong)firstOffset);
            _moovBuffer.EndBox(start);
        }
        else
        {
            int start = _moovBuffer.BeginBox("stco"u8);
            _moovBuffer.WriteUInt32(0); // ver/flags
            _moovBuffer.WriteUInt32(1); // entry_count
            _moovBuffer.WriteUInt32((uint)firstOffset);
            _moovBuffer.EndBox(start);
        }
    }

    private void WriteIdentityMatrix()
    {
        for (int i = 0; i < IdentityMatrix.Length; i++)
            _moovBuffer.WriteUInt32(IdentityMatrix[i]);
    }

    private static string NormalizeAndValidateCodec(string codecFourCc)
    {
        ArgumentNullException.ThrowIfNull(codecFourCc);
        if (codecFourCc.Length != 4)
            throw new ArgumentException("Codec FourCC must be exactly 4 ASCII characters.", nameof(codecFourCc));

        Span<char> lower = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            char c = codecFourCc[i];
            lower[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
        }

        return lower switch
        {
            "av01" => "av01",
            "hvc1" => "hvc1",
            "hev1" => "hev1",
            "avc1" => "avc1",
            "mp4v" => "mp4v",
            "mjpg" => "mjpg",
            _ => throw new ArgumentException(
                $"Unsupported MP4 codec FourCC '{codecFourCc}'. Supported values: av01, hvc1, hev1, avc1, mp4v, mjpg.",
                nameof(codecFourCc))
        };
    }

    private static void ValidateParameters(int width, int height, uint timescale)
    {
        if (width is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), width, "MP4 width must be in 1..65535.");
        if (height is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(height), height, "MP4 height must be in 1..65535.");
        ArgumentOutOfRangeException.ThrowIfZero(timescale);
    }

    private static byte[] BuildCodecConfigBox(string normalizedCodec, ReadOnlySpan<byte> codecConfig)
    {
        if (codecConfig.IsEmpty)
            return [];

        ReadOnlySpan<byte> expectedTag = normalizedCodec switch
        {
            "av01" => "av1C"u8,
            "hvc1" or "hev1" => "hvcC"u8,
            "avc1" => "avcC"u8,
            "mp4v" => "esds"u8,
            _ => ReadOnlySpan<byte>.Empty
        };

        if (codecConfig.Length >= 8)
        {
            uint declaredSize = BinaryPrimitives.ReadUInt32BigEndian(codecConfig[..4]);
            if (declaredSize == (uint)codecConfig.Length &&
                (expectedTag.IsEmpty || codecConfig.Slice(4, 4).SequenceEqual(expectedTag)))
            {
                return codecConfig.ToArray();
            }
        }

        if (expectedTag.IsEmpty)
            return [];

        if (codecConfig.Length > int.MaxValue - 8)
            throw new ArgumentException("Codec configuration box exceeds maximum supported size.", nameof(codecConfig));

        byte[] box = GC.AllocateUninitializedArray<byte>(8 + codecConfig.Length);
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        expectedTag.CopyTo(box.AsSpan(4, 4));
        codecConfig.CopyTo(box.AsSpan(8));
        return box;
    }

    /// <summary>支援原地回填 box 長度之池化位元組緩衝。</summary>
    private sealed class MoovBuffer : IDisposable
    {
        private byte[] _buffer;
        private int _length;

        public MoovBuffer(int initialCapacity)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1024, initialCapacity));
        }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

        public void Reset() => _length = 0;

        public int BeginBox(ReadOnlySpan<byte> fourCc)
        {
            int start = _length;
            EnsureCapacity(8);
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(start, 4), 0u);
            fourCc.CopyTo(_buffer.AsSpan(start + 4, 4));
            _length += 8;
            return start;
        }

        public void EndBox(int start)
        {
            uint size = (uint)(_length - start);
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(start, 4), size);
        }

        public int ReserveUInt32()
        {
            int pos = _length;
            EnsureCapacity(4);
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(pos, 4), 0u);
            _length += 4;
            return pos;
        }

        public void PatchUInt32(int pos, uint value) =>
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(pos, 4), value);

        public void WriteUInt16(ushort value)
        {
            EnsureCapacity(2);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(_length, 2), value);
            _length += 2;
        }

        public void WriteUInt32(uint value)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_length, 4), value);
            _length += 4;
        }

        public void WriteUInt64(ulong value)
        {
            EnsureCapacity(8);
            BinaryPrimitives.WriteUInt64BigEndian(_buffer.AsSpan(_length, 8), value);
            _length += 8;
        }

        public void WriteBytes(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            EnsureCapacity(data.Length);
            data.CopyTo(_buffer.AsSpan(_length));
            _length += data.Length;
        }

        public void WriteZeros(int count)
        {
            if (count <= 0) return;
            EnsureCapacity(count);
            _buffer.AsSpan(_length, count).Clear();
            _length += count;
        }

        private void EnsureCapacity(int additional)
        {
            long required = (long)_length + additional;
            if (required <= _buffer.Length) return;
            if (required > int.MaxValue)
                throw new InvalidOperationException("MP4 moov buffer exceeded maximum size.");
            int nextCap = (int)Math.Min(int.MaxValue, Math.Max((long)_buffer.Length * 2L, required));
            byte[] grown = ArrayPool<byte>.Shared.Rent(nextCap);
            _buffer.AsSpan(0, _length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = grown;
        }

        public void Dispose()
        {
            if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
                _length = 0;
            }
        }
    }
}
