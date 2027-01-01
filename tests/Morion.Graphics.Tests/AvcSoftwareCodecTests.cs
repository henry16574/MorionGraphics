using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Avc;
using Morion.Graphics.Codecs.Avc.Core;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;

namespace Morion.Graphics.Tests;

/// <summary>
/// 純託管 ITU-T H.264（<c>avc1</c>）Constrained-Baseline 編解碼器之單元與整合測試。
/// </summary>
[TestClass]
public sealed class AvcSoftwareCodecTests
{
    /// <summary>
    /// 驗證 CAVLC Table 9-5（coeff_token）、9-7（total_zeros）、9-9 與 9-10（run_before）皆滿足無前綴衝突與 Kraft 不等式（無單一錯位）。
    /// </summary>
    [TestMethod]
    public void Given_StandardCavlcTables_When_ValidatedForPrefixFreeness_Then_AllTablesAreValid()
    {
        // Arrange
        var tables = new List<(string Name, AvcVlcCode[] Codes)>();
        for (int tbl = 0; tbl < 3; tbl++)
        {
            var list = new List<AvcVlcCode>();
            for (int tc = 0; tc <= 16; tc++)
                for (int t1 = 0; t1 <= Math.Min(3, tc); t1++)
                    list.Add(AvcCavlc.CoeffTokenTable[tbl, tc, t1]);
            tables.Add(($"CoeffToken[{tbl}]", list.ToArray()));
        }
        var cdc = new List<AvcVlcCode>();
        for (int tc = 0; tc <= 4; tc++)
            for (int t1 = 0; t1 <= Math.Min(3, tc); t1++)
                cdc.Add(AvcCavlc.CoeffTokenChromaDc[tc, t1]);
        tables.Add(("CoeffTokenChromaDc", cdc.ToArray()));
        for (int tc = 1; tc <= 15; tc++)
        {
            var row = new List<AvcVlcCode>();
            for (int z = 0; z <= 16 - tc; z++)
                row.Add(AvcCavlc.TotalZerosTable[tc - 1, z]);
            tables.Add(($"TotalZeros[{tc}]", row.ToArray()));
        }
        for (int tc = 1; tc <= 3; tc++)
        {
            var row = new List<AvcVlcCode>();
            for (int z = 0; z <= 4 - tc; z++)
                row.Add(AvcCavlc.TotalZerosChromaDc[tc - 1, z]);
            tables.Add(($"TotalZerosChromaDc[{tc}]", row.ToArray()));
        }
        for (int zl = 0; zl < AvcCavlc.RunBeforeTable.Length; zl++)
            tables.Add(($"RunBefore[{zl + 1}]", AvcCavlc.RunBeforeTable[zl]));

        // Act
        var errors = new List<string>();
        foreach ((string name, AvcVlcCode[] codes) in tables)
        {
            double kraft = 0;
            for (int i = 0; i < codes.Length; i++)
            {
                AvcVlcCode a = codes[i];
                if (a.Length == 0) { errors.Add($"{name}: empty entry at {i}"); continue; }
                kraft += Math.Pow(2, -a.Length);
                for (int j = i + 1; j < codes.Length; j++)
                {
                    AvcVlcCode b = codes[j];
                    if (b.Length == 0) continue;
                    int minLen = Math.Min(a.Length, b.Length);
                    int pa = a.Code >> (a.Length - minLen);
                    int pb = b.Code >> (b.Length - minLen);
                    if (pa == pb)
                        errors.Add($"{name}: prefix collision between ({a.Code},{a.Length}) and ({b.Code},{b.Length})");
                }
            }
            if (kraft > 1.0 + 1e-12)
                errors.Add($"{name}: kraft sum {kraft} > 1.0");
        }

        // Assert
        Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
    }

    /// <summary>
    /// 驗證 CAVLC 殘差區塊編解碼於高幅值係數、尾隨 ±1 與全零區塊上皆能無損還原（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_HighAmplitudeAndTrailingOneResidual_When_CavlcRoundTripped_Then_MatchesExactly()
    {
        // Arrange
        int[] src = [45, 0, -19, 12, 0, 0, 1, -1, 1, 0, 0, 0, 0, 0, 0, 0];
        int[] dst = new int[16];
        using var bw = new AvcBitWriter(64);
        AvcCavlc.WriteResidualBlock(bw, src, 16, nC: 0);
        bw.WriteRbspTrailingBits();
        var br = new AvcBitReader(bw.WrittenSpan);

        // Act
        bool ok = AvcCavlc.TryReadResidualBlock(ref br, dst, 16, nC: 0, out int totalCoeff);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(6, totalCoeff);
        CollectionAssert.AreEqual(src, dst);
    }

