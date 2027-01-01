using System.Buffers;
using System.Buffers.Binary;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Video;

/// <summary>
/// 純託管 RIFF <c>AVI </c> Motion JPEG（<c>MJPG</c>）串流寫入器：
/// 重用內部 RGBA 暫存緩衝與可重用編碼緩衝串流呼叫 <see cref="JpegEncoder"/>，
/// 對奇數長度之 <c>00dc</c> 區塊執行 2 位元組偶數對齊填補，
/// 並於 <c>movi</c> 超過閾值時自動切換 OpenDML <c>AVIX</c> 區段以突破單一 RIFF 2GB/4GB 限制。
/// </summary>
public sealed class MjpegAviMuxer : IDisposable
{
    internal const long DefaultAvixRolloverBytes = 1_000_000_000L; // ~1 GB safe rollover

    private const int AviMainHeaderOffset = 32;
    private const int AvihFlagsOffset = AviMainHeaderOffset + 12;          // 44
    private const int AvihMaxBytesPerSecOffset = AviMainHeaderOffset + 4;  // 36
    private const int AvihTotalFramesOffset = AviMainHeaderOffset + 16;    // 48
    private const int AvihSuggestedBufOffset = AviMainHeaderOffset + 28;   // 60

    private const int StrhBodyOffset = 108;
    private const int StrhLengthOffset = StrhBodyOffset + 32;              // 140
    private const int StrhSuggestedBufOffset = StrhBodyOffset + 36;        // 144

    private const int DmlhTotalFramesOffset = 232;
    private const int FirstMoviSizeOffset = 240;
    private const int FirstMoviStartOffset = 236;
    private const int FirstHeaderTotalSize = 248;
    private const int AvixHeaderSize = 24;

    private const uint AviFlagHasIndex = 0x00000010u;
    private const uint AviIfKeyFrame = 0x00000010u;

    private readonly record struct AviIndexEntry(uint Offset, uint Size);

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly long _streamStartOffset;
    private readonly int _width;
    private readonly int _height;
    private readonly uint _timebaseNum;
    private readonly uint _timebaseDen;
    private readonly JpegEncodeOptions _jpegOptions;
    private readonly ReusableByteStream _jpegStream;
    private readonly List<AviIndexEntry> _indexEntries = [];

    private byte[]? _rgbaScratch;
    private long _currentRiffStart;
    private long _currentMoviSizeOffset;
    private long _currentMoviPayloadBytes;
    private long _currentStreamEnd;
    private int _riffChunkIndex;
    private uint _firstRiffFrameCount;
    private uint _totalFrameCount;
    private uint _maxFrameSize;
    private long _totalEncodedBytes;
    private bool _hasTempIdx1;
    private bool _disposed;

    /// <summary>
    /// 建立寫入指定串流之 Motion JPEG AVI 多工器。
    /// </summary>
    /// <param name="stream">目標可寫串流。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timebaseNum">時間基準分子（scale，必須大於 0）。</param>
    /// <param name="timebaseDen">時間基準分母（rate，必須大於 0）。</param>
    /// <param name="jpegQuality">JPEG 編碼品質（1..100）。</param>
    /// <param name="subsampling">JPEG 色度次取樣模式。</param>
    /// <param name="leaveOpen">處置時是否保留底層串流開啟狀態。</param>
    public MjpegAviMuxer(
        Stream stream,
        int width,
        int height,
        uint timebaseNum = 1,
        uint timebaseDen = 30,
        int jpegQuality = 85,
        JpegSubsampling subsampling = JpegSubsampling.Yuv420,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("Target stream must be writable.", nameof(stream));

        ValidateParameters(width, height, timebaseNum, timebaseDen);

        _stream = stream;
        _leaveOpen = leaveOpen;
        _width = width;
        _height = height;
        _timebaseNum = timebaseNum;
        _timebaseDen = timebaseDen;
        _jpegOptions = new JpegEncodeOptions(Math.Clamp(jpegQuality, 1, 100), subsampling);
        _jpegStream = new ReusableByteStream(Math.Max(4096, (width * height) / 2));

        _streamStartOffset = stream.CanSeek ? stream.Position : 0L;
        _currentRiffStart = _streamStartOffset;
        _currentMoviSizeOffset = _streamStartOffset + FirstMoviSizeOffset;
        WriteInitialHeaders();
        _currentStreamEnd = _streamStartOffset + FirstHeaderTotalSize;
    }

