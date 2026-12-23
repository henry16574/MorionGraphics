using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// AV1 §7.12.3 量化矩陣（<c>using_qmatrix</c> / <c>qm_y/qm_u/qm_v</c>）查表、轉置對稱、零配置、
/// 真實 <c>libaom enable-qm=1</c>（4:2:0 / 4:4:4 / 10-bit / Screen / IntraBC / Inter）對標 <c>dav1d 1.4.1</c> 位元一致驗證，
/// 以及 AV1 §7.14.3 迴圈濾波強度計算回歸測試。
/// </summary>
[TestClass]
public sealed class Av1QuantMatrixTests
{
    private const string Qm420RawSha256 = "8c4037037a229197246d05676312ee905ee1da5e72c225d74ca32f848d826617";
    private const string Qm444RawSha256 = "e4d3e5c8f53eab93d7fb5cda36f5e309a85ea9d363aa8b31025409b9bf1e32fe";
    private const string Qm10Bit420RawSha256 = "c745fbe2b67f6d9fc6ec59ed6e4cca0bdde991b971e28c1f40b956ae355dea3e";
    private const string QmScreen444RawSha256 = "cebb2dc2a19baf8ef1f727a8cee0d04002e3ac62248958c466c9bf046451c203";
    private const string QmIntraBcRawSha256 = "778b15d17a965f9973469b15a85ab298e26fe6fc2feaa7e9d35437efe0a9ec0d";
    private const string QmInterCombinedSha256 = "8b5908f46897d89de9ddc315183b92f5d97dbdefb1bb82df217e58155bb553ee";

    private static string Av1FixtureDir =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Av1");

    /// <summary>驗證幀標頭未啟用 using_qmatrix 時 GetTable 回傳空 Span。</summary>
    [TestMethod]
    public void Given_UsingQMatrixDisabled_When_GetTable_Then_ReturnsEmptySpan()
    {
        // Arrange
        var fh = new Av1FrameHeader { UsingQMatrix = false, QmY = 2, QmU = 3, QmV = 4 };

        // Act
        ReadOnlySpan<byte> table = Av1QuantMatrices.GetTable(fh, plane: 0, Av1TxSize.Tx8x8);

        // Assert
        Assert.IsTrue(table.IsEmpty);
    }

    /// <summary>驗證平坦量化階層（qmLevel = 15）於各平面皆回傳空 Span（跳過權重縮放）。</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void Given_FlatQmLevel15_When_GetTable_Then_ReturnsEmptySpan(int plane)
    {
        // Arrange
        var fh = new Av1FrameHeader { UsingQMatrix = true, QmY = 15, QmU = 15, QmV = 15 };

        // Act
        ReadOnlySpan<byte> table = Av1QuantMatrices.GetTable(fh, plane, Av1TxSize.Tx16x16);

        // Assert
        Assert.IsTrue(table.IsEmpty);
    }

    /// <summary>驗證越界量化階層或無效變換尺寸時 GetMatrix 安全回傳空 Span。</summary>
    [TestMethod]
    [DataRow(-1, false, (int)Av1TxSize.Tx4x4)]
    [DataRow(15, false, (int)Av1TxSize.Tx4x4)]
    [DataRow(16, true, (int)Av1TxSize.Tx8x8)]
    [DataRow(3, false, (int)Av1TxSize.Count)]
    public void Given_OutOfRangeQmLevelOrTxSize_When_GetMatrix_Then_ReturnsEmptySpan(int qmLevel, bool isChroma, int txCode)
    {
        // Arrange
        var tx = (Av1TxSize)txCode;

        // Act
        ReadOnlySpan<byte> table = Av1QuantMatrices.GetMatrix(qmLevel, isChroma, tx);

        // Assert
        Assert.IsTrue(table.IsEmpty);
    }