    /// <summary>
    /// 驗證 RBSP 防競爭位元組（0x00 0x00 0x03）編解碼零配置還原且無損（含熱路徑 0L 配置斷言）。
    /// </summary>
    [TestMethod]
    public void Given_RbspWithStartCodeEmulation_When_EscapedAndUnescapedInto_Then_ZeroAllocAndExact()
    {
        // Arrange
        byte[] rbsp = [0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00, 0x02, 0xFF];
        byte[] ebsp = new byte[rbsp.Length * 2];
        byte[] decoded = new byte[rbsp.Length];
        int ebspLen = AvcBitStream.RbspToEbspInto(rbsp, ebsp);
        _ = AvcBitStream.EbspToRbspInto(ebsp.AsSpan(0, ebspLen), decoded); // Warm-up

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int decodedLen = AvcBitStream.EbspToRbspInto(ebsp.AsSpan(0, ebspLen), decoded);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.AreEqual(rbsp.Length, decodedLen);
        CollectionAssert.AreEqual(rbsp, decoded);
    }

    /// <summary>
    /// 驗證 Annex-B 與 4-byte AVCC 互轉及 <c>avcC</c> 建構解析正確保留 SPS/PPS 與非 16 倍數裁切資訊（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NonMultipleOf16SpsAndPps_When_AvcCRoundTripped_Then_CroppedDimensionsMatch()
    {
        // Arrange
        byte[] spsNal = AvcParameters.WriteSps(width: 50, height: 34, fullRange: true);
        byte[] ppsNal = AvcParameters.WritePps();
        byte[] avcC = AvcBitStream.BuildAvcC(spsNal, ppsNal);

        // Act
        bool parsedAvcC = AvcBitStream.TryParseAvcC(avcC, out AvcConfigurationRecord? rec);
        bool parsedSps = rec is not null && AvcParameters.TryParseSps(rec.Sps[0], out AvcSps? sps) && sps is not null;
        bool parsedPps = rec is not null && AvcParameters.TryParsePps(rec.Pps[0], out AvcPps? _);
        _ = AvcParameters.TryParseSps(rec!.Sps[0], out AvcSps? actualSps);

        // Assert
        Assert.IsTrue(parsedAvcC);
        Assert.IsTrue(parsedSps);
        Assert.IsTrue(parsedPps);
        Assert.AreEqual(50, actualSps!.CroppedWidth);
        Assert.AreEqual(34, actualSps.CroppedHeight);
        Assert.AreEqual(66, actualSps.ProfileIdc);
        Assert.AreNotEqual(0, actualSps.ConstraintSetFlags & 0x40);
    }

    /// <summary>
    /// 驗證 Quality=100 之 <c>I_PCM</c> 無失真編解碼在 YCbCr 平面達成位元級完全一致（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_LosslessQuality100_When_EncodedAndDecoded_Then_YuvPlanesAreBitExact()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] rgba = CreateGradientMovingBox(w, h, offsetX: 0);
        using var encCore = new AvcEncoderCore();
        Assert.IsTrue(encCore.Configure(w, h, quality: 100, keyFrameInterval: 10));
        var decCore = new AvcDecoderCore();
        Assert.IsTrue(decCore.ConfigureFromAvcC(encCore.AvcC.Span));
        var expectedYuv = new AvcFrameBuffer();
        expectedYuv.EnsureSize(w, h);
        Assert.IsTrue(AvcCommon.ConvertToYuv420(rgba, w * 4, PixelFormat.Rgba8888, w, h, fullRange: true, expectedYuv));

        // Act
        bool encOk = encCore.TryEncodeFrame(rgba, w * 4, PixelFormat.Rgba8888, forceKeyFrame: true, out byte[] packet, out bool isKey);
        bool decOk = decCore.TryDecodeAccessUnit(packet);