    /// <summary>
    /// 建立寫入指定檔案路徑之 Motion JPEG AVI 多工器。
    /// </summary>
    /// <param name="filePath">輸出 AVI 檔案路徑。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timebaseNum">時間基準分子（scale，必須大於 0）。</param>
    /// <param name="timebaseDen">時間基準分母（rate，必須大於 0）。</param>
    /// <param name="jpegQuality">JPEG 編碼品質（1..100）。</param>
    /// <param name="subsampling">JPEG 色度次取樣模式。</param>
    public MjpegAviMuxer(
        string filePath,
        int width,
        int height,
        uint timebaseNum = 1,
        uint timebaseDen = 30,
        int jpegQuality = 85,
        JpegSubsampling subsampling = JpegSubsampling.Yuv420)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ValidateParameters(width, height, timebaseNum, timebaseDen);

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
            _width = width;
            _height = height;
            _timebaseNum = timebaseNum;
            _timebaseDen = timebaseDen;
            _jpegOptions = new JpegEncodeOptions(Math.Clamp(jpegQuality, 1, 100), subsampling);
            _jpegStream = new ReusableByteStream(Math.Max(4096, (width * height) / 2));

            _streamStartOffset = fileStream.CanSeek ? fileStream.Position : 0L;
            _currentRiffStart = _streamStartOffset;
            _currentMoviSizeOffset = _streamStartOffset + FirstMoviSizeOffset;
            WriteInitialHeaders();
            _currentStreamEnd = _streamStartOffset + FirstHeaderTotalSize;
        }
        catch
        {
            _jpegStream?.Dispose();
            fileStream.Dispose();
            throw;
        }
    }

    /// <summary>視訊寬度。</summary>
    public int Width => _width;

    /// <summary>視訊高度。</summary>
    public int Height => _height;

    /// <summary>目前已寫入之總影格數（跨所有 RIFF 區段）。</summary>
    public uint FrameCount => _totalFrameCount;

    /// <summary>目前 RIFF 區段數（1 表示單一 AVI 1.0，&gt;= 2 表示含 OpenDML <c>AVIX</c> 擴充）。</summary>
    public int RiffChunkCount => _riffChunkIndex + 1;

    /// <summary>單一 <c>movi</c> 區塊觸發 OpenDML <c>AVIX</c> 輪替之位元組上限（供測試驗證用）。</summary>
    internal long AvixRolloverThreshold { get; set; } = DefaultAvixRolloverBytes;

    /// <summary>
    /// 將原始像素緩衝編碼為 JPEG 並寫入 AVI <c>00dc</c> 區塊。
    /// </summary>
    /// <param name="pixels">輸入像素資料。</param>
    /// <param name="info">像素格式與尺寸描述資訊。</param>
    /// <param name="rowBytes">輸入資料列跨距（0 或負值代表緊密排列）。</param>
    public void WriteFrame(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (info.Width != _width || info.Height != _height)
            throw new ArgumentException($"Frame dimensions {info.Width}x{info.Height} do not match muxer dimensions {_width}x{_height}.", nameof(info));

        int minRow = info.MinimumRowBytes;
        int stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow)
            throw new ArgumentOutOfRangeException(nameof(rowBytes), rowBytes, $"RowBytes cannot be smaller than {minRow}.");

        long required = ((long)(_height - 1) * stride) + minRow;
        if (pixels.Length < required)
            throw new ArgumentException($"Pixel buffer length {pixels.Length} is smaller than required {required}.", nameof(pixels));

        int rgbaLen = checked(_width * _height * 4);
        ReadOnlySpan<byte> rgbaSpan;
        bool isSrgb = info.ColorSpace is null || ReferenceEquals(info.ColorSpace, ColorSpace.Srgb);
        if (info.Format == PixelFormat.Rgba8888 && stride == minRow && isSrgb)
        {
            rgbaSpan = pixels[..rgbaLen];
        }
        else
        {
            _rgbaScratch ??= GC.AllocateUninitializedArray<byte>(rgbaLen);
            var dstInfo = new PixmapInfo(
                _width,
                _height,
                PixelFormat.Rgba8888,
                info.AlphaType == AlphaType.Opaque ? AlphaType.Opaque : AlphaType.Unpremultiplied,
                ColorSpace.Srgb);
            PixelConverter.Convert(pixels, in info, _rgbaScratch.AsSpan(0, rgbaLen), in dstInfo, stride, _width * 4);
            rgbaSpan = _rgbaScratch.AsSpan(0, rgbaLen);
        }

        _jpegStream.Reset();
        JpegEncoder.Encode(rgbaSpan, _width, _height, _jpegStream, in _jpegOptions);
        WriteEncodedJpegFrame(_jpegStream.WrittenSpan);
    }

    /// <summary>
    /// 直接將已編碼之 JPEG 影格位元組寫入 AVI <c>00dc</c> 區塊（含偶數對齊填補）。
    /// </summary>
    /// <param name="jpegBytes">完整 JPEG 影格位元組。</param>
    public void WriteEncodedJpegFrame(ReadOnlySpan<byte> jpegBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (jpegBytes.IsEmpty)
            throw new ArgumentException("JPEG frame payload cannot be empty.", nameof(jpegBytes));
        if (jpegBytes.Length > int.MaxValue - 16)
            throw new ArgumentOutOfRangeException(nameof(jpegBytes), jpegBytes.Length, "JPEG frame payload exceeds maximum supported chunk size.");
        if (_totalFrameCount == uint.MaxValue)
            throw new InvalidOperationException("AVI frame count has reached uint.MaxValue.");

        int pad = jpegBytes.Length & 1;
        long chunkTotalBytes = 8L + jpegBytes.Length + pad;

        if (_hasTempIdx1 && _stream.CanSeek)
        {
            _stream.Position = _currentStreamEnd;
            _hasTempIdx1 = false;
        }

        if (_currentMoviPayloadBytes > 0 && _currentMoviPayloadBytes + chunkTotalBytes > AvixRolloverThreshold)
            RolloverToAvix();

        long chunkOffsetInMovi = 4L + _currentMoviPayloadBytes;
        if (_riffChunkIndex == 0 && chunkOffsetInMovi <= uint.MaxValue)
            _indexEntries.Add(new AviIndexEntry((uint)chunkOffsetInMovi, (uint)jpegBytes.Length));

        Span<byte> chunkHeader = stackalloc byte[8];
        "00dc"u8.CopyTo(chunkHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(chunkHeader.Slice(4, 4), (uint)jpegBytes.Length);
        _stream.Write(chunkHeader);
        _stream.Write(jpegBytes);
        if (pad != 0)
            _stream.WriteByte(0);

        _currentMoviPayloadBytes += chunkTotalBytes;
        _currentStreamEnd += chunkTotalBytes;
        _totalEncodedBytes += jpegBytes.Length;
        _totalFrameCount++;
        if (_riffChunkIndex == 0)
            _firstRiffFrameCount++;
        if ((uint)jpegBytes.Length > _maxFrameSize)
            _maxFrameSize = (uint)jpegBytes.Length;
    }

    /// <summary>
    /// 在可尋址串流上回填 RIFF、<c>avih</c>、<c>strh</c>、<c>dmlh</c> 與 <c>movi</c> 大小並寫出臨時 <c>idx1</c>，
    /// 隨後將游標復原至 <c>movi</c> 尾端以便後續繼續寫入影格。
    /// </summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FinalizeContainer(finalClose: false);
        _stream.Flush();
    }

    /// <summary>
    /// 最終化 AVI 容器並安全處置底層串流（除非 <c>leaveOpen</c> 為 <c>true</c>）。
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
            _rgbaScratch = null;
            _jpegStream.Dispose();
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    private void WriteInitialHeaders()
    {
        Span<byte> hdr = stackalloc byte[FirstHeaderTotalSize];
        hdr.Clear();

        // RIFF 'AVI '
        "RIFF"u8.CopyTo(hdr[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), 0); // backfilled
        "AVI "u8.CopyTo(hdr.Slice(8, 4));

        // LIST 'hdrl' (payload = 216 bytes)
        "LIST"u8.CopyTo(hdr.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), 216u);
        "hdrl"u8.CopyTo(hdr.Slice(20, 4));

        // avih (56 bytes)
        "avih"u8.CopyTo(hdr.Slice(24, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), 56u);
        uint microSecPerFrame = (uint)Math.Clamp(
            Math.Round(1_000_000.0 * _timebaseNum / _timebaseDen),
            1.0,
            uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(AviMainHeaderOffset, 4), microSecPerFrame);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(AvihFlagsOffset, 4), _stream.CanSeek ? AviFlagHasIndex : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(AviMainHeaderOffset + 24, 4), 1u); // dwStreams
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(AviMainHeaderOffset + 32, 4), (uint)_width);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(AviMainHeaderOffset + 36, 4), (uint)_height);

        // LIST 'strl' (payload = 116 bytes)
        "LIST"u8.CopyTo(hdr.Slice(88, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(92, 4), 116u);
        "strl"u8.CopyTo(hdr.Slice(96, 4));

        // strh (56 bytes)
        "strh"u8.CopyTo(hdr.Slice(100, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(104, 4), 56u);
        "vids"u8.CopyTo(hdr.Slice(StrhBodyOffset, 4));
        "MJPG"u8.CopyTo(hdr.Slice(StrhBodyOffset + 4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(StrhBodyOffset + 20, 4), _timebaseNum);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(StrhBodyOffset + 24, 4), _timebaseDen);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(StrhBodyOffset + 40, 4), uint.MaxValue); // dwQuality default
        BinaryPrimitives.WriteInt16LittleEndian(hdr.Slice(StrhBodyOffset + 52, 2), (short)Math.Min(_width, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(hdr.Slice(StrhBodyOffset + 54, 2), (short)Math.Min(_height, short.MaxValue));

        // strf (BITMAPINFOHEADER, 40 bytes)
        "strf"u8.CopyTo(hdr.Slice(164, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(168, 4), 40u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(172, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(176, 4), _width);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(180, 4), _height);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(184, 2), 1);  // biPlanes
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(186, 2), 24); // biBitCount
        "MJPG"u8.CopyTo(hdr.Slice(188, 4));
        uint sizeImage = (uint)Math.Min((long)_width * _height * 3L, uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(192, 4), sizeImage);

        // LIST 'odml' / 'dmlh' (24 bytes)
        "LIST"u8.CopyTo(hdr.Slice(212, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(216, 4), 16u);
        "odml"u8.CopyTo(hdr.Slice(220, 4));
        "dmlh"u8.CopyTo(hdr.Slice(224, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(228, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(DmlhTotalFramesOffset, 4), 0u);

        // LIST 'movi'
        "LIST"u8.CopyTo(hdr.Slice(FirstMoviStartOffset, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(FirstMoviSizeOffset, 4), 4u);
        "movi"u8.CopyTo(hdr.Slice(FirstMoviStartOffset + 8, 4));

        _stream.Write(hdr);
    }

    private void RolloverToAvix()
    {
        if (_stream.CanSeek)
        {
            if (_riffChunkIndex == 0)
            {
                _stream.Position = _currentStreamEnd;
                long idx1Bytes = WriteIdx1();
                BackfillCurrentMoviSize();
                long riffPayload = (FirstMoviStartOffset + 12L + _currentMoviPayloadBytes + idx1Bytes) - 8L;
                WriteUInt32At(_streamStartOffset + 4, (uint)Math.Min(riffPayload, uint.MaxValue));
                _currentStreamEnd += idx1Bytes;
                BackfillGlobalHeaders();
                _stream.Position = _currentStreamEnd;
            }
            else
            {
                BackfillCurrentMoviSize();
                long avixPayload = 16L + _currentMoviPayloadBytes;
                WriteUInt32At(_currentRiffStart + 4, (uint)Math.Min(avixPayload, uint.MaxValue));
                _stream.Position = _currentStreamEnd;
            }
        }

        _riffChunkIndex++;
        _currentRiffStart = _currentStreamEnd;
        _currentMoviSizeOffset = _currentRiffStart + 16;
        _currentMoviPayloadBytes = 0;

        Span<byte> avixHdr = stackalloc byte[AvixHeaderSize];
        "RIFF"u8.CopyTo(avixHdr[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(avixHdr.Slice(4, 4), 16u);
        "AVIX"u8.CopyTo(avixHdr.Slice(8, 4));
        "LIST"u8.CopyTo(avixHdr.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(avixHdr.Slice(16, 4), 4u);
        "movi"u8.CopyTo(avixHdr.Slice(20, 4));
        _stream.Write(avixHdr);
        _currentStreamEnd += AvixHeaderSize;
    }

    private void FinalizeContainer(bool finalClose)
    {
        if (!_stream.CanSeek)
            return;

        if (_riffChunkIndex == 0)
        {
            if (_hasTempIdx1 && finalClose)
            {
                BackfillGlobalHeaders();
                return;
            }

            _stream.Position = _currentStreamEnd;
            long idx1Bytes = WriteIdx1();
            BackfillCurrentMoviSize();
            long riffPayload = (FirstMoviStartOffset + 12L + _currentMoviPayloadBytes + idx1Bytes) - 8L;
            WriteUInt32At(_streamStartOffset + 4, (uint)Math.Min(riffPayload, uint.MaxValue));
            BackfillGlobalHeaders();

            if (finalClose)
            {
                _currentStreamEnd += idx1Bytes;
                _stream.Position = _currentStreamEnd;
                _hasTempIdx1 = false;
            }
            else
            {
                _hasTempIdx1 = true;
                _stream.Position = _currentStreamEnd;
            }
        }
        else
        {
            BackfillCurrentMoviSize();
            long avixPayload = 16L + _currentMoviPayloadBytes;
            WriteUInt32At(_currentRiffStart + 4, (uint)Math.Min(avixPayload, uint.MaxValue));
            BackfillGlobalHeaders();
            _stream.Position = _currentStreamEnd;
        }
    }

    private void BackfillCurrentMoviSize()
    {
        long moviPayload = 4L + _currentMoviPayloadBytes;
        WriteUInt32At(_currentMoviSizeOffset, (uint)Math.Min(moviPayload, uint.MaxValue));
    }

    private void BackfillGlobalHeaders()
    {
        uint maxBytesPerSec = 0;
        if (_totalFrameCount > 0)
        {
            double durationSec = (double)_totalFrameCount * _timebaseNum / _timebaseDen;
            if (durationSec > 0.0)
                maxBytesPerSec = (uint)Math.Clamp(Math.Round(_totalEncodedBytes / durationSec), 0.0, uint.MaxValue);
        }

        WriteUInt32At(_streamStartOffset + AvihMaxBytesPerSecOffset, maxBytesPerSec);
        WriteUInt32At(_streamStartOffset + AvihTotalFramesOffset, _firstRiffFrameCount);
        WriteUInt32At(_streamStartOffset + AvihSuggestedBufOffset, _maxFrameSize);
        WriteUInt32At(_streamStartOffset + StrhLengthOffset, _totalFrameCount);
        WriteUInt32At(_streamStartOffset + StrhSuggestedBufOffset, _maxFrameSize);
        WriteUInt32At(_streamStartOffset + DmlhTotalFramesOffset, _totalFrameCount);
    }

    private long WriteIdx1()
    {
        int count = _indexEntries.Count;
        long dataSize = (long)count * 16L;
        Span<byte> header = stackalloc byte[8];
        "idx1"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), (uint)dataSize);
        _stream.Write(header);

        const int batchCount = 32;
        Span<byte> batch = stackalloc byte[batchCount * 16];
        int i = 0;
        while (i < count)
        {
            int n = Math.Min(batchCount, count - i);
            for (int j = 0; j < n; j++)
            {
                AviIndexEntry entry = _indexEntries[i + j];
                Span<byte> dst = batch.Slice(j * 16, 16);
                "00dc"u8.CopyTo(dst[..4]);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), AviIfKeyFrame);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), entry.Offset);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12, 4), entry.Size);
            }
            _stream.Write(batch[..(n * 16)]);
            i += n;
        }

        return 8L + dataSize;
    }

    private void WriteUInt32At(long offset, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        _stream.Position = offset;
        _stream.Write(buf);
    }

    private static void ValidateParameters(int width, int height, uint timebaseNum, uint timebaseDen)
    {
        if (width is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), width, "AVI width must be in 1..65535.");
        if (height is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(height), height, "AVI height must be in 1..65535.");
        ArgumentOutOfRangeException.ThrowIfZero(timebaseNum);
        ArgumentOutOfRangeException.ThrowIfZero(timebaseDen);
    }

    /// <summary>可重用位元組緩衝串流，避免每次呼叫 <see cref="JpegEncoder"/> 配置新陣列。</summary>
    private sealed class ReusableByteStream : Stream
    {
        private byte[] _buffer;
        private int _length;

        public ReusableByteStream(int initialCapacity)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1024, initialCapacity));
        }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public void Reset() => _length = 0;

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty) return;
            EnsureCapacity(buffer.Length);
            buffer.CopyTo(_buffer.AsSpan(_length));
            _length += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            EnsureCapacity(1);
            _buffer[_length++] = value;
        }

        private void EnsureCapacity(int additional)
        {
            long required = (long)_length + additional;
            if (required <= _buffer.Length) return;
            if (required > int.MaxValue)
                throw new InvalidOperationException("Encoded JPEG frame exceeds maximum buffer size.");
            int nextCap = (int)Math.Min(int.MaxValue, Math.Max((long)_buffer.Length * 2L, required));
            byte[] grown = ArrayPool<byte>.Shared.Rent(nextCap);
            _buffer.AsSpan(0, _length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = grown;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
                _length = 0;
            }
            base.Dispose(disposing);
        }
    }
}
