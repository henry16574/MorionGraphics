using System.Globalization;

namespace Morion.Graphics.Lottie;

internal enum LottieExprValueKind : byte
{
    Null = 0,
    Number = 1,
    Bool = 2,
    String = 3,
    Vector = 4,
    ObjectRef = 5
}

internal enum LottieExprObjectKind : byte
{
    None = 0,
    ThisComp = 1,
    Layer = 2,
    Transform = 3,
    Property = 4,
    Math = 5,
    Keyframe = 6
}

internal readonly struct LottieExprValue
{
    public readonly LottieExprValueKind Kind;
    public readonly double Num;
    public readonly bool Flag;
    public readonly string? Str;
    public readonly float[]? Vec;
    public readonly LottieExprObjectKind ObjKind;
    public readonly int ObjArg;
    public readonly LottieAnimatedProperty? PropRef;
    public readonly LottieLayer? LayerRef;

    private LottieExprValue(
        LottieExprValueKind kind, double num = 0, bool flag = false,
        string? str = null, float[]? vec = null,
        LottieExprObjectKind objKind = LottieExprObjectKind.None, int objArg = 0,
        LottieAnimatedProperty? propRef = null, LottieLayer? layerRef = null)
    {
        Kind = kind; Num = num; Flag = flag; Str = str; Vec = vec; ObjKind = objKind; ObjArg = objArg;
        PropRef = propRef; LayerRef = layerRef;
    }

    public static LottieExprValue Null => new(LottieExprValueKind.Null);
    public static LottieExprValue Number(double n) => new(LottieExprValueKind.Number, num: n);
    public static LottieExprValue Boolean(bool b) => new(LottieExprValueKind.Bool, num: b ? 1 : 0, flag: b);
    public static LottieExprValue String(string s) => new(LottieExprValueKind.String, str: s);
    public static LottieExprValue Vector(float[] v) => new(LottieExprValueKind.Vector, num: v.Length > 0 ? v[0] : 0, vec: v);
    public static LottieExprValue Object(LottieExprObjectKind kind, int arg = 0) => new(LottieExprValueKind.ObjectRef, objKind: kind, objArg: arg);
    public static LottieExprValue Property(LottieAnimatedProperty prop, LottieLayer? owner, float[] evaluated) =>
        new(LottieExprValueKind.ObjectRef, num: evaluated.Length > 0 ? evaluated[0] : 0, vec: evaluated,
            objKind: LottieExprObjectKind.Property, propRef: prop, layerRef: owner);

    public double AsScalar(double fallback = 0.0) => Kind switch
    {
        LottieExprValueKind.Number => Num,
        LottieExprValueKind.Bool => Flag ? 1.0 : 0.0,
        LottieExprValueKind.Vector => Vec is { Length: > 0 } ? Vec[0] : fallback,
        LottieExprValueKind.ObjectRef when ObjKind == LottieExprObjectKind.Property => Vec is { Length: > 0 } ? Vec[0] : fallback,
        LottieExprValueKind.String => double.TryParse(Str, CultureInfo.InvariantCulture, out double v) ? v : fallback,
        _ => fallback
    };

    public bool AsBool() => Kind switch
    {
        LottieExprValueKind.Bool => Flag,
        LottieExprValueKind.Number => Math.Abs(Num) > 1e-9 && !double.IsNaN(Num),
        LottieExprValueKind.String => !string.IsNullOrEmpty(Str),
        LottieExprValueKind.Vector => Vec is { Length: > 0 },
        LottieExprValueKind.ObjectRef => true,
        _ => false
    };

    public float[] AsFloatArray() => Kind switch
    {
        LottieExprValueKind.Vector => Vec ?? [],
        LottieExprValueKind.ObjectRef when ObjKind == LottieExprObjectKind.Property => Vec ?? [],
        LottieExprValueKind.Number => [(float)Num],
        LottieExprValueKind.Bool => [Flag ? 1f : 0f],
        _ => []
    };
}

internal enum LTokKind : byte
{
    Id, Num, Str, Op, LParen, RParen, LBrace, RBrace, LBracket, RBracket,
    Comma, Semi, Dot, Question, Colon, Eof
}

internal readonly record struct LTok(LTokKind Kind, string Text);

