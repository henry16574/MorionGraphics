using System.Globalization;
using System.Text;

namespace Morion.Graphics.Shaders;

/// <summary>SkSL target language.</summary>
public enum SkslTargetLanguage : byte
{
    Hlsl = 0,
    Msl = 1,
    GlslEs300 = 2,
    GlslVulkan450 = 3
}


/// <summary>Zero-Regex cross-platform SkSL lexical transpiler.</summary>
public static class SkslCrossCompiler
{
    private enum TokenKind : byte
    {
        Whitespace,
        Identifier,
        Number,
        Symbol
    }

    private readonly record struct LexToken(TokenKind Kind, string Text);

    private static readonly HashSet<string> SupportedUniformTypes = new(StringComparer.Ordinal)
    {
        "float", "half", "int",
        "float2", "half2", "vec2", "int2",
        "float3", "half3", "vec3", "int3",
        "float4", "half4", "vec4", "int4", "ivec2", "ivec3", "ivec4",
        "mat2", "mat3", "mat4", "float2x2", "float3x3", "float4x4", "half2x2", "half3x3", "half4x4"
    };

    private static readonly HashSet<string> TypeKeywords = new(StringComparer.Ordinal)
    {
        "float", "half", "int", "uint", "bool", "void",
        "float2", "float3", "float4",
        "half2", "half3", "half4",
        "vec2", "vec3", "vec4",
        "int2", "int3", "int4", "ivec2", "ivec3", "ivec4",
        "mat2", "mat3", "mat4",
        "float2x2", "float3x3", "float4x4",
        "half2x2", "half3x3", "half4x4"
    };

    /// <summary>Transpiles RuntimeShader SkSL to target GPU shading language.</summary>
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

        string stripped = StripComments(shader.SkslSource);
        List<LexToken> rawTokens = Tokenize(stripped);
        var uniformTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        List<LexToken> bodyTokens = ExtractUniforms(rawTokens, uniformOrder, uniformTypes);

        if (!HasFunctionCallOrDecl(bodyTokens, "main"))
        {
            error = "SKSL_MAIN_ENTRYPOINT_NOT_FOUND";
            return false;
        }