    /// <summary>驗證 GetTable 依平面索引（0=Y、1=U、2=V）選取對應 qmLevel 與亮度／色度矩陣。</summary>
    [TestMethod]
    [DataRow(0, 2, false)]
    [DataRow(1, 5, true)]
    [DataRow(2, 9, true)]
    public void Given_PlaneIndexYuv_When_GetTable_Then_SelectsMatchingQmLevelAndChromaTable(int plane, int expectedLevel, bool expectedChroma)
    {
        // Arrange
        var fh = new Av1FrameHeader { UsingQMatrix = true, QmY = 2, QmU = 5, QmV = 9 };
        ReadOnlySpan<byte> expected = Av1QuantMatrices.GetMatrix(expectedLevel, expectedChroma, Av1TxSize.Tx8x16);

        // Act
        ReadOnlySpan<byte> actual = Av1QuantMatrices.GetTable(fh, plane, Av1TxSize.Tx8x16);

        // Assert
        Assert.IsFalse(actual.IsEmpty);
        Assert.IsTrue(actual.SequenceEqual(expected));
    }

    /// <summary>驗證全部 15 個非平坦階層 × 亮度／色度 × 19 種變換尺寸皆符合規格長度與權重範圍 [30..242]。</summary>
    [TestMethod]
    public void Given_AllNonFlatLevelsAndTxSizes_When_GetMatrix_Then_MatchesSpecDimensionsAndWeightRange()
    {
        // Arrange
        int checkedCount = 0;
        byte minVal = byte.MaxValue;
        byte maxVal = 0;
        bool allLengthsMatch = true;

        // Act
        for (int level = 0; level < 15; level++)
        {
            for (int chroma = 0; chroma < 2; chroma++)
            {
                for (int txIdx = 0; txIdx < (int)Av1TxSize.Count; txIdx++)
                {
                    var tx = (Av1TxSize)txIdx;
                    Av1TxDim dim = Av1Tables.TxfmDimensions[txIdx];
                    int expectedLen = Math.Min(dim.W * 4, 32) * Math.Min(dim.H * 4, 32);
                    ReadOnlySpan<byte> m = Av1QuantMatrices.GetMatrix(level, chroma != 0, tx);
                    if (m.Length != expectedLen)
                    {
                        allLengthsMatch = false;
                        break;
                    }
                    for (int k = 0; k < m.Length; k++)
                    {
                        if (m[k] < minVal) minVal = m[k];
                        if (m[k] > maxVal) maxVal = m[k];
                    }
                    checkedCount++;
                }
            }
        }

        // Assert
        Assert.AreEqual(15 * 2 * (int)Av1TxSize.Count, checkedCount);
        Assert.IsTrue(allLengthsMatch);
        Assert.IsTrue(minVal >= 30, $"Min QM weight {minVal} below AV1 spec range.");
        Assert.IsTrue(maxVal <= 242, $"Max QM weight {maxVal} above AV1 spec range.");
    }

