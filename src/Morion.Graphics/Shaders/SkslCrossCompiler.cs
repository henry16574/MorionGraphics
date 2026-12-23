using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

/// <summary>跨平台 GPU SkSL 著色器目標語言。</summary>
public enum SkslTargetLanguage : byte
{
    Hlsl = 0,
    Msl = 1,
    GlslEs300 = 2,
    GlslVulkan450 = 3
}

/// <summary>
/// 純託管跨平台 SkSL 轉譯器：將 <see cref="RuntimeShader"/> 的 SkSL 轉譯為
/// Windows HLSL (<c>ps_4_0</c>)、macOS Metal Shading Language (MSL)、Linux OpenGL ES 3.00 GLSL 或 Vulkan 450 GLSL，
/// 並於缺乏硬體支援時可無縫由 <see cref="RuntimeShader.RenderToImage"/> 執行純軟體渲染。
/// </summary>
public static class SkslCrossCompiler
{
    /// <summary>將 <see cref="RuntimeShader"/> 原始 SkSL 碼轉譯為指定平台之 GPU 片段著色器原始碼。</summary>
    public static bool TryTranspile(
        RuntimeShader shader,
        SkslTargetLanguage target,
        out string sourceCode,
        out List<string> uniformOrder,
        out string? error)
    {
        if (!Enum.IsDefined(target))
            throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported SkslTargetLanguage.");

        sourceCode = string.Empty;
        uniformOrder = [];
        error = null;

        if (shader is null || string.IsNullOrWhiteSpace(shader.SkslSource) || shader.ChildShaders.Count > 0)
        {
            error = shader?.ChildShaders.Count > 0
                ? "SKSL_CHILD_SHADER_REQUIRES_CPU_FALLBACK"
                : "SKSL_SOURCE_EMPTY";
            return false;
        }

        string src = shader.SkslSource;
        var uniformTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var bodyLines = new List<string>();

        foreach (string rawLine in src.Replace("\r", "").Split('\n'))
        {
            Match um = Regex.Match(rawLine.Trim(), @"^uniform\s+(float|half|float2|half2|float3|half3|float4|half4)\s+(\w+)\s*;$");
            if (um.Success)
            {
                string uType = um.Groups[1].Value;
                string uName = um.Groups[2].Value;
                uniformOrder.Add(uName);
                uniformTypes[uName] = uType;
                continue;
            }
            bodyLines.Add(rawLine);
        }

        string rawBody = string.Join('\n', bodyLines);
        if (!Regex.IsMatch(rawBody, @"\bmain\s*\("))
        {
            error = "SKSL_MAIN_ENTRYPOINT_NOT_FOUND";
            return false;
        }

        sourceCode = target switch
        {
            SkslTargetLanguage.Hlsl => EmitHlsl(rawBody, uniformOrder, uniformTypes),
            SkslTargetLanguage.Msl => EmitMsl(rawBody, uniformOrder, uniformTypes),
            SkslTargetLanguage.GlslEs300 => EmitGlsl(rawBody, uniformOrder, uniformTypes, isVulkan: false),
            SkslTargetLanguage.GlslVulkan450 => EmitGlsl(rawBody, uniformOrder, uniformTypes, isVulkan: true),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported SkslTargetLanguage.")
        };
        return true;
    }

    private static string EmitHlsl(string rawBody, List<string> uniformOrder, Dictionary<string, string> uniformTypes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("cbuffer MorionUniforms : register(b0) {");
        sb.AppendLine("  float4 _morion_rect;");
        foreach (string u in uniformOrder)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  float4 _u_{u};");
        sb.AppendLine("};");

        sb.AppendLine("float morion_mod(float x, float y) { return x - y * floor(x / y); }");
        sb.AppendLine("float2 morion_mod(float2 x, float2 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float3 morion_mod(float3 x, float3 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float4 morion_mod(float4 x, float4 y) { return x - y * floor(x / y); }");

        string body = RewriteBodyCommon(rawBody);
        body = Regex.Replace(body, @"\bvec4\b", "float4");
        body = Regex.Replace(body, @"\bvec3\b", "float3");
        body = Regex.Replace(body, @"\bvec2\b", "float2");
        body = Regex.Replace(body, @"\bmat2\b", "float2x2");
        body = Regex.Replace(body, @"\bmat3\b", "float3x3");
        body = RewriteHlslMatrixMultiplications(body);
        body = Regex.Replace(body, @"\bmix\s*\(", "lerp(");
        body = Regex.Replace(body, @"\bfract\s*\(", "frac(");
        body = Regex.Replace(body, @"\bmod\s*\(", "morion_mod(");
        body = RewriteTwoArgAtanToAtan2(body);
        body = RewriteUniformTokens(body, uniformOrder, uniformTypes, "_u_");
        body = Regex.Replace(body, @"\bmain\s*\(", "sksl_main(");

        sb.AppendLine(body);
        sb.AppendLine("""
            float4 PSMain(float4 pos : SV_Position) : SV_Target
            {
                return saturate(sksl_main(pos.xy + _morion_rect.xy));
            }
            """);
        return sb.ToString();
    }

