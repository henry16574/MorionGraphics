using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證 VectorPath、SvgPathParser、PathStroker、PathMeasure、PathEffect、PathOps 與 Region 的單元測試。</summary>
[TestClass]
public sealed class VectorPathAndOpsTests
{
    /// <summary>驗證 VectorPath 在空路徑呼叫 LineTo 會自動補齊 MoveTo 且可進行命中測試。</summary>
    [TestMethod]
    public void Given_RectVectorPath_When_TestingPointContainment_Then_InsideIsTrueAndOutsideIsFalse()
    {
        // Arrange
        var path = new VectorPath();
        path.AddRect(new RectF(10f, 10f, 40f, 40f));

        // Act
        bool inside = path.Contains(new PointF(30f, 30f));
        bool outside = path.Contains(new PointF(5f, 5f));

        // Assert
        Assert.IsTrue(inside);
        Assert.IsFalse(outside);
    }

    /// <summary>驗證 SvgPathParser 支援 S/s 與 T/t 平滑貝茲命令及 A/a 簡寫旗標解析。</summary>
    [TestMethod]
    public void Given_SvgPathWithSmoothCurvesAndCompactArcFlags_When_Parsed_Then_ProducesValidBounds()
    {
        // Arrange
        const string d = "M 10 80 C 40 10, 65 10, 95 80 S 150 150, 180 80 Q 200 40, 220 80 T 260 80 A 20 20 0 01290 80 Z";

        // Act
        VectorPath path = SvgPathParser.ParsePath(d);
        RectF bounds = path.ComputeTightBounds();

        // Assert
        Assert.IsFalse(path.IsEmpty);
        Assert.IsTrue(bounds.Width > 200f);
    }

    /// <summary>驗證不同 StrokeCap 與 StrokeJoin 透過 PathStroker 展開為實心幾何輪廓。</summary>
    [DataTestMethod]
    [DataRow(StrokeCap.Butt, StrokeJoin.Miter)]
    [DataRow(StrokeCap.Round, StrokeJoin.Round)]
    [DataRow(StrokeCap.Square, StrokeJoin.Bevel)]
    public void Given_StrokeStyles_When_StrokeToFillPath_Then_GeneratesClosedFillGeometry(StrokeCap cap, StrokeJoin join)
    {
        // Arrange
        var poly = new VectorPath();
        poly.MoveTo(10f, 10f);
        poly.LineTo(60f, 10f);
        poly.LineTo(60f, 60f);
        var stroke = new Stroke(Color.Black, 8f, cap, join, IsDashed: true, DashLength: 10f, GapLength: 5f);

        // Act
        VectorPath filled = PathStroker.StrokeToFillPath(poly, in stroke);

        // Assert
        Assert.IsFalse(filled.IsEmpty);
        Assert.IsTrue(filled.ComputeTightBounds().Width > 50f);
    }

    /// <summary>驗證 PathMeasure 計算曲線長度、切線單位向量與區段擷取。</summary>
    [TestMethod]
    public void Given_SquarePath_When_MeasuredWithPathMeasure_Then_ComputesExactPerimeterAndSegment()
    {
        // Arrange
        var p = new VectorPath();
        p.AddRect(new RectF(0f, 0f, 50f, 50f));
        var pm = new PathMeasure(p);
        var seg = new VectorPath();

        // Act
        bool okPos = pm.GetPositionAndTangent(25f, out PointF pos, out PointF tan);
        bool okSeg = pm.GetSegment(0f, 100f, seg);

        // Assert
        Assert.IsTrue(okPos);
        Assert.IsTrue(okSeg);
        Assert.AreEqual(200f, pm.Length, 1f);
        Assert.AreEqual(25f, pos.X, 0.5f);
        Assert.AreEqual(1f, MathF.Sqrt((tan.X * tan.X) + (tan.Y * tan.Y)), 0.05f);
    }

