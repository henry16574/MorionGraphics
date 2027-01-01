using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jp2;
using Morion.Graphics.Codecs.Jp2.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>ISO/IEC 15444-1 JPEG 2000（.jp2 / .j2k）純託管編解碼外掛之完整單元測試。</summary>
[TestClass]
public sealed class Jp2CodecTests
{
    [TestInitialize]
    public void SetUp()
    {
        Jp2CodecBootstrap.Register();
    }

    /// <summary>驗證 MQ 算術編解碼器於隨機偏態與均勻上下文下達成位元級完全一致。</summary>
    [TestMethod]
    public void Given_MqCoderRandomBiasedAndUniformBits_When_RoundTripped_Then_BitExact()
    {
        // Arrange
        var rng = new Random(15444);
        int count = 4000;
        int[] ctxs = new int[count];
        int[] bits = new int[count];
        var enc = new J2kMqEncoder(256);
        for (int i = 0; i < count; i++)
        {
            int c = i % J2kMqTables.ContextCount;
            int b = c == 0 ? (rng.Next(100) < 92 ? 0 : 1)
                : c == 1 ? (rng.Next(100) < 85 ? 1 : 0)
                : rng.Next(2);
            ctxs[i] = c;
            bits[i] = b;
            enc.Encode(c, b);
        }
        byte[] encoded = enc.Flush().ToArray();

        // Act
        Span<byte> st = stackalloc byte[J2kMqTables.ContextCount];
        Span<byte> mps = stackalloc byte[J2kMqTables.ContextCount];
        var dec = new J2kMqDecoder(encoded, st, mps);
        int[] decoded = new int[count];
        for (int i = 0; i < count; i++)
            decoded[i] = dec.Decode(ctxs[i]);

        // Assert
        CollectionAssert.AreEqual(bits, decoded);
    }

