using System.Text;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux GLES 3.00 2D 繪圖管線所使用的 GLSL ES 3.00 著色器原始碼：以單一頂點著色器（<c>gl_VertexID</c> 產生四邊形，無 VBO）
/// 搭配 SDF 片段著色器，解析式涵蓋圓角矩形／橢圓填色與描邊、線段、線性漸層與貼圖取樣。
/// </summary>
internal static class LinuxGlesShaderSource
{
    /// <summary>顯示類型代碼：與片段著色器 <c>u_kind</c> 對應。</summary>
    internal const int KindRoundRectFill = 0;
    internal const int KindRoundRectStroke = 1;
    internal const int KindEllipseFill = 2;
    internal const int KindEllipseStroke = 3;
    internal const int KindLine = 4;
    internal const int KindLinearGradient = 5;
    internal const int KindImage = 6;

    internal const int MaxGradientStops = 16;

    internal const string Vertex =
        """
        #version 300 es
        uniform vec4 u_box;
        uniform vec2 u_view;
        out vec2 v_dev;
        void main() {
            vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
            vec2 dev = mix(u_box.xy, u_box.zw, c);
            v_dev = dev;
            gl_Position = vec4(dev.x / u_view.x * 2.0 - 1.0, dev.y / u_view.y * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    internal const string Fragment =
        """
        #version 300 es
        precision highp float;
        precision highp int;
        in vec2 v_dev;
        out vec4 o_color;
        uniform int u_kind;
        uniform vec4 u_inv;
        uniform vec2 u_invT;
        uniform vec4 u_rect;
        uniform vec4 u_misc;
        uniform vec4 u_color;
        uniform vec4 u_line;
        uniform vec4 u_gb;
        uniform vec2 u_gdir;
        uniform float u_so[16];
        uniform vec4 u_sc[16];
        uniform int u_sn;
        uniform vec4 u_uv;
        uniform sampler2D u_tex;

        float sdBox(vec2 p, vec2 h, float r) {
            vec2 q = abs(p) - h + vec2(r);
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        float sdEllipse(vec2 p, vec2 h) {
            float k0 = length(p / h);
            float k1 = length(p / (h * h));
            return k1 > 1e-6 ? k0 * (k0 - 1.0) / k1 : -min(h.x, h.y);
        }

        float sdStrokeBox(vec2 p, vec2 h, float r, float hs) {
            float dOut = sdBox(p, h + vec2(hs), r > 0.0 ? r + hs : 0.0);
            vec2 hi = h - vec2(hs);
            float dIn = (hi.x <= 0.0 || hi.y <= 0.0) ? -1.0e6 : sdBox(p, hi, max(r - hs, 0.0));
            return max(dOut, -dIn);
        }

        vec4 gradientColor(float t) {
            if (t <= u_so[0]) return u_sc[0];
            vec4 c = u_sc[u_sn - 1];
            for (int i = 1; i < 16; i++) {
                if (i >= u_sn) break;
                if (t <= u_so[i]) {
                    float a = (t - u_so[i - 1]) / max(u_so[i] - u_so[i - 1], 1.0e-6);
                    c = mix(u_sc[i - 1], u_sc[i], a);
                    break;
                }
            }
            return c;
        }

        void main() {
            vec2 local = vec2(v_dev.x * u_inv.x + v_dev.y * u_inv.z, v_dev.x * u_inv.y + v_dev.y * u_inv.w) + u_invT;
            vec2 p = local - u_rect.xy;
            vec2 h = u_rect.zw;
            float radius = u_misc.x;
            float hs = u_misc.y;
            float scale = u_misc.z;
            vec4 c = u_color;
            float d = 0.0;

            if (u_kind == 0) {
                d = sdBox(p, h, radius);
            } else if (u_kind == 1) {
                d = sdStrokeBox(p, h, radius, hs);
            } else if (u_kind == 2) {
                d = sdEllipse(p, h);
            } else if (u_kind == 3) {
                d = abs(sdEllipse(p, h)) - hs;
            } else if (u_kind == 4) {
                vec2 a = u_line.xy;
                vec2 ba = u_line.zw - a;
                float len = length(ba);
                vec2 dir = len > 1.0e-6 ? ba / len : vec2(1.0, 0.0);
                vec2 pa = local - a;
                float al = dot(pa, dir);
                float pe = dot(pa, vec2(-dir.y, dir.x));
                int cap = int(u_misc.w + 0.5);
                if (cap == 1) {
                    d = length(pa - dir * clamp(al, 0.0, len)) - hs;
                } else {
                    float e = cap == 2 ? hs : 0.0;
                    d = max(abs(pe) - hs, max(-al - e, al - len - e));
                }
            } else if (u_kind == 5) {
                d = sdBox(p, h, radius);
                vec2 n = (local - u_gb.xy) * u_gb.zw - 0.5;
                float t = clamp(dot(n, u_gdir) + 0.5, 0.0, 1.0);
                vec4 g = gradientColor(t);
                c = vec4(g.rgb, g.a * u_color.a);
            } else {
                d = sdBox(p, h, 0.0);
                vec2 uv = u_uv.xy + u_uv.zw * ((p + h) / (2.0 * h));
                vec4 s = texture(u_tex, uv);
                c = vec4(s.rgb, s.a * u_color.a);
            }

            float cov = clamp(0.5 - d * scale, 0.0, 1.0);
            float a = c.a * cov;
            o_color = vec4(c.rgb * a, a);
        }
        """;

    /// <summary>取得 NUL 結尾之 UTF-8 位元組（供 <c>glShaderSource</c>）。</summary>
    internal static byte[] ToUtf8Z(string source) => Encoding.UTF8.GetBytes(source + "\0");
}
