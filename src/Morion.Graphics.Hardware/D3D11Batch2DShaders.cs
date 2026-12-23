using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Direct3D 11 實例化 2D 解析式 SDF 著色器原始碼、GPU 結構定義與行程級位元組碼快取。
/// 單一 <c>DrawInstanced</c> 批次即可同時渲染矩形、圓角矩形、橢圓、線段、線性／輻射漸層、貼圖與圓角剪裁。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class D3D11Batch2DShaders
{
    internal const uint KindFillRoundRect = 0;
    internal const uint KindStrokeRoundRect = 1;
    internal const uint KindFillEllipse = 2;
    internal const uint KindStrokeEllipse = 3;
    internal const uint KindLine = 4;
    internal const uint KindLinearGradient = 5;
    internal const uint KindRadialGradient = 6;
    internal const uint KindImage = 7;
    internal const uint KindAlphaMask = 8;

    internal const uint FlagPremulTex = 1u << 10;
    internal const uint FlagHasClipRR = 1u << 11;
    internal const uint FlagClipRRAntialias = 1u << 12;
    internal const uint FlagHasClipRect = 1u << 13;

    /// <summary>單筆 2D 圖元實例資料（144 bytes = 9 × float4，與 HLSL <c>StructuredBuffer&lt;DrawInstance&gt;</c> 完全對齊）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct DrawInstance
    {
        public float Bx0, By0, Bx1, By1;
        public float InvM11, InvM12, InvM21, InvM22;
        public float InvTx, InvTy, AaScale, ClipRadius;
        public float Rect0, Rect1, Rect2, Rect3;
        public float ColorR, ColorG, ColorB, ColorA;
        public float CornerRadius, HalfStroke;
        public uint KindAndFlags;
        public uint StopRange;
        public float Aux0, Aux1, Aux2, Aux3;
        public float ClipLeft, ClipTop, ClipRight, ClipBottom;
        public float ClipRRCx, ClipRRCy, ClipRRHalfW, ClipRRHalfH;
    }

    /// <summary>GPU 漸層停駐點資料（32 bytes = 2 × float4，對應 <c>StructuredBuffer&lt;GradientStopGpu&gt;</c>）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GradientStopGpu
    {
        public float R, G, B, A;
        public float Offset, Pad0, Pad1, Pad2;
    }

    /// <summary>視口常數緩衝區（16 bytes）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BatchConstants
    {
        public float InvWidth, InvHeight, Width, Height;
    }

    private const string Batch2DHlsl = """
        cbuffer BatchConstants : register(b0)
        {
            float2 g_InvView;
            float2 g_View;
        };

        struct DrawInstance
        {
            float4 DevBox;
            float4 InvMat;
            float4 InvTScaleClipR;
            float4 RectOrLine;
            float4 Color;
            float2 RadiusHalfStroke;
            uint   KindAndFlags;
            uint   StopRange;
            float4 Aux;
            float4 ClipRect;
            float4 ClipRR;
        };

        struct GradientStopGpu
        {
            float4 Color;
            float4 OffsetPad;
        };

        StructuredBuffer<DrawInstance>    g_Instances : register(t0);
        StructuredBuffer<GradientStopGpu> g_Stops     : register(t1);
        Texture2D<float4>                 g_Tex       : register(t2);
        SamplerState                      g_Sampler   : register(s0);

        struct VSOut
        {
            float4 Pos    : SV_Position;
            nointerpolation uint InstId : TEXCOORD0;
        };

        VSOut VSMain(uint vid : SV_VertexID, uint iid : SV_InstanceID)
        {
            DrawInstance inst = g_Instances[iid];
            // 兩組三角形 (0,1,2) 與 (2,1,3)：vid -> corner (0,0),(1,0),(0,1),(0,1),(1,0),(1,1)
            uint corner = (vid == 3u) ? 2u : ((vid == 4u) ? 1u : ((vid == 5u) ? 3u : vid));
            float2 c = float2((corner & 1u) != 0u ? 1.0 : 0.0, (corner & 2u) != 0u ? 1.0 : 0.0);
            float2 dev = lerp(inst.DevBox.xy, inst.DevBox.zw, c);
            VSOut o;
            o.Pos = float4(dev.x * g_InvView.x * 2.0 - 1.0, 1.0 - dev.y * g_InvView.y * 2.0, 0.0, 1.0);
            o.InstId = iid;
            return o;
        }

        float sdBox(float2 p, float2 h, float r)
        {
            float2 q = abs(p) - h + r;
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        float sdEllipse(float2 p, float2 h)
        {
            float2 invH = 1.0 / max(h, 1.0e-4);
            float k0 = length(p * invH);
            float k1 = length(p * invH * invH);
            return k1 > 1.0e-6 ? k0 * (k0 - 1.0) / k1 : -min(h.x, h.y);
        }

        float sdStrokeBox(float2 p, float2 h, float r, float hs)
        {
            float dOut = sdBox(p, h + hs, r > 0.0 ? r + hs : 0.0);
            float2 hi = h - hs;
            float dIn = (hi.x <= 0.0 || hi.y <= 0.0) ? -1.0e6 : sdBox(p, hi, max(r - hs, 0.0));
            return max(dOut, -dIn);
        }

        float4 sampleGradient(uint stopRange, float t)
        {
            uint offset = stopRange & 0xFFFFu;
            uint count = stopRange >> 16u;
            GradientStopGpu s0 = g_Stops[offset];
            if (count <= 1u || t <= s0.OffsetPad.x) return s0.Color;
            GradientStopGpu sLast = g_Stops[offset + count - 1u];
            if (t >= sLast.OffsetPad.x) return sLast.Color;
            GradientStopGpu prev = s0;
            [loop]
            for (uint i = 1u; i < count; i++)
            {
                GradientStopGpu cur = g_Stops[offset + i];
                if (t <= cur.OffsetPad.x)
                {
                    float denom = max(cur.OffsetPad.x - prev.OffsetPad.x, 1.0e-6);
                    float f = saturate((t - prev.OffsetPad.x) / denom);
                    return lerp(prev.Color, cur.Color, f);
                }
                prev = cur;
            }
            return sLast.Color;
        }

        float4 PSMain(VSOut input) : SV_Target
        {
            DrawInstance inst = g_Instances[input.InstId];
            float2 dev = input.Pos.xy;
            uint flags = inst.KindAndFlags;

            if ((flags & 0x2000u) != 0u)
            {
                if (dev.x < inst.ClipRect.x || dev.x >= inst.ClipRect.z ||
                    dev.y < inst.ClipRect.y || dev.y >= inst.ClipRect.w)
                {
                    discard;
                }
            }

            uint kind = flags & 0xFFu;
            if (kind == 8u)
            {
                float2 uv = (dev - inst.RectOrLine.xy) * inst.Aux.zw + inst.Aux.xy;
                float maskCov = g_Tex.SampleLevel(g_Sampler, uv, 0.0).r;
                if ((flags & 0x800u) != 0u)
                {
                    float cd = sdBox(dev - inst.ClipRR.xy, inst.ClipRR.zw, inst.InvTScaleClipR.w);
                    float cCov = ((flags & 0x1000u) != 0u) ? saturate(0.5 - cd) : (cd <= 0.0 ? 1.0 : 0.0);
                    maskCov *= cCov;
                }
                if (maskCov <= 0.0) discard;
                float maskAlpha = inst.Color.a * maskCov;
                return float4(inst.Color.rgb * maskAlpha, maskAlpha);
            }

            float2 local = float2(
                dev.x * inst.InvMat.x + dev.y * inst.InvMat.z,
                dev.x * inst.InvMat.y + dev.y * inst.InvMat.w) + inst.InvTScaleClipR.xy;

            float radius = inst.RadiusHalfStroke.x;
            float hs = inst.RadiusHalfStroke.y;
            float aaScale = inst.InvTScaleClipR.z;

            float2 p = local - inst.RectOrLine.xy;
            float2 h = inst.RectOrLine.zw;
            float d = 0.0;
            float4 c = inst.Color;
            bool isPremul = false;

            if (kind == 0u)
            {
                d = sdBox(p, h, radius);
            }
            else if (kind == 1u)
            {
                d = sdStrokeBox(p, h, radius, hs);
            }
            else if (kind == 2u)
            {
                d = sdEllipse(p, h);
            }
            else if (kind == 3u)
            {
                d = abs(sdEllipse(p, h)) - hs;
            }
            else if (kind == 4u)
            {
                float2 a = inst.RectOrLine.xy;
                float2 ba = inst.RectOrLine.zw - a;
                float len = length(ba);
                float2 dir = len > 1.0e-6 ? ba / len : float2(1.0, 0.0);
                float2 pa = local - a;
                float al = dot(pa, dir);
                float pe = dot(pa, float2(-dir.y, dir.x));
                uint cap = (flags >> 8u) & 3u;
                if (cap == 1u)
                {
                    d = length(pa - dir * clamp(al, 0.0, len)) - hs;
                }
                else
                {
                    float e = (cap == 2u) ? hs : 0.0;
                    d = max(abs(pe) - hs, max(-al - e, al - len - e));
                }
            }
            else if (kind == 5u)
            {
                d = sdBox(p, h, radius);
                float t = saturate(dot(p, inst.Aux.xy) + 0.5);
                float4 g = sampleGradient(inst.StopRange, t);
                c = float4(g.rgb, g.a * inst.Color.a);
            }
            else if (kind == 6u)
            {
                d = sdBox(p, h, radius);
                float t = saturate(length(local - inst.Aux.xy) * inst.Aux.z);
                float4 g = sampleGradient(inst.StopRange, t);
                c = float4(g.rgb, g.a * inst.Color.a);
            }
            else
            {
                d = sdBox(p, h, 0.0);
                float2 uv = inst.Aux.xy + inst.Aux.zw * ((p + h) / max(2.0 * h, 1.0e-5));
                float4 s = g_Tex.SampleLevel(g_Sampler, uv, 0.0);
                isPremul = (flags & 0x400u) != 0u;
                c = isPremul ? (s * inst.Color.a) : float4(s.rgb, s.a * inst.Color.a);
            }

            float cov = saturate(0.5 - d * aaScale);

            if ((flags & 0x800u) != 0u)
            {
                float cd = sdBox(dev - inst.ClipRR.xy, inst.ClipRR.zw, inst.InvTScaleClipR.w);
                float cCov = ((flags & 0x1000u) != 0u) ? saturate(0.5 - cd) : (cd <= 0.0 ? 1.0 : 0.0);
                cov *= cCov;
            }

            if (cov <= 0.0) discard;
            if (isPremul) return c * cov;
            float a = c.a * cov;
            return float4(c.rgb * a, a);
        }
        """;

    private static readonly Lock CompileSync = new();
    private static byte[]? s_vsBytecode;
    private static byte[]? s_psBytecode;
    private static bool s_compileFailed;

    /// <summary>取得行程層級快取之頂點與片段著色器位元組碼（僅首次執行編譯一次）。</summary>
    internal static bool TryGetCompiledBytecode(out byte[] vsBytecode, out byte[] psBytecode)
    {
        if (s_vsBytecode is not null && s_psBytecode is not null)
        {
            vsBytecode = s_vsBytecode;
            psBytecode = s_psBytecode;
            return true;
        }
        if (s_compileFailed)
        {
            vsBytecode = [];
            psBytecode = [];
            return false;
        }

        lock (CompileSync)
        {
            if (s_vsBytecode is not null && s_psBytecode is not null)
            {
                vsBytecode = s_vsBytecode;
                psBytecode = s_psBytecode;
                return true;
            }
            if (s_compileFailed)
            {
                vsBytecode = [];
                psBytecode = [];
                return false;
            }

            if (D3D11BatchInterop.TryCompileHlslToBytes(Batch2DHlsl, "VSMain", "vs_5_0", out byte[] vs, out _) &&
                D3D11BatchInterop.TryCompileHlslToBytes(Batch2DHlsl, "PSMain", "ps_5_0", out byte[] ps, out _))
            {
                s_vsBytecode = vs;
                s_psBytecode = ps;
                vsBytecode = vs;
                psBytecode = ps;
                return true;
            }

            s_compileFailed = true;
            vsBytecode = [];
            psBytecode = [];
            return false;
        }
    }
}