    private static string EmitMsl(string rawBody, List<string> uniformOrder, Dictionary<string, string> uniformTypes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#include <metal_stdlib>");
        sb.AppendLine("using namespace metal;");
        sb.AppendLine();
        sb.AppendLine("struct MorionUniforms {");
        sb.AppendLine("  float4 _morion_rect;");
        foreach (string u in uniformOrder)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  float4 _u_{u};");
        sb.AppendLine("};");
        sb.AppendLine("static inline float morion_mod(float x, float y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float2 morion_mod(float2 x, float2 y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float3 morion_mod(float3 x, float3 y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float4 morion_mod(float4 x, float4 y) { return x - y * floor(x / y); }");

        string body = RewriteBodyCommon(rawBody);
        body = Regex.Replace(body, @"\bvec4\b", "float4");
        body = Regex.Replace(body, @"\bvec3\b", "float3");
        body = Regex.Replace(body, @"\bvec2\b", "float2");
        body = Regex.Replace(body, @"\bmat2\b", "float2x2");
        body = Regex.Replace(body, @"\bmat3\b", "float3x3");
        body = Regex.Replace(body, @"\bmod\s*\(", "morion_mod(");
        body = RewriteUniformTokens(body, uniformOrder, uniformTypes, "_ubuf._u_");
        body = RewriteMslHelperUniformPassing(body);
        body = Regex.Replace(body, @"\bmain\s*\(\s*(?:float2|half2|vec2)\s+(\w+)\s*\)", "sksl_main(float2 $1, constant MorionUniforms& _ubuf)");

        sb.AppendLine(body);
        sb.AppendLine("""
            fragment float4 PSMain(float4 pos [[position]], constant MorionUniforms& _ubuf [[buffer(0)]])
            {
                return clamp(sksl_main(pos.xy + _ubuf._morion_rect.xy, _ubuf), 0.0f, 1.0f);
            }
            """);
        return sb.ToString();
    }

