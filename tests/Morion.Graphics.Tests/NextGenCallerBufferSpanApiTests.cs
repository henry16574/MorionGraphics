using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證次世代編解碼器（AVIF / HEIF / JPEG XL / Adobe DNG）雙向呼叫端緩衝區 <see cref="Span{T}"/> 直寫 API 之位元級一致性與過小緩衝區防禦。
/// </summary>
[TestClass]
public sealed class NextGenCallerBufferSpanApiTests
{
    private static void EnsureRegistered()
    {
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
    }

    private static byte[] CreatePatternRgba(int width, int height, bool withAlpha = false)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)((x * 17 + y * 5) & 0xFF);
                rgba[o + 1] = (byte)((y * 19 + x * 3) & 0xFF);
                rgba[o + 2] = (byte)(((x ^ y) * 11) & 0xFF);
                rgba[o + 3] = withAlpha ? (byte)(80 + ((x + y) % 176)) : (byte)255;
            }
        }
        return rgba;
    }

    /// <summary>確認 AvifCodec.TryDecodeAvifInto、NextGenImageCodec.TryDecodeAvifInto 與 ImageCodec.TryDecodeInto(Span) 與 TryDecode 完全像素一致（含 Alpha）。</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_EncodedAvifWithOrWithoutAlpha_When_DecodingIntoCallerSpan_Then_MatchesTryDecodeBitExact(bool withAlpha)
    {
        // Arrange
        EnsureRegistered();
        const int w = 32, h = 24;
        byte[] src = CreatePatternRgba(w, h, withAlpha);
        byte[] avif = AvifCodec.EncodeAvif(src, w, h, quality: 88);
        Assert.IsTrue(NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? expected) && expected is not null);
        Span<byte> span1 = stackalloc byte[w * h * 4];
        Span<byte> span2 = stackalloc byte[w * h * 4];
        Span<byte> span3 = stackalloc byte[w * h * 4];

        // Act
        bool ok1 = AvifCodec.TryDecodeAvifInto(avif, span1, out int w1, out int h1, out bool a1);
        bool ok2 = NextGenImageCodec.TryDecodeAvifInto(avif, span2, out int w2, out int h2, out bool a2);
        bool ok3 = ImageCodec.TryDecodeInto(avif, span3, out int w3, out int h3, out bool a3, out string? err3);

        // Assert
        Assert.IsTrue(ok1 && ok2 && ok3, err3);
        Assert.AreEqual(w, w1);
        Assert.AreEqual(h, h1);
        Assert.AreEqual(w, w2);
        Assert.AreEqual(h, h2);
        Assert.AreEqual(w, w3);
        Assert.AreEqual(h, h3);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, a1);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, a2);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, a3);
        Assert.IsTrue(span1.SequenceEqual(expected.Pixels));
        Assert.IsTrue(span2.SequenceEqual(expected.Pixels));
        Assert.IsTrue(span3.SequenceEqual(expected.Pixels));
    }

    /// <summary>確認 HEIF 雙向直寫 API（TryEncodeHeifInto 與 TryDecodeHeifInto / ImageCodec.TryDecodeInto）與配置型 API 位元級一致。</summary>
    [TestMethod]
    [DataRow(75, false)]
    [DataRow(100, true)]
    public void Given_RawRgbaBuffer_When_EncodingAndDecodingHeifIntoCallerSpans_Then_MatchesAllocatingApisBitExact(int quality, bool withAlpha)
    {
        // Arrange
        EnsureRegistered();
        const int w = 32, h = 24;
        byte[] src = CreatePatternRgba(w, h, withAlpha);
        byte[] refHeif = NextGenImageCodec.EncodeHeif(src, w, h, quality);
        byte[] encDst = new byte[refHeif.Length + 64];
        byte[] decDst1 = new byte[w * h * 4];
        byte[] decDst2 = new byte[w * h * 4];

        // Act
        bool encOk = ImageCodec.TryEncodeHeifInto(src, w, h, encDst, out int written, quality);
        ReadOnlySpan<byte> heifSpan = encDst.AsSpan(0, written);
        Assert.IsTrue(NextGenImageCodec.TryDecodeHeif(heifSpan, out RgbaImage? refImg) && refImg is not null);
        bool decOk1 = NextGenImageCodec.TryDecodeHeifInto(heifSpan, decDst1, out int w1, out int h1, out bool a1);
        bool decOk2 = ImageCodec.TryDecodeInto(heifSpan, decDst2.AsSpan(), out int w2, out int h2, out bool a2, out string? decErr);

        // Assert
        Assert.IsTrue(encOk);
        Assert.IsTrue(heifSpan.SequenceEqual(refHeif));
        Assert.IsTrue(decOk1 && decOk2, decErr);
        Assert.AreEqual(w, w1);
        Assert.AreEqual(h, h1);
        Assert.AreEqual(w, w2);
        Assert.AreEqual(h, h2);
        Assert.AreEqual(refImg.HasNonOpaqueAlpha, a1);
        Assert.AreEqual(refImg.HasNonOpaqueAlpha, a2);
        Assert.IsTrue(decDst1.AsSpan().SequenceEqual(refImg.Pixels));
        Assert.IsTrue(decDst2.AsSpan().SequenceEqual(refImg.Pixels));
    }

    /// <summary>確認 JPEG XL VarDCT（含 AVX2+FMA 立方根）與 Modular 無損雙向直寫 API 之位元級與像素級正確性。</summary>
    [TestMethod]
    [DataRow(85, false, false)]
    [DataRow(85, true, true)]
    [DataRow(100, false, true)]
    public void Given_RawRgbaBuffer_When_EncodingAndDecodingJxlIntoCallerSpans_Then_MatchesAllocatingApisAndFidelity(
        int quality, bool wrapContainer, bool withAlpha)
    {
        // Arrange
        EnsureRegistered();
        const int w = 32, h = 24;
        byte[] src = CreatePatternRgba(w, h, withAlpha);
        byte[] refJxl = NextGenImageCodec.EncodeJxl(src, w, h, wrapContainer, quality);
        byte[] encDst = new byte[refJxl.Length + 128];
        byte[] decDst1 = new byte[w * h * 4];
        byte[] decDst2 = new byte[w * h * 4];

        // Act
        bool encOk = ImageCodec.TryEncodeJxlInto(src, w, h, encDst, out int written, quality, wrapContainer);
        ReadOnlySpan<byte> jxlSpan = encDst.AsSpan(0, written);
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxl(jxlSpan, out RgbaImage? refImg) && refImg is not null);
        bool decOk1 = NextGenImageCodec.TryDecodeJxlInto(jxlSpan, decDst1, out int w1, out int h1, out bool a1);
        bool decOk2 = ImageCodec.TryDecodeInto(jxlSpan, decDst2.AsSpan(), out int w2, out int h2, out bool a2, out string? decErr);

        // Assert
        Assert.IsTrue(encOk);
        Assert.IsTrue(jxlSpan.SequenceEqual(refJxl));
        Assert.IsTrue(decOk1 && decOk2, decErr);
        Assert.AreEqual(w, w1);
        Assert.AreEqual(h, h1);
        Assert.AreEqual(w, w2);
        Assert.AreEqual(h, h2);
        Assert.AreEqual(refImg.HasNonOpaqueAlpha, a1);
        Assert.AreEqual(refImg.HasNonOpaqueAlpha, a2);
        Assert.IsTrue(decDst1.AsSpan().SequenceEqual(refImg.Pixels));
        Assert.IsTrue(decDst2.AsSpan().SequenceEqual(refImg.Pixels));
        if (quality == 100)
            Assert.IsTrue(decDst1.AsSpan().SequenceEqual(src));
    }

    /// <summary>確認 Adobe DNG（Bayer CFA 與 LinearRaw Deflate）雙向直寫 API 與配置型 API 完全一致。</summary>
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void Given_RawRgbaBuffer_When_EncodingAndDecodingDngIntoCallerSpans_Then_MatchesAllocatingApisBitExact(
        bool bayerCfa, bool useDeflate)
    {
        // Arrange
        EnsureRegistered();
        const int w = 32, h = 24;
        byte[] src = CreatePatternRgba(w, h);
        byte[] refDng = NextGenImageCodec.EncodeDng(src, w, h, bayerCfa, useDeflate);
        byte[] encDst = new byte[refDng.Length + 64];
        byte[] decDst1 = new byte[w * h * 4];
        byte[] decDst2 = new byte[w * h * 4];

        // Act
        bool encOk = ImageCodec.TryEncodeDngInto(src, w, h, encDst, out int written, bayerCfa, useDeflate);
        ReadOnlySpan<byte> dngSpan = encDst.AsSpan(0, written);
        Assert.IsTrue(NextGenImageCodec.TryDecodeDng(dngSpan, out RgbaImage? refImg) && refImg is not null);
        bool decOk1 = NextGenImageCodec.TryDecodeDngInto(dngSpan, decDst1, out int w1, out int h1);
        bool decOk2 = ImageCodec.TryDecodeInto(dngSpan, decDst2.AsSpan(), out int w2, out int h2, out bool a2, out string? decErr);

        // Assert
        Assert.IsTrue(encOk);
        Assert.IsTrue(dngSpan.SequenceEqual(refDng));
        Assert.IsTrue(decOk1 && decOk2, decErr);
        Assert.AreEqual(w, w1);
        Assert.AreEqual(h, h1);
        Assert.AreEqual(w, w2);
        Assert.AreEqual(h, h2);
        Assert.IsFalse(a2);
        Assert.IsTrue(decDst1.AsSpan().SequenceEqual(refImg.Pixels));
        Assert.IsTrue(decDst2.AsSpan().SequenceEqual(refImg.Pixels));
    }

    /// <summary>確認所有雙向 *Into API 在呼叫端 Span 容量不足時皆安全回傳 false 且不拋出例外。</summary>
    [TestMethod]
    public void Given_UndersizedDestinationSpans_When_CallingBidirectionalNextGenIntoApis_Then_ReturnsFalseCleanly()
    {
        // Arrange
        EnsureRegistered();
        const int w = 16, h = 16;
        byte[] src = CreatePatternRgba(w, h);
        byte[] avif = NextGenImageCodec.EncodeAvif(src, w, h, 85);
        byte[] heif = NextGenImageCodec.EncodeHeif(src, w, h, 85);
        byte[] jxl = NextGenImageCodec.EncodeJxl(src, w, h, false, 85);
        byte[] dng = NextGenImageCodec.EncodeDng(src, w, h);
        Span<byte> tinyEnc = stackalloc byte[8];
        Span<byte> tinyDec = stackalloc byte[(w * h * 4) - 4];

        // Act & Assert
        Assert.IsFalse(ImageCodec.TryEncodeAvifInto(src, w, h, tinyEnc, out int bwAvif, 85));
        Assert.AreEqual(0, bwAvif);
        Assert.IsFalse(ImageCodec.TryEncodeHeifInto(src, w, h, tinyEnc, out int bwHeif, 85));
        Assert.AreEqual(0, bwHeif);
        Assert.IsFalse(ImageCodec.TryEncodeJxlInto(src, w, h, tinyEnc, out int bwJxl, 85));
        Assert.AreEqual(0, bwJxl);
        Assert.IsFalse(ImageCodec.TryEncodeDngInto(src, w, h, tinyEnc, out int bwDng));
        Assert.AreEqual(0, bwDng);

        Assert.IsFalse(AvifCodec.TryDecodeAvifInto(avif, tinyDec, out _, out _, out _));
        Assert.IsFalse(NextGenImageCodec.TryDecodeHeifInto(heif, tinyDec, out _, out _, out _));
        Assert.IsFalse(NextGenImageCodec.TryDecodeJxlInto(jxl, tinyDec, out _, out _, out _));
        Assert.IsFalse(NextGenImageCodec.TryDecodeDngInto(dng, tinyDec, out _, out _));
        Assert.IsFalse(ImageCodec.TryDecodeInto(jxl, tinyDec, out _, out _, out _, out string? err));
        Assert.IsTrue(err is not null && err.StartsWith("DECODE_BUFFER_TOO_SMALL:", StringComparison.Ordinal));
    }

    /// <summary>確認 JPEG XL 執行緒本地池在交替執行 VarDCT 單群組、多群組與 Modular 無損編解碼時，位元組完全一致且無狀態殘留。</summary>
    [TestMethod]
    public void Given_AlternatingJxlVarDctAndModularFrames_When_RepeatedlyEncodingAndDecodingIntoSpans_Then_MatchesBaselineBitExact()
    {
        // Arrange
        EnsureRegistered();
        byte[] srcSmall = CreatePatternRgba(64, 48);
        byte[] srcLarge = CreatePatternRgba(272, 264);
        byte[] refLossySmall = NextGenImageCodec.EncodeJxl(srcSmall, 64, 48, wrapContainer: false, quality: 85);
        byte[] refLosslessSmall = NextGenImageCodec.EncodeJxl(srcSmall, 64, 48, wrapContainer: false, quality: 100);
        byte[] refLossyLarge = NextGenImageCodec.EncodeJxl(srcLarge, 272, 264, wrapContainer: false, quality: 82);
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxl(refLossySmall, out RgbaImage? expLossySmall) && expLossySmall is not null);
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxl(refLosslessSmall, out RgbaImage? expLosslessSmall) && expLosslessSmall is not null);
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxl(refLossyLarge, out RgbaImage? expLossyLarge) && expLossyLarge is not null);
        byte[] encScratch = new byte[262_144];
        byte[] decSmall = new byte[64 * 48 * 4];
        byte[] decLarge = new byte[272 * 264 * 4];

        // Act & Assert
        for (int iter = 0; iter < 6; iter++)
        {
            Assert.IsTrue(ImageCodec.TryEncodeJxlInto(srcSmall, 64, 48, encScratch, out int bw1, quality: 85, wrapContainer: false));
            Assert.IsTrue(encScratch.AsSpan(0, bw1).SequenceEqual(refLossySmall));
            Assert.IsTrue(NextGenImageCodec.TryDecodeJxlInto(encScratch.AsSpan(0, bw1), decSmall, out _, out _, out _));
            Assert.IsTrue(decSmall.AsSpan().SequenceEqual(expLossySmall.Pixels));

            Assert.IsTrue(ImageCodec.TryEncodeJxlInto(srcSmall, 64, 48, encScratch, out int bw2, quality: 100, wrapContainer: false));
            Assert.IsTrue(encScratch.AsSpan(0, bw2).SequenceEqual(refLosslessSmall));
            Assert.IsTrue(NextGenImageCodec.TryDecodeJxlInto(encScratch.AsSpan(0, bw2), decSmall, out _, out _, out _));
            Assert.IsTrue(decSmall.AsSpan().SequenceEqual(expLosslessSmall.Pixels));

            Assert.IsTrue(NextGenImageCodec.TryDecodeJxlInto(refLossyLarge, decLarge, out _, out _, out _));
            Assert.IsTrue(decLarge.AsSpan().SequenceEqual(expLossyLarge.Pixels));
        }
    }

    /// <summary>確認 AVIF 執行緒本地 av1C 快取與單幀 Av1FrameHeader 物件池在交替不同尺寸與品質影像時位元級一致。</summary>
    [TestMethod]
    public void Given_AlternatingAvifProfilesAndDimensions_When_RepeatedlyDecodingIntoSpans_Then_MatchesBaselineBitExact()
    {
        // Arrange
        EnsureRegistered();
        byte[] avifA = NextGenImageCodec.EncodeAvif(CreatePatternRgba(32, 24), 32, 24, quality: 75);
        byte[] avifB = NextGenImageCodec.EncodeAvif(CreatePatternRgba(48, 32, withAlpha: true), 48, 32, quality: 100);
        Assert.IsTrue(AvifCodec.TryDecodeAvif(avifA, out RgbaImage? expA) && expA is not null);
        Assert.IsTrue(AvifCodec.TryDecodeAvif(avifB, out RgbaImage? expB) && expB is not null);
        byte[] dstA = new byte[32 * 24 * 4];
        byte[] dstB = new byte[48 * 32 * 4];

        // Act & Assert
        for (int iter = 0; iter < 8; iter++)
        {
            Assert.IsTrue(AvifCodec.TryDecodeAvifInto(avifA, dstA, out int wA, out int hA, out bool aA));
            Assert.AreEqual((32, 24, false), (wA, hA, aA));
            Assert.IsTrue(dstA.AsSpan().SequenceEqual(expA.Pixels));

            Assert.IsTrue(AvifCodec.TryDecodeAvifInto(avifB, dstB, out int wB, out int hB, out bool aB));
            Assert.AreEqual((48, 32, true), (wB, hB, aB));
            Assert.IsTrue(dstB.AsSpan().SequenceEqual(expB.Pixels));
        }
    }
}
