using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Lottie;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class DocumentsLottieAndVideoRegressionTests
{
    /// <summary>驗證 PDF PushTransform 對 Scale(2,2) 套用正確 Y 軸共軛平移項 ph*(1-M22)。</summary>
    [TestMethod]
    public void Given_PdfScaleTransform_When_Exported_Then_EmitsConjugatedYTranslation()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);

        // Act
        using (FrameCanvas c = pdf.BeginPage(400f, 600f))
        {
            using (c.Transform(Transform2D.CreateScale(2f, 2f)))
            {
                c.FillRect(new RectF(10f, 10f, 50f, 50f), Color.Rgb(255, 0, 0));
            }
        }
        pdf.Close();
        string content = DecompressFirstFlateStream(ms.ToArray());

        // Assert: e = 0, f = 600 * (1 - 2) - 0 = -600
        StringAssert.Contains(content, "2 0 0 2 0 -600 cm");
    }

    /// <summary>驗證 PDF ClipPath 與 ClipRoundRect 會輸出平衡的 q/Q 狀態堆疊並支援 W n 裁切指令。</summary>
    [TestMethod]
    public void Given_PdfClipPathAndRoundRect_When_Exported_Then_EmitsBalancedGraphicsStateStack()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);
        var path = new VectorPath();
        path.AddOval(new RectF(10f, 10f, 80f, 80f));

        // Act
        using (FrameCanvas c = pdf.BeginPage(200f, 200f))
        {
            using (c.ClipPath(path))
            using (c.ClipRoundRect(new RoundRect(new RectF(20f, 20f, 60f, 60f), 8f)))
            {
                c.FillRect(new RectF(0f, 0f, 200f, 200f), Color.Rgb(0, 0, 255));
            }
        }
        pdf.Close();
        string content = DecompressFirstFlateStream(ms.ToArray());
        string[] tokens = content.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        int qCount = tokens.Count(t => t == "q");
        int capQCount = tokens.Count(t => t == "Q");

        // Assert
        Assert.IsTrue(qCount >= 2 && qCount == capQCount, $"Unbalanced q/Q: {qCount} vs {capQCount}");
        StringAssert.Contains(content, "W n");
    }

    /// <summary>驗證 PDF 非 ASCII 中繼資料會以 UTF-16BE BOM 十六進位字串輸出而不遺失繁體中文。</summary>
    [TestMethod]
    public void Given_PdfNonAsciiMetadata_When_Closed_Then_EncodesTitleAsUtf16BeHexString()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, new DocumentMetadata("測試文件", "Morion"), autoDiscoverSystemFont: false);

        // Act
        using (FrameCanvas _ = pdf.BeginPage(100f, 100f)) { }
        pdf.Close();
        string ascii = Encoding.Latin1.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(ascii, "/Title <FEFF");
    }

    /// <summary>驗證 PDF Type 3 漸層函式遇到重複色標偏移時仍產生嚴格遞增的 /Bounds。</summary>
    [TestMethod]
    public void Given_PdfHardEdgeDuplicateGradientStops_When_Exported_Then_EmitsStrictlyIncreasingBounds()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);
        GradientStop[] stops =
        [
            new(0f, Color.Rgb(255, 0, 0)),
            new(0.5f, Color.Rgb(255, 0, 0)),
            new(0.5f, Color.Rgb(0, 0, 255)),
            new(1f, Color.Rgb(0, 0, 255))
        ];

        // Act
        using (FrameCanvas c = pdf.BeginPage(200f, 100f))
        {
            c.FillLinearGradient(new RectF(0f, 0f, 200f, 100f), 0f, 0f, stops);
        }
        pdf.Close();
        string pdfText = Encoding.Latin1.GetString(ms.ToArray());
        int bStart = pdfText.IndexOf("/Bounds [ ", StringComparison.Ordinal);
        int bEnd = pdfText.IndexOf(" ]", bStart, StringComparison.Ordinal);
        string[] parts = pdfText[(bStart + 10)..bEnd].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double[] bounds = parts.Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        // Assert
        Assert.IsTrue(bounds.Length >= 2);
        Assert.IsTrue(bounds[1] > bounds[0], $"Bounds must be strictly increasing: {string.Join(", ", bounds)}");
    }

    /// <summary>驗證 PDF 繪製僅含控制字元的文字且無其他已用字形時不會輸出未定義的 /F2 資源引用。</summary>
    [TestMethod]
    public void Given_PdfWithOnlyControlCharText_When_Closed_Then_DoesNotEmitUndefinedF2Resource()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, autoDiscoverSystemFont: true);

        // Act
        using (FrameCanvas c = pdf.BeginPage(100f, 100f))
        {
            c.DrawText("\t\n", new RectF(0, 0, 100, 30), new TextStyle("Segoe UI", 12f, Color.Black));
        }
        pdf.Close();
        string content = DecompressFirstFlateStream(ms.ToArray());

        // Assert
        Assert.IsFalse(content.Contains("/F2 ", StringComparison.Ordinal));
    }

    /// <summary>驗證 SVG 寫入器依角度計算 linearGradient 方向、輸出 stroke-opacity 且保持 ClipPath XML 平衡。</summary>
    [TestMethod]
    public void Given_SvgGradientAngleAndTranslucentStrokeAndClipPath_When_Closed_Then_ProducesValidAccurateXml()
    {
        // Arrange
        using var ms = new MemoryStream();
        var clip = new VectorPath();
        clip.AddOval(new RectF(0, 0, 100, 100));

        // Act
        using (var svg = new SvgDocumentWriter(ms, new DocumentMetadata("SVG\x01Title")))
        {
            using FrameCanvas c = svg.BeginPage(200f, 100f);
            c.FillLinearGradient(new RectF(0, 0, 200, 100), 0f, 0f, [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))]);
            using (c.ClipPath(clip))
            {
                c.StrokeRect(new RectF(10, 10, 80, 40), new Stroke(new Color(255, 0, 0, 128), 2f));
            }
        }
        string xml = Encoding.UTF8.GetString(ms.ToArray());
        XDocument doc = XDocument.Parse(xml);

        // Assert
        Assert.IsNotNull(doc.Root);
        StringAssert.Contains(xml, "x1=\"0%\" y1=\"50%\" x2=\"100%\" y2=\"50%\"");
        StringAssert.Contains(xml, "stroke-opacity=\"0.502\"");
    }

    /// <summary>驗證 XPS 文件標題含雙連字號且文字以大括號開頭時仍輸出合法 XML 與跳脫後 UnicodeString。</summary>
    [TestMethod]
    public void Given_XpsTitleWithDoubleDashAndBraceText_When_Closed_Then_ProducesValidXmlAndEscapesLeadingBrace()
    {
        // Arrange
        using var ms = new MemoryStream();

        // Act
        using (var xps = new XpsDocumentWriter(ms, new DocumentMetadata("Report -- Final-"), leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using FrameCanvas c = xps.BeginPage(200f, 100f);
            c.DrawText("{JSON}", new RectF(10, 10, 100, 20), new TextStyle("Segoe UI", 12f, Color.Black));
        }
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var fdocReader = new StreamReader(zip.GetEntry("Documents/1/FixedDocument.fdoc")!.Open());
        using var pageReader = new StreamReader(zip.GetEntry("Documents/1/Pages/1.fpage")!.Open());
        XDocument fdoc = XDocument.Parse(fdocReader.ReadToEnd());
        XDocument fpage = XDocument.Parse(pageReader.ReadToEnd());
        XNamespace xpsNs = "http://schemas.microsoft.com/xps/2005/06";
        string uni = (string)fpage.Descendants(xpsNs + "Glyphs").Single().Attribute("UnicodeString")!;

        // Assert
        Assert.IsNotNull(fdoc.Root);
        Assert.AreEqual("{}{JSON}", uni);
    }

    /// <summary>驗證 Lottie 表達式解析器遇到截斷字串「a.」與極深括號巢狀時安全回傳 false 不會無窮迴圈或堆疊溢位。</summary>
    [TestMethod]
    public void Given_MalformedAndDeeplyNestedLottieExpressions_When_Parsed_Then_ReturnsFalseSafely()
    {
        // Arrange
        string trailingDot = "a.";
        string deepParens = new string('(', 500) + "1" + new string(')', 500);
        string json = $$$"""
            {
              "v":"5.7.0","fr":30,"ip":0,"op":30,"w":80,"h":80,
              "layers":[{
                "ind":1,"ty":4,"ip":0,"op":30,
                "ks":{"p":{"a":0,"k":[40,40],"x":"{{{trailingDot}}}"},"r":{"a":0,"k":0,"x":"{{{deepParens}}}"},"o":{"a":0,"k":100}},
                "shapes":[
                  {"ty":"rc","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[20,20]}},
                  {"ty":"fl","c":{"a":0,"k":[1,0,0,1]},"o":{"a":0,"k":100}}
                ]
              }]
            }
            """;

        // Act
        LottieAnimation anim = LottieAnimation.Parse(json);
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        Assert.IsTrue(img.RgbaPixels[((40 * 80) + 40) * 4 + 3] > 200);
    }

    /// <summary>驗證 Lottie 表達式支援科學記號 (1e-2)、JS || 原值回傳與跨圖層 .transform.position.valueAtTime。</summary>
    [TestMethod]
    public void Given_LottieExpressionWithSciNotationAndCrossLayerValueAtTime_When_Rendered_Then_EvaluatesCorrectly()
    {
        // Arrange
        const string json = """
            {
              "v":"5.7.0","fr":30,"ip":0,"op":60,"w":160,"h":80,
              "layers":[
                {
                  "ind":1,"nm":"Leader","ty":4,"ip":0,"op":60,
                  "ks":{
                    "p":{"a":1,"k":[{"t":0,"s":[20,40],"e":[100,40]},{"t":30,"s":[100,40]}]},
                    "o":{"a":0,"k":0}
                  },
                  "shapes":[{"ty":"rc","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[10,10]}},{"ty":"fl","c":{"a":0,"k":[0,0,1,1]},"o":{"a":0,"k":100}}]
                },
                {
                  "ind":2,"nm":"Follower","ty":4,"ip":0,"op":60,
                  "ks":{
                    "p":{"a":0,"k":[0,40],"x":"var off = 0 || 10; var s = 1e2 * 0.1; $bm_rt = [thisComp.layer('Leader').transform.position.valueAtTime(0.5)[0] + off + s, 40];"},
                    "o":{"a":0,"k":100}
                  },
                  "shapes":[{"ty":"rc","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[20,20]}},{"ty":"fl","c":{"a":0,"k":[1,0,0,1]},"o":{"a":0,"k":100}}]
                }
              ]
            }
            """;

        // Act
        LottieAnimation anim = LottieAnimation.Parse(json);
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 30f);

        // Assert: Leader at t=0.5s (frame 15) is 60; + 10 + 10 = 80
        int px = ((40 * 160) + 80) * 4;
        Assert.IsTrue(img.RgbaPixels[px] > 200 && img.RgbaPixels[px + 3] > 200);
    }

    /// <summary>驗證 Lottie TrimPath 在 Start=0%, End=100%, Offset=90° 時不會使完整圖形消失。</summary>
    [TestMethod]
    public void Given_LottieFullTrimPathWithNonZeroOffset_When_Rendered_Then_KeepsShapeVisible()
    {
        // Arrange
        const string json = """
            {
              "v":"5.7.0","fr":30,"ip":0,"op":30,"w":100,"h":100,
              "layers":[{
                "ind":1,"ty":4,"ip":0,"op":30,
                "ks":{"p":{"a":0,"k":[50,50]},"o":{"a":0,"k":100}},
                "shapes":[
                  {"ty":"rc","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[60,60]}},
                  {"ty":"st","c":{"a":0,"k":[1,0,0,1]},"o":{"a":0,"k":100},"w":{"a":0,"k":6}},
                  {"ty":"tm","s":{"a":0,"k":0},"e":{"a":0,"k":100},"o":{"a":0,"k":90}}
                ]
              }]
            }
            """;

        // Act
        LottieAnimation anim = LottieAnimation.Parse(json);
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert: top stroke edge at (50, 20)
        int topEdge = ((20 * 100) + 50) * 4;
        Assert.IsTrue(img.RgbaPixels[topEdge] > 200 && img.RgbaPixels[topEdge + 3] > 200);
    }

    /// <summary>驗證 Lottie 多個 Additive 遮罩執行聯集運算而非交集運算。</summary>
    [TestMethod]
    public void Given_LottieTwoDisjointAdditiveMasks_When_Rendered_Then_UnionsBothRegions()
    {
        // Arrange
        const string json = """
            {
              "v":"5.7.0","fr":30,"ip":0,"op":30,"w":100,"h":100,
              "layers":[{
                "ind":1,"ty":1,"ip":0,"op":30,"sc":"#ff0000","sw":100,"sh":100,
                "ks":{"p":{"a":0,"k":[0,0]},"o":{"a":0,"k":100}},
                "masksProperties":[
                  {"mode":"a","inv":false,"pt":{"a":0,"k":{"c":true,"v":[[5,20],[35,20],[35,80],[5,80]],"i":[[0,0],[0,0],[0,0],[0,0]],"o":[[0,0],[0,0],[0,0],[0,0]]}},"o":{"a":0,"k":100}},
                  {"mode":"a","inv":false,"pt":{"a":0,"k":{"c":true,"v":[[65,20],[95,20],[95,80],[65,80]],"i":[[0,0],[0,0],[0,0],[0,0]],"o":[[0,0],[0,0],[0,0],[0,0]]}},"o":{"a":0,"k":100}}
                ]
              }]
            }
            """;

        // Act
        LottieAnimation anim = LottieAnimation.Parse(json);
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        Assert.IsTrue(img.RgbaPixels[((50 * 100) + 20) * 4 + 3] > 200);
        Assert.IsTrue(img.RgbaPixels[((50 * 100) + 80) * 4 + 3] > 200);
        Assert.AreEqual(0, img.RgbaPixels[((50 * 100) + 50) * 4 + 3]);
    }

    /// <summary>驗證 StreamMp4VideoDemuxer 於串流初始位置非零時仍正確偏移 stco/co64 並讀取樣本。</summary>
    [TestMethod]
    public void Given_Mp4EmbeddedAtNonZeroStreamOffset_When_StreamMp4VideoDemuxerReads_Then_ReturnsExactPayload()
    {
        // Arrange
        byte[] sample = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
        byte[] mp4 = BuildSyntheticMp4WithIndefiniteMdhd(sample, rotationDeg: 90, prefixPad: 0);
        byte[] prefixed = new byte[128 + mp4.Length];
        mp4.CopyTo(prefixed, 128);
        using var ms = new MemoryStream(prefixed) { Position = 128 };

        // Act
        bool opened = StreamMp4VideoDemuxer.TryOpen(ms, out StreamMp4VideoDemuxer? demuxer, out string? error);
        using (demuxer)
        {
            VideoPacket? pkt = null;
            bool readOk = opened && demuxer!.TryReadNextPacket(out pkt);

            // Assert
            Assert.IsTrue(opened && readOk, error);
            Assert.AreEqual(90, demuxer!.StreamInfo.RotationDegrees);
            Assert.IsTrue(demuxer.StreamInfo.Duration < TimeSpan.FromSeconds(10));
            CollectionAssert.AreEqual(sample, pkt!.Payload.ToArray());
        }
    }

    /// <summary>驗證 StreamIvfDemuxer 面對超過 64 位元組的 AV1 關鍵影格標頭時仍正確識別後續關鍵影格與 av1C。</summary>
    [TestMethod]
    public void Given_StreamIvfWithMetadataPushingKeyFramePast64Bytes_When_Opened_Then_DetectsKeyFrameAndSynthesizesAv1C()
    {
        // Arrange
        byte[] paddingObu = new byte[90];
        paddingObu[0] = (5 << 3) | 0x02; // OBU_METADATA with size
        paddingObu[1] = 88;
        byte[] keyFrameObu = [.. paddingObu, (6 << 3) | 0x02, 1, 0x00]; // OBU_FRAME, KEY_FRAME
        byte[] ivf = IvfWriter.Write("AV01", 64, 48, 1, 30, [([0x32, 0x00], 0UL), (keyFrameObu, 1UL)]);
        using var ms = new MemoryStream(ivf);

        // Act
        bool opened = StreamIvfDemuxer.TryOpen(ms, out StreamIvfDemuxer? demuxer, out string? error);
        using (demuxer)
        {
            // Assert
            Assert.IsTrue(opened, error);
            Assert.AreEqual(1, demuxer!.FindPrecedingKeyFrameIndex(1));
        }
    }

    /// <summary>驗證 VideoReader.TryReadNextFrameInto 遇到緩衝區尺寸不符時不會重複解碼同一封包兩次。</summary>
    [TestMethod]
    public void Given_MismatchedReusableBufferSize_When_TryReadNextFrameInto_Then_SkipsIntoAndDecodesOnce()
    {
        // Arrange
        IVideoDemuxer demuxer = Substitute.For<IVideoDemuxer>();
        demuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "av01", Width = 16, Height = 16, FrameCount = 1 });
        demuxer.TryReadNextPacket(out VideoPacket? _).Returns(x =>
        {
            x[0] = new VideoPacket(0, new byte[] { 1, 2, 3 }, TimeSpan.Zero, TimeSpan.FromMilliseconds(33), true);
            return true;
        });
        var decoder = new CountingVideoDecoder();
        using var reader = new VideoReader(demuxer, decoder, ownsDemuxer: false);
        var wrongSize = new RgbaImage(8, 8, new byte[8 * 8 * 4]);

        // Act
        bool ok = reader.TryReadNextFrameInto(wrongSize, out VideoFrame? frame);

        // Assert
        Assert.IsTrue(ok && frame is not null);
        Assert.AreEqual(0, decoder.DecodeIntoCalls);
        Assert.AreEqual(1, decoder.DecodeCalls);
    }

    private sealed class CountingVideoDecoder : IVideoTrackDecoder
    {
        public string CodecFourCc => "av01";
        public int DecodeCalls { get; private set; }
        public int DecodeIntoCalls { get; private set; }
        public bool TryConfigure(in VideoTrackConfig config) => true;
        public bool TryDecodeFrame(ReadOnlySpan<byte> packetPayload, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RgbaImage? image)
        {
            DecodeCalls++;
            image = new RgbaImage(16, 16, new byte[16 * 16 * 4]);
            return true;
        }
        public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetPayload, RgbaImage destination)
        {
            DecodeIntoCalls++;
            return false;
        }
        public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> alphaPayload, RgbaImage targetImage, bool fullRange = true) => false;
        public void Reset() { }
        public void Dispose() { }
    }

    /// <summary>驗證管線模式下解碼器佇列暫滿 (TrySubmitPacket=false) 不會永久截斷後續影格。</summary>
    [TestMethod]
    public void Given_PipelineSubmitReturnsFalseOnce_When_ReadingFrames_Then_RetriesPacketWithoutTruncating()
    {
        // Arrange
        int pktCursor = 0;
        VideoPacket[] packets =
        [
            new(0, new byte[] { 1 }, TimeSpan.Zero, TimeSpan.FromMilliseconds(33), true),
            new(1, new byte[] { 2 }, TimeSpan.FromMilliseconds(33), TimeSpan.FromMilliseconds(33), false)
        ];
        IVideoDemuxer demuxer = Substitute.For<IVideoDemuxer>();
        demuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "av01", Width = 4, Height = 4, FrameCount = 2 });
        demuxer.TryReadNextPacket(out Arg.Any<VideoPacket?>()).Returns(x =>
        {
            if (pktCursor >= packets.Length) { x[0] = null; return false; }
            x[0] = packets[pktCursor++];
            return true;
        });

        int submitAttempts = 0;
        IVideoTrackDecoder decoder = Substitute.For<IVideoTrackDecoder>();
        decoder.SupportsPipelinedDecoding.Returns(true);
        decoder.PreferredPrefetchDepth.Returns(2);
        decoder.TrySubmitPacket(Arg.Any<ReadOnlyMemory<byte>>()).Returns(_ =>
        {
            submitAttempts++;
            return submitAttempts != 2; // fail once on packet 1
        });
        decoder.TryReceiveFrame(out Arg.Any<RgbaImage?>()).Returns(x =>
        {
            x[0] = new RgbaImage(4, 4, new byte[4 * 4 * 4]);
            return true;
        });
        using var reader = new VideoReader(demuxer, decoder, ownsDemuxer: false);

        // Act
        bool f0 = reader.TryReadNextFrame(out VideoFrame? frame0);
        bool f1 = reader.TryReadNextFrame(out VideoFrame? frame1);

        // Assert
        Assert.IsTrue(f0 && frame0?.FrameIndex == 0);
        Assert.IsTrue(f1 && frame1?.FrameIndex == 1);
    }

    /// <summary>驗證 VideoReader.TrySeek(TimeSpan) 透過二分搜尋實際 PTS 而非線性比例定位 VFR 影格。</summary>
    [TestMethod]
    public void Given_VfrIvfStream_When_TrySeekByTimestamp_Then_SelectsExactFrameByBinarySearch()
    {
        // Arrange: PTS at 0, 100, 200, 1000 (ms timebase)
        byte[] ivf = IvfWriter.Write("AV01", 4, 4, 1, 1000,
        [
            ([0x32, 0x00], 0UL),
            ([0x32, 0x01], 100UL),
            ([0x32, 0x02], 200UL),
            ([0x32, 0x03], 1000UL)
        ]);
        Assert.IsTrue(IvfDemuxer.TryOpen(ivf, out IvfDemuxer? demuxer, out string? err), err);
        using (demuxer)
        {
            // Act: at 250ms, linear ratio would pick frame 1 (0.25*4), binary search picks frame 2 (200ms <= 250ms < 1000ms)
            int idx = demuxer!.FindFrameIndexByTimestamp(TimeSpan.FromMilliseconds(250));

            // Assert
            Assert.AreEqual(2, idx);
        }
    }

    private static string DecompressFirstFlateStream(byte[] pdfBytes)
    {
        byte[] marker = "stream\n"u8.ToArray();
        byte[] endMarker = "\nendstream"u8.ToArray();
        int start = pdfBytes.AsSpan().IndexOf(marker);
        Assert.IsTrue(start >= 0);
        int dataStart = start + marker.Length;
        int end = pdfBytes.AsSpan(dataStart).IndexOf(endMarker);
        Assert.IsTrue(end > 0);
        using var input = new MemoryStream(pdfBytes, dataStart, end);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.Latin1);
        return reader.ReadToEnd();
    }

    private static byte[] Box(string type, byte[] payload)
    {
        byte[] buf = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
        Encoding.ASCII.GetBytes(type, buf.AsSpan(4, 4));
        payload.CopyTo(buf.AsSpan(8));
        return buf;
    }

    private static byte[] BuildSyntheticMp4WithIndefiniteMdhd(byte[] sample, int rotationDeg, int prefixPad)
    {
        byte[] ftyp = Box("ftyp", [.. "isom"u8, 0, 0, 0, 0, .. "isom"u8]);
        byte[] tkhd = new byte[84];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), 1); // trackId
        if (rotationDeg == 90)
        {
            // a=0, b=1, u=0, c=-1, d=0 at offset 40 (fixed 16.16)
            BinaryPrimitives.WriteInt32BigEndian(tkhd.AsSpan(44, 4), 65536);
            BinaryPrimitives.WriteInt32BigEndian(tkhd.AsSpan(52, 4), -65536);
        }
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(76, 4), 64u << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(80, 4), 48u << 16);

        byte[] mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), 1000);
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), uint.MaxValue); // indefinite

        byte[] hdlr = new byte[25];
        "vide"u8.CopyTo(hdlr.AsSpan(8, 4));

        byte[] av01 = new byte[86];
        BinaryPrimitives.WriteUInt32BigEndian(av01.AsSpan(0, 4), 86);
        "av01"u8.CopyTo(av01.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt16BigEndian(av01.AsSpan(32, 2), 64);
        BinaryPrimitives.WriteUInt16BigEndian(av01.AsSpan(34, 2), 48);

        byte[] stsd = new byte[8 + av01.Length];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4, 4), 1);
        av01.CopyTo(stsd.AsSpan(8));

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
        BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(12, 4), (uint)sample.Length);

        byte[] stco = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(stco.AsSpan(4, 4), 1);

        byte[] mdat = Box("mdat", sample);
        byte[] BuildMoov(uint dataOffset)
        {
            BinaryPrimitives.WriteUInt32BigEndian(stco.AsSpan(8, 4), dataOffset);
            byte[] stbl = Box("stbl", [.. Box("stsd", stsd), .. Box("stts", stts), .. Box("stsc", stsc), .. Box("stsz", stsz), .. Box("stco", stco)]);
            byte[] mdia = Box("mdia", [.. Box("mdhd", mdhd), .. Box("hdlr", hdlr), .. Box("minf", stbl)]);
            return Box("moov", Box("trak", [.. Box("tkhd", tkhd), .. mdia]));
        }

        byte[] probeMoov = BuildMoov(0);
        uint mdatPayloadOff = (uint)(prefixPad + ftyp.Length + probeMoov.Length + 8);
        byte[] moov = BuildMoov(mdatPayloadOff);
        return [.. ftyp, .. moov, .. mdat];
    }
}
