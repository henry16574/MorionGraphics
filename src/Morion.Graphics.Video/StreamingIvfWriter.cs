using System.Buffers.Binary;

namespace Morion.Graphics.Video;

/// <summary>
/// 零影格緩衝之純託管 IVF（<c>DKIF</c>）串流寫入器：
/// 建構時立即寫出 32 位元組容器標頭，每次 <see cref="WriteFrame"/> 直接寫出 12 位元組影格標頭與負載，
/// 並於 <see cref="Flush"/>／<see cref="Dispose"/> 時在可尋址串流上回填偏移 24 處之影格總數。
/// </summary>
public sealed class StreamingIvfWriter : IDisposable
{
    private const int FileHeaderSize = 32;
    private const int FrameHeaderSize = 12;
    private const int FrameCountOffset = 24;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly long _headerOffset;
    private uint _frameCount;
    private uint _lastBackfilledCount;
    private bool _disposed;

    /// <summary>
    /// 建立寫入指定串流之 IVF 串流寫入器，並立即寫出 32 位元組標頭。
    /// </summary>
    /// <param name="stream">目標可寫串流。</param>
    /// <param name="codecFourCc">4 字元 ASCII 編解碼器 FourCC（例如 <c>"av01"</c>、<c>"vp09"</c>）。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timebaseNum">時間基準分子（scale，必須大於 0）。</param>
    /// <param name="timebaseDen">時間基準分母（rate，必須大於 0）。</param>
    /// <param name="leaveOpen">處置時是否保留底層串流開啟狀態。</param>
    public StreamingIvfWriter(
        Stream stream,
        string codecFourCc,
        int width,
        int height,
        uint timebaseNum,
        uint timebaseDen,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("Target stream must be writable.", nameof(stream));

        Span<byte> header = stackalloc byte[FileHeaderSize];
        BuildHeader(header, codecFourCc, width, height, timebaseNum, timebaseDen);

        _headerOffset = stream.CanSeek ? stream.Position : -1L;
        stream.Write(header);

        _stream = stream;
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// 建立寫入指定檔案路徑之 IVF 串流寫入器，並立即寫出 32 位元組標頭。
    /// </summary>
    /// <param name="filePath">輸出檔案路徑。</param>
    /// <param name="codecFourCc">4 字元 ASCII 編解碼器 FourCC（例如 <c>"av01"</c>、<c>"vp09"</c>）。</param>
    /// <param name="width">視訊寬度（1..65535）。</param>
    /// <param name="height">視訊高度（1..65535）。</param>
    /// <param name="timebaseNum">時間基準分子（scale，必須大於 0）。</param>
    /// <param name="timebaseDen">時間基準分母（rate，必須大於 0）。</param>
    public StreamingIvfWriter(
        string filePath,
        string codecFourCc,
        int width,
        int height,
        uint timebaseNum,
        uint timebaseDen)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        Span<byte> header = stackalloc byte[FileHeaderSize];
        BuildHeader(header, codecFourCc, width, height, timebaseNum, timebaseDen);

        var fileStream = new FileStream(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 65536);
        try
        {
            _headerOffset = fileStream.CanSeek ? fileStream.Position : -1L;
            fileStream.Write(header);
        }
        catch
        {
            fileStream.Dispose();
            throw;
        }

        _stream = fileStream;
        _leaveOpen = false;
    }

    /// <summary>目前已寫入之影格總數。</summary>
    public uint FrameCount => _frameCount;

    /// <summary>
    /// 立即將單一影格封包寫入底層串流（不於記憶體緩衝影格負載，穩態 0 配置）。
    /// </summary>
    /// <param name="payload">已編碼影格負載位元組。</param>
    /// <param name="pts">影格顯示時間戳記（以時間基準單位計算）。</param>
    public void WriteFrame(ReadOnlySpan<byte> payload, ulong pts)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_frameCount == uint.MaxValue)
            throw new InvalidOperationException("IVF frame count has reached uint.MaxValue.");

        Span<byte> frameHeader = stackalloc byte[FrameHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(frameHeader[..4], (uint)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(frameHeader.Slice(4, 8), pts);

        _stream.Write(frameHeader);
        if (!payload.IsEmpty)
            _stream.Write(payload);

        _frameCount++;
    }

    /// <summary>
    /// 若底層串流可尋址，將目前影格總數回填至標頭偏移 24 處並排空緩衝區。
    /// </summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        BackfillFrameCountIfSeekable();
        _stream.Flush();
    }

    /// <summary>
    /// 完成標頭回填並安全排空及處置底層串流（除非 <c>leaveOpen</c> 為 <c>true</c>）。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            BackfillFrameCountIfSeekable();
            _stream.Flush();
        }
        finally
        {
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    private void BackfillFrameCountIfSeekable()
    {
        if (!_stream.CanSeek || _headerOffset < 0 || _frameCount == _lastBackfilledCount)
            return;

        long savedPos = _stream.Position;
        try
        {
            Span<byte> countBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(countBytes, _frameCount);
            _stream.Position = _headerOffset + FrameCountOffset;
            _stream.Write(countBytes);
            _lastBackfilledCount = _frameCount;
        }
        finally
        {
            _stream.Position = savedPos;
        }
    }

    private static void BuildHeader(
        Span<byte> header,
        string codecFourCc,
        int width,
        int height,
        uint timebaseNum,
        uint timebaseDen)
    {
        ArgumentNullException.ThrowIfNull(codecFourCc);
        if (codecFourCc.Length != 4)
            throw new ArgumentException("Codec FourCC must be exactly 4 ASCII characters.", nameof(codecFourCc));

        if (width is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), width, "IVF width must be in 1..65535.");
        if (height is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(height), height, "IVF height must be in 1..65535.");

        ArgumentOutOfRangeException.ThrowIfZero(timebaseNum);
        ArgumentOutOfRangeException.ThrowIfZero(timebaseDen);

        header.Clear();
        "DKIF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), FileHeaderSize);

        for (int i = 0; i < 4; i++)
        {
            char c = codecFourCc[i];
            if (c is < (char)0x20 or > (char)0x7E)
                throw new ArgumentException("Codec FourCC must contain only printable ASCII characters.", nameof(codecFourCc));
            header[8 + i] = (byte)(c is >= 'a' and <= 'z' ? c - 32 : c);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(14, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), timebaseDen);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(20, 4), timebaseNum);
    }
}