        sourceCode = target switch
        {
            SkslTargetLanguage.Hlsl => EmitHlsl(bodyTokens, uniformOrder, uniformTypes),
            SkslTargetLanguage.Msl => EmitMsl(bodyTokens, uniformOrder, uniformTypes),
            SkslTargetLanguage.GlslEs300 => EmitGlsl(bodyTokens, uniformOrder, uniformTypes, isVulkan: false),
            SkslTargetLanguage.GlslVulkan450 => EmitGlsl(bodyTokens, uniformOrder, uniformTypes, isVulkan: true),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported SkslTargetLanguage.")
        };
        return true;
    }

    private static string StripComments(string src)
    {
        var sb = new StringBuilder(src.Length);
        int i = 0;
        while (i < src.Length)
        {
            char c = src[i];
            if (c == '\r') { i++; continue; }
            if (c == '/' && i + 1 < src.Length)
            {
                if (src[i + 1] == '/')
                {
                    i += 2;
                    while (i < src.Length && src[i] != '\n') i++;
                    continue;
                }
                if (src[i + 1] == '*')
                {
                    i += 2;
                    while (i < src.Length)
                    {
                        if (src[i] == '\n') sb.Append('\n');
                        if (src[i] == '*' && i + 1 < src.Length && src[i + 1] == '/') { i += 2; break; }
                        i++;
                    }
                    continue;
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static List<LexToken> Tokenize(string src)
    {
        var tokens = new List<LexToken>(Math.Max(32, src.Length / 3)) ;
        int i = 0;
        while (i < src.Length)
        {
            char c = src[i];
            if (char.IsWhiteSpace(c))
            {
                int s = i++;
                while (i < src.Length && char.IsWhiteSpace(src[i])) i++;
                tokens.Add(new LexToken(TokenKind.Whitespace, src[s..i])) ;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                int s = i++;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                tokens.Add(new LexToken(TokenKind.Identifier, src[s..i])) ;
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < src.Length && char.IsDigit(src[i + 1])))
            {
                int s = i++;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '.' ||
                       ((src[i] is '+' or '-') && i > s && (src[i - 1] is 'e' or 'E'))))
                {
                    i++;
                }
                tokens.Add(new LexToken(TokenKind.Number, src[s..i])) ;
            }
            else
            {
                tokens.Add(new LexToken(TokenKind.Symbol, c.ToString())) ;
                i++;
            }
        }
        return tokens;
    }

    private static int NextNonWs(List<LexToken> t, int idx)
    {
        while (idx < t.Count && t[idx].Kind == TokenKind.Whitespace) idx++;
        return idx;
    }

    private static int PrevNonWs(List<LexToken> t, int idx)
    {
        while (idx >= 0 && t[idx].Kind == TokenKind.Whitespace) idx--;
        return idx;
    }

    private static List<LexToken> ExtractUniforms(
        List<LexToken> tokens,
        List<string> uniformOrder,
        Dictionary<string, string> uniformTypes)
    {
        var outTokens = new List<LexToken>(tokens.Count);
        int braceDepth = 0;
        int i = 0;
        while (i < tokens.Count)
        {
            LexToken tk = tokens[i];
            if (tk.Kind == TokenKind.Symbol)
            {
                if (tk.Text == "{") braceDepth++;
                else if (tk.Text == "}") braceDepth = Math.Max(0, braceDepth - 1);
            }

            if (braceDepth == 0 && tk.Kind == TokenKind.Identifier && tk.Text == "uniform")
            {
                int tIdx = NextNonWs(tokens, i + 1);
                if (tIdx < tokens.Count && tokens[tIdx].Kind == TokenKind.Identifier &&
                    SupportedUniformTypes.Contains(tokens[tIdx].Text))
                {
                    string uType = tokens[tIdx].Text;
                    int cur = NextNonWs(tokens, tIdx + 1);
                    var names = new List<string>(2);
                    bool valid = false;
                    while (cur < tokens.Count && tokens[cur].Kind == TokenKind.Identifier)
                    {
                        names.Add(tokens[cur].Text);
                        int sep = NextNonWs(tokens, cur + 1);
                        if (sep < tokens.Count && tokens[sep].Kind == TokenKind.Symbol && tokens[sep].Text == ",")
                        {
                            cur = NextNonWs(tokens, sep + 1);
                            continue;
                        }
                        if (sep < tokens.Count && tokens[sep].Kind == TokenKind.Symbol && tokens[sep].Text == ";")
                        {
                            cur = sep + 1;
                            valid = true;
                        }
                        break;
                    }

                    if (valid && names.Count > 0)
                    {
                        foreach (string uName in names)
                        {
                            if (!uniformTypes.ContainsKey(uName))
                                uniformOrder.Add(uName);
                            uniformTypes[uName] = uType;
                        }
                        i = cur;
                        continue;
                    }
                }
            }

            outTokens.Add(tk);
            i++;
        }
        return outTokens;
    }

    private static bool HasFunctionCallOrDecl(List<LexToken> tokens, string funcName)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == funcName)
            {
                int nxt = NextNonWs(tokens, i + 1);
                if (nxt < tokens.Count && tokens[nxt].Kind == TokenKind.Symbol && tokens[nxt].Text == "(")
                    return true;
            }
        }
        return false;
    }

    private static string EmitHlsl(List<LexToken> bodyTokens, List<string> uniformOrder, Dictionary<string, string> uniformTypes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("cbuffer MorionUniforms : register(b0) {");
        sb.AppendLine("  float4 _morion_rect;");
        foreach (string u in uniformOrder)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {(uniformTypes[u] is "mat4" or "float4x4" or "half4x4" ? "float4x4" : (uniformTypes[u] is "mat3" or "float3x3" or "half3x3" ? "float3x3" : (uniformTypes[u] is "mat2" or "float2x2" or "half2x2" ? "float2x2" : "float4")))} _u_{u};");
        sb.AppendLine("};");
        sb.AppendLine("float morion_mod(float x, float y) { return x - y * floor(x / y); }");
        sb.AppendLine("float2 morion_mod(float2 x, float2 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float3 morion_mod(float3 x, float3 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float4 morion_mod(float4 x, float4 y) { return x - y * floor(x / y); }");

        string body = TransformTokens(bodyTokens, SkslTargetLanguage.Hlsl, uniformTypes, "_u_", out List<MatrixVarBinding> matrixVars, out _);
        body = RewriteHlslMatrixMultiplications(body, matrixVars, uniformTypes);

        sb.AppendLine(body);
        sb.AppendLine("""
            float4 PSMain(float4 pos : SV_Position) : SV_Target
            {
                return saturate(sksl_main(pos.xy + _morion_rect.xy));
            }
            """);
        return sb.ToString();
    }

    private static string EmitMsl(List<LexToken> bodyTokens, List<string> uniformOrder, Dictionary<string, string> uniformTypes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#include <metal_stdlib>");
        sb.AppendLine("using namespace metal;");
        sb.AppendLine();
        sb.AppendLine("struct MorionUniforms {");
        sb.AppendLine("  float4 _morion_rect;");
        foreach (string u in uniformOrder)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {(uniformTypes[u] is "mat4" or "float4x4" or "half4x4" ? "float4x4" : (uniformTypes[u] is "mat3" or "float3x3" or "half3x3" ? "float3x3" : (uniformTypes[u] is "mat2" or "float2x2" or "half2x2" ? "float2x2" : "float4")))} _u_{u};");
        sb.AppendLine("};");
        sb.AppendLine("static inline float morion_mod(float x, float y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float2 morion_mod(float2 x, float2 y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float3 morion_mod(float3 x, float3 y) { return x - y * floor(x / y); }");
        sb.AppendLine("static inline float4 morion_mod(float4 x, float4 y) { return x - y * floor(x / y); }");

        string body = TransformTokens(bodyTokens, SkslTargetLanguage.Msl, uniformTypes, "_ubuf._u_", out _, out HashSet<string> helpers);
        body = RewriteMslSignaturesAndCalls(Tokenize(body), helpers);

        sb.AppendLine(body);
        sb.AppendLine("""
            fragment float4 PSMain(float4 pos [[position]], constant MorionUniforms& _ubuf [[buffer(0)]])
            {
                return clamp(sksl_main(pos.xy + _ubuf._morion_rect.xy, _ubuf), 0.0f, 1.0f);
            }
            """);
        return sb.ToString();
    }

    private static string EmitGlsl(List<LexToken> bodyTokens, List<string> uniformOrder, Dictionary<string, string> uniformTypes, bool isVulkan)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isVulkan ? "#version 450" : "#version 300 es");
        if (!isVulkan) sb.AppendLine("precision highp float;");

        if (isVulkan)
        {
            sb.AppendLine("layout(std140, binding = 0) uniform MorionUniforms {");
            sb.AppendLine("  vec4 _morion_rect;");
            foreach (string u in uniformOrder)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {MapGlslUniformDeclType(uniformTypes[u])} _u_{u};");
            sb.AppendLine("};");
            sb.AppendLine("layout(location = 0) out vec4 morion_fragColor;");
        }
        else
        {
            sb.AppendLine("uniform vec4 _morion_rect;");
            foreach (string u in uniformOrder)
                sb.AppendLine(CultureInfo.InvariantCulture, $"uniform {MapGlslUniformDeclType(uniformTypes[u])} _u_{u};");
            sb.AppendLine("out vec4 morion_fragColor;");
        }

        SkslTargetLanguage lang = isVulkan ? SkslTargetLanguage.GlslVulkan450 : SkslTargetLanguage.GlslEs300;
        string body = TransformTokens(bodyTokens, lang, uniformTypes, "_u_", out _, out _);

        sb.AppendLine(body);
        if (isVulkan)
        {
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

    private readonly record struct MatrixVarBinding(string Name, int ScopeId);

    private static bool IsMatrixTypeName(string type) =>
        type is "mat2" or "mat3" or "mat4" or "float2x2" or "float3x3" or "float4x4" or "half2x2" or "half3x3" or "half4x4";

    private static string MapGlslUniformDeclType(string type) => type switch
    {
        "mat2" or "float2x2" or "half2x2" => "mat2",
        "mat3" or "float3x3" or "half3x3" => "mat3",
        "mat4" or "float4x4" or "half4x4" => "mat4",
        _ => "vec4"
    };

    private static string TransformTokens(
        List<LexToken> tokens,
        SkslTargetLanguage target,
        Dictionary<string, string> uniformTypes,
        string uniformPrefix,
        out List<MatrixVarBinding> matrixVars,
        out HashSet<string> helperFunctions)
    {
        matrixVars = [];
        helperFunctions = new HashSet<string>(StringComparer.Ordinal);
        var scopeStack = new List<HashSet<string>> { new(StringComparer.Ordinal) };
        var scopeMatrixStack = new List<HashSet<string>> { new(StringComparer.Ordinal) };
        var pendingParams = new HashSet<string>(StringComparer.Ordinal);
        var pendingMatrixParams = new HashSet<string>(StringComparer.Ordinal);
        bool inParamList = false;
        int paramParenDepth = 0;
        int pendingDeclIsMatrix = 0; // 0=none, 1=non-matrix, 2=matrix
        int stmtBraceDepth = 0;

        foreach (KeyValuePair<string, string> kv in uniformTypes)
        {
            if (IsMatrixTypeName(kv.Value))
                scopeMatrixStack[0].Add(kv.Key);
        }

        var sb = new StringBuilder(tokens.Count * 4);
        for (int i = 0; i < tokens.Count; i++)
        {
            LexToken tk = tokens[i];
            if (tk.Kind == TokenKind.Symbol)
            {
                if (tk.Text == "(")
                {
                    if (inParamList) paramParenDepth++;
                }
                else if (tk.Text == ")")
                {
                    if (inParamList)
                    {
                        paramParenDepth--;
                        if (paramParenDepth <= 0) inParamList = false;
                    }
                }
                else if (tk.Text == ";")
                {
                    if (!inParamList)
                    {
                        pendingParams.Clear();
                        pendingMatrixParams.Clear();
                        pendingDeclIsMatrix = 0;
                    }
                }
                else if (tk.Text == ",")
                {
                    if (!inParamList && pendingDeclIsMatrix != 0)
                    {
                        int nextId = NextNonWs(tokens, i + 1);
                        if (nextId < tokens.Count && tokens[nextId].Kind == TokenKind.Identifier)
                        {
                            string extraName = tokens[nextId].Text;
                            scopeStack[^1].Add(extraName);
                            if (pendingDeclIsMatrix == 2)
                            {
                                scopeMatrixStack[^1].Add(extraName);
                                matrixVars.Add(new MatrixVarBinding(extraName, stmtBraceDepth));
                            }
                            else
                            {
                                scopeMatrixStack[^1].Remove(extraName);
                            }
                        }
                    }
                }
                else if (tk.Text == "{")
                {
                    stmtBraceDepth++;
                    var nextScope = new HashSet<string>(pendingParams, StringComparer.Ordinal);
                    var nextMatScope = new HashSet<string>(pendingMatrixParams, StringComparer.Ordinal);
                    pendingParams.Clear();
                    pendingMatrixParams.Clear();
                    pendingDeclIsMatrix = 0;
                    scopeStack.Add(nextScope);
                    scopeMatrixStack.Add(nextMatScope);
                }
                else if (tk.Text == "}")
                {
                    stmtBraceDepth = Math.Max(0, stmtBraceDepth - 1);
                    if (scopeStack.Count > 1)
                    {
                        scopeStack.RemoveAt(scopeStack.Count - 1);
                        scopeMatrixStack.RemoveAt(scopeMatrixStack.Count - 1);
                    }
                }
                sb.Append(tk.Text);
                continue;
            }

            if (tk.Kind != TokenKind.Identifier)
            {
                sb.Append(tk.Text);
                continue;
            }

            string id = tk.Text;
            int prev = PrevNonWs(tokens, i - 1);
            int next = NextNonWs(tokens, i + 1);
            bool afterDot = prev >= 0 && tokens[prev].Kind == TokenKind.Symbol && tokens[prev].Text == ".";
            bool beforeParen = next < tokens.Count && tokens[next].Kind == TokenKind.Symbol && tokens[next].Text == "(";

            if (!afterDot && TypeKeywords.Contains(id))
            {
                bool isMatrixType = IsMatrixTypeName(id);
                if (!beforeParen && next < tokens.Count && tokens[next].Kind == TokenKind.Identifier)
                {
                    string declName = tokens[next].Text;
                    int afterDecl = NextNonWs(tokens, next + 1);
                    bool isFuncDecl = scopeStack.Count == 1 && afterDecl < tokens.Count &&
                                      tokens[afterDecl].Kind == TokenKind.Symbol && tokens[afterDecl].Text == "(";
                    if (isFuncDecl)
                    {
                        if (declName is not ("main" or "sksl_main" or "morion_mod"))
                            helperFunctions.Add(declName);
                        inParamList = true;
                        paramParenDepth = 0;
                        pendingParams.Clear();
                        pendingMatrixParams.Clear();
                    }
                    else if (inParamList)
                    {
                        pendingParams.Add(declName);
                        if (isMatrixType)
                        {
                            pendingMatrixParams.Add(declName);
                            matrixVars.Add(new MatrixVarBinding(declName, stmtBraceDepth + 1));
                        }
                    }
                    else
                    {
                        scopeStack[^1].Add(declName);
                        pendingDeclIsMatrix = isMatrixType ? 2 : 1;
                        if (isMatrixType)
                        {
                            scopeMatrixStack[^1].Add(declName);
                            matrixVars.Add(new MatrixVarBinding(declName, stmtBraceDepth));
                        }
                        else
                        {
                            scopeMatrixStack[^1].Remove(declName);
                        }
                    }
                }

                sb.Append(MapTypeKeyword(id, target));
                continue;
            }

            if (!afterDot && beforeParen)
            {
                if (id == "main") { sb.Append("sksl_main"); continue; }
                if (target == SkslTargetLanguage.Hlsl)
                {
                    if (id == "mix") { sb.Append("lerp"); continue; }
                    if (id == "fract") { sb.Append("frac"); continue; }
                    if (id == "mod") { sb.Append("morion_mod"); continue; }
                    if (id == "atan" && IsTwoArgumentCall(tokens, next)) { sb.Append("atan2"); continue; }
                }
                else if (target == SkslTargetLanguage.Msl)
                {
                    if (id == "mod") { sb.Append("morion_mod"); continue; }
                    if (id == "atan" && IsTwoArgumentCall(tokens, next)) { sb.Append("atan2"); continue; }
                }
            }

            if (!afterDot && !beforeParen && uniformTypes.TryGetValue(id, out string? uType) &&
                !IsShadowed(id, scopeStack, pendingParams))
            {
                sb.Append(FormatUniformAccess(uniformPrefix, id, uType, target));
                continue;
            }

            sb.Append(id);
        }
        return sb.ToString();
    }

    private static bool IsShadowed(string name, List<HashSet<string>> scopeStack, HashSet<string> pendingParams)
    {
        if (pendingParams.Contains(name)) return true;
        for (int i = scopeStack.Count - 1; i >= 0; i--)
        {
            if (scopeStack[i].Contains(name)) return true;
        }
        return false;
    }

    private static string MapTypeKeyword(string type, SkslTargetLanguage target)
    {
        bool glsl = target is SkslTargetLanguage.GlslEs300 or SkslTargetLanguage.GlslVulkan450;
        if (glsl)
        {
            return type switch
            {
                "half" => "float",
                "half2" or "float2" => "vec2",
                "half3" or "float3" => "vec3",
                "half4" or "float4" => "vec4",
                "int2" => "ivec2",
                "int3" => "ivec3",
                "int4" => "ivec4",
                "float2x2" or "half2x2" => "mat2",
                "float3x3" or "half3x3" => "mat3",
                "float4x4" or "half4x4" => "mat4",
                _ => type
            };
        }

        return type switch
        {
            "half" => "float",
            "half2" or "vec2" => "float2",
            "half3" or "vec3" => "float3",
            "half4" or "vec4" => "float4",
            "ivec2" => "int2",
            "ivec3" => "int3",
            "ivec4" => "int4",
            "mat2" or "half2x2" => "float2x2",
            "mat3" or "half3x3" => "float3x3",
            "mat4" or "half4x4" => "float4x4",
            _ => type
        };
    }

    private static string FormatUniformAccess(string prefix, string name, string uType, SkslTargetLanguage target)
    {
        bool glsl = target is SkslTargetLanguage.GlslEs300 or SkslTargetLanguage.GlslVulkan450;
        return uType switch
        {
            "int" => $"int({prefix}{name}.x)",
            "int2" => glsl ? $"ivec2({prefix}{name}.xy)" : $"int2({prefix}{name}.xy)",
            "int3" => glsl ? $"ivec3({prefix}{name}.xyz)" : $"int3({prefix}{name}.xyz)",
            "int4" => glsl ? $"ivec4({prefix}{name})" : $"int4({prefix}{name})",
            "float2" or "half2" or "vec2" => $"({prefix}{name}.xy)",
            "float3" or "half3" or "vec3" => $"({prefix}{name}.xyz)",
            "float4" or "half4" or "vec4" => $"({prefix}{name})",
            "mat2" or "mat3" or "mat4" or
            "float2x2" or "float3x3" or "float4x4" or
            "half2x2" or "half3x3" or "half4x4" => $"{prefix}{name}",
            _ => $"({prefix}{name}.x)"
        };
    }

    private static bool IsTwoArgumentCall(List<LexToken> tokens, int openParenIdx)
    {
        int depth = 0, commas = 0;
        for (int i = openParenIdx; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TokenKind.Symbol) continue;
            if (tokens[i].Text == "(") depth++;
            else if (tokens[i].Text == ")")
            {
                depth--;
                if (depth == 0) return commas == 1;
            }
            else if (tokens[i].Text == "," && depth == 1) commas++;
        }
        return false;
    }

    private static string RewriteHlslMatrixMultiplications(
        string body, List<MatrixVarBinding> matrixVars, Dictionary<string, string> uniformTypes)
    {
        var allMatNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (MatrixVarBinding b in matrixVars) allMatNames.Add(b.Name);
        foreach (KeyValuePair<string, string> kv in uniformTypes)
        {
            if (IsMatrixTypeName(kv.Value))
                allMatNames.Add("_u_" + kv.Key);
        }
        if (allMatNames.Count == 0) return body;

        for (int pass = 0; pass < 4; pass++)
        {
            List<LexToken> tks = Tokenize(body);
            var sb = new StringBuilder(body.Length + 16);
            var localScopes = new List<HashSet<string>> { new(StringComparer.Ordinal) };
            var localNonMatrixScopes = new List<HashSet<string>> { new(StringComparer.Ordinal) };
            foreach (KeyValuePair<string, string> kv in uniformTypes)
            {
                if (IsMatrixTypeName(kv.Value))
                    localScopes[0].Add("_u_" + kv.Key);
            }
            var pendingMat = new HashSet<string>(StringComparer.Ordinal);
            var pendingNonMat = new HashSet<string>(StringComparer.Ordinal);
            bool inParam = false;
            int paramDepth = 0;
            bool changed = false;

            int i = 0;
            while (i < tks.Count)
            {
                LexToken tk = tks[i];
                if (tk.Kind == TokenKind.Symbol)
                {
                    if (tk.Text == "(" && inParam) paramDepth++;
                    else if (tk.Text == ")" && inParam)
                    {
                        paramDepth--;
                        if (paramDepth <= 0) inParam = false;
                    }
                    else if (tk.Text == ";" && !inParam)
                    {
                        pendingMat.Clear();
                        pendingNonMat.Clear();
                    }
                    else if (tk.Text == "{")
                    {
                        localScopes.Add(new HashSet<string>(pendingMat, StringComparer.Ordinal));
                        localNonMatrixScopes.Add(new HashSet<string>(pendingNonMat, StringComparer.Ordinal));
                        pendingMat.Clear();
                        pendingNonMat.Clear();
                    }
                    else if (tk.Text == "}" && localScopes.Count > 1)
                    {
                        localScopes.RemoveAt(localScopes.Count - 1);
                        localNonMatrixScopes.RemoveAt(localNonMatrixScopes.Count - 1);
                    }
                    sb.Append(tk.Text);
                    i++;
                    continue;
                }

                if (tk.Kind == TokenKind.Identifier)
                {
                    int prev = PrevNonWs(tks, i - 1);
                    int next = NextNonWs(tks, i + 1);
                    bool afterDot = prev >= 0 && tks[prev].Kind == TokenKind.Symbol && tks[prev].Text == ".";
                    if (!afterDot && TypeKeywords.Contains(tk.Text) && next < tks.Count && tks[next].Kind == TokenKind.Identifier)
                    {
                        bool isMatDecl = IsMatrixTypeName(tk.Text);
                        string dName = tks[next].Text;
                        int afterD = NextNonWs(tks, next + 1);
                        if (localScopes.Count == 1 && afterD < tks.Count && tks[afterD].Kind == TokenKind.Symbol && tks[afterD].Text == "(")
                        {
                            inParam = true;
                            paramDepth = 0;
                        }
                        else if (inParam)
                        {
                            if (isMatDecl) pendingMat.Add(dName);
                            else pendingNonMat.Add(dName);
                        }
                        else
                        {
                            if (isMatDecl) { localScopes[^1].Add(dName); localNonMatrixScopes[^1].Remove(dName); }
                            else { localNonMatrixScopes[^1].Add(dName); localScopes[^1].Remove(dName); }
                        }
                        sb.Append(tk.Text);
                        i++;
                        continue;
                    }

                    bool isMatVar = !afterDot && IsInMatrixScope(tk.Text, localScopes, localNonMatrixScopes);
                    bool isChainedMul = !afterDot && tk.Text == "mul" && next < tks.Count && tks[next].Kind == TokenKind.Symbol && tks[next].Text == "(";

                    if (isMatVar)
                    {
                        int starIdx = next;
                        if (starIdx < tks.Count && tks[starIdx].Kind == TokenKind.Symbol && tks[starIdx].Text == "*")
                        {
                            int rhsStartTok = NextNonWs(tks, starIdx + 1);
                            if (rhsStartTok < tks.Count)
                            {
                                int rhsEndTok = FindOperandEndToken(tks, rhsStartTok);
                                var rhsSb = new StringBuilder();
                                for (int k = rhsStartTok; k <= rhsEndTok; k++) rhsSb.Append(tks[k].Text);
                                sb.Append(CultureInfo.InvariantCulture, $"mul({rhsSb.ToString().Trim()}, {tk.Text})");
                                i = rhsEndTok + 1;
                                changed = true;
                                continue;
                            }
                        }
                    }
                    else if (isChainedMul)
                    {
                        int closeIdx = FindMatchingCloseParen(tks, next);
                        int starIdx = NextNonWs(tks, closeIdx + 1);
                        if (starIdx < tks.Count && tks[starIdx].Kind == TokenKind.Symbol && tks[starIdx].Text == "*")
                        {
                            // Rewrite mul(rhsMat, lhsMat) * v => mul(v, mul(rhsMat, lhsMat)) only when first arg is also a matrix var
                            int firstArg = NextNonWs(tks, next + 1);
                            if (firstArg < closeIdx && tks[firstArg].Kind == TokenKind.Identifier &&
                                IsInMatrixScope(tks[firstArg].Text, localScopes, localNonMatrixScopes))
                            {
                                int rhsStartTok = NextNonWs(tks, starIdx + 1);
                                if (rhsStartTok < tks.Count)
                                {
                                    int rhsEndTok = FindOperandEndToken(tks, rhsStartTok);
                                    var lhsSb = new StringBuilder();
                                    for (int k = i; k <= closeIdx; k++) lhsSb.Append(tks[k].Text);
                                    var rhsSb = new StringBuilder();
                                    for (int k = rhsStartTok; k <= rhsEndTok; k++) rhsSb.Append(tks[k].Text);
                                    sb.Append(CultureInfo.InvariantCulture, $"mul({rhsSb.ToString().Trim()}, {lhsSb})");
                                    i = rhsEndTok + 1;
                                    changed = true;
                                    continue;
                                }
                            }
                        }
                    }
                }

                sb.Append(tk.Text);
                i++;
            }

            body = sb.ToString();
            if (!changed) break;
        }
        return body;
    }

    private static bool IsInMatrixScope(string name, List<HashSet<string>> matScopes, List<HashSet<string>> nonMatScopes)
    {
        for (int s = matScopes.Count - 1; s >= 0; s--)
        {
            if (nonMatScopes[s].Contains(name)) return false;
            if (matScopes[s].Contains(name)) return true;
        }
        return false;
    }

    private static int FindOperandEndToken(List<LexToken> tks, int start)
    {
        int i = start;
        while (i < tks.Count && tks[i].Kind == TokenKind.Symbol && tks[i].Text is "-" or "+")
            i = NextNonWs(tks, i + 1);
        if (i >= tks.Count) return tks.Count - 1;

        int last;
        if (tks[i].Kind == TokenKind.Symbol && tks[i].Text == "(")
        {
            last = FindMatchingCloseParen(tks, i);
            i = last + 1;
        }
        else
        {
            last = i;
            i++;
        }

        while (i < tks.Count)
        {
            if (tks[i].Kind == TokenKind.Whitespace)
            {
                int peek = NextNonWs(tks, i);
                if (peek < tks.Count && tks[peek].Kind == TokenKind.Symbol && tks[peek].Text == "(" && last == start)
                {
                    last = FindMatchingCloseParen(tks, peek);
                    i = last + 1;
                    continue;
                }
                break;
            }
            if (tks[i].Kind == TokenKind.Symbol && tks[i].Text == ".")
            {
                last = i++;
                if (i < tks.Count && tks[i].Kind == TokenKind.Identifier) last = i++;
                continue;
            }
            if (tks[i].Kind == TokenKind.Symbol && tks[i].Text == "(")
            {
                last = FindMatchingCloseParen(tks, i);
                i = last + 1;
                continue;
            }
            if (tks[i].Kind == TokenKind.Symbol && tks[i].Text == "[")
            {
                last = FindMatchingCloseBracket(tks, i);
                i = last + 1;
                continue;
            }
            break;
        }
        return last;
    }

    private static int FindMatchingCloseBracket(List<LexToken> tks, int openIdx)
    {
        int depth = 0;
        for (int i = openIdx; i < tks.Count; i++)
        {
            if (tks[i].Kind != TokenKind.Symbol) continue;
            if (tks[i].Text == "[") depth++;
            else if (tks[i].Text == "]")
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return tks.Count - 1;
    }

    private static int FindMatchingCloseParen(List<LexToken> tks, int openIdx)
    {
        int depth = 0;
        for (int i = openIdx; i < tks.Count; i++)
        {
            if (tks[i].Kind != TokenKind.Symbol) continue;
            if (tks[i].Text == "(") depth++;
            else if (tks[i].Text == ")")
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return tks.Count - 1;
    }

    private static string RewriteMslSignaturesAndCalls(List<LexToken> tks, HashSet<string> helpers)
    {
        var sb = new StringBuilder(tks.Count * 4);
        int braceDepth = 0;
        int i = 0;
        while (i < tks.Count)
        {
            LexToken tk = tks[i];
            if (tk.Kind == TokenKind.Symbol)
            {
                if (tk.Text == "{") braceDepth++;
                else if (tk.Text == "}") braceDepth = Math.Max(0, braceDepth - 1);
            }

            if (tk.Kind == TokenKind.Identifier && (tk.Text == "sksl_main" || helpers.Contains(tk.Text)))
            {
                int openIdx = NextNonWs(tks, i + 1);
                if (openIdx < tks.Count && tks[openIdx].Kind == TokenKind.Symbol && tks[openIdx].Text == "(")
                {
                    int closeIdx = FindMatchingCloseParen(tks, openIdx);
                    int afterClose = NextNonWs(tks, closeIdx + 1);
                    bool isDecl = braceDepth == 0 && afterClose < tks.Count &&
                                  tks[afterClose].Kind == TokenKind.Symbol && tks[afterClose].Text == "{";

                    var innerSlice = tks.GetRange(openIdx + 1, Math.Max(0, closeIdx - openIdx - 1));
                    string inner = isDecl
                        ? string.Concat(innerSlice.ConvertAll(static t => t.Text))
                        : RewriteMslSignaturesAndCalls(innerSlice, helpers);
                    bool emptyInner = string.IsNullOrWhiteSpace(inner);

                    sb.Append(tk.Text).Append('(');
                    if (isDecl)
                    {
                        sb.Append(emptyInner ? "constant MorionUniforms& _ubuf)" : $"{inner.Trim()}, constant MorionUniforms& _ubuf)");
                    }
                    else
                    {
                        sb.Append(emptyInner ? "_ubuf)" : $"{inner}, _ubuf)");
                    }
                    i = closeIdx + 1;
                    continue;
                }
            }

            sb.Append(tk.Text);
            i++;
        }
        return sb.ToString();
    }
}
