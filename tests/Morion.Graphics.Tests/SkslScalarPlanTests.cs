using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Tests;

/// <summary>驗證標量化 SkSL SSA SIMD 編譯器、專用 SIMD Sin/Cos 精度、謂詞化分支、迴圈展開、旋轉矩陣、Uniform 重綁定與零 GC 配置。</summary>
[TestClass]
public sealed class SkslScalarPlanTests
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
                dst[o] = c.R;
                dst[o + 1] = c.G;
                dst[o + 2] = c.B;
                dst[o + 3] = c.A;
            }
        }
        return dst;
    }

    /// <summary>驗證專用 Vector128 Sin128 與 Cos128 在 [-100, 100] 範圍內與 MathF 誤差低於 2e-6。</summary>
    [TestMethod]
    public void Given_WideRangeAngles_When_ComputingSin128AndCos128_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        const int steps = 4000;
        float maxSinErr = 0f;
        float maxCosErr = 0f;

        // Act
        for (int i = 0; i < steps; i += 4)
        {
            float a0 = -100f + (200f * i / steps);
            float a1 = -100f + (200f * (i + 1) / steps);
            float a2 = -100f + (200f * (i + 2) / steps);
            float a3 = -100f + (200f * (i + 3) / steps);
            Vector128<float> vx = Vector128.Create(a0, a1, a2, a3);
            Vector128<float> vs = SkslSimdMath.Sin128(vx);
            Vector128<float> vc = SkslSimdMath.Cos128(vx);
            for (int k = 0; k < 4; k++)
            {
                float x = vx.GetElement(k);
                maxSinErr = MathF.Max(maxSinErr, MathF.Abs(vs.GetElement(k) - MathF.Sin(x)));
                maxCosErr = MathF.Max(maxCosErr, MathF.Abs(vc.GetElement(k) - MathF.Cos(x)));
            }
        }

        // Assert
        Assert.IsTrue(maxSinErr < 2e-6f, $"Sin128 maxErr={maxSinErr}");
        Assert.IsTrue(maxCosErr < 2e-6f, $"Cos128 maxErr={maxCosErr}");
    }

    /// <summary>驗證專用 AVX2 Sin256 與 Cos256 在支援 AVX2+FMA 平台下與 MathF 誤差低於 2e-6。</summary>
    [TestMethod]
    public void Given_WideRangeAngles_When_ComputingSin256AndCos256_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        if (!Avx2.IsSupported || !Fma.IsSupported) Assert.Inconclusive("AVX2 + FMA not supported on this CPU.");
        const int steps = 4000;
        float maxSinErr = 0f;
        float maxCosErr = 0f;

        // Act
        Span<float> vals = stackalloc float[8];
        for (int i = 0; i < steps; i += 8)
        {
            for (int k = 0; k < 8; k++) vals[k] = -100f + (200f * (i + k) / steps);
            Vector256<float> vx = Vector256.Create<float>(vals);
            Vector256<float> vs = SkslSimdMath.Sin256(vx);
            Vector256<float> vc = SkslSimdMath.Cos256(vx);
            for (int k = 0; k < 8; k++)
            {
                float x = vals[k];
                maxSinErr = MathF.Max(maxSinErr, MathF.Abs(vs.GetElement(k) - MathF.Sin(x)));
                maxCosErr = MathF.Max(maxCosErr, MathF.Abs(vc.GetElement(k) - MathF.Cos(x)));
            }
        }

        // Assert
        Assert.IsTrue(maxSinErr < 2e-6f, $"Sin256 maxErr={maxSinErr}");
        Assert.IsTrue(maxCosErr < 2e-6f, $"Cos256 maxErr={maxCosErr}");
    }

    /// <summary>驗證專用 AVX-512F Sin512 與 Cos512 在支援 AVX-512F 平台下與 MathF 誤差低於 2e-6。</summary>
    [TestMethod]
    public void Given_WideRangeAngles_When_ComputingSin512AndCos512_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        if (!Avx512F.IsSupported) Assert.Inconclusive("AVX-512F not supported on this CPU.");
        const int steps = 4000;
        float maxSinErr = 0f;
        float maxCosErr = 0f;

        // Act
        Span<float> vals = stackalloc float[16];
        for (int i = 0; i < steps; i += 16)
        {
            for (int k = 0; k < 16; k++) vals[k] = -100f + (200f * (i + k) / steps);
            Vector512<float> vx = Vector512.Create<float>(vals);
            Vector512<float> vs = SkslSimdMath.Sin512(vx);
            Vector512<float> vc = SkslSimdMath.Cos512(vx);
            for (int k = 0; k < 16; k++)
            {
                float x = vals[k];
                maxSinErr = MathF.Max(maxSinErr, MathF.Abs(vs.GetElement(k) - MathF.Sin(x)));
                maxCosErr = MathF.Max(maxCosErr, MathF.Abs(vc.GetElement(k) - MathF.Cos(x)));
            }
        }

        // Assert
        Assert.IsTrue(maxSinErr < 2e-6f, $"Sin512 maxErr={maxSinErr}");
        Assert.IsTrue(maxCosErr < 2e-6f, $"Cos512 maxErr={maxCosErr}");
    }

    /// <summary>驗證巢狀謂詞化 if/else、區域變數修改、邏輯運算子與提早 return 與標量參考完全一致。</summary>
    [TestMethod]
    public void Given_NestedPredicatedBranchesAndEarlyReturns_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 53, h = 29;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                float acc = 0.2;
                if (uv.x > 0.25 && uv.y < 0.75) {
                    acc += 0.3;
                    if (uv.x + uv.y > 0.9) {
                        return half4(acc, uv.x, uv.y, 1.0);
                    }
                    acc *= 1.5;
                } else {
                    acc = uv.y > 0.5 ? 0.8 : 0.1;
                }
                if (uv.x < 0.1 || uv.y > 0.9) {
                    return half4(0.9, 0.1, acc, 0.6);
                }
                return half4(acc, 0.5, 1.0 - acc, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(actual.HasNonOpaqueAlpha);
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 1);
    }

    /// <summary>驗證僅在條件分支內 return（未涵蓋所有路徑）時，未 return 像素回傳全透明且與標量一致。</summary>
    [TestMethod]
    public void Given_PartialConditionalReturn_When_RenderedToImage_Then_UnreturnedLanesAreTransparent()
    {
        // Arrange
        const int w = 36, h = 10;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            half4 main(float2 coord) {
                if (coord.x > 18.0) {
                    return half4(0.8, 0.4, 0.2, 1.0);
                }
            }
            """);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(actual.HasNonOpaqueAlpha);
        Assert.AreEqual(0, MaxChannelDiff(expected, actual.RgbaPixels));
    }

    /// <summary>驗證遞減與非單位步長固定 for 迴圈展開及非固定邊界動態迴圈回退皆與標量一致。</summary>
    [TestMethod]
    public void Given_DecrementStepLoopAndDynamicLoopFallback_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 37, h = 11;
        RuntimeShader unrolled = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                float sum = 0.0;
                for (int i = 6; i > 0; i -= 2) {
                    sum += 0.1 * sin(uv.x * float(i) + uv.y);
                }
                return half4(clamp(0.5 + sum, 0.0, 1.0), uv.y, 0.4, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h);
        RuntimeShader dynamicLoop = RuntimeShader.CompileSksl("""
            uniform float u_iters;
            half4 main(float2 coord) {
                float acc = 0.0;
                float k = 0.0;
                while (k < u_iters) {
                    acc += 0.15;
                    k += 1.0;
                }
                return half4(clamp(acc, 0.0, 1.0), 0.2, 0.7, 1.0);
            }
            """).SetUniform("u_iters", 4f);
        byte[] expUnrolled = RenderScalarReference(unrolled, w, h);
        byte[] expDynamic = RenderScalarReference(dynamicLoop, w, h);

        // Act
        RgbaImage actUnrolled = unrolled.RenderToImage(w, h);
        RgbaImage actDynamic = dynamicLoop.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expUnrolled, actUnrolled.RgbaPixels) <= 1);
        Assert.IsTrue(MaxChannelDiff(expDynamic, actDynamic.RgbaPixels) <= 1);
    }

    /// <summary>驗證重新設定 Uniform（含除數變更與歸零）會正確失效快取並重新特化輸出。</summary>
    [TestMethod]
    public void Given_ReboundUniformValues_When_RenderedRepeatedly_Then_UpdatesOutputAndHandlesZeroDivisor()
    {
        // Arrange
        const int w = 32, h = 8;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            uniform float u_gain;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                return half4(clamp(uv.x * u_gain, 0.0, 1.0), clamp(uv.y, 0.0, 1.0), 0.5, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h).SetUniform("u_gain", 1.0f);
        _ = shader.RenderToImage(w, h);

        // Act
        shader.SetUniform("u_res", 0f, (float)h).SetUniform("u_gain", 2.0f);
        byte[] expected = RenderScalarReference(shader, w, h);
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.AreEqual(0, MaxChannelDiff(expected, actual.RgbaPixels));
    }

    /// <summary>驗證旋轉 LocalMatrix 下 RowCode 不會錯誤跨 X 軸快取，輸出與標量參考完全一致。</summary>
    [TestMethod]
    public void Given_RotatedLocalMatrix_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 49, h = 23;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 n = coord / u_res;
                float s = sin(n.y * 6.0) * 0.5 + 0.5;
                return half4(clamp(n.x, 0.0, 1.0), s, clamp(n.y, 0.0, 1.0), 1.0);
            }
            """, Transform2D.CreateRotationDegrees(25f)).SetUniform("u_res", (float)w, (float)h);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 1);
    }

    /// <summary>驗證條件分支內呼叫 child.eval 時安全退回 Bytecode 路徑且結果與標量一致。</summary>
    [TestMethod]
    public void Given_ChildEvalInsideConditionalBranch_When_RenderedToImage_Then_MatchesScalarReference()
    {
        // Arrange
        const int w = 36, h = 12;
        Shader child = Shader.CreateLinearGradient(
            new PointF(0f, 0f), new PointF(36f, 0f),
            [new(0f, Color.Rgb(255, 64, 0)), new(1f, Color.Rgb(0, 128, 255))]);
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform shader u_child;
            half4 main(float2 coord) {
                if (coord.x > 12.0) {
                    return u_child.eval(coord);
                }
                return half4(0.1, 0.2, 0.3, 1.0);
            }
            """).SetChild("u_child", child);
        byte[] expected = RenderScalarReference(shader, w, h);

        // Act
        RgbaImage actual = shader.RenderToImage(w, h);

        // Assert
        Assert.IsTrue(MaxChannelDiff(expected, actual.RgbaPixels) <= 1);
    }

    /// <summary>驗證開啟影像內多執行緒模式時，條帶平行渲染輸出與單執行緒渲染位元組完全一致。</summary>
    [TestMethod]
    public void Given_IntraImageMultiThreadingEnabled_When_RenderedInto_Then_MatchesSingleThreadedExactly()
    {
        // Arrange
        const int w = 128, h = 64;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 n = coord / u_res;
                float2 uv = float2((0.866 * n.x) - (0.5 * n.y), (0.5 * n.x) + (0.866 * n.y));
                float b = 0.25 * sin(uv.x * 8.0) + 0.25 * cos(uv.y * 6.0);
                if (uv.y > 0.35) return half4(clamp(uv.x, 0.0, 1.0), clamp(0.45 + b, 0.0, 1.0), 0.92, 1.0);
                return half4(clamp(0.5 + b, 0.0, 1.0), 0.35, 0.85, 1.0);
            }
            """).SetUniform("u_res", (float)w, (float)h);
        byte[] singleBuf = new byte[w * h * 4];
        byte[] parallelBuf = new byte[w * h * 4];
        bool prev = MorionExecutionOptions.EnableIntraImageMultiThreading;

        // Act
        try
        {
            MorionExecutionOptions.EnableIntraImageMultiThreading = false;
            shader.RenderInto(singleBuf, w, h, out _);
            MorionExecutionOptions.EnableIntraImageMultiThreading = true;
            shader.RenderInto(parallelBuf, w, h, out _);
        }
        finally
        {
            MorionExecutionOptions.EnableIntraImageMultiThreading = prev;
        }

        // Assert
        Assert.AreEqual(0, MaxChannelDiff(singleBuf, parallelBuf));
    }

    /// <summary>驗證暖機後的標量化 SkSL SIMD 渲染在穩態 RenderInto 呼叫下維持嚴格 0 B GC 託管配置。</summary>
    [TestMethod]
    public void Given_WarmedScalarPlanShader_When_RenderIntoSteadyState_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int size = 256;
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
            """).SetUniform("u_res", (float)size, (float)size);
        byte[] dst = new byte[size * size * 4];
        bool prev = MorionExecutionOptions.EnableIntraImageMultiThreading;
        MorionExecutionOptions.EnableIntraImageMultiThreading = false;

        // Act
        long allocated;
        try
        {
            shader.RenderInto(dst, size, size, out _); // 暖機並快取 ScalarRunner
            long before = GC.GetAllocatedBytesForCurrentThread();
            shader.RenderInto(dst, size, size, out _);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            MorionExecutionOptions.EnableIntraImageMultiThreading = prev;
        }

        // Assert
        Assert.AreEqual(0L, allocated);
    }
}
