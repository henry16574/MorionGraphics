using System.Runtime.Versioning;
using System.Text;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// 由 D3D11 Video 與 D3D12 Video（Compute 引擎）共用之 16-bit 定點數雙線性色度上取樣 NV12 → RGBA8 HLSL Compute Shader。
/// 與 CPU <c>Av1ColorConverter.Convert420CenteredByteSimd</c> 逐位元一致（PSNR 99.99 dB / 零差異）。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class Nv12ToRgbaColorShader
{
    public const string HlslSource = """
        Texture2D<float> YTex : register(t0);
        Texture2D<float2> UvTex : register(t1);
        RWTexture2D<unorm float4> OutRgba : register(u0);
        cbuffer Params : register(b0)
        {
            uint Width;
            uint Height;
            uint SliceIdx;
            uint Pad0;
            float4 RowR;
            float4 RowG;
            float4 RowB;
            float4 UvBias;
        };
        [numthreads(8, 8, 1)]
        void CSMain(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= Width || dtid.y >= Height) return;
            int cw = (int)((Width + 1u) >> 1);
            int ch = (int)((Height + 1u) >> 1);
            int x0 = (int)dtid.x;
            int y0 = (int)dtid.y;
            int cx = x0 >> 1;
            int cy = y0 >> 1;
            int cxN = (x0 & 1) == 0 ? max(cx - 1, 0) : min(cx + 1, cw - 1);
            int cyN = (y0 & 1) == 0 ? max(cy - 1, 0) : min(cy + 1, ch - 1);
            int2 c00 = (int2)(UvTex.Load(int3(cx,  cy,  0)) * 255.0 + 0.5);
            int2 c10 = (int2)(UvTex.Load(int3(cxN, cy,  0)) * 255.0 + 0.5);
            int2 c01 = (int2)(UvTex.Load(int3(cx,  cyN, 0)) * 255.0 + 0.5);
            int2 c11 = (int2)(UvTex.Load(int3(cxN, cyN, 0)) * 255.0 + 0.5);
            int2 uv = ((c00 * 9 + c10 * 3 + c01 * 3 + c11 + 8) >> 4) - (int)UvBias.y;
            int y = (int)(YTex.Load(int3(x0, y0, 0)) * 255.0 + 0.5) - (int)UvBias.x;
            int yVal = y * (int)RowR.x;
            int r = (yVal + (int)RowR.z * uv.y + 32768) >> 16;
            int g = (yVal + (int)RowG.y * uv.x + (int)RowG.z * uv.y + 32768) >> 16;
            int b = (yVal + (int)RowB.y * uv.x + 32768) >> 16;
            OutRgba[dtid.xy] = float4(saturate(r / 255.0), saturate(g / 255.0), saturate(b / 255.0), 1.0);
        }
        """;

    public static void FillColorConstants(float* p, uint w, uint h, uint slice, int mc, bool full)
    {
        uint* u = (uint*)p;
        u[0] = w; u[1] = h; u[2] = slice; u[3] = 0;
        double kr = mc == 1 ? 0.2126 : (mc == 7 ? 0.212 : (mc is 9 or 10 ? 0.2627 : 0.299));
        double kb = mc == 1 ? 0.0722 : (mc == 7 ? 0.087 : (mc is 9 or 10 ? 0.0593 : 0.114));
        double kg = 1.0 - kr - kb;
        double ys = full ? 1.0 : (255.0 / 219.0);
        double uvs = full ? 1.0 : (255.0 / 224.0);
        int iYScale = (int)Math.Round(ys * 65536.0);
        int iCrToR = (int)Math.Round(2.0 * (1.0 - kr) * uvs * 65536.0);
        int iCbToB = (int)Math.Round(2.0 * (1.0 - kb) * uvs * 65536.0);
        int iCbToG = (int)Math.Round(-2.0 * kb * (1.0 - kb) / kg * uvs * 65536.0);
        int iCrToG = (int)Math.Round(-2.0 * kr * (1.0 - kr) / kg * uvs * 65536.0);
        p[4] = iYScale; p[5] = 0f; p[6] = iCrToR; p[7] = 0f;
        p[8] = iYScale; p[9] = iCbToG; p[10] = iCrToG; p[11] = 0f;
        p[12] = iYScale; p[13] = iCbToB; p[14] = 0f; p[15] = 0f;
        p[16] = full ? 0f : 16f; p[17] = 128f; p[18] = 0f; p[19] = 0f;
    }

    public static bool TryCompileCs50(out nint blob, out string? error)
    {
        blob = 0;
        error = null;
        byte[] src = Encoding.ASCII.GetBytes(HlslSource);
        byte[] entry = "CSMain\0"u8.ToArray();
        byte[] target = "cs_5_0\0"u8.ToArray();
        fixed (byte* pSrc = src, pEnt = entry, pTgt = target)
        {
            int hr = D3D11VideoInterop.D3DCompile(pSrc, (nuint)src.Length, null, 0, 0, pEnt, pTgt, 0, 0, out blob, out nint err);
            if (hr < 0 || blob == 0)
            {
                string msg = string.Empty;
                if (err != 0)
                {
                    nint* ev = *(nint**)err;
                    nint ep = ((delegate* unmanaged[Stdcall]<nint, nint>)ev[3])(err);
                    nuint es = ((delegate* unmanaged[Stdcall]<nint, nuint>)ev[4])(err);
                    if (ep != 0 && es > 0)
                        msg = Encoding.ASCII.GetString((byte*)ep, (int)Math.Min(es, 512));
                }
                ComNative.ComRelease(err);
                ComNative.ComRelease(blob);
                blob = 0;
                error = $"D3DCompile hr=0x{hr:X8} {msg}";
                return false;
            }
            ComNative.ComRelease(err);
            return true;
        }
    }
}
