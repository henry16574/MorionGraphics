using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// macOS Metal Shading Language (MSL 2.0) 2D SDF 著色器與 SkSL 全畫面三角形頂點著色器原始碼，
/// 以及與 C# 端 16 位元組對齊之 Uniform 緩衝區結構。
/// </summary>
internal static class MacOsMetalShaderSource
{
    internal const int KindRoundRectFill = 0;
    internal const int KindRoundRectStroke = 1;
    internal const int KindEllipseFill = 2;
    internal const int KindEllipseStroke = 3;
    internal const int KindLine = 4;
    internal const int KindLinearGradient = 5;
    internal const int KindRadialGradient = 6;
    internal const int KindImage = 7;

    internal const int MaxGradientStops = 16;

    internal const string VertexEntryPoint = "morion_2d_vs";
    internal const string FragmentEntryPoint = "morion_2d_fs";
    internal const string SkslVertexEntryPoint = "morion_sksl_vs";
    internal const string SkslFragmentEntryPoint = "PSMain";

    /// <summary>2D 頂點 Uniform 結構（32 bytes，嚴格 16-byte 對齊）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct VertexUniforms
    {
        public float BoxX0, BoxY0, BoxX1, BoxY1;
        public float ViewW, ViewH, Pad0, Pad1;
    }

    /// <summary>2D 片段 Uniform 結構（16-byte 對齊 float4 陣列對應 MSL <c>Morion2DFragmentUniforms</c>）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FragmentUniforms
    {
        public float InvM11, InvM12, InvM21, InvM22;
        public float InvTx, InvTy, Kind, StopCount;
        public float RectMidX, RectMidY, RectHalfW, RectHalfH;
        public float Radius, StrokeHalf, Scale, Cap;
        public float ColorR, ColorG, ColorB, ColorA;
        public float LineAx, LineAy, LineBx, LineBy;
        public float GradX, GradY, GradW, GradH;
        public float GradP0, GradP1, GradP2, GradP3;
        public float UvU0, UvV0, UvDu, UvDv;
        public fixed float StopOffsets[MaxGradientStops];
        public fixed float StopColors[MaxGradientStops * 4];
    }

    /// <summary>SkSL 全畫面三角形頂點著色器（附加於 <see cref="Morion.Graphics.Shaders.SkslCrossCompiler"/> 產生之 MSL 後方）。</summary>
    internal const string SkslVertex =
        """

        struct MorionSkslVOut {
            float4 pos [[position]];
        };

        vertex MorionSkslVOut morion_sksl_vs(uint vid [[vertex_id]]) {
            float2 p = float2(float((vid << 1u) & 2u), float(vid & 2u));
            MorionSkslVOut out;
            out.pos = float4(p.x * 2.0f - 1.0f, 1.0f - p.y * 2.0f, 0.0f, 1.0f);
            return out;
        }
        """;