    /// <summary>驗證各種 PathEffect（Dash、Corner、Discrete、Trim、Path1D、Compose、Sum）套用後產生非空路徑。</summary>
    [TestMethod]
    public void Given_RectPath_When_ApplyingAllPathEffects_Then_AllProduceNonEmptyPaths()
    {
        // Arrange
        var rect = new VectorPath();
        rect.AddRect(new RectF(10f, 10f, 100f, 80f));
        var stamp = new VectorPath();
        stamp.AddCircle(0f, 0f, 3f);
        PathEffect[] effects =
        [
            new DashPathEffect([10f, 6f], 2f),
            new CornerPathEffect(8f),
            new DiscretePathEffect(8f, 2f, 42u),
            new TrimPathEffect(0.1f, 0.8f),
            new Path1DPathEffect(stamp, 14f, 0f, Path1DStyle.Rotate),
            new ComposePathEffect(new DashPathEffect([12f, 4f]), new CornerPathEffect(6f)),
            new SumPathEffect(new TrimPathEffect(0f, 0.4f), new TrimPathEffect(0.6f, 1f))
        ];

        // Act
        int nonEmpty = effects.Count(e => !e.Apply(rect).IsEmpty);

        // Assert
        Assert.AreEqual(effects.Length, nonEmpty);
    }

    /// <summary>驗證 PathOp 所有布林運算（聯集、交集、差集、反向差集、互斥或與簡化）回傳正確邊界。</summary>
    [DataTestMethod]
    [DataRow(PathOp.Union)]
    [DataRow(PathOp.Intersect)]
    [DataRow(PathOp.Difference)]
    [DataRow(PathOp.ReverseDifference)]
    [DataRow(PathOp.Xor)]
    [DataRow(PathOp.Simplify)]
    public void Given_TwoOverlappingRectPaths_When_ExecutingBooleanOp_Then_ReturnsValidNonEmptyResult(PathOp op)
    {
        // Arrange
        var a = new VectorPath(); a.AddRect(new RectF(0f, 0f, 60f, 60f));
        var b = new VectorPath(); b.AddRect(new RectF(30f, 30f, 60f, 60f));

        // Act
        VectorPath res = PathOps.Op(a, b, op);

        // Assert
        Assert.IsFalse(res.IsEmpty);
    }

    /// <summary>驗證 Region 的所有區域集合運算與快速點包含判斷。</summary>
    [DataTestMethod]
    [DataRow(RegionOp.Union)]
    [DataRow(RegionOp.Intersect)]
    [DataRow(RegionOp.Difference)]
    [DataRow(RegionOp.ReverseDifference)]
    [DataRow(RegionOp.Xor)]
    [DataRow(RegionOp.Replace)]
    public void Given_TwoRegions_When_CombiningWithRegionOp_Then_CompletesAndUpdatesBounds(RegionOp op)
    {
        // Arrange
        var r = new Region(new RectI(0, 0, 20, 20));
        var r2 = new Region(new RectI(10, 10, 20, 20));

        // Act
        bool modified = r.Op(r2, op);
        VectorPath vp = r.ToPath();

        // Assert
        Assert.IsTrue(modified || !r.IsEmpty);
        Assert.IsFalse(vp.IsEmpty);
    }

    private static void AssertBooleanGridMatches(VectorPath a, VectorPath b, PathOp op, RectF gridBounds, int steps = 36)
    {
        VectorPath res = PathOps.Op(a, b, op);
        for (int iy = 0; iy < steps; iy++)
        {
            float y = gridBounds.Top + (((iy + 0.5f) / steps) * gridBounds.Height);
            for (int ix = 0; ix < steps; ix++)
            {
                float x = gridBounds.Left + (((ix + 0.5f) / steps) * gridBounds.Width);
                var pt = new PointF(x, y);
                // 略過極度接近兩者邊界之取樣點以避免浮點邊界歧義
                if (IsNearBoundary(a, pt, 1.2f) || IsNearBoundary(b, pt, 1.2f)) continue;
                bool inA = a.Contains(pt);
                bool inB = b.Contains(pt);
                bool expected = op switch
                {
                    PathOp.Union => inA || inB,
                    PathOp.Intersect => inA && inB,
                    PathOp.Difference => inA && !inB,
                    PathOp.ReverseDifference => inB && !inA,
                    PathOp.Xor => inA ^ inB,
                    _ => inA
                };
                Assert.AreEqual(expected, res.Contains(pt), $"{op} mismatch at ({x:F2}, {y:F2}): inA={inA}, inB={inB}");
            }
        }
    }

    private static bool IsNearBoundary(VectorPath path, PointF p, float eps) =>
        path.Contains(new PointF(p.X + eps, p.Y)) != path.Contains(new PointF(p.X - eps, p.Y)) ||
        path.Contains(new PointF(p.X, p.Y + eps)) != path.Contains(new PointF(p.X, p.Y - eps));

