using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Video;

namespace Morion.Graphics.Tests;

/// <summary>
/// 串流視訊解封裝器（<see cref="StreamIvfDemuxer"/> 與 <see cref="StreamMp4VideoDemuxer"/>）單元測試，
/// 含超過 4GB 虛擬偏移之 <c>co64</c> 大檔串流讀取驗證。
/// </summary>
[TestClass]
public sealed class StreamVideoDemuxerTests
{
    private static byte[] BuildSyntheticIvf(params byte[][] frames)
    {
        using var ms = new MemoryStream();
        byte[] hdr = new byte[32];
        "DKIF"u8.CopyTo(hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(6, 2), 32);
        "AV01"u8.CopyTo(hdr.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(12, 2), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(14, 2), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), 30);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(20, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(24, 4), (uint)frames.Length);
        ms.Write(hdr);

        for (int i = 0; i < frames.Length; i++)
        {
            byte[] fh = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(0, 4), (uint)frames[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.AsSpan(4, 8), (ulong)i);
            ms.Write(fh);
            ms.Write(frames[i]);
        }
        return ms.ToArray();
    }

    /// <summary>驗證 <see cref="StreamIvfDemuxer"/> 可循序讀取所有影格並在 Seek 後重新解封裝。</summary>
    [TestMethod]
    public void Given_ValidIvfStream_When_ReadingAndSeeking_Then_ReturnsExactFramePayloads()
    {
        // Arrange
        byte[] f0 = [0x12, 0x00, 0xAA, 0xBB]; // minimal payload
        byte[] f1 = [0x12, 0x00, 0xCC, 0xDD, 0xEE];
        byte[] ivf = BuildSyntheticIvf(f0, f1);
        using var ms = new MemoryStream(ivf);

        // Act
        bool opened = StreamIvfDemuxer.TryOpen(ms, out StreamIvfDemuxer? demuxer, out string? error);
        using (demuxer)
        {
            VideoPacket? p0 = null, p1 = null, p0Again = null;
            bool r0 = demuxer?.TryReadNextPacket(out p0) ?? false;
            bool r1 = demuxer?.TryReadNextPacket(out p1) ?? false;
            bool rEnd = demuxer?.TryReadNextPacket(out _) ?? false;
            bool seekOk = demuxer?.SeekToFrameIndex(0) ?? false;
            bool r0Again = demuxer?.TryReadNextPacket(out p0Again) ?? false;

            // Assert
            Assert.IsTrue(opened, error);
            Assert.IsTrue(r0 && r1 && seekOk && r0Again);
            Assert.IsFalse(rEnd);
            Assert.AreEqual(64, demuxer!.StreamInfo.Width);
            Assert.AreEqual(48, demuxer.StreamInfo.Height);
            CollectionAssert.AreEqual(f0, p0!.Payload.ToArray());
            CollectionAssert.AreEqual(f1, p1!.Payload.ToArray());
            CollectionAssert.AreEqual(f0, p0Again!.Payload.ToArray());
        }
    }

    /// <summary>驗證不可搜尋串流傳入 <see cref="VideoReader.TryOpen(Stream, out VideoReader?, out string?, bool)"/> 時回傳錯誤。</summary>
    [TestMethod]
    public void Given_UnseekableStream_When_VideoReaderTryOpen_Then_ReturnsFalseWithError()
    {
        // Arrange
        using var stream = new NonSeekableStream();

        // Act
        bool ok = VideoReader.TryOpen(stream, out VideoReader? reader, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(reader);
        Assert.IsNotNull(error);
    }

    /// <summary>驗證虛擬 >4GB 可搜尋串流中的 64-bit <c>co64</c> MP4 樣本偏移可被正確解析與讀取而不需配置 4GB 記憶體。</summary>
    [TestMethod]
    public void Given_VirtualOver4GbMp4WithCo64_When_StreamMp4VideoDemuxerReadsSample_Then_ReturnsExactPayload()
    {
        // Arrange
        const long highOffset = (1L << 32) + 4096L;
        byte[] samplePayload = [0xDE, 0xAD, 0xBE, 0xEF, 0x11, 0x22, 0x33, 0x44];
        byte[] ftyp = Box("ftyp", [.. "isom"u8, 0, 0, 0, 0, .. "isom"u8]);
        byte[] moov = BuildMinimalMp4MoovWithCo64(64, 48, samplePayload.Length, highOffset);
        using var vStream = new SparseVirtualStream(highOffset + samplePayload.Length, [(0, ftyp), (ftyp.Length, moov), (highOffset, samplePayload)]);

        // Act
        bool opened = StreamMp4VideoDemuxer.TryOpen(vStream, out StreamMp4VideoDemuxer? demuxer, out string? error);

        // Assert
        Assert.IsTrue(opened, error);
        using (demuxer)
        {
            Assert.IsTrue(demuxer!.TryReadNextPacket(out VideoPacket? pkt));
            Assert.IsNotNull(pkt);
            Assert.AreEqual(64, demuxer.StreamInfo.Width);
            Assert.AreEqual(48, demuxer.StreamInfo.Height);
            CollectionAssert.AreEqual(samplePayload, pkt.Payload.ToArray());
        }
    }

    private static byte[] Box(string type, byte[] payload)
    {
        byte[] buf = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
        System.Text.Encoding.ASCII.GetBytes(type, buf.AsSpan(4, 4));
        payload.CopyTo(buf.AsSpan(8));
        return buf;
    }

    private static byte[] BuildMinimalMp4MoovWithCo64(int width, int height, int sampleSize, long chunkOffset)
    {
        byte[] mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), 1000); // timescale
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), 33);   // duration

        byte[] hdlr = new byte[25];
        "vide"u8.CopyTo(hdlr.AsSpan(8, 4));

        byte[] av01Entry = new byte[86];
        BinaryPrimitives.WriteUInt32BigEndian(av01Entry.AsSpan(0, 4), 86);
        "av01"u8.CopyTo(av01Entry.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt16BigEndian(av01Entry.AsSpan(32, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(av01Entry.AsSpan(34, 2), (ushort)height);

        byte[] stsdPayload = new byte[8 + av01Entry.Length];
        BinaryPrimitives.WriteUInt32BigEndian(stsdPayload.AsSpan(4, 4), 1);
        av01Entry.CopyTo(stsdPayload.AsSpan(8));

        byte[] stts = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(12, 4), 33);

        byte[] stsc = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(16, 4), 1);

        byte[] stsz = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(12, 4), (uint)sampleSize);

        byte[] co64 = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(co64.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt64BigEndian(co64.AsSpan(8, 8), (ulong)chunkOffset);

        byte[] stbl = Box("stbl", [.. Box("stsd", stsdPayload), .. Box("stts", stts), .. Box("stsc", stsc), .. Box("stsz", stsz), .. Box("co64", co64)]);
        byte[] minf = Box("minf", stbl);
        byte[] mdia = Box("mdia", [.. Box("mdhd", mdhd), .. Box("hdlr", hdlr), .. minf]);
        byte[] trak = Box("trak", mdia);
        return Box("moov", trak);
    }

    private sealed class NonSeekableStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SparseVirtualStream(long length, (long Offset, byte[] Data)[] segments) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= length) return 0;
            int toRead = (int)Math.Min(count, length - _pos);
            Array.Clear(buffer, offset, toRead);
            foreach ((long segOff, byte[] data) in segments)
            {
                long segEnd = segOff + data.Length;
                long ovStart = Math.Max(_pos, segOff);
                long ovEnd = Math.Min(_pos + toRead, segEnd);
                if (ovStart < ovEnd)
                {
                    int len = (int)(ovEnd - ovStart);
                    Array.Copy(data, (int)(ovStart - segOff), buffer, offset + (int)(ovStart - _pos), len);
                }
            }
            _pos += toRead;
            return toRead;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            _pos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return _pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