    /// <summary>MSL 2.0 2D SDF 完整著色器（涵蓋圓角矩形／橢圓填色描邊、線段端帽、線性／徑向漸層與貼圖合成）。</summary>
    internal const string Pipeline2D =
        """
        #include <metal_stdlib>
        using namespace metal;

        struct Morion2DVertexOut {
            float4 position [[position]];
            float2 dev;
        };

        struct Morion2DVertexUniforms {
            float4 box;
            float4 view;
        };

        struct Morion2DFragmentUniforms {
            float4 inv;
            float4 invTKind;
            float4 rect;
            float4 misc;
            float4 color;
            float4 line;
            float4 gradBounds;
            float4 gradParams;
            float4 uv;
            float4 stopOff[4];
            float4 stopCol[16];
        };

        static inline float morion_sd_box(float2 p, float2 h, float r) {
            float2 q = abs(p) - h + float2(r);
            return length(max(q, 0.0f)) + min(max(q.x, q.y), 0.0f) - r;
        }

        static inline float morion_sd_ellipse(float2 p, float2 h) {
            float k0 = length(p / h);
            float k1 = length(p / (h * h));
            return k1 > 1.0e-6f ? k0 * (k0 - 1.0f) / k1 : -min(h.x, h.y);
        }

        static inline float morion_sd_stroke_box(float2 p, float2 h, float r, float hs) {
            float dOut = morion_sd_box(p, h + float2(hs), r > 0.0f ? r + hs : 0.0f);
            float2 hi = h - float2(hs);
            float dIn = (hi.x <= 0.0f || hi.y <= 0.0f) ? -1.0e6f : morion_sd_box(p, hi, max(r - hs, 0.0f));
            return max(dOut, -dIn);
        }

        static inline float morion_stop_offset(constant Morion2DFragmentUniforms& u, int i) {
            float4 v = u.stopOff[i >> 2];
            int c = i & 3;
            return c == 0 ? v.x : (c == 1 ? v.y : (c == 2 ? v.z : v.w));
        }

        static inline float4 morion_gradient_color(constant Morion2DFragmentUniforms& u, float t, int count) {
            if (count <= 0) return float4(0.0f);
            if (t <= morion_stop_offset(u, 0)) return u.stopCol[0];
            float4 c = u.stopCol[count - 1];
            for (int i = 1; i < 16; i++) {
                if (i >= count) break;
                float cur = morion_stop_offset(u, i);
                if (t <= cur) {
                    float prev = morion_stop_offset(u, i - 1);
                    float a = (t - prev) / max(cur - prev, 1.0e-6f);
                    c = mix(u.stopCol[i - 1], u.stopCol[i], a);
                    break;
                }
            }
            return c;
        }

        vertex Morion2DVertexOut morion_2d_vs(
            uint vid [[vertex_id]],
            constant Morion2DVertexUniforms& v [[buffer(0)]])
        {
            float2 c = float2(float(vid & 1u), float((vid >> 1u) & 1u));
            float2 dev = mix(v.box.xy, v.box.zw, c);
            Morion2DVertexOut out;
            out.dev = dev;
            out.position = float4(
                dev.x / max(v.view.x, 1.0f) * 2.0f - 1.0f,
                1.0f - dev.y / max(v.view.y, 1.0f) * 2.0f,
                0.0f,
                1.0f);
            return out;
        }

        fragment float4 morion_2d_fs(
            Morion2DVertexOut in [[stage_in]],
            constant Morion2DFragmentUniforms& u [[buffer(0)]],
            texture2d<float> tex [[texture(0)]],
            sampler samp [[sampler(0)]])
        {
            float2 local = float2(
                in.dev.x * u.inv.x + in.dev.y * u.inv.z,
                in.dev.x * u.inv.y + in.dev.y * u.inv.w) + u.invTKind.xy;
            int kind = int(u.invTKind.z + 0.5f);
            int stopCount = int(u.invTKind.w + 0.5f);
            float2 p = local - u.rect.xy;
            float2 h = u.rect.zw;
            float radius = u.misc.x;
            float hs = u.misc.y;
            float scale = u.misc.z;
            float4 c = u.color;
            float d = 0.0f;

            if (kind == 0) {
                d = morion_sd_box(p, h, radius);
            } else if (kind == 1) {
                d = morion_sd_stroke_box(p, h, radius, hs);
            } else if (kind == 2) {
                d = morion_sd_ellipse(p, h);
            } else if (kind == 3) {
                d = abs(morion_sd_ellipse(p, h)) - hs;
            } else if (kind == 4) {
                float2 a = u.line.xy;
                float2 ba = u.line.zw - a;
                float len = length(ba);
                float2 dir = len > 1.0e-6f ? ba / len : float2(1.0f, 0.0f);
                float2 pa = local - a;
                float al = dot(pa, dir);
                float pe = dot(pa, float2(-dir.y, dir.x));
                int cap = int(u.misc.w + 0.5f);
                if (cap == 1) {
                    d = length(pa - dir * clamp(al, 0.0f, len)) - hs;
                } else {
                    float e = cap == 2 ? hs : 0.0f;
                    d = max(abs(pe) - hs, max(-al - e, al - len - e));
                }
            } else if (kind == 5) {
                d = morion_sd_box(p, h, radius);
                float2 n = (local - u.gradBounds.xy) / max(u.gradBounds.zw, float2(1.0f)) - 0.5f;
                float t = clamp(dot(n, u.gradParams.xy) + 0.5f, 0.0f, 1.0f);
                float4 g = morion_gradient_color(u, t, stopCount);
                c = float4(g.rgb, g.a * u.color.a);
            } else if (kind == 6) {
                d = morion_sd_box(p, h, radius);
                float2 center = u.gradBounds.xy + u.gradBounds.zw * u.gradParams.xy;
                float rMax = max(1.0f, max(u.gradBounds.z, u.gradBounds.w) * u.gradParams.z);
                float t = clamp(length(local - center) / rMax, 0.0f, 1.0f);
                float4 g = morion_gradient_color(u, t, stopCount);
                c = float4(g.rgb, g.a * u.color.a);
            } else {
                d = morion_sd_box(p, h, 0.0f);
                float2 uv = u.uv.xy + u.uv.zw * ((p + h) / max(2.0f * h, float2(1.0e-5f)));
                float4 s = tex.sample(samp, uv);
                c = float4(s.rgb, s.a * u.color.a);
            }

            float cov = clamp(0.5f - d * scale, 0.0f, 1.0f);
            float a = c.a * cov;
            return float4(c.rgb * a, a);
        }
        """;

    /// <summary>將 <see cref="Morion.Graphics.Shaders.SkslCrossCompiler"/> 輸出之 MSL 片段著色器與全畫面頂點著色器合併為單一可編譯模組。</summary>
    internal static string CombineSkslMsl(string fragmentMsl) => fragmentMsl + SkslVertex;
}