    private static string EmitGlsl(string rawBody, List<string> uniformOrder, Dictionary<string, string> uniformTypes, bool isVulkan)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isVulkan ? "#version 450" : "#version 300 es");
        if (!isVulkan) sb.AppendLine("precision highp float;");

        if (isVulkan)
        {
            sb.AppendLine("layout(std140, binding = 0) uniform MorionUniforms {");
            sb.AppendLine("  vec4 _morion_rect;");
            foreach (string u in uniformOrder)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  vec4 _u_{u};");
            sb.AppendLine("};");
            sb.AppendLine("layout(location = 0) out vec4 morion_fragColor;");
        }
        else
        {
            sb.AppendLine("uniform vec4 _morion_rect;");
            foreach (string u in uniformOrder)
                sb.AppendLine(CultureInfo.InvariantCulture, $"uniform vec4 _u_{u};");
            sb.AppendLine("out vec4 morion_fragColor;");
        }

        string body = RewriteBodyCommon(rawBody);
        body = Regex.Replace(body, @"\bfloat4\b", "vec4");
        body = Regex.Replace(body, @"\bfloat3\b", "vec3");
        body = Regex.Replace(body, @"\bfloat2\b", "vec2");
        body = RewriteUniformTokens(body, uniformOrder, uniformTypes, "_u_");
        body = Regex.Replace(body, @"\bmain\s*\(", "sksl_main(");

        sb.AppendLine(body);
        if (isVulkan)
        {
            // Vulkan gl_FragCoord 原點已在左上角，不可再翻轉 Y
            sb.AppendLine("""
                void main()
                {
                    vec2 coord = gl_FragCoord.xy + _morion_rect.xy;
                    morion_fragColor = clamp(sksl_main(coord), 0.0, 1.0);
                }
                """);
        }
        else
        {
            sb.AppendLine("""
                void main()
                {
                    vec2 coord = vec2(gl_FragCoord.x + _morion_rect.x, (_morion_rect.w - gl_FragCoord.y) + _morion_rect.y);
                    morion_fragColor = clamp(sksl_main(coord), 0.0, 1.0);
                }
                """);
        }
        return sb.ToString();
    }

    private static string RewriteUniformTokens(string body, List<string> uniformOrder, Dictionary<string, string> uniformTypes, string prefix)
    {
        // 以詞法邊界替換 uniform 識別字，並避開成員存取 (.name) 以避免 #define 污染
        foreach (string u in uniformOrder)
        {
            string repl = $"({prefix}{u}{UniformSwizzle(uniformTypes[u])})";
            body = Regex.Replace(body, $@"(?<![.\w]){Regex.Escape(u)}\b", repl);
        }
        return body;
    }

    private static string RewriteTwoArgAtanToAtan2(string body)
    {
        var sb = new StringBuilder(body.Length + 16);
        int i = 0;
        while (i < body.Length)
        {
            Match m = Regex.Match(body[i..], @"\batan\s*\(");
            if (!m.Success) { sb.Append(body, i, body.Length - i); break; }
            int start = i + m.Index;
            int openParen = start + m.Length - 1;
            sb.Append(body, i, start - i);
            int depth = 0, commas = 0, closeParen = -1;
            for (int k = openParen; k < body.Length; k++)
            {
                char ch = body[k];
                if (ch == '(') depth++;
                else if (ch == ')') { depth--; if (depth == 0) { closeParen = k; break; } }
                else if (ch == ',' && depth == 1) commas++;
            }
            if (closeParen > openParen && commas == 1)
            {
                sb.Append("atan2(");
                sb.Append(body, openParen + 1, closeParen - openParen);
                i = closeParen + 1;
            }
            else
            {
                sb.Append(body, start, openParen - start + 1);
                i = openParen + 1;
            }
        }
        return sb.ToString();
    }

    private static string RewriteHlslMatrixMultiplications(string body)
    {
        foreach (Match m in Regex.Matches(body, @"\b(?:float2x2|float3x3)\s+(\w+)\b"))
        {
            string matVar = m.Groups[1].Value;
            // SkSL mat 為行優先 (column-major)，HLSL 預設列優先 (row-major)，以 mul(rhs, mat) 等價轉置
            string pattern = $@"\b{Regex.Escape(matVar)}\s*\*\s*";
            var sb = new StringBuilder(body.Length + 16);
            int pos = 0;
            foreach (Match hit in Regex.Matches(body, pattern))
            {
                if (hit.Index < pos) continue;
                sb.Append(body, pos, hit.Index - pos);
                int rhsStart = hit.Index + hit.Length;
                int rhsEnd = FindBalancedOperandEnd(body, rhsStart);
                string rhs = body[rhsStart..rhsEnd].Trim();
                sb.Append(CultureInfo.InvariantCulture, $"mul({rhs}, {matVar})");
                pos = rhsEnd;
            }
            sb.Append(body, pos, body.Length - pos);
            body = sb.ToString();
        }
        return body;
    }

    private static int FindBalancedOperandEnd(string s, int start)
    {
        int i = start;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i < s.Length && s[i] == '(')
        {
            int depth = 0;
            for (; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') { depth--; if (depth == 0) return i + 1; }
            }
            return s.Length;
        }
        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '.')) i++;
        if (i < s.Length && s[i] == '(')
        {
            int depth = 0;
            for (; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') { depth--; if (depth == 0) return i + 1; }
            }
        }
        return i;
    }

    private static string RewriteBodyCommon(string rawBody)
    {
        string body = rawBody;
        body = Regex.Replace(body, @"\bhalf4\b", "float4");
        body = Regex.Replace(body, @"\bhalf3\b", "float3");
        body = Regex.Replace(body, @"\bhalf2\b", "float2");
        body = Regex.Replace(body, @"\bhalf\b", "float");
        return body;
    }

    private static string RewriteMslHelperUniformPassing(string body)
    {
        var helperNames = new HashSet<string>(StringComparer.Ordinal);
        const string declPattern = @"\b(?:float|float2|float3|float4|int|bool|void|float2x2|float3x3)\s+(\w+)\s*\(([^)]*)\)\s*\{";
        body = Regex.Replace(body, declPattern, m =>
        {
            string name = m.Groups[1].Value;
            if (name is "main" or "sksl_main" or "morion_mod" or "if" or "for" or "while" or "switch")
                return m.Value;
            helperNames.Add(name);
            string parms = m.Groups[2].Value.Trim();
            string newParams = parms.Length == 0
                ? "constant MorionUniforms& _ubuf"
                : $"{parms}, constant MorionUniforms& _ubuf";
            string prefix = m.Value[..m.Value.IndexOf('(')];
            return $"{prefix}({newParams}) {{";
        });

        foreach (string helper in helperNames)
        {
            string callPattern = $@"\b{Regex.Escape(helper)}\s*\(";
            var sb = new StringBuilder(body.Length + 32);
            int i = 0;
            while (i < body.Length)
            {
                Match hit = Regex.Match(body[i..], callPattern);
                if (!hit.Success) { sb.Append(body, i, body.Length - i); break; }
                int start = i + hit.Index;
                int openParen = start + hit.Length - 1;
                sb.Append(body, i, openParen + 1 - i);
                int depth = 0, closeParen = -1;
                for (int k = openParen; k < body.Length; k++)
                {
                    if (body[k] == '(') depth++;
                    else if (body[k] == ')') { depth--; if (depth == 0) { closeParen = k; break; } }
                }
                if (closeParen <= openParen) { i = openParen + 1; continue; }
                string inner = body[(openParen + 1)..closeParen];
                bool isDecl = inner.Contains("MorionUniforms& _ubuf", StringComparison.Ordinal);
                if (isDecl)
                {
                    sb.Append(inner).Append(')');
                }
                else
                {
                    sb.Append(inner.Trim().Length == 0 ? "_ubuf)" : $"{inner}, _ubuf)");
                }
                i = closeParen + 1;
            }
            body = sb.ToString();
        }
        return body;
    }

    private static string UniformSwizzle(string uType) => uType switch
    {
        "float2" or "half2" => ".xy",
        "float3" or "half3" => ".xyz",
        "float4" or "half4" => "",
        _ => ".x"
    };
}
