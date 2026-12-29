using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ChartsCoreAndContractsTests
{
    /// <summary>驗證標準座標視界黃金樣本通過語意契約檢查。</summary>
    [TestMethod]
    public void Given_GoldenAxisLimits_When_Validated_Then_ReturnsTrue()
    {
        // Arrange
        AxisLimits limits = ChartContractGoldenSamples.StandardLimits;

        // Act
        bool valid = limits.IsValidSemanticContract(out string? violation);

        // Assert
        Assert.IsTrue(valid);
        Assert.IsNull(violation);
    }

    /// <summary>驗證反轉或 NaN 之 AxisLimits 拒絕通過語意契約檢查。</summary>
    [TestMethod]
    public void Given_InvalidAxisLimits_When_Validated_Then_ReturnsFalse()
    {
        // Arrange
        var invalid = new AxisLimits(10.0, 2.0, double.NaN, 5.0);

        // Act
        bool valid = invalid.IsValidSemanticContract(out string? violation);

        // Assert
        Assert.IsFalse(valid);
        Assert.IsNotNull(violation);
    }

    /// <summary>驗證黃金 OHLC 與不合法高低價 OHLC 之語意契約。</summary>
    [TestMethod]
    public void Given_ValidAndInvalidOhlcBars_When_Validated_Then_ReflectsContract()
    {
        // Arrange
        OhlcBar good = ChartContractGoldenSamples.BullishOhlcBar;
        var bad = new OhlcBar(1.0, 100.0, 95.0, 90.0, 98.0, 0.5);

        // Act
        bool goodOk = good.IsValidSemanticContract(out _);
        bool badOk = bad.IsValidSemanticContract(out string? badViolation);

        // Assert
        Assert.IsTrue(goodOk);
        Assert.IsFalse(badOk);
        Assert.IsNotNull(badViolation);
    }

    /// <summary>驗證全部 8 種連續感知色帶於 [0, 1] 皆輸出不透明且可區分之色彩。</summary>
    [TestMethod]
    [DataRow(ColormapKind.Viridis)]
    [DataRow(ColormapKind.Plasma)]
    [DataRow(ColormapKind.Inferno)]
    [DataRow(ColormapKind.Turbo)]
    [DataRow(ColormapKind.Coolwarm)]
    [DataRow(ColormapKind.Grayscale)]
    [DataRow(ColormapKind.Magma)]
    [DataRow(ColormapKind.Cividis)]
    public void Given_AllEightColormaps_When_SampledAtEndpoints_Then_ReturnsOpaqueDistinctColors(ColormapKind colormap)
    {
        // Arrange
        double tLow = 0.0;
        double tHigh = 1.0;

        // Act
        Color c0 = ChartPalettes.SampleColormap(colormap, tLow);
        Color c1 = ChartPalettes.SampleColormap(colormap, tHigh);

        // Assert
        Assert.AreEqual(255, c0.A);
        Assert.AreEqual(255, c1.A);
        Assert.AreNotEqual(c0, c1);
    }

    /// <summary>驗證透明玻璃卡片樣式設定保留 TransparentBackground 與 ShowFrame 旗標。</summary>
    [TestMethod]
    public void Given_ObsidianDarkStyle_When_WithTransparentCard_Then_SetsTransparentFlags()
    {
        // Arrange
        PlotStyleColors baseStyle = PlotStyleResolver.Resolve(PlotThemeKind.ObsidianDark);

        // Act
        PlotStyleColors cardStyle = baseStyle.WithTransparentCard(showFrame: false);

        // Assert
        Assert.IsTrue(cardStyle.TransparentBackground);
        Assert.IsFalse(cardStyle.ShowFrame);
        Assert.AreEqual(6, new[]
        {
            ChartPalettes.VistaAero, ChartPalettes.ObsidianDark, ChartPalettes.PublicationLight,
            ChartPalettes.Scientific, ChartPalettes.Pastel, ChartPalettes.OkabeItoColorblind
        }.Length);
    }

    /// <summary>驗證線性與 Log10 座標系統雙向轉換精度與 NaN 安全保護。</summary>
    [TestMethod]
    public void Given_Log10CoordinateSystem_When_RoundTripped_Then_PreservesPositiveData()
    {
        // Arrange
        var rect = new RectF(50f, 20f, 400f, 300f);
        var coords = new CoordinateSystem(rect, new AxisLimits(1.0, 1000.0, 0.1, 100.0), AxisScaleKind.Log10, AxisScaleKind.Log10);

        // Act
        float px = coords.GetPixelX(100.0);
        float py = coords.GetPixelY(1.0);
        double backX = coords.GetDataX(px);
        double backY = coords.GetDataY(py);

        // Assert
        Assert.AreEqual(100.0, backX, 0.5);
        Assert.AreEqual(1.0, backY, 0.05);
        Assert.IsTrue(float.IsFinite(coords.GetPixelX(double.NaN)));
    }

    /// <summary>驗證雙軸聯動與解除聯動 BFS 傳播正確性。</summary>
    [TestMethod]
    public void Given_ThreeChainedAxisManagers_When_LinkedAndUnlinked_Then_PropagatesLimitsCorrectly()
    {
        // Arrange
        var a = new AxisManager();
        var b = new AxisManager();
        var c = new AxisManager();
        a.LinkX(b);
        b.LinkX(c);

        // Act
        a.SetLimitsX(10.0, 50.0);
        double cMaxLinked = c.Bottom.Max;
        b.UnlinkX(c);
        a.SetLimitsX(0.0, 100.0);

        // Assert
        Assert.AreEqual(50.0, cMaxLinked, 1e-9);
        Assert.AreEqual(100.0, b.Bottom.Max, 1e-9);
        Assert.AreEqual(50.0, c.Bottom.Max, 1e-9);
    }

    /// <summary>驗證統計工具（Histogram、BoxSummary、KDE、SquarifiedTreemap）輸出決定性且面積覆蓋完整。</summary>
    [TestMethod]
    public void Given_DeterministicSamples_When_ComputingStatistics_Then_ProducesValidSummaries()
    {
        // Arrange
        double[] samples = [1, 2, 3, 4, 5, 6, 7, 8, 9, 100];
        double[] weights = [50, 30, 15, 5];
        var bounds = new RectF(0f, 0f, 400f, 200f);

        // Act
        (double[] centers, double[] counts, double bw) = ChartDataGen.ComputeHistogram(samples, binCount: 5);
        BoxSummary box = ChartDataGen.ComputeBoxSummary(samples);
        (double[] pos, double[] dens) = ChartDataGen.ComputeGaussianKde(samples, sampleCount: 32);
        TreemapLayoutRect[] treemap = ChartDataGen.ComputeSquarifiedTreemap(weights, bounds);

        // Assert
        Assert.AreEqual(5, centers.Length);
        Assert.AreEqual(5, counts.Length);
        Assert.IsTrue(bw > 0.0);
        Assert.IsTrue(box.IsValid);
        Assert.AreEqual(1, box.Outliers.Length);
        Assert.AreEqual(32, pos.Length);
        Assert.AreEqual(32, dens.Length);
        Assert.AreEqual(4, treemap.Length);
        float totalArea = 0f;
        for (int i = 0; i < treemap.Length; i++) totalArea += treemap[i].Bounds.Width * treemap[i].Bounds.Height;
        Assert.AreEqual(bounds.Width * bounds.Height, totalArea, 2f);
    }
}
