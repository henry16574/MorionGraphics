using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class NextGenStreamingPixmapIntoTests
{
    private static string AnimPath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Av1Anim", name);

    /// <summary>驗證 10-bit AV1 8 幀視訊透過 VideoReader.TryReadNextFramePixmapInto 直寫 Rgba16161616 與自訂跨距完全位元一致。</summary>
    [TestMethod]
    public void Given_10BitAv1VideoStream_When_ReadingAllFramesViaPixmapInto_Then_MatchesTryReadNextFramePixmapBitExact()
    {
        Av1CodecBootstrap.Register(); HevcCodecBootstrap.Register(); JxlCodecBootstrap.Register();
        byte[] ivf = File.ReadAllBytes(AnimPath("aom_inter_10bit.ivf"));
        Assert.IsTrue(VideoReader.TryOpen(ivf, out VideoReader? rExp, out _) && rExp is not null);
        Assert.IsTrue(VideoReader.TryOpen(ivf, out VideoReader? rAct, out _) && rAct is not null);
        using (rExp) using (rAct)
        {
            int frames = 0; byte[] dst = new byte[48 * ((64 * 8) + 32)];
            while (rExp.TryReadNextFramePixmap(out VideoPixmapFrame? ef))
            {
                Assert.IsTrue(rAct.TryReadNextFramePixmapInto(dst, out VideoSpanFrameInfo af, null, (64 * 8) + 32));
                Assert.AreEqual(ef!.FrameIndex, af.FrameIndex); Assert.AreEqual(PixelFormat.Rgba16161616, af.Info.Format);
                for (int y = 0; y < 48; y++) CollectionAssert.AreEqual(ef.Pixmap.Span.Slice(y * 512, 512).ToArray(), dst.AsSpan(y * 544, 512).ToArray());
                frames++;
            }
            Assert.AreEqual(8, frames);
        }
    }
    /// <summary>驗證 AVIS 透明動畫與多幀 JXL 動畫透過 TryReadNextFramePixmapInto 直寫 Bgra8888 與 Reset 重播完全一致。</summary>
    [TestMethod]
    public void Given_AnimatedAvisAndJxl_When_ReadingFramesIntoBgra8888_Then_MatchesSwappedRgbaAndReplaysOnReset()
    {
        Av1CodecBootstrap.Register(); JxlCodecBootstrap.Register();
        byte[] avis = File.ReadAllBytes(AnimPath("aom_inter_alpha.avif"));
        byte[] jxlAnim = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Jxl", "anim_3frames.jxl"));
        foreach (byte[] blob in new[] { avis, jxlAnim })
        {
            Assert.IsTrue(ImageCodec.TryOpenAnimation(blob, out IAnimatedImageDecoder? dExp, out _) && dExp is not null);
            Assert.IsTrue(ImageCodec.TryOpenAnimation(blob, out IAnimatedImageDecoder? dAct, out _) && dAct is not null);
            using (dExp) using (dAct)
            {
                byte[] bgra = new byte[dAct!.Width * dAct.Height * 4]; int cnt = 0;
                while (dExp!.TryReadNextFrame(out ImageFrame ef)) { Assert.IsTrue(dAct.TryReadNextFramePixmapInto(bgra, out _, out int ms, PixelFormat.Bgra8888)); Assert.AreEqual(ef.DelayMs, ms); Assert.AreEqual(ef.Image.Pixels[2], bgra[0]); Assert.AreEqual(ef.Image.Pixels[0], bgra[2]); cnt++; }
                Assert.IsTrue(cnt >= 2); dAct.Reset(); Assert.IsTrue(dAct.TryReadNextFramePixmapInto(bgra, out _, out _, PixelFormat.Bgra8888));
            }
        }
    }
}
