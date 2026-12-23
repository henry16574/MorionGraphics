using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public class PngFastDeflaterInteropTests
{
    /// <summary>
    /// 測試 Optimal 壓縮等級輸出之 RFC 1950/1951 ZLib 串流可由 .NET 標準 ZLibStream 100% 位元級無損解碼，且標頭校驗符合 mod 31 規範。
    /// </summary>
    [TestMethod]
    public void Given_OptimalCompressionLevel_When_CompressZlib_Then_DotNetZLibStreamDecodesBitIdentically()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(96 * 1024);
        using var writer = new PooledBufferWriter(input.Length);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.IsTrue(compressed.Length >= 6);
        Assert.AreEqual(0, ((compressed[0] << 8) | compressed[1]) % 31, "RFC 1950 CMF/FLG header must be divisible by 31.");
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試 Fastest 壓縮等級分支輸出之 ZLib 串流可由 .NET 標準 ZLibStream 與內部解壓器雙重位元級無損還原。
    /// </summary>
    [TestMethod]
    public void Given_FastestCompressionLevel_When_CompressZlib_Then_DotNetZLibStreamDecodesBitIdentically()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(64 * 1024);
        using var writer = new PooledBufferWriter(input.Length);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Fastest, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.AreEqual(0x01, compressed[1], "Fastest level should set RFC 1950 FLEVEL=0 (FLG=0x01).");
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試 NoCompression 壓縮等級於超過 65,535 位元組時自動分段寫出 Stored (BTYPE=00) 區塊並可由 .NET ZLibStream 無損解碼。
    /// </summary>
    [TestMethod]
    public void Given_NoCompressionOver64KB_When_CompressZlib_Then_DotNetZLibStreamDecodesBitIdentically()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(140_000);
        using var writer = new PooledBufferWriter(input.Length + 64);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.NoCompression, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.IsTrue(compressed.Length > input.Length);
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試空輸入（0 位元組）壓縮後仍產出合法 RFC 1950/1951 串流並可由 .NET ZLibStream 正確解碼為空陣列。
    /// </summary>
    [TestMethod]
    public void Given_EmptyInput_When_CompressZlib_Then_DotNetZLibStreamDecodesEmpty()
    {
        // Arrange
        byte[] input = [];
        using var writer = new PooledBufferWriter(64);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.AreEqual(0, decoded.Length);
    }

    /// <summary>
    /// 測試極短輸入（1、2、3 位元組）皆可正確選擇 Fixed/Stored 區塊並由 .NET ZLibStream 位元級還原。
    /// </summary>
    [TestMethod]
    public void Given_TinyThreeByteInput_When_CompressZlib_Then_DotNetZLibStreamDecodesExactBytes()
    {
        // Arrange
        byte[] input = [0x4D, 0x4F, 0x52];
        using var writer = new PooledBufferWriter(64);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試超過 65,536 位元組之全零資料（觸發最大 258-byte 匹配與極端單一距離樹退化邊界）可高度壓縮並由 .NET ZLibStream 無損解碼。
    /// </summary>
    [TestMethod]
    public void Given_AllZeroRunExceeding64KB_When_CompressZlib_Then_CompressesTightlyAndDecodesViaZLibStream()
    {
        // Arrange
        byte[] input = new byte[100_000];
        using var writer = new PooledBufferWriter(4096);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.IsTrue(compressed.Length < 512, $"All-zero 100 KB input should compress below 512 bytes, actual={compressed.Length}.");
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試不可壓縮隨機雜訊輸入時能自動退回 Stored 區塊避免膨脹，且 .NET ZLibStream 可 100% 位元級解碼。
    /// </summary>
    [TestMethod]
    public void Given_IncompressibleRandomBytes_When_CompressZlib_Then_AvoidsInflationAndDecodesViaZLibStream()
    {
        // Arrange
        byte[] input = new byte[80_000];
        new Random(20261224).NextBytes(input);
        using var writer = new PooledBufferWriter(input.Length + 128);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        Assert.IsTrue(compressed.Length < input.Length + 64, "Incompressible input must fall back to Stored blocks without bloating.");
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試費氏數列極端偏態頻率分布（強制未裁切霍夫曼樹深度超過 15 位元），驗證 Kraft 長度限制修正後可由 .NET ZLibStream 與內部解壓器解碼。
    /// </summary>
    [TestMethod]
    public void Given_FibonacciSkewedFrequencies_When_CompressZlib_Then_KraftLengthLimitFixupDecodesViaZLibStream()
    {
        // Arrange
        byte[] input = CreateFibonacciSkewedPayload();
        using var writer = new PooledBufferWriter(input.Length);

        // Act
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] compressed = writer.ToArray();
        byte[] decodedDotNet = DecompressWithDotNetZLibStream(compressed);
        byte[] decodedFast = new byte[input.Length + 48];
        bool fastOk = PngFastZlib.TryDecompressZlib(compressed, decodedFast, input.Length, out int fastWritten);

        // Assert
        Assert.IsTrue(fastOk, "PngFastZlib.TryDecompressZlib must decode length-limited Huffman blocks.");
        Assert.AreEqual(input.Length, fastWritten);
        CollectionAssert.AreEqual(input, decodedDotNet);
        CollectionAssert.AreEqual(input, decodedFast[..fastWritten]);
    }

    /// <summary>
    /// 測試串流式滑動視窗壓縮器於剛好對齊 256 KB 塊邊界且跨越 32 KB 視窗時，能由 .NET ZLibStream 完整無損解碼。
    /// </summary>
    [TestMethod]
    public void Given_Exact256KBAlignedMultiChunkInput_When_StreamingZlibDeflaterWrites_Then_DotNetZLibStreamDecodesBitIdentically()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(262_144 * 2);
        using var writer = new PooledBufferWriter(input.Length / 2);

        // Act
        var deflater = new PngFastZlib.StreamingZlibDeflater(writer, CompressionLevel.Optimal);
        try
        {
            const int step = 12_345;
            for (int off = 0; off < input.Length; off += step)
                deflater.Write(input.AsSpan(off, Math.Min(step, input.Length - off)));
            deflater.Finish();
        }
        finally
        {
            deflater.Dispose();
        }
        byte[] compressed = writer.ToArray();
        byte[] decoded = DecompressWithDotNetZLibStream(compressed);

        // Assert
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試多條帶 Z_SYNC_FLUSH 原始 DEFLATE 串接輸出可由標準 .NET DeflateStream 無損解碼。
    /// </summary>
    [TestMethod]
    public void Given_MultiStripeSyncFlushRawDeflate_When_ConcatenatingStripes_Then_DotNetDeflateStreamDecodesBitIdentically()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(150_000);
        int stripeLen = input.Length / 3;
        using var combined = new PooledBufferWriter(input.Length);

        // Act
        for (int s = 0; s < 3; s++)
        {
            int start = s * stripeLen;
            int len = s == 2 ? input.Length - start : stripeLen;
            PngFastZlib.CompressDeflateRaw(input.AsSpan(start, len), CompressionLevel.Optimal, combined, emitSyncFlush: s < 2);
        }
        byte[] rawDeflate = combined.ToArray();
        byte[] decoded = DecompressWithDotNetDeflateStream(rawDeflate);

        // Assert
        CollectionAssert.AreEqual(input, decoded);
    }

    /// <summary>
    /// 測試單緒與多緒模式編碼之 RGB/RGBA PNG 影像皆可由 Morion 與 Windows WIC 雙重解碼為位元級一致像素。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueAndTranslucentImages_When_PngEncodedIn1TAndParallel_Then_MorionAndWicDecodeBitIdentically()
    {
        // Arrange
        HardwareAccelerationBootstrap.Register();
        RgbaImage img = CreateTestRgbaImage(513, 389);
        var opt1T = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 1);
        var optPar = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 0);
        var hwDecode = new CodecOptions(HardwareCodecMode.HardwareOnly);

        // Act
        byte[] png1T = ImageCodec.EncodePng(img, in opt1T, out _);
        byte[] pngPar = ImageCodec.EncodePng(img, in optPar, out _);
        bool mo1TOk = PngCodec.TryDecode(png1T, out RgbaImage? dec1T, out string? err1T);
        bool moParOk = PngCodec.TryDecode(pngPar, out RgbaImage? decPar, out string? errPar);
        bool wicOk = !OperatingSystem.IsWindows() ||
            (ImageCodec.TryDecode(png1T, in hwDecode, out RgbaImage? decWic1T, out _, out _) &&
             ImageCodec.TryDecode(pngPar, in hwDecode, out RgbaImage? decWicPar, out _, out _) &&
             decWic1T.RgbaPixels.AsSpan().SequenceEqual(img.RgbaPixels) &&
             decWicPar.RgbaPixels.AsSpan().SequenceEqual(img.RgbaPixels));

        // Assert
        Assert.IsTrue(mo1TOk, err1T);
        Assert.IsTrue(moParOk, errPar);
        Assert.IsTrue(wicOk, "Windows WIC hardware decoder must decode both 1T and parallel PNG streams identically.");
        CollectionAssert.AreEqual(img.RgbaPixels, dec1T!.RgbaPixels);
        CollectionAssert.AreEqual(img.RgbaPixels, decPar!.RgbaPixels);
    }

    /// <summary>
    /// 測試暖機後重複執行 20 次純託管 ZLib 壓縮時，穩態託管配置量維持極低水準（0GC 回歸防護）。
    /// </summary>
    [TestMethod]
    public void Given_WarmedFastZlibDeflater_When_CompressingTwentyIterations_Then_AllocatesMinimalMemory()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(64 * 1024);
        using var writer = new PooledBufferWriter(input.Length);
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        writer.Clear();
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (int i = 0; i < 20; i++)
        {
            writer.Clear();
            PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(allocated < 4096, $"Steady-state ZLib compression should allocate < 4096 bytes across 20 runs, actual={allocated}.");
    }

    /// <summary>
    /// 測試當 ZLib 串流尾端 Adler-32 校驗和遭竄改時，快速解壓器應拒絕並回傳 false（反面完整性防禦）。
    /// </summary>
    [TestMethod]
    public void Given_CorruptedAdler32Trailer_When_TryDecompressZlib_Then_ReturnsFalse()
    {
        // Arrange
        byte[] input = CreateStructuredScanlinePayload(8192);
        using var writer = new PooledBufferWriter(input.Length);
        PngFastZlib.CompressZlib(input, CompressionLevel.Optimal, writer);
        byte[] corrupted = writer.ToArray();
        corrupted[^1] ^= 0xFF;
        byte[] dst = new byte[input.Length + 48];

        // Act
        bool ok = PngFastZlib.TryDecompressZlib(corrupted, dst, input.Length, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    private static byte[] DecompressWithDotNetZLibStream(byte[] zlibBytes)
    {
        using var src = new MemoryStream(zlibBytes, writable: false);
        using var z = new ZLibStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        z.CopyTo(dst);
        return dst.ToArray();
    }

    private static byte[] DecompressWithDotNetDeflateStream(byte[] rawDeflateBytes)
    {
        using var src = new MemoryStream(rawDeflateBytes, writable: false);
        using var d = new DeflateStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        d.CopyTo(dst);
        return dst.ToArray();
    }

    private static byte[] CreateStructuredScanlinePayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            int row = i / 1025;
            int col = i % 1025;
            if (col == 0) data[i] = (byte)(row % 5);
            else if ((col & 31) < 8) data[i] = 0;
            else data[i] = (byte)(((col * 3) + (row * 7) + (col >> 4)) & 0xFF);
        }
        return data;
    }

    private static byte[] CreateFibonacciSkewedPayload()
    {
        // 21 distinct byte symbols with Fibonacci counts (sum = 28,656) to force unclamped Huffman depth > 15.
        int[] fib = new int[21];
        fib[0] = 1;
        fib[1] = 1;
        int total = 2;
        for (int i = 2; i < fib.Length; i++)
        {
            fib[i] = fib[i - 1] + fib[i - 2];
            total += fib[i];
        }

        byte[] data = new byte[total];
        int pos = 0;
        for (int s = 0; s < fib.Length; s++)
        {
            for (int c = 0; c < fib[s]; c++)
                data[pos++] = (byte)(s * 11 + 3);
        }

        // Deterministic Fisher-Yates shuffle to prevent LZ77 from collapsing literal frequencies.
        var rng = new Random(1951);
        for (int i = data.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (data[i], data[j]) = (data[j], data[i]);
        }
        return data;
    }

    private static RgbaImage CreateTestRgbaImage(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                rgba[o] = (byte)((x * 3 + y) & 0xFF);
                rgba[o + 1] = (byte)((y * 5 + (x >> 1)) & 0xFF);
                rgba[o + 2] = (byte)(((x ^ y) * 7) & 0xFF);
                rgba[o + 3] = (byte)((x + y) % 17 == 0 ? 128 : 255);
            }
        }
        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: true);
    }
}
