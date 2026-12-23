using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

[TestClass]
public class RadialGradientSimdBlendTests
{
    private const int Size = 96;

    private static byte[] CreateOpaqueBuffer(byte r, byte g, byte b)
    {
        byte[] buf = new byte[Size * Size * 4];
        for (int i = 0; i < buf.Length; i += 4) { buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = 255; }
        return buf;
    }

    /// <summary>驗證半透明純色徑向漸層覆蓋於不透明黑底時，圓心附近（SIMD 內部區段）每個像素皆為精確的 50% 混合值且 Alpha 維持 255。</summary>
    [TestMethod]
    public void Given_HalfTransparentWhiteGradientOverBlack_When_FilledRadial_Then_InteriorPixelsBlendTo128()
    {
        // Arrange
        byte[] buf = CreateOpaqueBuffer(0, 0, 0);
        GradientStop[] stops = [new(0f, new Color(255, 255, 255, 128)), new(1f, new Color(255, 255, 255, 128))];
        var bounds = new RectF(8f, 8f, 80f, 80f);

        // Act
        SoftwareGraphicsRasterizer.FillRadialGradient(buf, Size, Size, bounds, 0f, new PointF(0.5f, 0.5f), 0.5f, stops, 1f, new RectF(0f, 0f, Size, Size));

        // Assert
        for (int y = 40; y <= 56; y++)
        {
            for (int x = 40; x <= 56; x++)
            {
                int o = ((y * Size) + x) * 4;
                Assert.AreEqual(128, buf[o], $"R @({x},{y})");
                Assert.AreEqual(128, buf[o + 1], $"G @({x},{y})");
                Assert.AreEqual(128, buf[o + 2], $"B @({x},{y})");
                Assert.AreEqual(255, buf[o + 3], $"A @({x},{y})");
            }
        }
    }

    /// <summary>驗證不透明紅到藍徑向漸層沿水平半徑單調由紅轉藍（驗證 SIMD 距離與色表索引通道順序）。</summary>
    [TestMethod]
    public void Given_OpaqueRedToBlueGradient_When_FilledRadial_Then_ColorsMoveMonotonicallyFromRedToBlue()
    {
        // Arrange
        byte[] buf = CreateOpaqueBuffer(0, 0, 0);
        GradientStop[] stops = [new(0f, new Color(255, 0, 0, 255)), new(1f, new Color(0, 0, 255, 255))];
        var bounds = new RectF(8f, 8f, 80f, 80f);

        // Act
        SoftwareGraphicsRasterizer.FillRadialGradient(buf, Size, Size, bounds, 0f, new PointF(0.5f, 0.5f), 0.5f, stops, 1f, new RectF(0f, 0f, Size, Size));

        // Assert
        int rowY = 48;
        int prevR = 256;
        for (int x = 48; x < 80; x++)
        {
            int o = ((rowY * Size) + x) * 4;
            Assert.IsTrue(buf[o] <= prevR, $"R must not increase at x={x}");
            Assert.AreEqual(0, buf[o + 1]);
            Assert.AreEqual(255, buf[o] + buf[o + 2], 2, $"R+B should stay near 255 at x={x}");
            prevR = buf[o];
        }
        Assert.IsTrue(buf[((rowY * Size) + 48) * 4] > 240);
        Assert.IsTrue(buf[((rowY * Size) + 79) * 4 + 2] > 150);
    }
}