internal abstract class LStmt;
internal sealed class LBlockStmt(List<LStmt> stmts) : LStmt { public readonly List<LStmt> Stmts = stmts; }
internal sealed class LExprStmt(LExpr expr) : LStmt { public readonly LExpr Expr = expr; }
internal sealed class LReturnStmt(LExpr? expr) : LStmt { public readonly LExpr? Expr = expr; }
internal sealed class LVarDeclStmt(string name, LExpr? init) : LStmt { public readonly string Name = name; public readonly LExpr? Init = init; }
internal sealed class LIfStmt(LExpr cond, LStmt thenBranch, LStmt? elseBranch) : LStmt
{
    public readonly LExpr Cond = cond; public readonly LStmt Then = thenBranch; public readonly LStmt? Else = elseBranch;
}
internal sealed class LForStmt(LStmt? init, LExpr? cond, LExpr? post, LStmt body) : LStmt
{
    public readonly LStmt? Init = init; public readonly LExpr? Cond = cond; public readonly LExpr? Post = post; public readonly LStmt Body = body;
}
internal sealed class LWhileStmt(LExpr cond, LStmt body) : LStmt
{
    public readonly LExpr Cond = cond; public readonly LStmt Body = body;
}
internal sealed class LBreakStmt : LStmt;
internal sealed class LContinueStmt : LStmt;

internal abstract class LExpr;
internal sealed class LNumExpr(double val) : LExpr { public readonly double Val = val; }
internal sealed class LStrExpr(string val) : LExpr { public readonly string Val = val; }
internal sealed class LBoolExpr(bool val) : LExpr { public readonly bool Val = val; }
internal sealed class LIdExpr(string name) : LExpr { public readonly string Name = name; }
internal sealed class LArrayExpr(List<LExpr> items) : LExpr { public readonly List<LExpr> Items = items; }
internal sealed class LUnaryExpr(string op, LExpr inner) : LExpr { public readonly string Op = op; public readonly LExpr Inner = inner; }
internal sealed class LPostfixExpr(LExpr target, string op) : LExpr { public readonly LExpr Target = target; public readonly string Op = op; }
internal sealed class LBinaryExpr(string op, LExpr left, LExpr right) : LExpr
{
    public readonly string Op = op; public readonly LExpr Left = left; public readonly LExpr Right = right;
}
internal sealed class LTernaryExpr(LExpr cond, LExpr tExpr, LExpr fExpr) : LExpr
{
    public readonly LExpr Cond = cond; public readonly LExpr TrueExpr = tExpr; public readonly LExpr FalseExpr = fExpr;
}
internal sealed class LAssignExpr(string name, LExpr? indexExpr, string op, LExpr value) : LExpr
{
    public readonly string Name = name; public readonly LExpr? IndexExpr = indexExpr; public readonly string Op = op; public readonly LExpr Value = value;
}
internal sealed class LMemberExpr(LExpr target, string member) : LExpr { public readonly LExpr Target = target; public readonly string Member = member; }
internal sealed class LIndexExpr(LExpr target, LExpr index) : LExpr { public readonly LExpr Target = target; public readonly LExpr Index = index; }
internal sealed class LCallExpr(LExpr callee, List<LExpr> args) : LExpr { public readonly LExpr Callee = callee; public readonly List<LExpr> Args = args; }

internal sealed class LottieExpressionProgram(List<LStmt> statements)
{
    public readonly List<LStmt> Statements = statements;
}