    /// <summary>驗證矩形變換配對（W×H 與 H×W）於轉置係數布局下互為嚴格轉置，且方形矩陣皆為對稱矩陣。</summary>
    [TestMethod]
    public void Given_RectangularAndSquareTxSizes_When_GetMatrix_Then_SatisfiesTransposedSymmetry()
    {
        // Arrange
        (Av1TxSize A, Av1TxSize B, int W, int H)[] rectPairs =
        [
            (Av1TxSize.Tx4x8, Av1TxSize.Tx8x4, 4, 8),
            (Av1TxSize.Tx4x16, Av1TxSize.Tx16x4, 4, 16),
            (Av1TxSize.Tx8x16, Av1TxSize.Tx16x8, 8, 16),
            (Av1TxSize.Tx8x32, Av1TxSize.Tx32x8, 8, 32),
            (Av1TxSize.Tx16x32, Av1TxSize.Tx32x16, 16, 32),
        ];
        bool allSymmetric = true;

        // Act
        for (int level = 0; level < 15 && allSymmetric; level++)
        {
            for (int chroma = 0; chroma < 2 && allSymmetric; chroma++)
            {
                bool isChroma = chroma != 0;
                foreach ((Av1TxSize a, Av1TxSize b, int w, int h) in rectPairs)
                {
                    ReadOnlySpan<byte> ma = Av1QuantMatrices.GetMatrix(level, isChroma, a);
                    ReadOnlySpan<byte> mb = Av1QuantMatrices.GetMatrix(level, isChroma, b);
                    for (int x = 0; x < w; x++)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            // Av1CoeffDecoder 索引為 rc = x * h + y（A）與 y * w + x（B）
                            if (ma[(x * h) + y] != mb[(y * w) + x])
                                allSymmetric = false;
                        }
                    }
                }

                ReadOnlySpan<byte> sq32 = Av1QuantMatrices.GetMatrix(level, isChroma, Av1TxSize.Tx32x32);
                for (int x = 0; x < 32; x++)
                {
                    for (int y = x + 1; y < 32; y++)
                    {
                        if (sq32[(x * 32) + y] != sq32[(y * 32) + x])
                            allSymmetric = false;
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allSymmetric);
    }

    /// <summary>驗證 64 點變換尺寸依 AV1 §7.12.3 重用對應左上 32 點矩陣。</summary>
    [TestMethod]
    [DataRow((int)Av1TxSize.Tx64x64, (int)Av1TxSize.Tx32x32)]
    [DataRow((int)Av1TxSize.Tx64x32, (int)Av1TxSize.Tx32x32)]
    [DataRow((int)Av1TxSize.Tx32x64, (int)Av1TxSize.Tx32x32)]
    [DataRow((int)Av1TxSize.Tx64x16, (int)Av1TxSize.Tx32x16)]
    [DataRow((int)Av1TxSize.Tx16x64, (int)Av1TxSize.Tx16x32)]
    public void Given_SixtyFourPointTxSizes_When_GetMatrix_Then_ReusesTopLeftThirtyTwoTables(int tx64Code, int expectedBaseCode)
    {
        // Arrange
        var tx64 = (Av1TxSize)tx64Code;
        ReadOnlySpan<byte> expected = Av1QuantMatrices.GetMatrix(qmLevel: 3, isChroma: false, (Av1TxSize)expectedBaseCode);

        // Act
        ReadOnlySpan<byte> actual = Av1QuantMatrices.GetMatrix(qmLevel: 3, isChroma: false, tx64);

        // Assert
        Assert.IsFalse(actual.IsEmpty);
        Assert.IsTrue(actual.SequenceEqual(expected));
    }

    /// <summary>驗證熱路徑穩態查詢 GetTable 不產生任何受管堆積配置（0 bytes）。</summary>
    [TestMethod]
    public void Given_SteadyStateLookup_When_GetTableCalledRepeatedly_Then_AllocatesZeroBytes()
    {
        // Arrange
        var fh = new Av1FrameHeader { UsingQMatrix = true, QmY = 2, QmU = 4, QmV = 6 };
        _ = Av1QuantMatrices.GetTable(fh, 0, Av1TxSize.Tx32x32); // 預熱靜態初始化
        long before = GC.GetAllocatedBytesForCurrentThread();
        int acc = 0;

        // Act
        for (int i = 0; i < 4096; i++)
        {
            ReadOnlySpan<byte> t = Av1QuantMatrices.GetTable(fh, i % 3, (Av1TxSize)(i % (int)Av1TxSize.Count));
            acc += t[0];
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(acc > 0);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證真實 libaom enable-qm=1 靜態 AVIF（4:2:0 / 4:4:4 / 10-bit / Screen / IntraBC）之原始 Y/U/V 與 dav1d 1.4.1 完全位元一致。</summary>
    [TestMethod]
    [DataRow("aom_qmatrix_420.avif", Qm420RawSha256, 8, false, false)]
    [DataRow("aom_qmatrix_444.avif", Qm444RawSha256, 8, false, false)]
    [DataRow("aom_qmatrix_10bit_420.avif", Qm10Bit420RawSha256, 10, false, false)]
    [DataRow("aom_qmatrix_screen_444.avif", QmScreen444RawSha256, 8, true, false)]
    [DataRow("aom_qmatrix_intrabc.avif", QmIntraBcRawSha256, 8, true, true)]
    public void Given_RealAomQMatrixStillAvif_When_Decoded_Then_UsesNonFlatQmAndMatchesDav1dRawYuvBitExact(
        string fixtureName,
        string expectedRawYuvSha256,
        int expectedBitDepth,
        bool expectScreenContent,
        bool expectIntraBc)
    {
        // Arrange
        byte[] avifBytes = File.ReadAllBytes(Path.Combine(Av1FixtureDir, fixtureName));
        Assert.IsTrue(IsoBmffContainer.TryParse(avifBytes, out IsoBmffParsedItem? item) && item is not null);
        ReadOnlySpan<byte> configObus = AvifContainerCodec.ExtractConfigObus(item.CodecConfig);
        using var session = new Av1DecoderSession { AllowParallelTiles = false };
        var hasher = new Av1InterConformanceTests.ManagedIncrementalSha256();
        byte[] rowBuf = [];

        // Act
        bool decoded = session.TryDecodeObuStream(item.PrimaryBitstream, out Av1DecodedFrame? frame, configObus);
        string actualSha256 = string.Empty;
        bool usingQm = false;
        int qmY = 15;
        int bitDepth = 0;
        bool screenTools = false;
        bool allowIntraBc = false;
        if (decoded && frame is not null)
        {
            using (frame)
            {
                usingQm = frame.FrameHeader.UsingQMatrix;
                qmY = frame.FrameHeader.QmY;
                bitDepth = frame.SequenceHeader.BitDepth;
                screenTools = frame.FrameHeader.AllowScreenContentTools;
                allowIntraBc = frame.FrameHeader.AllowIntraBc;
                Av1InterConformanceTests.AppendRawFrame(hasher, frame, ref rowBuf);
                actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
        }

        // Assert
        Assert.IsTrue(decoded, $"{fixtureName}: decode failed.");
        Assert.IsTrue(usingQm, $"{fixtureName}: expected using_qmatrix=1.");
        Assert.IsTrue(qmY < 15, $"{fixtureName}: expected non-flat qm_y < 15, got {qmY}.");
        Assert.AreEqual(expectedBitDepth, bitDepth);
        if (expectScreenContent)
            Assert.IsTrue(screenTools, $"{fixtureName}: expected allow_screen_content_tools=1.");
        if (expectIntraBc)
            Assert.IsTrue(allowIntraBc, $"{fixtureName}: expected allow_intrabc=1.");
        Assert.AreEqual(expectedRawYuvSha256, actualSha256, $"{fixtureName}: raw Y/U/V differs from dav1d 1.4.1.");
    }

    /// <summary>驗證真實 libaom enable-qm=1 雙幀 Inter AVIS 動畫兩幀皆啟用非平坦 QM 且原始 Y/U/V 與 dav1d 1.4.1 完全位元一致。</summary>
    [TestMethod]
    public void Given_RealAomQMatrixInterAvis_When_Decoded_Then_UsesNonFlatQmAndMatchesDav1dRawYuvBitExact()
    {
        // Arrange
        byte[] avisBytes = File.ReadAllBytes(Path.Combine(Av1FixtureDir, "aom_qmatrix_inter.avif"));
        Assert.IsTrue(IsoBmffTrackParser.TryParse(avisBytes, out IsoBmffMovieInfo? movie) && movie?.PrimaryVisualTrack is not null);
        IsoBmffTrackInfo track = movie.PrimaryVisualTrack;
        ReadOnlySpan<byte> cfg = AvifContainerCodec.ExtractConfigObus(track.CodecConfig);
        using var session = new Av1DecoderSession { AllowParallelTiles = false };
        var hasher = new Av1InterConformanceTests.ManagedIncrementalSha256();
        byte[] rowBuf = [];
        int decodedFrames = 0;
        bool allUsedNonFlatQm = true;
        bool hasInterFrame = false;

        // Act
        foreach (int idx in track.DisplayOrderIndices)
        {
            IsoBmffTrackSample sample = track.Samples[idx];
            ReadOnlySpan<byte> packet = avisBytes.AsSpan((int)sample.FileOffset, sample.Length);
            if (!session.TryDecodeObuStream(packet, out Av1DecodedFrame? df, cfg) || df is null)
                break;
            using (df)
            {
                if (!df.FrameHeader.UsingQMatrix || df.FrameHeader.QmY >= 15)
                    allUsedNonFlatQm = false;
                if (df.FrameHeader.FrameType != 0)
                    hasInterFrame = true;
                Av1InterConformanceTests.AppendRawFrame(hasher, df, ref rowBuf);
                decodedFrames++;
            }
        }
        string actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());

        // Assert
        Assert.AreEqual(2, decodedFrames);
        Assert.IsTrue(allUsedNonFlatQm, "All frames should use non-flat QMatrix.");
        Assert.IsTrue(hasInterFrame, "Fixture should include an Inter frame.");
        Assert.AreEqual(QmInterCombinedSha256, actualSha256, "Inter QMatrix raw Y/U/V differs from dav1d 1.4.1.");
    }

    /// <summary>驗證 AV1 §7.14.3 迴圈濾波強度：基準值 ≥ 32 時 mode/ref delta 須乘以 2，且僅對總和做單次飽和截斷。</summary>
    [TestMethod]
    [DataRow(31, 0, 1, 0, 32)]
    [DataRow(32, 0, 1, 0, 34)]
    [DataRow(32, 1, -2, 1, 30)]
    [DataRow(62, 1, 3, -2, 63)]
    [DataRow(2, 1, -5, 4, 1)]
    public void Given_LoopFilterModeRefDeltas_When_ComputeFilterLevel_Then_AppliesShiftAndSingleClampPerSpec(
        int baseLevel,
        int refFrame,
        int refDelta,
        int modeDelta,
        int expectedLevel)
    {
        // Arrange
        var fh = new Av1FrameHeader { LfDeltaEnabled = true };
        fh.LfLevel[0] = (byte)baseLevel;
        fh.LfLevel[1] = (byte)baseLevel;
        fh.LfRefDeltas[refFrame] = (sbyte)refDelta;
        fh.LfModeDeltas[0] = (sbyte)modeDelta;
        ReadOnlySpan<sbyte> zeroDeltaLf = [0, 0, 0, 0];

        // Act
        byte actual = Av1FrameState<byte>.ComputeFilterLevel(fh, segId: 0, zeroDeltaLf, planeDir: 0, refFrame, modeDeltaIdx: 0);

        // Assert
        Assert.AreEqual((byte)expectedLevel, actual);
    }

    /// <summary>驗證 AV1 §7.14.3：色度基準值為 0 時固定回傳 0；單一亮度方向為 0 但另一方向非 0 時仍套用 delta。</summary>
    [TestMethod]
    [DataRow(2, 10, 0, 0, 4, 0)]
    [DataRow(1, 10, 0, 0, 4, 4)]
    [DataRow(0, 0, 0, 0, 4, 0)]
    public void Given_ZeroBaseLevelOnSinglePlane_When_ComputeFilterLevel_Then_MatchesDav1dLumaVsChromaRule(
        int planeDir,
        int lfY0,
        int lfY1,
        int lfU,
        int refDelta0,
        int expectedLevel)
    {
        // Arrange
        var fh = new Av1FrameHeader { LfDeltaEnabled = true };
        fh.LfLevel[0] = (byte)lfY0;
        fh.LfLevel[1] = (byte)lfY1;
        fh.LfLevel[2] = (byte)lfU;
        fh.LfRefDeltas[0] = (sbyte)refDelta0;
        ReadOnlySpan<sbyte> zeroDeltaLf = [0, 0, 0, 0];

        // Act
        byte actual = Av1FrameState<byte>.ComputeFilterLevel(fh, segId: 0, zeroDeltaLf, planeDir, refFrame: 0, modeDeltaIdx: 0);

        // Assert
        Assert.AreEqual((byte)expectedLevel, actual);
    }
}
