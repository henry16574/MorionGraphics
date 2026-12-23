using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Tests;

/// <summary>驗證 SkSL SIMD SoA 批次 VM（AVX-512F 16-wide / AVX2 8-wide / Vector128 4-wide）與標量直譯路徑之精度、分支分歧回退與低 GC 配置。</summary>
[TestClass]
public sealed class SkslSoaBatchVmTests
{
    private static int MaxChannelDiff(byte[] a, byte[] b)
    {
        int maxDiff = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > maxDiff) maxDiff = d;
        }
        return maxDiff;
    }

    private static byte[] RenderScalarReference(RuntimeShader shader, int width, int height)
    {
        byte[] dst = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Color c = shader.Sample(x + 0.5f, y + 0.5f).Clamp01().ToColor();
                int o = ((y * width) + x) * 4;
                dst[o] = c.R; dst[o + 1] = c.G; dst[o + 2] = c.B; dst[o + 3] = c.A;
            }
        }
        return dst;
    }

    /// <summary>驗證包含 uniform、旋轉 UV、固定迴圈、sin 與條件分支的 SkSL 經 SoA 批次渲染後與逐像素 Sample 高度一致。</summary>
    [TestMethod]
    public void Given_LoopSinAndUniformBranchSksl_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 65, h = 19;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 n = coord / u_res;
                float2 uv = float2((0.866 * n.x) - (0.5 * n.y), (0.5 * n.x) + (0.866 * n.y));
                float bands = 0.0;
                for (int i = 0; i < 3; i++) {
                    bands += 0.25 * sin((uv.x + float(i) * 0.2) * 8.0);
                }
                if (uv.y > 0.35) {
                    return half4(clamp(uv.x, 0.0, 1.0), clamp(0.45 + bands, 0.0, 1.0), 0.92, 1.0);
                }
                return half4(clamp(0.5 + bands, 0.0, 1.0), 0.35, 0.85, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 1);
    }

    /// <summary>驗證高分歧棋盤格條件分支觸發 SoA 批次分歧回退與自適應列防護後仍維持完全精確結果。</summary>
    [TestMethod]
    public void Given_CheckerboardDivergentBranches_When_RenderedToImage_Then_MatchesScalarExactly()
    {
        // Arrange
        const int w = 48, h = 12;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            half4 main(float2 coord) {
                if (mod(coord.x, 2.0) > 1.0) {
                    return half4(0.9, 0.2, 0.1, 1.0);
                }
                return half4(0.1, 0.4, 0.9, 0.5);
            }
            """);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(actual.HasNonOpaqueAlpha);
        Assert.AreEqual(0, MaxChannelDiff(expected, actual.RgbaPixels));
    }

    /// <summary>驗證超越函數（cos/exp/log/pow/sqrt）與向量幾何函式（dot/cross/normalize/reflect/smoothstep）在 SoA 批次下與標量一致。</summary>
    [TestMethod]
    public void Given_TranscendentalAndVectorBuiltinsSksl_When_RenderedToImage_Then_MatchesScalarWithinTolerance()
    {
        // Arrange
        const int w = 33, h = 17;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                float r = smoothstep(0.0, 1.0, 0.5 + 0.5 * cos(uv.x * 6.0)) * exp(-uv.y * 0.5);
                float g = clamp(log(1.0 + uv.x * 2.0) * pow(max(uv.y, 0.05), 0.7), 0.0, 1.0);
                float3 n = normalize(float3(uv.x - 0.5, uv.y - 0.5, 1.0));
                float3 refl = reflect(float3(0.0, 0.0, -1.0), n);
                float3 cr = cross(n, float3(0.0, 1.0, 0.0));
                float b = clamp(abs(dot(refl, cr)) + 0.1 * sqrt(uv.x + uv.y), 0.0, 1.0);
                return half4(r, g, b, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 2);
    }

    /// <summary>驗證含子著色器 child.eval 與非單位 LocalMatrix 的 SkSL 在 SoA 批次模式下正確套用逆變換與取樣。</summary>
    [TestMethod]
    public void Given_ChildShaderAndLocalMatrix_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 35, h = 10;
        Shader child = Shader.CreateLinearGradient(new PointF(0f, 0f), new PointF(32f, 0f), [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))]);
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform shader u_child;
            half4 main(float2 coord) {
                half4 s = u_child.eval(coord);
                return half4(s.r, s.g, s.b, s.a);
            }
            """, Transform2D.CreateTranslation(3f, 2f)).SetChild("u_child", child);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 1);
    }

    /// <summary>驗證無效或除數為零的運算（SafeDiv/SafeMod）在 SoA 批次下安全輸出零而不產生 NaN 或崩潰。</summary>
    [TestMethod]
    public void Given_ZeroDivisorSksl_When_RenderedToImage_Then_SafelyReturnsZeroChannels()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            half4 main(float2 coord) {
                float z = 0.0;
                float a = coord.x / z;
                float b = mod(coord.y, z);
                return half4(a, b, 0.5, 1.0);
            }
            """);

        // Act
        RgbaImage img = shader.RenderToImage(20, 4);

        // Assert
        Assert.AreEqual(0, img.RgbaPixels[0]);
        Assert.AreEqual(0, img.RgbaPixels[1]);
        Assert.AreEqual(128, img.RgbaPixels[2]);
        Assert.AreEqual(255, img.RgbaPixels[3]);
    }

    /// <summary>驗證多種奇數寬度（1/3/7/15/17/31/33）均能正確執行 SIMD 批次與標量尾端。</summary>
    [TestMethod]
    public void Given_OddWidths_When_RenderedToImage_Then_MatchesScalarForAllTailSizes()
    {
        // Arrange
        int[] widths = [1, 3, 7, 15, 17, 31, 33];
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            half4 main(float2 coord) {
                return half4(clamp(coord.x / 40.0, 0.0, 1.0), clamp(coord.y / 8.0, 0.0, 1.0), 0.25, 1.0);
            }
            """);

        // Act
        int worstDiff = 0;
        foreach (int w in widths)
        {
            byte[] expected = RenderScalarReference(shader, w, 4);
            RgbaImage actual = shader.RenderToImage(w, 4);
            worstDiff = Math.Max(worstDiff, MaxChannelDiff(expected, actual.RgbaPixels));
        }

        // Assert
        Assert.IsTrue(worstDiff <= 1);
    }

    /// <summary>驗證無效的 SkSL 原始碼在 TryCompileSksl 時應回傳 false 且不拋出例外（反面測試）。</summary>
    [TestMethod]
    public void Given_EmptySkslSource_When_TryCompileSksl_Then_ReturnsFalseWithError()
    {
        // Arrange
        const string emptySource = "   ";

        // Act
        bool ok = RuntimeShader.TryCompileSksl(emptySource, out RuntimeShader? shader, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(shader);
        Assert.IsNotNull(error);
    }
}