    /// <summary>驗證 5/3 可逆小波轉換與 RCT 於奇偶及退化維度下達成零誤差還原。</summary>
    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(1, 7)]
    [DataRow(7, 1)]
    [DataRow(17, 13)]
    [DataRow(64, 48)]
    public void Given_Wavelet53AndRctArbitraryDimensions_When_ForwardThenInverse_Then_ExactZeroDiff(int w, int h)
    {
        // Arrange
        var rng = new Random(42 + (w * 31) + h);
        int n = w * h;
        int[] r = new int[n], g = new int[n], b = new int[n];
        for (int i = 0; i < n; i++)
        {
            r[i] = rng.Next(65536) - 32768;
            g[i] = rng.Next(65536) - 32768;
            b[i] = rng.Next(65536) - 32768;
        }
        int[] r0 = (int[])r.Clone(), g0 = (int[])g.Clone(), b0 = (int[])b.Clone();

        // Act
        J2kWavelet.ForwardRct(r, g, b);
        int levels = Math.Min(w, h) <= 1 ? 0 : Math.Clamp(int.Log2(Math.Min(w, h)) - 1, 1, 5);
        J2kWavelet.ForwardDwt53(r, w, h, levels);
        J2kWavelet.ForwardDwt53(g, w, h, levels);
        J2kWavelet.ForwardDwt53(b, w, h, levels);
        J2kWavelet.InverseDwt53(r, w, h, levels);
        J2kWavelet.InverseDwt53(g, w, h, levels);
        J2kWavelet.InverseDwt53(b, w, h, levels);
        J2kWavelet.InverseRct(r, g, b);

        // Assert
        CollectionAssert.AreEqual(r0, r);
        CollectionAssert.AreEqual(g0, g);
        CollectionAssert.AreEqual(b0, b);
    }

    /// <summary>驗證 EBCOT Tier-1 於四種子帶類型（LL/HL/LH/HH）編解碼達成位元級一致。</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void Given_EbcotCodeBlock_When_EncodeThenDecode_Then_BitExact(int subbandIndex)
    {
        // Arrange
        J2kSubbandType subband = (J2kSubbandType)subbandIndex;
        var rng = new Random(777 + subbandIndex);
        int cbW = 33, cbH = 29;
        int[] src = new int[cbW * cbH];
        for (int i = 0; i < src.Length; i++)
            src[i] = rng.Next(100) < 35 ? 0 : rng.Next(-1200, 1201);
        int maxBp = J2kTier1Ebcot.FindMaxBitPlane(src, cbW, cbH, cbW);

        // Act
        byte[] coded = J2kTier1Ebcot.EncodeCodeBlock(src, cbW, cbH, cbW, subband, maxBp, out int passes, out _);
        int[] dst = new int[cbW * cbH];
        J2kTier1Ebcot.DecodeCodeBlock(coded, dst, cbW, cbH, cbW, subband, maxBp, passes);

        // Assert
        CollectionAssert.AreEqual(src, dst);
    }

    /// <summary>驗證 8 位元 1/3/4 通道影像於多種奇偶與邊界維度下無損 JP2 往返位元級一致。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Gray8, 17, 13)]
    [DataRow(PixelFormat.Gray8, 64, 48)]
    [DataRow(PixelFormat.Gray8, 1, 7)]
    [DataRow(PixelFormat.Gray8, 7, 1)]
    [DataRow(PixelFormat.Rgb888, 17, 13)]
    [DataRow(PixelFormat.Rgb888, 64, 48)]
    [DataRow(PixelFormat.Rgb888, 1, 7)]
    [DataRow(PixelFormat.Rgb888, 7, 1)]
    [DataRow(PixelFormat.Rgba8888, 17, 13)]
    [DataRow(PixelFormat.Rgba8888, 64, 48)]
    [DataRow(PixelFormat.Rgba8888, 1, 7)]
    [DataRow(PixelFormat.Rgba8888, 7, 1)]
    [DataRow(PixelFormat.Rgba8888, 1, 1)]
    public void Given_8BitPixmap_When_LosslessJp2RoundTrip_Then_BitExact(PixelFormat format, int w, int h)
    {
        // Arrange
        Pixmap src = CreatePatternPixmap8(w, h, format);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);

        // Act
        byte[] jp2 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        bool ok = ImageCodec.TryDecodePixmap(jp2, out Pixmap? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        Assert.AreEqual(format, decoded.Info.Format);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 16 位元 1/3/4 通道影像無損 JP2 往返位元級完全一致。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Gray16, 17, 13)]
    [DataRow(PixelFormat.Gray16, 64, 48)]
    [DataRow(PixelFormat.Rgb161616, 17, 13)]
    [DataRow(PixelFormat.Rgb161616, 64, 48)]
    [DataRow(PixelFormat.Rgba16161616, 17, 13)]
    [DataRow(PixelFormat.Rgba16161616, 64, 48)]
    [DataRow(PixelFormat.Rgba16161616, 1, 7)]
    public void Given_16BitPixmap_When_LosslessJp2RoundTrip_Then_BitExact(PixelFormat format, int w, int h)
    {
        // Arrange
        Pixmap src = CreatePatternPixmap16(w, h, format);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);

        // Act
        byte[] jp2 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        bool ok = ImageCodec.TryDecodePixmap(jp2, out Pixmap? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(format, decoded.Info.Format);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證跨越多個 64x64 codeblock 之大型影像透過 Tag-Tree 封包標頭無損解碼一致。</summary>
    [TestMethod]
    public void Given_MultiCodeBlockImage_When_LosslessRoundTrip_Then_TagTreesDecodeBitExact()
    {
        // Arrange
        Pixmap src = CreatePatternPixmap8(160, 120, PixelFormat.Rgb888);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);

        // Act
        byte[] jp2 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        bool ok = ImageCodec.TryDecodePixmap(jp2, out Pixmap? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證有損 9/7+ICT 編碼於 Q=90/60/30 階梯下 PSNR 與檔案大小呈單調遞減。</summary>
    [TestMethod]
    public void Given_LossyQualityLadder_When_EncodedAt90_60_30_Then_PsnrAndSizeDropMonotonically()
    {
        // Arrange
        Pixmap src = CreateNaturalTestPixmap(96, 96);
        var q90 = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 90);
        var q60 = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 60);
        var q30 = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 30);

        // Act
        byte[] b90 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in q90, out _);
        byte[] b60 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in q60, out _);
        byte[] b30 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in q30, out _);
        bool ok90 = ImageCodec.TryDecodePixmap(b90, out Pixmap? d90, out string? e90);
        bool ok60 = ImageCodec.TryDecodePixmap(b60, out Pixmap? d60, out string? e60);
        bool ok30 = ImageCodec.TryDecodePixmap(b30, out Pixmap? d30, out string? e30);

        // Assert
        Assert.IsTrue(ok90, e90);
        Assert.IsTrue(ok60, e60);
        Assert.IsTrue(ok30, e30);
        double psnr90 = ComputePsnr(src.ReadOnlySpan, d90!.ReadOnlySpan);
        double psnr60 = ComputePsnr(src.ReadOnlySpan, d60!.ReadOnlySpan);
        double psnr30 = ComputePsnr(src.ReadOnlySpan, d30!.ReadOnlySpan);
        Console.WriteLine($"JP2 Lossy Ladder (96x96 RGB): Q90={b90.Length}B/{psnr90:F2}dB, Q60={b60.Length}B/{psnr60:F2}dB, Q30={b30.Length}B/{psnr30:F2}dB");
        Assert.IsTrue(psnr90 > psnr60, $"Expected PSNR(Q90={psnr90:F2}) > PSNR(Q60={psnr60:F2})");
        Assert.IsTrue(psnr60 > psnr30, $"Expected PSNR(Q60={psnr60:F2}) > PSNR(Q30={psnr30:F2})");
        Assert.IsTrue(b90.Length > b60.Length, $"Expected size(Q90={b90.Length}) > size(Q60={b60.Length})");
        Assert.IsTrue(b60.Length > b30.Length, $"Expected size(Q60={b60.Length}) > size(Q30={b30.Length})");
        Assert.IsTrue(psnr90 > 30.0, $"Expected Q90 PSNR > 30 dB, got {psnr90:F2}");
    }

    /// <summary>驗證 .jp2 容器與原始 .j2k 位元流皆可正確嗅探格式、零像素探測標頭並無損解碼。</summary>
    [TestMethod]
    public void Given_Jp2ContainerAndRawJ2k_When_ProbedAndDecoded_Then_BothSucceedAndFormatMatches()
    {
        // Arrange
        Pixmap src = CreatePatternPixmap8(37, 29, PixelFormat.Rgba8888);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] jp2 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        bool encJ2kOk = Jp2SoftwareImageCodec.TryEncodeCodestream(src, in opts, out byte[]? j2k, out string? encErr);

        // Act
        bool isJp2 = ImageCodec.IsJp2(jp2);
        bool isJ2k = encJ2kOk && ImageCodec.IsJp2(j2k);
        ImageFormat fmtJp2 = ImageCodec.DetectFormat(jp2);
        ImageFormat fmtJ2k = encJ2kOk ? ImageCodec.DetectFormat(j2k) : ImageFormat.Unknown;
        bool hJp2 = ImageCodec.TryReadHeader(jp2, out ImageHeaderInfo infoJp2);
        ImageHeaderInfo infoJ2k = default;
        bool hJ2k = encJ2kOk && ImageCodec.TryReadHeader(j2k, out infoJ2k);
        Pixmap? decJ2k = null;
        string? decErr = encErr;
        bool dJ2k = encJ2kOk && ImageCodec.TryDecodePixmap(j2k, out decJ2k, out decErr);

        // Assert
        Assert.IsTrue(encJ2kOk, encErr);
        Assert.IsTrue(isJp2 && isJ2k);
        Assert.AreEqual(ImageFormat.Jpeg2000, fmtJp2);
        Assert.AreEqual(ImageFormat.Jpeg2000, fmtJ2k);
        Assert.IsTrue(hJp2 && hJ2k);
        Assert.AreEqual(37, infoJp2.Width);
        Assert.AreEqual(29, infoJp2.Height);
        Assert.AreEqual(8, infoJp2.BitsPerChannel);
        Assert.AreEqual(PixelFormat.Rgba8888, infoJp2.RecommendedFormat);
        Assert.AreEqual(AlphaType.Unpremultiplied, infoJp2.AlphaType);
        Assert.AreEqual(infoJp2.Width, infoJ2k.Width);
        Assert.AreEqual(infoJp2.Height, infoJ2k.Height);
        Assert.AreEqual(infoJp2.RecommendedFormat, infoJ2k.RecommendedFormat);
        Assert.IsTrue(dJ2k, decErr);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), decJ2k!.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 TryDecodeInto 與含自訂列跨距之 TryDecodePixmapInto 正確寫入呼叫端緩衝區。</summary>
    [TestMethod]
    public void Given_ValidJp2_When_TryDecodeIntoAndTryDecodePixmapIntoWithStride_Then_MatchesExactPixels()
    {
        // Arrange
        Pixmap src = CreatePatternPixmap8(23, 19, PixelFormat.Rgba8888);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] jp2 = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        int customStride = (23 * 4) + 16;
        byte[] rgbaDst = new byte[23 * 19 * 4];
        byte[] stridedDst = new byte[customStride * 19];

        // Act
        bool okRgba = ImageCodec.TryDecodeInto(jp2, rgbaDst.AsSpan(), out int w, out int h, out bool nonOpaque, out string? err1);
        bool okPm = ImageCodec.TryDecodePixmapInto(jp2, stridedDst, out PixmapInfo info, out string? err2, PixelFormat.Rgba8888, customStride);

        // Assert
        Assert.IsTrue(okRgba, err1);
        Assert.IsTrue(okPm, err2);
        Assert.AreEqual(23, w);
        Assert.AreEqual(19, h);
        Assert.IsTrue(nonOpaque);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), rgbaDst);
        for (int y = 0; y < 19; y++)
            CollectionAssert.AreEqual(
                src.ReadOnlySpan.Slice(y * 23 * 4, 23 * 4).ToArray(),
                stridedDst.AsSpan(y * customStride, 23 * 4).ToArray());
    }

    /// <summary>驗證 Jp2CodecBootstrap 取消註冊與重新註冊時全域外掛狀態正確更新且可安全還原。</summary>
    [TestMethod]
    public void Given_Jp2CodecBootstrap_When_UnregisterAndRegister_Then_CodecStateUpdates()
    {
        // Arrange
        bool presentAfterUnreg;
        bool presentAfterReg;
        ISoftwareImageCodec? codec;

        // Act
        try
        {
            Jp2CodecBootstrap.Unregister();
            presentAfterUnreg = ImageCodec.TryGetSoftwareCodec(ImageFormat.Jpeg2000, out _);
            Jp2CodecBootstrap.RegisterIfUnset();
            presentAfterReg = ImageCodec.TryGetSoftwareCodec(ImageFormat.Jpeg2000, out codec);
        }
        finally
        {
            Jp2CodecBootstrap.Register();
        }

        // Assert
        Assert.IsFalse(presentAfterUnreg);
        Assert.IsTrue(presentAfterReg);
        Assert.AreSame(Jp2SoftwareImageCodec.Instance, codec);
    }

    /// <summary>驗證截斷容器、緩衝區過小與零維度 SIZ 皆安全回傳 false 並提供錯誤訊息。</summary>
    [TestMethod]
    public void Given_TruncatedOrCorruptJp2AndJ2k_When_Decoded_Then_ReturnsFalseGracefully()
    {
        // Arrange
        Pixmap src = CreatePatternPixmap8(16, 16, PixelFormat.Rgb888);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] valid = ImageCodec.Encode(src, ImageFormat.Jpeg2000, in opts, out _);
        byte[] truncated = valid[..(valid.Length / 2)];
        byte[] tooSmallDst = new byte[4];
        byte[] zeroDimJ2k = new byte[45];
        zeroDimJ2k[0] = 0xFF; zeroDimJ2k[1] = 0x4F; zeroDimJ2k[2] = 0xFF; zeroDimJ2k[3] = 0x51;
        BinaryPrimitives.WriteUInt16BigEndian(zeroDimJ2k.AsSpan(4, 2), 41);
        BinaryPrimitives.WriteUInt16BigEndian(zeroDimJ2k.AsSpan(40, 2), 1);

        // Act
        bool okTrunc = ImageCodec.TryDecode(truncated, out _, out string? truncErr);
        bool okSmall = ImageCodec.TryDecodeInto(valid, tooSmallDst.AsSpan(), out _, out _, out _, out string? smallErr);
        bool okZeroDim = ImageCodec.TryDecode(zeroDimJ2k, out _, out string? zeroErr);
        bool okHeaderZero = ImageCodec.TryReadHeader(zeroDimJ2k, out _);

        // Assert
        Assert.IsFalse(okTrunc);
        Assert.IsNotNull(truncErr);
        Assert.IsFalse(okSmall);
        StringAssert.Contains(smallErr, "DECODE_BUFFER_TOO_SMALL");
        Assert.IsFalse(okZeroDim);
        Assert.IsNotNull(zeroErr);
        Assert.IsFalse(okHeaderZero);
    }

    /// <summary>驗證超出最大像素上限之 SIZ 標頭於標頭探測與解碼階段皆遭拒絕。</summary>
    [TestMethod]
    public void Given_OversizedJ2kSiz_When_ProbedAndDecoded_Then_Rejected()
    {
        // Arrange
        byte[] oversized = new byte[45];
        oversized[0] = 0xFF; oversized[1] = 0x4F; oversized[2] = 0xFF; oversized[3] = 0x51;
        BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(4, 2), 41);
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(8, 4), 20_000u);
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(12, 4), 20_000u);
        BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(40, 2), 1);

        // Act
        bool okHeader = ImageCodec.TryReadHeader(oversized, out _);
        bool okDecode = ImageCodec.TryDecode(oversized, out _, out string? err);

        // Assert
        Assert.IsFalse(okHeader);
        Assert.IsFalse(okDecode);
        Assert.IsNotNull(err);
    }

    /// <summary>驗證 SOD 之後遭截斷或全零填充之封包標頭不會觸發 Tag-Tree 無限迴圈。</summary>
    [TestMethod]
    public void Given_TruncatedOrZeroFilledPacketHeader_When_Decoded_Then_FailsWithoutHanging()
    {
        // Arrange
        // Header: 1 non-empty packet + 1 inclusion bit (=1) + zero-filled zbp tag-tree -> must terminate on EOF
        byte[] crafted = BuildCraftedJ2kCodestream(width: 8, height: 8, guardBits: 2, eps: 8, packetBytes: [0xC0, 0x00, 0x00, 0x00]);

        // Act
        bool ok = ImageCodec.TryDecode(crafted, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(err);
    }

    /// <summary>驗證偽造之高 guardBits/eps 導致 maxBp 超過 30 時遭拒絕且不發生位元位移溢位。</summary>
    [TestMethod]
    public void Given_CraftedMaxBitPlaneExceeding30_When_Decoded_Then_RejectedCleanly()
    {
        // Arrange
        // guardBits=7, eps=31 => mb=37, packet bits: nonEmpty=1, inc=1, zbp=1 (bit=1 -> zbp=0), passes=1 (bit=0), lblock=3 (bit=0), len=0 (3 bits=0)
        // Binary: 1 1 1 0 0 000 = 0xE0 => maxBp = 37 - 0 - 1 = 36 > 30
        byte[] crafted = BuildCraftedJ2kCodestream(width: 8, height: 8, guardBits: 7, eps: 31, packetBytes: [0xE0]);

        // Act
        bool ok = ImageCodec.TryDecode(crafted, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        StringAssert.Contains(err, "J2K_CORRUPT_PACKET_HEADER");
    }

    private static byte[] BuildCraftedJ2kCodestream(int width, int height, int guardBits, int eps, byte[] packetBytes)
    {
        var buf = new List<byte>(80 + packetBytes.Length);
        // SOC
        buf.AddRange([0xFF, 0x4F]);
        // SIZ (1 component, 8-bit)
        buf.AddRange([0xFF, 0x51, 0x00, 41, 0x00, 0x00]);
        WriteU32Be(buf, (uint)width);
        WriteU32Be(buf, (uint)height);
        WriteU32Be(buf, 0); WriteU32Be(buf, 0);
        WriteU32Be(buf, (uint)width);
        WriteU32Be(buf, (uint)height);
        WriteU32Be(buf, 0); WriteU32Be(buf, 0);
        buf.AddRange([0x00, 0x01, 0x07, 0x01, 0x01]);
        // COD (0 decomp levels, 64x64 cb, 5/3 lossless)
        buf.AddRange([0xFF, 0x52, 0x00, 12, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x04, 0x04, 0x00, 0x01]);
        // QCD (style 0, 1 subband)
        buf.AddRange([0xFF, 0x5C, 0x00, 4, (byte)((guardBits & 0x07) << 5), (byte)((eps & 0x1F) << 3)]);
        // SOT + SOD + packet bytes + EOC
        buf.AddRange([0xFF, 0x90, 0x00, 10, 0x00, 0x00]);
        WriteU32Be(buf, (uint)(14 + packetBytes.Length));
        buf.AddRange([0x00, 0x01, 0xFF, 0x93]);
        buf.AddRange(packetBytes);
        buf.AddRange([0xFF, 0xD9]);
        return buf.ToArray();
    }

    private static void WriteU32Be(List<byte> dst, uint v)
    {
        dst.Add((byte)(v >> 24));
        dst.Add((byte)(v >> 16));
        dst.Add((byte)(v >> 8));
        dst.Add((byte)v);
    }

    private static Pixmap CreatePatternPixmap8(int w, int h, PixelFormat format)
    {
        AlphaType alpha = format == PixelFormat.Rgba8888 ? AlphaType.Unpremultiplied : AlphaType.Opaque;
        var pm = Pixmap.Allocate(new PixmapInfo(w, h, format, alpha, ColorSpace.Srgb));
        Span<byte> s = pm.Span;
        int bpp = pm.Info.BytesPerPixel;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * pm.RowBytes) + (x * bpp);
                s[o] = (byte)(((x * 37) + (y * 17)) & 255);
                if (bpp >= 3)
                {
                    s[o + 1] = (byte)(((x * 13) + (y * 53) + 40) & 255);
                    s[o + 2] = (byte)(((x ^ y) * 29 + 90) & 255);
                }
                if (bpp == 4)
                    s[o + 3] = (byte)(64 + (((x * 19) + (y * 7)) % 192));
            }
        }
        return pm;
    }

    private static Pixmap CreatePatternPixmap16(int w, int h, PixelFormat format)
    {
        AlphaType alpha = format == PixelFormat.Rgba16161616 ? AlphaType.Unpremultiplied : AlphaType.Opaque;
        var pm = Pixmap.Allocate(new PixmapInfo(w, h, format, alpha, ColorSpace.Srgb));
        Span<byte> s = pm.Span;
        int bpp = pm.Info.BytesPerPixel;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * pm.RowBytes) + (x * bpp);
                ushort v0 = (ushort)(((x * 1237) + (y * 4391)) & 0xFFFF);
                BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(o, 2), v0);
                if (bpp >= 6)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(o + 2, 2), (ushort)(((x * 3187) + (y * 911) + 7000) & 0xFFFF));
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(o + 4, 2), (ushort)(((x ^ y) * 2749 + 12000) & 0xFFFF));
                }
                if (bpp == 8)
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(o + 6, 2), (ushort)(1000 + (((x * 1931) + (y * 733)) & 0x7FFF)));
            }
        }
        return pm;
    }

    private static Pixmap CreateNaturalTestPixmap(int w, int h)
    {
        var pm = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb));
        Span<byte> s = pm.Span;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double fx = x / (double)w;
                double fy = y / (double)h;
                int o = (y * pm.RowBytes) + (x * 3);
                double wave = 0.5 + (0.3 * Math.Sin(fx * Math.PI * 6.0) * Math.Cos(fy * Math.PI * 4.0))
                                  + (0.15 * Math.Sin((fx + fy) * Math.PI * 10.0));
                s[o] = (byte)Math.Clamp((int)Math.Round(255 * ((0.6 * fx) + (0.4 * wave))), 0, 255);
                s[o + 1] = (byte)Math.Clamp((int)Math.Round(255 * ((0.5 * fy) + (0.5 * wave))), 0, 255);
                s[o + 2] = (byte)Math.Clamp((int)Math.Round(255 * (1.0 - (0.5 * fx) - (0.3 * fy) + (0.2 * wave))), 0, 255);
            }
        }
        return pm;
    }

    private static double ComputePsnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double mse = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double d = a[i] - b[i];
            mse += d * d;
        }
        mse /= a.Length;
        return mse <= 1e-12 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }
}
