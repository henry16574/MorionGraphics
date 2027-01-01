using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <see cref="StreamingIvfWriter"/>、<see cref="MjpegAviMuxer"/> 與 <see cref="StreamingMp4Muxer"/>
/// 之封裝／解封裝往返、容器結構、非可尋址串流、處置冪等性、邊界驗證與穩態零配置行為。
/// </summary>
[TestClass]
public sealed class VideoMuxerTests
{
    /// <summary>驗證 StreamingIvfWriter 寫入多幀 AV1 封包後可由 IvfDemuxer 與 StreamIvfDemuxer 完整往返讀回。</summary>
    [TestMethod]
    public void Given_MultipleFrames_When_WrittenWithStreamingIvfWriter_Then_RoundTripsWithBothIvfDemuxers()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] f0 = [0x12, 0x00, 0x0A, 0x08, 0x00, 0x00, 0x00, 0x42];
        byte[] f1 = [0x32, 0x01, 0x02, 0x03];
        byte[] f2 = [0x32, 0x04, 0x05, 0x06, 0x07];

        // Act
        using (var writer = new StreamingIvfWriter(ms, "av01", 320, 240, 1, 30, leaveOpen: true))
        {
            writer.WriteFrame(f0, 0);
            writer.WriteFrame(f1, 1);
            writer.WriteFrame(f2, 2);
            writer.Flush();
        }
        byte[] data = ms.ToArray();
        bool memOk = IvfDemuxer.TryOpen(data, out IvfDemuxer? memDemux, out string? memErr);
        ms.Position = 0;
        bool streamOk = StreamIvfDemuxer.TryOpen(ms, out StreamIvfDemuxer? streamDemux, out string? streamErr, leaveOpen: true);

        // Assert
        Assert.IsTrue(memOk, memErr);
        Assert.IsTrue(streamOk, streamErr);
        using (memDemux)
        using (streamDemux)
        {
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24, 4)));
            Assert.AreEqual("av01", memDemux!.StreamInfo.CodecFourCc);
            Assert.AreEqual(320, memDemux.StreamInfo.Width);
            Assert.AreEqual(240, memDemux.StreamInfo.Height);
            Assert.AreEqual(3, memDemux.StreamInfo.FrameCount);
            Assert.AreEqual(3, streamDemux!.StreamInfo.FrameCount);

            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p0));
            Assert.IsTrue(streamDemux.TryReadNextPacket(out VideoPacket? s0));
            CollectionAssert.AreEqual(f0, p0!.Payload.ToArray());
            CollectionAssert.AreEqual(f0, s0!.Payload.ToArray());

            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p1));
            CollectionAssert.AreEqual(f1, p1!.Payload.ToArray());
            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p2));
            CollectionAssert.AreEqual(f2, p2!.Payload.ToArray());
            Assert.IsFalse(memDemux.TryReadNextPacket(out _));
        }
    }

    /// <summary>驗證 StreamingIvfWriter 於暖機後呼叫 WriteFrame 之穩態託管堆積配置嚴格為 0 位元組。</summary>
    [TestMethod]
    public void Given_WarmedStreamingIvfWriter_When_CallingWriteFrame_Then_AllocatesZeroBytes()
    {
        // Arrange
        using var ms = new MemoryStream(capacity: 4096);
        using var writer = new StreamingIvfWriter(ms, "vp09", 64, 64, 1, 60, leaveOpen: true);
        byte[] payload = [0x82, 0x49, 0x83, 0x42, 0x00, 0x11, 0x22, 0x33];
        writer.WriteFrame(payload, 0);
        writer.WriteFrame(payload, 1);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        writer.WriteFrame(payload, 2);
        writer.WriteFrame(payload, 3);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(4u, writer.FrameCount);
    }

    /// <summary>驗證 StreamingIvfWriter 於非可尋址串流上仍能正常串流寫出且於 Dispose 不拋出例外。</summary>
    [TestMethod]
    public void Given_NonSeekableStream_When_WritingIvfAndDisposing_Then_WritesHeaderAndFramesWithoutException()
    {
        // Arrange
        using var backing = new MemoryStream();
        using var nonSeekable = new NonSeekableWriteStream(backing);
        byte[] payload = [1, 2, 3, 4];

        // Act
        using (var writer = new StreamingIvfWriter(nonSeekable, "av01", 16, 16, 1, 24, leaveOpen: true))
        {
            writer.WriteFrame(payload, 0);
            writer.Flush();
        }
        byte[] bytes = backing.ToArray();

        // Assert
        Assert.AreEqual("DKIF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.AreEqual(32 + 12 + payload.Length, bytes.Length);
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)));
    }

    /// <summary>驗證 StreamingIvfWriter 拒絕無效 FourCC、尺寸、時間基準、唯讀串流與處置後寫入。</summary>
    [TestMethod]
    public void Given_InvalidIvfArgumentsOrDisposedWriter_When_ConstructingOrWriting_Then_ThrowsExpectedException()
    {
        // Arrange
        using var writable = new MemoryStream();
        using var readOnly = new MemoryStream([0, 1, 2], writable: false);
        var disposedWriter = new StreamingIvfWriter(writable, "av01", 16, 16, 1, 30, leaveOpen: true);
        disposedWriter.Dispose();
        disposedWriter.Dispose(); // idempotent

        // Act
        var badFourCc = Assert.ThrowsException<ArgumentException>(() => new StreamingIvfWriter(writable, "av", 16, 16, 1, 30, leaveOpen: true));
        var badWidth = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new StreamingIvfWriter(writable, "av01", 0, 16, 1, 30, leaveOpen: true));
        var badTimebase = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new StreamingIvfWriter(writable, "av01", 16, 16, 0, 30, leaveOpen: true));
        var badStream = Assert.ThrowsException<ArgumentException>(() => new StreamingIvfWriter(readOnly, "av01", 16, 16, 1, 30, leaveOpen: true));
        var afterDispose = Assert.ThrowsException<ObjectDisposedException>(() => disposedWriter.WriteFrame([1, 2, 3], 0));

        // Assert
        Assert.IsNotNull(badFourCc);
        Assert.IsNotNull(badWidth);
        Assert.IsNotNull(badTimebase);
        Assert.IsNotNull(badStream);
        Assert.IsNotNull(afterDispose);
    }

    /// <summary>驗證 MjpegAviMuxer 寫出合規之 RIFF AVI、hdrl/avih/strh(MJPG)、movi 00dc（含奇數對齊）與 idx1 結構。</summary>
    [TestMethod]
    public void Given_OddAndEvenJpegFrames_When_WrittenWithMjpegAviMuxer_Then_ProducesValidRiffAviStructure()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] oddFrame = [0xFF, 0xD8, 0x11, 0x22, 0x33, 0xFF, 0xD9]; // 7 bytes (needs 1 pad byte)
        byte[] evenFrame = [0xFF, 0xD8, 0x44, 0x55, 0xFF, 0xD9];      // 6 bytes (no pad)

        // Act
        using (var muxer = new MjpegAviMuxer(ms, 32, 24, 1, 25, leaveOpen: true))
        {
            muxer.WriteEncodedJpegFrame(oddFrame);
            muxer.WriteEncodedJpegFrame(evenFrame);
            muxer.Flush();
        }
        byte[] avi = ms.ToArray();

        // Assert
        Assert.AreEqual("RIFF", Encoding.ASCII.GetString(avi, 0, 4));
        Assert.AreEqual((uint)(avi.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(4, 4)));
        Assert.AreEqual("AVI ", Encoding.ASCII.GetString(avi, 8, 4));
        Assert.AreEqual("hdrl", Encoding.ASCII.GetString(avi, 20, 4));
        Assert.AreEqual("avih", Encoding.ASCII.GetString(avi, 24, 4));
        Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(48, 4))); // avih.dwTotalFrames
        Assert.AreEqual("strh", Encoding.ASCII.GetString(avi, 100, 4));
        Assert.AreEqual("MJPG", Encoding.ASCII.GetString(avi, 112, 4)); // fccHandler
        Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(140, 4))); // strh.dwLength
        Assert.AreEqual("movi", Encoding.ASCII.GetString(avi, 244, 4));

        Assert.AreEqual("00dc", Encoding.ASCII.GetString(avi, 248, 4));
        Assert.AreEqual((uint)oddFrame.Length, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(252, 4)));
        Assert.AreEqual((byte)0, avi[256 + oddFrame.Length]); // 1-byte WORD pad

        int secondChunk = 248 + 8 + oddFrame.Length + 1;
        Assert.AreEqual("00dc", Encoding.ASCII.GetString(avi, secondChunk, 4));
        Assert.AreEqual((uint)evenFrame.Length, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(secondChunk + 4, 4)));

        int idx1Pos = secondChunk + 8 + evenFrame.Length;
        Assert.AreEqual("idx1", Encoding.ASCII.GetString(avi, idx1Pos, 4));
        Assert.AreEqual(32u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(idx1Pos + 4, 4))); // 2 * 16
        Assert.AreEqual(4u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(idx1Pos + 16, 4))); // frame 0 offset
        Assert.AreEqual((uint)oddFrame.Length, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(idx1Pos + 20, 4)));
        Assert.AreEqual((uint)(4 + 8 + oddFrame.Length + 1), BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(idx1Pos + 32, 4))); // frame 1 offset
    }

    /// <summary>驗證 MjpegAviMuxer 可直接編碼多種像素格式（RGBA8888／BGRA8888／RGB888／Gray8）並重用內部暫存緩衝。</summary>
    [TestMethod]
    public void Given_MultiplePixelFormats_When_WritingRawFramesToMjpegAviMuxer_Then_EncodesValidJpegChunks()
    {
        // Arrange
        const int w = 16, h = 16;
        using var ms = new MemoryStream();
        byte[] rgba = new byte[w * h * 4];
        byte[] bgra = new byte[w * h * 4];
        byte[] rgb = new byte[w * h * 3];
        byte[] gray = new byte[w * h];
        Array.Fill(rgba, (byte)180);
        Array.Fill(bgra, (byte)120);
        Array.Fill(rgb, (byte)90);
        Array.Fill(gray, (byte)200);

        // Act
        using (var muxer = new MjpegAviMuxer(ms, w, h, 1, 30, jpegQuality: 80, leaveOpen: true))
        {
            muxer.WriteFrame(rgba, new PixmapInfo(w, h, PixelFormat.Rgba8888));
            muxer.WriteFrame(bgra, new PixmapInfo(w, h, PixelFormat.Bgra8888));
            muxer.WriteFrame(rgb, new PixmapInfo(w, h, PixelFormat.Rgb888));
            muxer.WriteFrame(gray, new PixmapInfo(w, h, PixelFormat.Gray8));
        }
        byte[] avi = ms.ToArray();

        // Assert
        Assert.AreEqual(4u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(48, 4)));
        Assert.AreEqual((byte)0xFF, avi[256]);
        Assert.AreEqual((byte)0xD8, avi[257]); // JPEG SOI marker
    }

    /// <summary>驗證 MjpegAviMuxer 於 movi 超過閾值時正確輪替至 OpenDML AVIX 區段並更新總影格數。</summary>
    [TestMethod]
    public void Given_SmallAvixRolloverThreshold_When_WritingMultipleFrames_Then_CreatesAvixExtensionChunk()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] frame = new byte[64];
        frame[0] = 0xFF; frame[1] = 0xD8; frame[^2] = 0xFF; frame[^1] = 0xD9;
        int riffCount;

        // Act
        using (var muxer = new MjpegAviMuxer(ms, 16, 16, 1, 30, leaveOpen: true))
        {
            muxer.AvixRolloverThreshold = 100;
            muxer.WriteEncodedJpegFrame(frame);
            muxer.WriteEncodedJpegFrame(frame);
            muxer.WriteEncodedJpegFrame(frame);
            riffCount = muxer.RiffChunkCount;
        }
        byte[] avi = ms.ToArray();
        string ascii = Encoding.Latin1.GetString(avi);

        // Assert
        Assert.IsTrue(riffCount >= 2, $"Expected at least 2 RIFF chunks, got {riffCount}.");
        StringAssert.Contains(ascii, "AVIX");
        Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(140, 4))); // strh.dwLength
        Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(avi.AsSpan(232, 4))); // dmlh.dwTotalFrames
    }

    /// <summary>驗證 MjpegAviMuxer 拒絕無效尺寸、空 JPEG 負載與不符尺寸之像素框。</summary>
    [TestMethod]
    public void Given_InvalidMjpegAviInputs_When_Writing_Then_ThrowsExpectedExceptions()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var muxer = new MjpegAviMuxer(ms, 16, 16, leaveOpen: true);

        // Act
        var badDim = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new MjpegAviMuxer(ms, 0, 16, leaveOpen: true));
        var emptyJpeg = Assert.ThrowsException<ArgumentException>(() => muxer.WriteEncodedJpegFrame(ReadOnlySpan<byte>.Empty));
        var mismatch = Assert.ThrowsException<ArgumentException>(() => muxer.WriteFrame(new byte[8 * 8 * 4], new PixmapInfo(8, 8)));

        // Assert
        Assert.IsNotNull(badDim);
        Assert.IsNotNull(emptyJpeg);
        Assert.IsNotNull(mismatch);
    }

    /// <summary>驗證 StreamingMp4Muxer 寫出之含組態 box 與 B-Frame 偏移 MP4 可由 Mp4VideoDemuxer 及 StreamMp4VideoDemuxer 完整往返讀回。</summary>
    [TestMethod]
    public void Given_EncodedSamplesWithCodecConfigAndCts_When_WrittenWithStreamingMp4Muxer_Then_RoundTripsWithBothMp4Demuxers()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] av1C = [0x81, 0x00, 0x0C, 0x00];
        byte[] s0 = [0x12, 0x00, 0x0A, 0x04, 0x11, 0x22];
        byte[] s1 = [0x32, 0xAA, 0xBB, 0xCC, 0xDD];
        byte[] s2 = [0x32, 0xEE, 0xFF];

        // Act
        using (var muxer = new StreamingMp4Muxer(ms, "av01", 640, 360, 1000, av1C, leaveOpen: true))
        {
            muxer.WriteSample(s0, durationTicks: 33, isKeyFrame: true, compositionTimeOffset: 0);
            muxer.WriteSample(s1, durationTicks: 33, isKeyFrame: false, compositionTimeOffset: 33);
            muxer.WriteSample(s2, durationTicks: 34, isKeyFrame: false, compositionTimeOffset: -33);
            muxer.Flush();
        }
        byte[] mp4 = ms.ToArray();
        bool memOk = Mp4VideoDemuxer.TryOpen(mp4, out Mp4VideoDemuxer? memDemux, out string? memErr);
        ms.Position = 0;
        bool streamOk = StreamMp4VideoDemuxer.TryOpen(ms, out StreamMp4VideoDemuxer? streamDemux, out string? streamErr, leaveOpen: true);

        // Assert
        Assert.IsTrue(memOk, memErr);
        Assert.IsTrue(streamOk, streamErr);
        using (memDemux)
        using (streamDemux)
        {
            Assert.AreEqual("av01", memDemux!.StreamInfo.CodecFourCc);
            Assert.AreEqual(640, memDemux.StreamInfo.Width);
            Assert.AreEqual(360, memDemux.StreamInfo.Height);
            Assert.AreEqual(3, memDemux.StreamInfo.FrameCount);
            CollectionAssert.AreEqual(av1C, memDemux.StreamInfo.CodecConfiguration);

            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p0));
            Assert.IsTrue(streamDemux!.TryReadNextPacket(out VideoPacket? r0));
            Assert.IsTrue(p0!.IsKeyFrame);
            CollectionAssert.AreEqual(s0, p0.Payload.ToArray());
            CollectionAssert.AreEqual(s0, r0!.Payload.ToArray());

            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p1));
            Assert.IsFalse(p1!.IsKeyFrame);
            CollectionAssert.AreEqual(s1, p1.Payload.ToArray());

            Assert.IsTrue(memDemux.TryReadNextPacket(out VideoPacket? p2));
            CollectionAssert.AreEqual(s2, p2!.Payload.ToArray());
            Assert.IsFalse(memDemux.TryReadNextPacket(out _));
        }
    }

    /// <summary>驗證 StreamingMp4Muxer 原生支援 hev1 FourCC（含大小寫正規化與 hvcC 組態 box 包裝）並可完整讀回。</summary>
    [TestMethod]
    public void Given_Hev1FourCcWithRawHvcC_When_WrittenWithStreamingMp4Muxer_Then_RoundTripsCodecAndConfig()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] rawHvcC = [0x01, 0x01, 0x60, 0x00, 0x00, 0x00];
        byte[] sample = [0x00, 0x00, 0x00, 0x02, 0x40, 0x01];

        // Act
        using (var muxer = new StreamingMp4Muxer(ms, "HEV1", 128, 72, 90000, rawHvcC, leaveOpen: true))
        {
            muxer.WriteSample(sample, durationTicks: 3000, isKeyFrame: true);
            muxer.Flush();
        }
        bool ok = Mp4VideoDemuxer.TryOpen(ms.ToArray(), out Mp4VideoDemuxer? demuxer, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        using (demuxer)
        {
            Assert.AreEqual("hev1", demuxer!.StreamInfo.CodecFourCc);
            CollectionAssert.AreEqual(rawHvcC, demuxer.StreamInfo.CodecConfiguration);
            Assert.IsTrue(demuxer.TryReadNextPacket(out VideoPacket? pkt));
            CollectionAssert.AreEqual(sample, pkt!.Payload.ToArray());
        }
    }

    /// <summary>驗證 StreamingMp4Muxer 拒絕不支援之 FourCC、空樣本與零持續時間，且 Dispose 具備冪等性。</summary>
    [TestMethod]
    public void Given_InvalidMp4InputsOrDisposedMuxer_When_ConstructingOrWriting_Then_ThrowsExpectedExceptions()
    {
        // Arrange
        using var ms = new MemoryStream();
        var muxer = new StreamingMp4Muxer(ms, "avc1", 128, 72, 90000, leaveOpen: true);
        muxer.Dispose();
        muxer.Dispose(); // idempotent

        // Act
        var badCodec = Assert.ThrowsException<ArgumentException>(() => new StreamingMp4Muxer(ms, "vp09", 128, 72, 90000, leaveOpen: true));
        var badDim = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new StreamingMp4Muxer(ms, "hvc1", 0, 72, 90000, leaveOpen: true));
        var badTs = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new StreamingMp4Muxer(ms, "mp4v", 128, 72, 0, leaveOpen: true));
        var afterDispose = Assert.ThrowsException<ObjectDisposedException>(() => muxer.WriteSample([1, 2, 3], 3000));

        // Assert
        Assert.IsNotNull(badCodec);
        Assert.IsNotNull(badDim);
        Assert.IsNotNull(badTs);
        Assert.IsNotNull(afterDispose);
    }

    /// <summary>模擬非可尋址唯寫串流之測試輔助類別。</summary>
    private sealed class NonSeekableWriteStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override void WriteByte(byte value) => inner.WriteByte(value);
    }
}
