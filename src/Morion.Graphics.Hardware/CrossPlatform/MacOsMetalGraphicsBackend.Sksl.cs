using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Hardware.CrossPlatform;

public sealed partial class MacOsMetalGraphicsBackend
{
    /// <summary>
    /// 將 SkSL 轉譯為 MSL 並結合 <c>morion_sksl_vs</c> 全畫面三角形著色器，
    /// 於真實 Metal RenderPass 上編譯執行並讀回 <see cref="RgbaImage"/>（未於 macOS 實機驗證）。
    /// 失敗時回傳 <c>false</c> 並提供診斷錯誤碼由上層無縫回退純軟體。
    /// </summary>
    public static bool TryExecuteSkslOnGpu(
        RuntimeShader shader,
        int width,
        int height,
        [NotNullWhen(true)] out RgbaImage? result,
        out string? error,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        result = null;
        if (!OperatingSystem.IsMacOS())
        {
            error = "MACOS_ONLY";
            return false;
        }
        return TryExecuteSkslOnBridge(MacOsMetalNativeBridge.Instance, shader, width, height, out result, out error, offsetX, offsetY);
    }

    /// <summary>將 <see cref="RuntimeShader"/> Uniform 打包為與 MSL <c>MorionUniforms</c> 對齊之 float4 陣列。</summary>
    internal static float[] PackSkslUniforms(
        RuntimeShader shader,
        IReadOnlyList<string> uniformOrder,
        int width,
        int height,
        float offsetX,
        float offsetY)
    {
        float[] data = new float[(1 + uniformOrder.Count) * 4];
        data[0] = offsetX;
        data[1] = offsetY;
        data[2] = width;
        data[3] = height;
        for (int i = 0; i < uniformOrder.Count; i++)
        {
            string name = uniformOrder[i];
            int baseIdx = (i + 1) * 4;
            if (shader.VecUniforms.TryGetValue(name, out ColorF vec))
            {
                data[baseIdx + 0] = vec.R;
                data[baseIdx + 1] = vec.G;
                data[baseIdx + 2] = vec.B;
                data[baseIdx + 3] = vec.A;
            }
            else if (shader.FloatUniforms.TryGetValue(name, out float flt))
            {
                data[baseIdx + 0] = flt;
            }
        }
        return data;
    }

    /// <summary>透過可注入的 <see cref="IMetalNativeBridge"/> 執行完整 Metal SkSL RenderPass。</summary>
    internal static unsafe bool TryExecuteSkslOnBridge(
        IMetalNativeBridge bridge,
        RuntimeShader shader,
        int width,
        int height,
        [NotNullWhen(true)] out RgbaImage? result,
        out string? error,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        result = null;
        if (shader is null || width <= 0 || height <= 0)
        {
            error = "INVALID_ARGS";
            return false;
        }
        if (!SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Msl, out string fragmentMsl, out List<string> uniformOrder, out error))
            return false;