        // Assert
        Assert.IsTrue(encOk);
        Assert.IsTrue(isKey);
        Assert.IsTrue(decOk);
        CollectionAssert.AreEqual(expectedYuv.Y, decCore.LastFrame.Y);
        CollectionAssert.AreEqual(expectedYuv.Cb, decCore.LastFrame.Cb);
        CollectionAssert.AreEqual(expectedYuv.Cr, decCore.LastFrame.Cr);
    }

    /// <summary>
    /// 驗證 I-frame 與多個包含移動方塊之 P-frame（含 <c>P_Skip</c>）往復編解碼皆保持高 PSNR（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MovingBoxSequence_When_EncodedAsIAndPFrames_Then_DecodedPsnrExceeds28Db()
    {
        // Arrange
        const int w = 64, h = 48, frameCount = 6;
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        var encCfg = new VideoEncodeConfig("avc1", w, h, Quality: 85, KeyFrameInterval: 30);
        Assert.IsTrue(encoder.TryConfigure(in encCfg));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration)));

        // Act
        double minPsnr = double.MaxValue;
        int pFrameCount = 0;
        for (int i = 0; i < frameCount; i++)
        {
            byte[] src = CreateGradientMovingBox(w, h, offsetX: i * 2);
            Assert.IsTrue(encoder.TryEncodeFrame(src, w * 4, PixelFormat.Rgba8888, i, forceKeyFrame: false, out EncodedVideoFrame pkt));
            if (!pkt.IsKeyFrame) pFrameCount++;
            Assert.IsTrue(decoder.TryDecodeFrame(pkt.Payload.Span, out RgbaImage? dec));
            minPsnr = Math.Min(minPsnr, ComputePsnr(src, dec!.RgbaPixels, w, h));
        }

        // Assert
        Assert.AreEqual(frameCount - 1, pFrameCount);
        Assert.IsTrue(minPsnr >= 28.0, $"Expected PSNR >= 28 dB, got {minPsnr:F2} dB.");
    }

    /// <summary>
    /// 驗證完整管線：<c>AvcVideoFrameEncoder</c> → <c>StreamingMp4Muxer</c>（<c>UpdateCodecConfig</c>）→ <c>VideoReader</c> → <c>AvcVideoTrackDecoder</c>。
    /// </summary>
    [TestMethod]
    public void Given_AvcFrames_When_MuxedToMp4AndReadBack_Then_AllFramesDecodeWithExpectedSizeAndPsnr()
    {
        // Arrange
        const int w = 64, h = 48, frameCount = 5;
        AvcCodecBootstrap.Register();
        try
        {
            var inputs = new byte[frameCount][];
            for (int i = 0; i < frameCount; i++)
                inputs[i] = CreateGradientMovingBox(w, h, offsetX: i * 3);

            using var ms = new MemoryStream();
            using (var enc = new AvcVideoFrameEncoder())
            using (var muxer = new StreamingMp4Muxer(ms, "avc1", w, h, timescale: 30, leaveOpen: true))
            {
                Assert.IsTrue(enc.TryConfigure(new VideoEncodeConfig("avc1", w, h, Quality: 82, KeyFrameInterval: 10)));
                for (int i = 0; i < frameCount; i++)
                {
                    Assert.IsTrue(enc.TryEncodeFrame(inputs[i], w * 4, PixelFormat.Rgba8888, i, forceKeyFrame: false, out EncodedVideoFrame ef));
                    if (i == 0 && !ef.CodecConfiguration.IsEmpty)
                        muxer.UpdateCodecConfig(ef.CodecConfiguration.Span);
                    muxer.WriteSample(ef.Payload.Span, durationTicks: 1, isKeyFrame: ef.IsKeyFrame);
                }
            }

            // Act
            ms.Position = 0;
            bool opened = VideoReader.TryOpen(ms, out VideoReader? reader, out string? error, leaveOpen: true);
            int decodedCount = 0;
            double minPsnr = double.MaxValue;
            if (opened && reader is not null)
            {
                using (reader)
                {
                    while (reader.TryReadNextFrame(out VideoFrame? vf))
                    {
                        minPsnr = Math.Min(minPsnr, ComputePsnr(inputs[decodedCount], vf!.Image.RgbaPixels, w, h));
                        decodedCount++;
                    }
                }
            }

            // Assert
            Assert.IsTrue(opened, error);
            Assert.AreEqual(frameCount, decodedCount);
            Assert.IsTrue(minPsnr >= 27.0, $"Expected PSNR >= 27 dB, got {minPsnr:F2} dB.");
        }
        finally
        {
            AvcCodecBootstrap.Unregister();
        }
    }

    /// <summary>
    /// 驗證 <c>AvcCodecBootstrap</c> 會以軟體預設優先權（0）向編碼器與解碼器註冊表註冊 <c>avc1</c>。
    /// </summary>
    [TestMethod]
    public void Given_AvcCodecBootstrap_When_Registered_Then_RegistryResolvesAvc1EncoderAndDecoder()
    {
        // Arrange
        AvcCodecBootstrap.Unregister();
        try
        {
            // Act
            AvcCodecBootstrap.Register();
            bool hasEncoder = VideoEncoderRegistry.TryCreateEncoder("avc1", out IVideoFrameEncoder? encoder);
            bool hasDecoder = VideoCodecRegistry.TryCreateDecoder("avc1", out IVideoTrackDecoder? decoder);
            using (encoder)
            using (decoder)
            {
                // Assert
                Assert.IsTrue(hasEncoder);
                Assert.IsNotNull(encoder);
                Assert.IsFalse(encoder.IsHardwareAccelerated);
                Assert.IsTrue(hasDecoder);
                Assert.IsNotNull(decoder);
                Assert.AreEqual("avc1", decoder.CodecFourCc);
            }
        }
        finally
        {
            AvcCodecBootstrap.Unregister();
        }
    }

    /// <summary>
    /// 驗證解碼器可直接輸出 BGRA8888 / BGR888 / Gray8 <see cref="Pixmap"/> 與重用緩衝區（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_EncodedFrame_When_DecodedToBgraAndGrayPixmap_Then_DimensionsAndFormatMatch()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] rgba = CreateGradientMovingBox(w, h, offsetX: 0);
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(encoder.TryConfigure(new VideoEncodeConfig("avc1", w, h, Quality: 85)));
        Assert.IsTrue(encoder.TryEncodeFrame(rgba, w * 4, PixelFormat.Rgba8888, pts: 0, forceKeyFrame: true, out EncodedVideoFrame pkt));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration)));
        byte[] bgrDst = new byte[w * h * 3];

        // Act
        bool pmOk = decoder.TryDecodeFramePixmap(pkt.Payload.Span, PixelFormat.Bgra8888, out Pixmap? bgra);
        bool intoOk = decoder.TryDecodeFramePixmapInto(pkt.Payload.Span, bgrDst, PixelFormat.Bgr888, w * 3, out PixmapInfo info);

        // Assert
        Assert.IsTrue(pmOk);
        Assert.IsNotNull(bgra);
        Assert.AreEqual(PixelFormat.Bgra8888, bgra.Info.Format);
        Assert.IsTrue(intoOk);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        Assert.AreEqual(w, info.Width);
        Assert.AreEqual(h, info.Height);
    }

    /// <summary>
    /// 驗證奇數尺寸在 <c>TryConfigure</c> 被明確拒絕（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OddDimensions_When_TryConfigureEncoder_Then_ReturnsFalse()
    {
        // Arrange
        using var encoder = new AvcVideoFrameEncoder();
        var cfg = new VideoEncodeConfig("avc1", Width: 33, Height: 32);

        // Act
        bool ok = encoder.TryConfigure(in cfg);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 驗證截斷之位元流封包於解碼時安全回傳 <c>false</c> 而非擲出例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_TruncatedPacket_When_TryDecodeFrame_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] rgba = CreateGradientMovingBox(w, h, offsetX: 0);
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(encoder.TryConfigure(new VideoEncodeConfig("avc1", w, h, Quality: 80)));
        Assert.IsTrue(encoder.TryEncodeFrame(rgba, w * 4, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame pkt));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration)));
        ReadOnlySpan<byte> truncated = pkt.Payload.Span[..Math.Max(1, pkt.Payload.Length / 2)];

        // Act
        bool ok = decoder.TryDecodeFrame(truncated, out RgbaImage? frame);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(frame);
    }

    /// <summary>
    /// 驗證損壞之 <c>avcC</c> 組態資料會被解碼器拒絕（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidAvcC_When_TryConfigureDecoder_Then_ReturnsFalse()
    {
        // Arrange
        using var decoder = new AvcVideoTrackDecoder();
        byte[] badAvcC = [0x02, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0x00, 0x02, 0x67, 0x42];

        // Act
        bool ok = decoder.TryConfigure(new VideoTrackConfig("avc1", 32, 32, badAvcC));

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 驗證在尚未接收參考 I-frame 時解碼 P-frame 會安全回傳 <c>false</c>（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NoReferenceFrame_When_DecodingPSlice_Then_ReturnsFalse()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] f0 = CreateGradientMovingBox(w, h, offsetX: 0);
        byte[] f1 = CreateGradientMovingBox(w, h, offsetX: 2);
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(encoder.TryConfigure(new VideoEncodeConfig("avc1", w, h, Quality: 80, KeyFrameInterval: 30)));
        Assert.IsTrue(encoder.TryEncodeFrame(f0, w * 4, PixelFormat.Rgba8888, 0, true, out _));
        Assert.IsTrue(encoder.TryEncodeFrame(f1, w * 4, PixelFormat.Rgba8888, 1, false, out EncodedVideoFrame pFrame));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration)));

        // Act
        bool ok = decoder.TryDecodeFrame(pFrame.Payload.Span, out RgbaImage? frame);

        // Assert
        Assert.IsFalse(pFrame.IsKeyFrame);
        Assert.IsFalse(ok);
        Assert.IsNull(frame);
    }

    /// <summary>
    /// 驗證處置後之編碼器呼叫 <c>TryEncodeFrame</c> 會拋出 <see cref="ObjectDisposedException"/>（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_DisposedEncoder_When_TryEncodeFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var encoder = new AvcVideoFrameEncoder();
        encoder.Dispose();
        byte[] rgba = new byte[16 * 16 * 4];

        // Act
        Action act = () => encoder.TryEncodeFrame(rgba, 16 * 4, PixelFormat.Rgba8888, 0, true, out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>
    /// 驗證處置後之解碼器呼叫 <c>TryDecodeFrame</c> 會拋出 <see cref="ObjectDisposedException"/>（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_DisposedDecoder_When_TryDecodeFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var decoder = new AvcVideoTrackDecoder();
        decoder.Dispose();
        byte[] pkt = [0x00, 0x00, 0x00, 0x02, 0x65, 0x88];

        // Act
        Action act = () => decoder.TryDecodeFrame(pkt, out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>
    /// 驗證未組態之編碼器執行 <c>TryEncodeFrame</c> 會回傳 <c>false</c>（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_UnconfiguredEncoder_When_TryEncodeFrame_Then_ReturnsFalse()
    {
        // Arrange
        using var encoder = new AvcVideoFrameEncoder();
        byte[] rgba = new byte[16 * 16 * 4];

        // Act
        bool ok = encoder.TryEncodeFrame(rgba, 16 * 4, PixelFormat.Rgba8888, 0, true, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 驗證惡意或損壞之超界負值 <c>mb_qp_delta</c>（例如 -100）會安全回傳 <c>false</c> 而非擲出 <see cref="IndexOutOfRangeException"/>（P1-AVC1 回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_OutOfRangeNegativeMbQpDelta_When_TryDecodeFrame_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        const int w = 16, h = 16;
        byte[] spsNal = AvcParameters.WriteSps(w, h, fullRange: true);
        byte[] ppsNal = AvcParameters.WritePps();
        byte[] avcC = AvcBitStream.BuildAvcC(spsNal, ppsNal);
        using var bw = new AvcBitWriter(64);
        AvcParameters.WriteSliceHeader(bw, isIdr: true, frameNum: 0, idrPicId: 0, sliceQp: 26, disableDeblockingFilterIdc: 1);
        bw.WriteUe(1);    // I_16x16_0_0_0
        bw.WriteUe(0);    // intra_chroma_pred_mode = DC
        bw.WriteSe(-100); // Out-of-range negative mb_qp_delta
        bw.WriteRbspTrailingBits();
        var pkt = new List<byte>(64);
        bw.WriteAvccNalInto(nalRefIdc: 3, AvcBitStream.NalSliceIdr, pkt);
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, avcC)));

        // Act
        bool ok = decoder.TryDecodeFrame(pkt.ToArray(), out RgbaImage? frame);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(frame);
    }

    /// <summary>
    /// 驗證中途收到不同解析度之 SPS 時會清除參考影格狀態，避免後續 P-slice 誤用舊解析度參考資料（P1-AVC1 回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_SpsResolutionChange_When_DecodingPSliceWithoutNewIdr_Then_ReturnsFalse()
    {
        // Arrange
        const int w1 = 32, h1 = 32, w2 = 48, h2 = 32;
        byte[] f0 = CreateGradientMovingBox(w1, h1, offsetX: 0);
        byte[] f1 = CreateGradientMovingBox(w1, h1, offsetX: 2);
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(encoder.TryConfigure(new VideoEncodeConfig("avc1", w1, h1, Quality: 80, KeyFrameInterval: 30)));
        Assert.IsTrue(encoder.TryEncodeFrame(f0, w1 * 4, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame idr));
        Assert.IsTrue(encoder.TryEncodeFrame(f1, w1 * 4, PixelFormat.Rgba8888, 1, false, out EncodedVideoFrame pSlice));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w1, h1, encoder.CodecConfiguration)));
        Assert.IsTrue(decoder.TryDecodeFrame(idr.Payload.Span, out _));
        byte[] newSps = AvcParameters.WriteSps(w2, h2, fullRange: true);
        byte[] combined = new byte[4 + newSps.Length + pSlice.Payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(combined.AsSpan(0, 4), (uint)newSps.Length);
        newSps.CopyTo(combined.AsSpan(4));
        pSlice.Payload.Span.CopyTo(combined.AsSpan(4 + newSps.Length));

        // Act
        bool ok = decoder.TryDecodeFrame(combined, out RgbaImage? frame);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(frame);
    }

    /// <summary>
    /// 驗證損壞 SPS 之超大 <c>crop_left + crop_right</c> 不會因 32 位元整數溢位而繞過裁切範圍檢查。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingSpsCropValues_When_TryParseSps_Then_ReturnsFalse()
    {
        // Arrange
        using var bw = new AvcBitWriter(64);
        bw.WriteBits(66, 8);          // profile_idc
        bw.WriteBits(0xC0, 8);        // constraints
        bw.WriteBits(10, 8);          // level_idc
        bw.WriteUe(0);                // sps_id
        bw.WriteUe(0);                // log2_max_frame_num_minus4
        bw.WriteUe(2);                // pic_order_cnt_type
        bw.WriteUe(1);                // max_num_ref_frames
        bw.WriteBit(0);               // gaps_in_frame_num_value_allowed_flag
        bw.WriteUe(1);                // pic_width_in_mbs_minus1 (32px)
        bw.WriteUe(1);                // pic_height_in_map_units_minus1 (32px)
        bw.WriteBit(1);               // frame_mbs_only_flag
        bw.WriteBit(1);               // direct_8x8_inference_flag
        bw.WriteBit(1);               // frame_cropping_flag
        bw.WriteUe(0x70000000u);      // crop_left (overflows int32 when added to crop_right)
        bw.WriteUe(0x70000000u);      // crop_right
        bw.WriteUe(0);
        bw.WriteUe(0);
        bw.WriteBit(0);               // vui_parameters_present_flag
        bw.WriteRbspTrailingBits();
        byte[] spsNal = bw.ToNalUnit(nalRefIdc: 3, AvcBitStream.NalSps);

        // Act
        bool ok = AvcParameters.TryParseSps(spsNal, out AvcSps? sps);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(sps);
    }

    /// <summary>
    /// 驗證損壞 PPS 之超高 <c>pps_id</c>（0x80000000）不會因轉為負數 <c>int</c> 而繞過驗證。
    /// </summary>
    [TestMethod]
    public void Given_HighBitPpsId_When_TryParsePps_Then_ReturnsFalse()
    {
        // Arrange
        using var bw = new AvcBitWriter(32);
        bw.WriteUe(0x80000000u); // Wraps negative if cast to int
        bw.WriteUe(0);           // sps_id
        bw.WriteBit(0);          // entropy_coding_mode_flag
        bw.WriteBit(0);          // bottom_field_pic_order_in_frame_present_flag
        bw.WriteUe(0);           // num_slice_groups_minus1
        bw.WriteRbspTrailingBits();
        byte[] ppsNal = bw.ToNalUnit(nalRefIdc: 3, AvcBitStream.NalPps);

        // Act
        bool ok = AvcParameters.TryParsePps(ppsNal, out AvcPps? pps);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(pps);
    }

    /// <summary>
    /// 驗證損壞 Slice Header 之超高 <c>disable_deblocking_filter_idc</c>（0x80000000）不會因轉負而繞過檢查。
    /// </summary>
    [TestMethod]
    public void Given_HighBitDisableDeblockIdc_When_TryParseSliceHeader_Then_ReturnsFalse()
    {
        // Arrange
        byte[] spsNal = AvcParameters.WriteSps(16, 16, fullRange: true);
        byte[] ppsNal = AvcParameters.WritePps();
        Assert.IsTrue(AvcParameters.TryParseSps(spsNal, out AvcSps? sps));
        Assert.IsTrue(AvcParameters.TryParsePps(ppsNal, out AvcPps? pps));
        using var bw = new AvcBitWriter(32);
        bw.WriteUe(0);           // first_mb_in_slice
        bw.WriteUe(7);           // all-I
        bw.WriteUe(0);           // pps_id
        bw.WriteBits(0, 4);      // frame_num
        bw.WriteUe(0);           // idr_pic_id
        bw.WriteBit(0);          // no_output_of_prior_pics_flag
        bw.WriteBit(0);          // long_term_reference_flag
        bw.WriteSe(0);           // slice_qp_delta
        bw.WriteUe(0x80000000u); // invalid disable_deblocking_filter_idc
        bw.WriteRbspTrailingBits();
        var br = new AvcBitReader(bw.WrittenSpan);

        // Act
        bool ok = AvcParameters.TryParseSliceHeader(ref br, sps!, pps!, nalRefIdc: 3, isIdr: true, out AvcSliceHeader header);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, header.SliceType);
    }

    /// <summary>
    /// 驗證運動補償遇到極端運動向量（如 <c>int.MinValue</c>）時不會發生整數溢位或擲出例外。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeMotionVector_When_MotionCompensatePlane_Then_ClampsSafelyWithoutThrowing()
    {
        // Arrange
        const int w = 16, h = 16;
        byte[] refPlane = new byte[w * h];
        for (int i = 0; i < refPlane.Length; i++) refPlane[i] = (byte)i;
        byte[] pred = new byte[256];

        // Act
        AvcCommon.MotionCompensatePlane(refPlane, w, w, h, dstX: 0, dstY: 0, size: 16, mvX: int.MinValue, mvY: int.MaxValue, pred, qpelShift: 2);

        // Assert
        Assert.AreEqual(refPlane[w * (h - 1) + 0], pred[0]);
    }

    /// <summary>
    /// 驗證 <c>AvcVideoTrackDecoder.TryDecodeFramePixmapInto</c> 在目標緩衝區過小時回傳 <c>false</c> 並將 <c>info</c> 重設為預設值。
    /// </summary>
    [TestMethod]
    public void Given_TooSmallDestinationBuffer_When_TryDecodeFramePixmapInto_Then_ReturnsFalseAndClearsInfo()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] rgba = CreateGradientMovingBox(w, h, offsetX: 0);
        using var encoder = new AvcVideoFrameEncoder();
        using var decoder = new AvcVideoTrackDecoder();
        Assert.IsTrue(encoder.TryConfigure(new VideoEncodeConfig("avc1", w, h, Quality: 80)));
        Assert.IsTrue(encoder.TryEncodeFrame(rgba, w * 4, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame pkt));
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration)));
        byte[] tiny = new byte[16];

        // Act
        bool ok = decoder.TryDecodeFramePixmapInto(pkt.Payload.Span, tiny, PixelFormat.Rgba8888, w * 4, out PixmapInfo info);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default, info);
    }

    /// <summary>
    /// 驗證 <c>AvcBitStream.ParseAnnexB</c> 可正確切分含 3-byte 與 4-byte 起始碼及尾端零填補之位元流。
    /// </summary>
    [TestMethod]
    public void Given_MixedAnnexBStartCodes_When_ParseAnnexB_Then_ExtractsExactNalSlices()
    {
        // Arrange
        byte[] stream = [0, 0, 0, 0, 1, 0x67, 0x42, 0xC0, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 1, 0x65, 0x88, 0x00];
        var nals = new List<AvcNalUnit>();

        // Act
        AvcBitStream.ParseAnnexB(stream, nals);

        // Assert
        Assert.AreEqual(3, nals.Count);
        Assert.AreEqual(AvcBitStream.NalSps, nals[0].NalUnitType);
        Assert.AreEqual(3, nals[0].Length);
        Assert.AreEqual(AvcBitStream.NalPps, nals[1].NalUnitType);
        Assert.AreEqual(2, nals[1].Length);
        Assert.AreEqual(AvcBitStream.NalSliceIdr, nals[2].NalUnitType);
        Assert.AreEqual(2, nals[2].Length);
    }

    /// <summary>
    /// 驗證 <c>AvcSimdKernels</c> 所有 SIMD 路徑（SAD、殘差差值、鉗位重建）與 <c>Scalar</c> 基準位元級完全一致且零配置。
    /// </summary>
    [TestMethod]
    public void Given_RandomBlocks_When_RunningAvcSimdKernels_Then_MatchesScalarBitExactlyWithZeroAlloc()
    {
        // Arrange
        var rng = new Random(2026);
        byte[] src = new byte[48 * 32];
        byte[] refPlane = new byte[48 * 32];
        byte[] pred16 = new byte[256];
        byte[] pred8 = new byte[64];
        int[] diffSimd16 = new int[256];
        int[] diffScalar16 = new int[256];
        int[] diffSimd8 = new int[64];
        int[] diffScalar8 = new int[64];
        byte[] recSimd16 = new byte[48 * 32];
        byte[] recScalar16 = new byte[48 * 32];
        byte[] recSimd8 = new byte[48 * 32];
        byte[] recScalar8 = new byte[48 * 32];
        rng.NextBytes(src);
        rng.NextBytes(refPlane);
        rng.NextBytes(pred16);
        rng.NextBytes(pred8);
        int[] resid16 = new int[256];
        int[] resid8 = new int[64];
        for (int i = 0; i < 256; i++) resid16[i] = rng.Next(-400, 401);
        for (int i = 0; i < 64; i++) resid8[i] = rng.Next(-400, 401);

        // Warm-up
        _ = AvcSimdKernels.ComputeSad16x16(src, 48, 48 * 3 + 5, pred16);
        _ = AvcSimdKernels.ComputeSad16x16Strided(src, 48, 48 * 3 + 5, refPlane, 48, 48 * 2 + 7);
        _ = AvcSimdKernels.ComputeSad8x8(src, 48, 48 * 3 + 5, pred8);
        AvcSimdKernels.ComputeResidualDiff16x16(src, 48, 48 * 3 + 5, pred16, diffSimd16);
        AvcSimdKernels.ComputeResidualDiff8x8(src, 48, 48 * 3 + 5, pred8, diffSimd8);
        AvcSimdKernels.ReconstructClamped16x16(pred16, resid16, recSimd16, 48, 48 * 3 + 5);
        AvcSimdKernels.ReconstructClamped8x8(pred8, resid8, recSimd8, 48, 48 * 3 + 5);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int sad16 = AvcSimdKernels.ComputeSad16x16(src, 48, 48 * 3 + 5, pred16);
        int sad16Str = AvcSimdKernels.ComputeSad16x16Strided(src, 48, 48 * 3 + 5, refPlane, 48, 48 * 2 + 7);
        int sad8 = AvcSimdKernels.ComputeSad8x8(src, 48, 48 * 3 + 5, pred8);
        AvcSimdKernels.ComputeResidualDiff16x16(src, 48, 48 * 3 + 5, pred16, diffSimd16);
        AvcSimdKernels.ComputeResidualDiff8x8(src, 48, 48 * 3 + 5, pred8, diffSimd8);
        AvcSimdKernels.ReconstructClamped16x16(pred16, resid16, recSimd16, 48, 48 * 3 + 5);
        AvcSimdKernels.ReconstructClamped8x8(pred8, resid8, recSimd8, 48, 48 * 3 + 5);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        AvcSimdKernels.ComputeResidualDiff16x16Scalar(src, 48, 48 * 3 + 5, pred16, diffScalar16);
        AvcSimdKernels.ComputeResidualDiff8x8Scalar(src, 48, 48 * 3 + 5, pred8, diffScalar8);
        AvcSimdKernels.ReconstructClamped16x16Scalar(pred16, resid16, recScalar16, 48, 48 * 3 + 5);
        AvcSimdKernels.ReconstructClamped8x8Scalar(pred8, resid8, recScalar8, 48, 48 * 3 + 5);

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.AreEqual(AvcSimdKernels.ComputeSad16x16Scalar(src, 48, 48 * 3 + 5, pred16), sad16);
        Assert.AreEqual(AvcSimdKernels.ComputeSad16x16StridedScalar(src, 48, 48 * 3 + 5, refPlane, 48, 48 * 2 + 7), sad16Str);
        Assert.AreEqual(AvcSimdKernels.ComputeSad8x8Scalar(src, 48, 48 * 3 + 5, pred8), sad8);
        CollectionAssert.AreEqual(diffScalar16, diffSimd16);
        CollectionAssert.AreEqual(diffScalar8, diffSimd8);
        CollectionAssert.AreEqual(recScalar16, recSimd16);
        CollectionAssert.AreEqual(recScalar8, recSimd8);
    }

    private static byte[] CreateGradientMovingBox(int width, int height, int offsetX)
    {
        byte[] rgba = new byte[width * height * 4];
        int boxX = 6 + (offsetX % Math.Max(1, width - 22));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                bool inBox = x >= boxX && x < boxX + 12 && y >= 8 && y < 22;
                if (inBox)
                {
                    rgba[o] = 230;
                    rgba[o + 1] = 80;
                    rgba[o + 2] = 40;
                }
                else
                {
                    rgba[o] = (byte)(x * 255 / Math.Max(1, width - 1));
                    rgba[o + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                    rgba[o + 2] = 110;
                }
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }

    private static double ComputePsnr(byte[] a, byte[] b, int width, int height)
    {
        double mse = 0;
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            int dr = a[o] - b[o];
            int dg = a[o + 1] - b[o + 1];
            int db = a[o + 2] - b[o + 2];
            mse += dr * dr + dg * dg + db * db;
        }
        mse /= count * 3.0;
        if (mse <= 1e-12) return 100.0;
        return 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }
}