/// <summary>純託管 Lottie / After Effects JS 表達式詞法與遞迴下降 AST 解析器。</summary>
internal static class LottieExpressionParser
{
    public static bool TryParse(string? source, out LottieExpressionProgram? program)
    {
        program = null;
        if (string.IsNullOrWhiteSpace(source)) return false;

        try
        {
            List<LTok> toks = Tokenize(source);
            int pos = 0;
            var stmts = new List<LStmt>();
            while (pos < toks.Count && !At(toks, pos, LTokKind.Eof))
            {
                stmts.Add(ParseStatement(toks, ref pos, 0));
            }
            program = new LottieExpressionProgram(stmts);
            return stmts.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static List<LTok> Tokenize(string src)
    {
        var list = new List<LTok>();
        int i = 0, n = src.Length;
        while (i < n)
        {
            char ch = src[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '/' && i + 1 < n && src[i + 1] == '/')
            {
                while (i < n && src[i] != '\n') i++;
                continue;
            }
            if (ch == '/' && i + 1 < n && src[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/')) i++;
                i = Math.Min(n, i + 2);
                continue;
            }
            if (ch is '\'' or '"')
            {
                char quote = ch; i++;
                var sb = new System.Text.StringBuilder();
                while (i < n && src[i] != quote)
                {
                    if (src[i] == '\\' && i + 1 < n)
                    {
                        i++;
                        sb.Append(src[i] switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            _ => src[i]
                        });
                    }
                    else
                    {
                        sb.Append(src[i]);
                    }
                    i++;
                }
                list.Add(new LTok(LTokKind.Str, sb.ToString()));
                if (i < n) i++;
                continue;
            }
            if (char.IsDigit(ch) || (ch == '.' && i + 1 < n && char.IsDigit(src[i + 1])))
            {
                int start = i;
                while (i < n && (char.IsDigit(src[i]) || src[i] == '.')) i++;
                if (i < n && src[i] is 'e' or 'E')
                {
                    int expPos = i + 1;
                    if (expPos < n && src[expPos] is '+' or '-') expPos++;
                    if (expPos < n && char.IsDigit(src[expPos]))
                    {
                        i = expPos;
                        while (i < n && char.IsDigit(src[i])) i++;
                    }
                }
                list.Add(new LTok(LTokKind.Num, src[start..i]));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_' || ch == '$')
            {
                int start = i;
                while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_' || src[i] == '$')) i++;
                list.Add(new LTok(LTokKind.Id, src[start..i]));
                continue;
            }

            if (i + 2 < n && src.AsSpan(i, 3) is "===" or "!==")
            {
                list.Add(new LTok(LTokKind.Op, src[i..(i + 2)]));
                i += 3;
                continue;
            }
            if (i + 1 < n && src.AsSpan(i, 2) is "==" or "!=" or "<=" or ">=" or "&&" or "||" or "+=" or "-=" or "*=" or "/=" or "++" or "--")
            {
                list.Add(new LTok(LTokKind.Op, src[i..(i + 2)]));
                i += 2;
                continue;
            }

            LTokKind k = ch switch
            {
                '(' => LTokKind.LParen,
                ')' => LTokKind.RParen,
                '{' => LTokKind.LBrace,
                '}' => LTokKind.RBrace,
                '[' => LTokKind.LBracket,
                ']' => LTokKind.RBracket,
                ',' => LTokKind.Comma,
                ';' => LTokKind.Semi,
                '.' => LTokKind.Dot,
                '?' => LTokKind.Question,
                ':' => LTokKind.Colon,
                _ => LTokKind.Op
            };
            list.Add(new LTok(k, ch.ToString()));
            i++;
        }
        list.Add(new LTok(LTokKind.Eof, ""));
        return list;
    }

    private static bool At(List<LTok> t, int p, LTokKind k, string? text = null) =>
        p < t.Count && t[p].Kind == k && (text is null || t[p].Text == text);

    private static void SkipSemi(List<LTok> t, ref int p) { while (At(t, p, LTokKind.Semi)) p++; }

    private const int MaxParseDepth = 64;

    private static void CheckDepth(int depth)
    {
        if (depth > MaxParseDepth) throw new InvalidOperationException("Expression nesting exceeds maximum depth.");
    }

    private static LStmt ParseStatement(List<LTok> t, ref int p, int depth = 0)
    {
        CheckDepth(depth);
        SkipSemi(t, ref p);
        if (At(t, p, LTokKind.LBrace))
        {
            p++;
            var list = new List<LStmt>();
            while (p < t.Count && !At(t, p, LTokKind.RBrace) && !At(t, p, LTokKind.Eof)) list.Add(ParseStatement(t, ref p, depth + 1));
            if (At(t, p, LTokKind.RBrace)) p++;
            return new LBlockStmt(list);
        }
        if (At(t, p, LTokKind.Id, "var") || At(t, p, LTokKind.Id, "let") || At(t, p, LTokKind.Id, "const"))
        {
            p++;
            if (p >= t.Count || At(t, p, LTokKind.Eof)) throw new InvalidOperationException("Expected identifier after variable declaration.");
            string name = t[p++].Text;
            LExpr? init = null;
            if (At(t, p, LTokKind.Op, "=")) { p++; init = ParseExpr(t, ref p, depth + 1); }
            SkipSemi(t, ref p);
            return new LVarDeclStmt(name, init);
        }
        if (At(t, p, LTokKind.Id, "return"))
        {
            p++;
            LExpr? ret = p >= t.Count || At(t, p, LTokKind.Eof) || At(t, p, LTokKind.Semi) || At(t, p, LTokKind.RBrace) ? null : ParseExpr(t, ref p, depth + 1);
            SkipSemi(t, ref p);
            return new LReturnStmt(ret);
        }
        if (At(t, p, LTokKind.Id, "break"))
        {
            p++;
            SkipSemi(t, ref p);
            return new LBreakStmt();
        }
        if (At(t, p, LTokKind.Id, "continue"))
        {
            p++;
            SkipSemi(t, ref p);
            return new LContinueStmt();
        }
        if (At(t, p, LTokKind.Id, "if"))
        {
            p++;
            if (At(t, p, LTokKind.LParen)) p++;
            LExpr cond = ParseExpr(t, ref p, depth + 1);
            if (At(t, p, LTokKind.RParen)) p++;
            LStmt thenS = ParseStatement(t, ref p, depth + 1);
            LStmt? elseS = null;
            if (At(t, p, LTokKind.Id, "else")) { p++; elseS = ParseStatement(t, ref p, depth + 1); }
            return new LIfStmt(cond, thenS, elseS);
        }
        if (At(t, p, LTokKind.Id, "while"))
        {
            p++;
            if (At(t, p, LTokKind.LParen)) p++;
            LExpr cond = ParseExpr(t, ref p, depth + 1);
            if (At(t, p, LTokKind.RParen)) p++;
            return new LWhileStmt(cond, ParseStatement(t, ref p, depth + 1));
        }
        if (At(t, p, LTokKind.Id, "for"))
        {
            p++;
            if (At(t, p, LTokKind.LParen)) p++;
            LStmt? init = null;
            if (At(t, p, LTokKind.Semi)) p++;
            else init = ParseStatement(t, ref p, depth + 1);
            LExpr? cond = At(t, p, LTokKind.Semi) ? null : ParseExpr(t, ref p, depth + 1);
            SkipSemi(t, ref p);
            LExpr? post = At(t, p, LTokKind.RParen) ? null : ParseExpr(t, ref p, depth + 1);
            if (At(t, p, LTokKind.RParen)) p++;
            return new LForStmt(init, cond, post, ParseStatement(t, ref p, depth + 1));
        }

        LExpr e = ParseExpr(t, ref p, depth + 1);
        SkipSemi(t, ref p);
        return new LExprStmt(e);
    }

    private static LExpr ParseExpr(List<LTok> t, ref int p, int depth = 0) => ParseAssign(t, ref p, depth);

    private static LExpr ParseAssign(List<LTok> t, ref int p, int depth)
    {
        CheckDepth(depth);
        LExpr lhs = ParseTernary(t, ref p, depth + 1);
        if (At(t, p, LTokKind.Op) && t[p].Text is "=" or "+=" or "-=" or "*=" or "/=")
        {
            string op = t[p++].Text;
            LExpr rhs = ParseAssign(t, ref p, depth + 1);
            if (lhs is LIdExpr id) return new LAssignExpr(id.Name, null, op, rhs);
            if (lhs is LIndexExpr idx && idx.Target is LIdExpr arrId) return new LAssignExpr(arrId.Name, idx.Index, op, rhs);
        }
        return lhs;
    }

    private static LExpr ParseTernary(List<LTok> t, ref int p, int depth)
    {
        CheckDepth(depth);
        LExpr c = ParseOr(t, ref p, depth + 1);
        if (At(t, p, LTokKind.Question))
        {
            p++;
            LExpr a = ParseExpr(t, ref p, depth + 1);
            if (At(t, p, LTokKind.Colon)) p++;
            LExpr b = ParseTernary(t, ref p, depth + 1);
            return new LTernaryExpr(c, a, b);
        }
        return c;
    }

    private static LExpr ParseOr(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseAnd(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op, "||")) { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseAnd(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseAnd(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseEq(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op, "&&")) { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseEq(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseEq(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseRel(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op) && t[p].Text is "==" or "!=") { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseRel(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseRel(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseAdd(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op) && t[p].Text is "<" or ">" or "<=" or ">=") { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseAdd(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseAdd(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseMul(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op) && t[p].Text is "+" or "-") { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseMul(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseMul(List<LTok> t, ref int p, int depth)
    {
        LExpr l = ParseUnary(t, ref p, depth + 1);
        while (At(t, p, LTokKind.Op) && t[p].Text is "*" or "/" or "%") { string op = t[p++].Text; l = new LBinaryExpr(op, l, ParseUnary(t, ref p, depth + 1)); }
        return l;
    }

    private static LExpr ParseUnary(List<LTok> t, ref int p, int depth)
    {
        CheckDepth(depth);
        if (At(t, p, LTokKind.Op) && t[p].Text is "-" or "+" or "!" or "++" or "--")
        {
            string op = t[p++].Text;
            return new LUnaryExpr(op, ParseUnary(t, ref p, depth + 1));
        }
        return ParsePostfix(t, ref p, depth + 1);
    }

    private static LExpr ParsePostfix(List<LTok> t, ref int p, int depth)
    {
        CheckDepth(depth);
        LExpr cur = ParsePrimary(t, ref p, depth + 1);
        while (p < t.Count && !At(t, p, LTokKind.Eof))
        {
            if (At(t, p, LTokKind.Dot))
            {
                p++;
                if (p >= t.Count || At(t, p, LTokKind.Eof)) throw new InvalidOperationException("Expected member name after '.'.");
                cur = new LMemberExpr(cur, t[p++].Text);
            }
            else if (At(t, p, LTokKind.LBracket))
            {
                p++;
                LExpr idx = ParseExpr(t, ref p, depth + 1);
                if (At(t, p, LTokKind.RBracket)) p++;
                cur = new LIndexExpr(cur, idx);
            }
            else if (At(t, p, LTokKind.LParen))
            {
                p++;
                var args = new List<LExpr>();
                while (p < t.Count && !At(t, p, LTokKind.RParen) && !At(t, p, LTokKind.Eof))
                {
                    args.Add(ParseExpr(t, ref p, depth + 1));
                    if (At(t, p, LTokKind.Comma)) p++;
                }
                if (At(t, p, LTokKind.RParen)) p++;
                cur = new LCallExpr(cur, args);
            }
            else if (At(t, p, LTokKind.Op) && t[p].Text is "++" or "--")
            {
                cur = new LPostfixExpr(cur, t[p++].Text);
            }
            else break;
        }
        return cur;
    }

    private static LExpr ParsePrimary(List<LTok> t, ref int p, int depth)
    {
        CheckDepth(depth);
        if (At(t, p, LTokKind.Num))
        {
            double.TryParse(t[p++].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v);
            return new LNumExpr(v);
        }
        if (At(t, p, LTokKind.Str)) return new LStrExpr(t[p++].Text);
        if (At(t, p, LTokKind.LParen))
        {
            p++;
            LExpr e = ParseExpr(t, ref p, depth + 1);
            if (At(t, p, LTokKind.RParen)) p++;
            return e;
        }
        if (At(t, p, LTokKind.LBracket))
        {
            p++;
            var items = new List<LExpr>();
            while (p < t.Count && !At(t, p, LTokKind.RBracket) && !At(t, p, LTokKind.Eof))
            {
                items.Add(ParseExpr(t, ref p, depth + 1));
                if (At(t, p, LTokKind.Comma)) p++;
            }
            if (At(t, p, LTokKind.RBracket)) p++;
            return new LArrayExpr(items);
        }
        if (At(t, p, LTokKind.Id))
        {
            string id = t[p++].Text;
            if (id == "true") return new LBoolExpr(true);
            if (id == "false") return new LBoolExpr(false);
            if (id == "null") return new LNumExpr(0);
            return new LIdExpr(id);
        }
        if (p < t.Count && !At(t, p, LTokKind.Eof)) p++;
        return new LNumExpr(0);
    }
}