        string combinedMsl = MacOsMetalShaderSource.CombineSkslMsl(fragmentMsl);
        nint dev = 0, queue = 0, lib = 0, vs = 0, fs = 0, pipeline = 0, texture = 0, pool = 0;
        try
        {
            if (!bridge.TryLoadMetalLibrary())
            {
                error = "METAL_UNAVAILABLE";
                return false;
            }
            dev = bridge.CreateSystemDefaultDevice();
            if (dev == 0)
            {
                error = "METAL_DEVICE_UNAVAILABLE";
                return false;
            }
            queue = bridge.NewCommandQueue(dev);
            if (queue == 0)
            {
                error = "METAL_COMMAND_QUEUE_FAILED";
                return false;
            }
            lib = bridge.NewLibraryWithSource(dev, combinedMsl, out string? libErr);
            if (lib == 0)
            {
                error = string.IsNullOrWhiteSpace(libErr)
                    ? "METAL_LIBRARY_COMPILE_FAILED"
                    : $"METAL_LIBRARY_COMPILE_FAILED: {libErr}";
                return false;
            }
            vs = bridge.NewFunctionWithName(lib, MacOsMetalShaderSource.SkslVertexEntryPoint);
            fs = bridge.NewFunctionWithName(lib, MacOsMetalShaderSource.SkslFragmentEntryPoint);
            if (vs == 0 || fs == 0)
            {
                error = "METAL_FUNCTION_NOT_FOUND";
                return false;
            }
            pipeline = bridge.NewRenderPipelineState(
                dev, vs, fs, MetalConstants.PixelFormatRgba8Unorm, blendingEnabled: false, out string? pipeErr);
            if (pipeline == 0)
            {
                error = string.IsNullOrWhiteSpace(pipeErr)
                    ? "METAL_PIPELINE_CREATE_FAILED"
                    : $"METAL_PIPELINE_CREATE_FAILED: {pipeErr}";
                return false;
            }
            nuint storage = bridge.IsManagedStorage ? MetalConstants.StorageModeManaged : MetalConstants.StorageModeShared;
            nuint usage = MetalConstants.TextureUsageShaderRead | MetalConstants.TextureUsageRenderTarget;
            texture = bridge.NewTexture2D(dev, width, height, MetalConstants.PixelFormatRgba8Unorm, usage, storage);
            if (texture == 0)
            {
                error = "METAL_TEXTURE_CREATE_FAILED";
                return false;
            }

            pool = bridge.PushAutoreleasePool();
            nint cmdBuf = bridge.CreateCommandBuffer(queue);
            if (cmdBuf == 0)
            {
                error = "METAL_COMMAND_BUFFER_FAILED";
                return false;
            }
            nint passDesc = bridge.CreateRenderPassDescriptor(
                texture, MetalConstants.LoadActionClear, MetalConstants.StoreActionStore, new MtlClearColor(0.0, 0.0, 0.0, 0.0));
            if (passDesc == 0)
            {
                error = "METAL_RENDER_PASS_FAILED";
                return false;
            }
            nint encoder = bridge.CreateRenderCommandEncoder(cmdBuf, passDesc);
            if (encoder == 0)
            {
                error = "METAL_ENCODER_FAILED";
                return false;
            }

            float[] uniformData = PackSkslUniforms(shader, uniformOrder, width, height, offsetX, offsetY);
            bridge.SetRenderPipelineState(encoder, pipeline);
            bridge.SetViewport(encoder, new MtlViewport(0.0, 0.0, width, height, 0.0, 1.0));
            fixed (float* pUniform = uniformData)
            {
                bridge.SetFragmentBytes(encoder, (nint)pUniform, uniformData.Length * sizeof(float), 0);
            }
            bridge.DrawPrimitives(encoder, MetalConstants.PrimitiveTypeTriangle, 0, 3);
            bridge.EndEncoding(encoder);

            if (bridge.IsManagedStorage)
            {
                nint blit = bridge.CreateBlitCommandEncoder(cmdBuf);
                if (blit != 0)
                {
                    bridge.SynchronizeResource(blit, texture);
                    bridge.EndEncoding(blit);
                }
            }

            bridge.CommitCommandBuffer(cmdBuf);
            bridge.WaitUntilCompleted(cmdBuf);
            if (bridge.GetCommandBufferStatus(cmdBuf) == MetalConstants.CommandBufferStatusError)
            {
                error = "METAL_COMMAND_BUFFER_FAILED";
                return false;
            }

            byte[] rgba = new byte[width * height * 4];
            fixed (byte* pRgba = rgba)
            {
                bridge.GetTextureBytes(texture, (nint)pRgba, rgba.Length, (nuint)(width * 4), MtlRegion.Make2D(0, 0, (nuint)width, (nuint)height));
            }
            result = new RgbaImage(width, height, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
            error = null;
            return true;
        }
        catch
        {
            error = "METAL_EXECUTION_FAILED";
            return false;
        }
        finally
        {
            if (pool != 0) bridge.PopAutoreleasePool(pool);
            if (texture != 0) bridge.Release(texture);
            if (pipeline != 0) bridge.Release(pipeline);
            if (fs != 0) bridge.Release(fs);
            if (vs != 0) bridge.Release(vs);
            if (lib != 0) bridge.Release(lib);
            if (queue != 0) bridge.Release(queue);
            if (dev != 0) bridge.Release(dev);
        }
    }
}