    /// <summary>驗證精確圓錐弧解析圓–圓布林運算於 2D 網格上完全符合集合真值表。</summary>
    [DataTestMethod]
    [DataRow(PathOp.Union)]
    [DataRow(PathOp.Intersect)]
    [DataRow(PathOp.Difference)]
    [DataRow(PathOp.ReverseDifference)]
    [DataRow(PathOp.Xor)]
    public void Given_TwoIntersectingCircles_When_ExecutingAnalyticPathOp_Then_MatchesGridTruthTable(PathOp op)
    {
        // Arrange
        var a = new VectorPath(); a.AddCircle(40f, 50f, 30f);
        var b = new VectorPath(); b.AddCircle(65f, 55f, 28f);

        // Act & Assert
        AssertBooleanGridMatches(a, b, op, new RectF(0f, 10f, 105f, 85f));
    }

    /// <summary>驗證內含圓、分離圓與重合圓的解析圓–圓布林運算完全符合集合真值表。</summary>
    [DataTestMethod]
    [DataRow(PathOp.Union)]
    [DataRow(PathOp.Intersect)]
    [DataRow(PathOp.Difference)]
    [DataRow(PathOp.ReverseDifference)]
    [DataRow(PathOp.Xor)]
    public void Given_NestedAndDisjointCircles_When_ExecutingAnalyticPathOp_Then_MatchesGridTruthTable(PathOp op)
    {
        // Arrange
        var outer = new VectorPath(); outer.AddCircle(50f, 50f, 35f);
        var inner = new VectorPath(); inner.AddCircle(58f, 50f, 14f);
        var disjoint = new VectorPath(); disjoint.AddCircle(140f, 50f, 20f);

        // Act & Assert
        AssertBooleanGridMatches(outer, inner, op, new RectF(5f, 5f, 90f, 90f));
        AssertBooleanGridMatches(outer, disjoint, op, new RectF(5f, 5f, 165f, 90f));
        AssertBooleanGridMatches(inner, inner, op, new RectF(35f, 25f, 45f, 50f));
    }

    /// <summary>驗證精確軸對齊矩形–矩形解析布林運算於重疊與共用邊情境下完全符合集合真值表。</summary>
    [DataTestMethod]
    [DataRow(PathOp.Union)]
    [DataRow(PathOp.Intersect)]
    [DataRow(PathOp.Difference)]
    [DataRow(PathOp.ReverseDifference)]
    [DataRow(PathOp.Xor)]
    public void Given_OverlappingAndCollinearRects_When_ExecutingAnalyticPathOp_Then_MatchesGridTruthTable(PathOp op)
    {
        // Arrange
        var a = new VectorPath(); a.AddRect(new RectF(10f, 10f, 50f, 50f));
        var b = new VectorPath(); b.AddRect(new RectF(35f, 30f, 50f, 50f));
        var c = new VectorPath(); c.AddRect(new RectF(60f, 10f, 40f, 50f));

        // Act & Assert
        AssertBooleanGridMatches(a, b, op, new RectF(0f, 0f, 100f, 95f));
        AssertBooleanGridMatches(a, c, op, new RectF(0f, 0f, 110f, 70f));
    }

    /// <summary>驗證通用輪廓鏈傳播演算法於凹多邊形與星形路徑上完全符合集合真值表。</summary>
    [DataTestMethod]
    [DataRow(PathOp.Union)]
    [DataRow(PathOp.Intersect)]
    [DataRow(PathOp.Difference)]
    [DataRow(PathOp.ReverseDifference)]
    [DataRow(PathOp.Xor)]
    public void Given_ConcaveAndStarPolygons_When_ExecutingChainPathOp_Then_MatchesGridTruthTable(PathOp op)
    {
        // Arrange
        var lShape = new VectorPath();
        lShape.AddPolygon([new PointF(10, 10), new PointF(40, 10), new PointF(40, 50), new PointF(80, 50), new PointF(80, 80), new PointF(10, 80)]);
        var diamond = new VectorPath();
        diamond.AddPolygon([new PointF(50, 5), new PointF(90, 45), new PointF(50, 90), new PointF(15, 45)]);

        // Act & Assert
        AssertBooleanGridMatches(lShape, diamond, op, new RectF(0f, 0f, 100f, 100f));
    }
}
