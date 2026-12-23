using System.Globalization;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    private sealed class SkslParser
    {
        private readonly List<Tok> _toks;
        private readonly HashSet<string> _structNames = new(StringComparer.Ordinal);
        private int _pos;

        private SkslParser(List<Tok> toks) => _toks = toks;

        public static bool TryParse(string src, out SkslProgram? program, out string? error)
        {
            program = null;
            error = null;
            var parser = new SkslParser(Tokenize(src));
            try
            {
                program = parser.ParseProgram();
                return true;
            }
            catch (FormatException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private Tok Peek => _pos < _toks.Count ? _toks[_pos] : new Tok(TokKind.Eof, "");
        private Tok PeekAhead(int offset) => _pos + offset < _toks.Count ? _toks[_pos + offset] : new Tok(TokKind.Eof, "");
        private Tok Next() => _pos < _toks.Count ? _toks[_pos++] : new Tok(TokKind.Eof, "");

        private SkslProgram ParseProgram()
        {
            string coordParam = "fragCoord";
            BlockStmt? mainBody = null;
            var structs = new Dictionary<string, SkslStructDef>(StringComparer.Ordinal);
            var funcs = new Dictionary<string, SkslFuncDef>(StringComparer.Ordinal);
            var uniformArities = new Dictionary<string, byte>(StringComparer.Ordinal);

            while (Peek.Kind != TokKind.Eof)
            {
                if (Peek.Kind == TokKind.Id && Peek.Text == "uniform")
                {
                    Next();
                    if (Peek.Kind == TokKind.Id && IsType(Peek.Text))
                    {
                        string uType = Next().Text;
                        if (Peek.Kind == TokKind.Id)
                        {
                            string uName = Next().Text;
                            uniformArities[uName] = uType switch
                            {
                                "float2" or "half2" or "vec2" => 2,
                                "float3" or "half3" or "vec3" => 3,
                                "float4" or "half4" or "vec4" => 4,
                                _ => 1
                            };
                        }
                    }
                    while (Peek.Kind != TokKind.Semi && Peek.Kind != TokKind.Eof) Next();
                    if (Peek.Kind == TokKind.Semi) Next();
                    continue;
                }

                if (Peek.Kind == TokKind.Id && Peek.Text == "struct")
                {
                    Next();
                    string sName = Expect(TokKind.Id).Text;
                    Expect(TokKind.LBrace);
                    var fields = new List<string>();
                    while (Peek.Kind != TokKind.RBrace && Peek.Kind != TokKind.Eof)
                    {
                        if (Peek.Kind == TokKind.Id && IsType(Peek.Text)) Next();
                        fields.Add(Expect(TokKind.Id).Text);
                        Expect(TokKind.Semi);
                    }
                    Expect(TokKind.RBrace);
                    if (Peek.Kind == TokKind.Semi) Next();
                    _structNames.Add(sName);
                    structs[sName] = new SkslStructDef(sName, fields);
                    continue;
                }

                if (Peek.Kind == TokKind.Id && IsType(Peek.Text))
                {
                    Next();
                    string fnName = Expect(TokKind.Id).Text;
                    Expect(TokKind.LParen);
                    var paramNames = new List<string>();
                    while (Peek.Kind != TokKind.RParen && Peek.Kind != TokKind.Eof)
                    {
                        while (Peek.Kind == TokKind.Id && Peek.Text is "in" or "out" or "inout" or "const") Next();
                        if (Peek.Kind == TokKind.Id && IsType(Peek.Text)) Next();
                        if (Peek.Kind == TokKind.Id)
                        {
                            string pName = Next().Text;
                            paramNames.Add(pName);
                        }
                        if (Peek.Kind == TokKind.Comma) Next();
                    }
                    Expect(TokKind.RParen);
                    BlockStmt body = ParseBlock();
                    if (fnName == "main")
                    {
                        if (paramNames.Count > 0) coordParam = paramNames[^1];
                        mainBody = body;
                    }
                    else
                    {
                        funcs[fnName] = new SkslFuncDef(fnName, paramNames, body);
                    }
                    continue;
                }
                Next();
            }

            if (mainBody is null)
                throw new FormatException("SkSL program must define a main(...) function.");
            ValidateCallsInStmt(mainBody, funcs, structs);
            foreach (SkslFuncDef fn in funcs.Values)
                ValidateCallsInStmt(fn.Body, funcs, structs);
            return new SkslProgram(coordParam, mainBody, structs, funcs, uniformArities);
        }

        private static void ValidateCallsInStmt(Stmt stmt, Dictionary<string, SkslFuncDef> funcs, Dictionary<string, SkslStructDef> structs)
        {
            switch (stmt)
            {
                case BlockStmt blk:
                    foreach (Stmt s in blk.Statements) ValidateCallsInStmt(s, funcs, structs);
                    break;
                case AssignStmt a:
                    if (a.Expression is not null) ValidateCallsInExpr(a.Expression, funcs, structs);
                    break;
                case IfStmt ifs:
                    ValidateCallsInExpr(ifs.Cond, funcs, structs);
                    ValidateCallsInStmt(ifs.ThenBranch, funcs, structs);
                    if (ifs.ElseBranch is not null) ValidateCallsInStmt(ifs.ElseBranch, funcs, structs);
                    break;
                case LoopStmt loop:
                    if (loop.Init is not null) ValidateCallsInStmt(loop.Init, funcs, structs);
                    if (loop.Cond is not null) ValidateCallsInExpr(loop.Cond, funcs, structs);
                    if (loop.Step is not null) ValidateCallsInStmt(loop.Step, funcs, structs);
                    ValidateCallsInStmt(loop.Body, funcs, structs);
                    break;
            }
        }

        private static void ValidateCallsInExpr(Expr expr, Dictionary<string, SkslFuncDef> funcs, Dictionary<string, SkslStructDef> structs)
        {
            switch (expr)
            {
                case UnaryExpr u:
                    ValidateCallsInExpr(u.Inner, funcs, structs);
                    break;
                case SwizzleOrFieldExpr sw:
                    ValidateCallsInExpr(sw.Target, funcs, structs);
                    break;
                case BinaryExpr bin:
                    ValidateCallsInExpr(bin.Left, funcs, structs);
                    ValidateCallsInExpr(bin.Right, funcs, structs);
                    break;
                case TernaryExpr tern:
                    ValidateCallsInExpr(tern.Cond, funcs, structs);
                    ValidateCallsInExpr(tern.ThenExpr, funcs, structs);
                    ValidateCallsInExpr(tern.ElseExpr, funcs, structs);
                    break;
                case CallExpr call:
                    foreach (Expr arg in call.Args) ValidateCallsInExpr(arg, funcs, structs);
                    int argc = call.Args.Count;
                    if (call.Obj is not null)
                    {
                        if (call.Name != "eval" || argc != 1)
                            throw new FormatException($"SkSL method call '{call.Obj}.{call.Name}' received invalid argument count {argc}.");
                        break;
                    }
                    if (funcs.ContainsKey(call.Name) || structs.ContainsKey(call.Name)) break;
                    bool valid = call.Builtin switch
                    {
                        BuiltinOp.Sin or BuiltinOp.Cos or BuiltinOp.Tan or BuiltinOp.Sqrt or BuiltinOp.Abs
                            or BuiltinOp.Floor or BuiltinOp.Ceiling or BuiltinOp.Fract or BuiltinOp.Exp
                            or BuiltinOp.Log or BuiltinOp.Length or BuiltinOp.Normalize => argc == 1,
                        BuiltinOp.Atan => argc is 1 or 2,
                        BuiltinOp.Pow or BuiltinOp.Mod or BuiltinOp.Min or BuiltinOp.Max or BuiltinOp.Step
                            or BuiltinOp.Distance or BuiltinOp.Dot or BuiltinOp.Cross or BuiltinOp.Reflect => argc == 2,
                        BuiltinOp.Clamp or BuiltinOp.Mix or BuiltinOp.SmoothStep => argc == 3,
                        BuiltinOp.Float or BuiltinOp.Vec2 or BuiltinOp.Vec3 or BuiltinOp.Vec4
                            or BuiltinOp.Mat2 or BuiltinOp.Mat3 => argc >= 1,
                        _ => true
                    };
                    if (!valid)
                        throw new FormatException($"SkSL builtin '{call.Name}' received invalid argument count {argc}.");
                    break;
            }
        }

        private BlockStmt ParseBlock()
        {
            Expect(TokKind.LBrace);
            var stmts = new List<Stmt>();
            while (Peek.Kind != TokKind.RBrace && Peek.Kind != TokKind.Eof)
                stmts.Add(ParseStatement());
            Expect(TokKind.RBrace);
            return new BlockStmt(stmts);
        }

        private Stmt ParseStatement()
        {
            if (Peek.Kind == TokKind.LBrace) return ParseBlock();

            if (Peek.Kind == TokKind.Id && Peek.Text == "return")
            {
                Next();
                Expr e = ParseTernary();
                Expect(TokKind.Semi);
                return new AssignStmt(null, "=", e, isReturn: true);
            }
            if (Peek.Kind == TokKind.Id && Peek.Text == "break") { Next(); Expect(TokKind.Semi); return new AssignStmt(null, "=", null, false, FlowSignal.Break); }
            if (Peek.Kind == TokKind.Id && Peek.Text == "continue") { Next(); Expect(TokKind.Semi); return new AssignStmt(null, "=", null, false, FlowSignal.Continue); }

            if (Peek.Kind == TokKind.Id && Peek.Text == "if")
            {
                Next();
                Expect(TokKind.LParen);
                Expr cond = ParseTernary();
                Expect(TokKind.RParen);
                Stmt thenS = ParseStatement();
                Stmt? elseS = null;
                if (Peek.Kind == TokKind.Id && Peek.Text == "else") { Next(); elseS = ParseStatement(); }
                return new IfStmt(cond, thenS, elseS);
            }

            if (Peek.Kind == TokKind.Id && Peek.Text == "for")
            {
                Next();
                Expect(TokKind.LParen);
                Stmt? init = Peek.Kind == TokKind.Semi ? null : ParseAssignOrExprNoSemi();
                Expect(TokKind.Semi);
                Expr? cond = Peek.Kind == TokKind.Semi ? null : ParseTernary();
                Expect(TokKind.Semi);
                Stmt? step = Peek.Kind == TokKind.RParen ? null : ParseAssignOrExprNoSemi();
                Expect(TokKind.RParen);
                return new LoopStmt(init, cond, step, ParseStatement());
            }

            if (Peek.Kind == TokKind.Id && Peek.Text == "while")
            {
                Next();
                Expect(TokKind.LParen);
                Expr cond = ParseTernary();
                Expect(TokKind.RParen);
                return new LoopStmt(null, cond, null, ParseStatement());
            }

            Stmt s = ParseAssignOrExprNoSemi();
            Expect(TokKind.Semi);
            return s;
        }

        private AssignStmt ParseAssignOrExprNoSemi()
        {
            if (Peek.Kind == TokKind.Id && IsType(Peek.Text)) Next();

            if (Peek.Kind == TokKind.Id && PeekAhead(1).Kind == TokKind.Op && PeekAhead(1).Text is "=" or "+=" or "-=" or "*=" or "/=")
            {
                string varName = Next().Text;
                string op = Next().Text;
                return new AssignStmt(varName, op, ParseTernary(), isReturn: false);
            }

            if (Peek.Kind == TokKind.Id && PeekAhead(1).Kind == TokKind.Op && PeekAhead(1).Text is "++" or "--")
            {
                string varName = Next().Text;
                string op = Next().Text;
                return new AssignStmt(varName, op == "++" ? "+=" : "-=", new NumExpr(1f), isReturn: false);
            }

            return new AssignStmt(null, "=", ParseTernary(), isReturn: false);
        }

        private Expr ParseTernary()
        {
            Expr cond = ParseLogicalOr();
            if (Peek.Kind == TokKind.Question)
            {
                Next();
                Expr t = ParseTernary();
                Expect(TokKind.Colon);
                Expr f = ParseTernary();
                return new TernaryExpr(cond, t, f);
            }
            return cond;
        }

        private Expr ParseLogicalOr()
        {
            Expr left = ParseLogicalAnd();
            while (Peek.Kind == TokKind.Op && Peek.Text == "||") { string op = Next().Text; left = new BinaryExpr(op, left, ParseLogicalAnd()); }
            return left;
        }

        private Expr ParseLogicalAnd()
        {
            Expr left = ParseCompare();
            while (Peek.Kind == TokKind.Op && Peek.Text == "&&") { string op = Next().Text; left = new BinaryExpr(op, left, ParseCompare()); }
            return left;
        }

        private Expr ParseCompare()
        {
            Expr left = ParseAddSub();
            while (Peek.Kind == TokKind.Op && Peek.Text is "<" or ">" or "<=" or ">=" or "==" or "!=")
            {
                string op = Next().Text;
                left = new BinaryExpr(op, left, ParseAddSub());
            }
            return left;
        }

        private Expr ParseAddSub()
        {
            Expr left = ParseMulDiv();
            while (Peek.Kind == TokKind.Op && Peek.Text is "+" or "-")
            {
                string op = Next().Text;
                left = new BinaryExpr(op, left, ParseMulDiv());
            }
            return left;
        }

        private Expr ParseMulDiv()
        {
            Expr left = ParseUnary();
            while (Peek.Kind == TokKind.Op && Peek.Text is "*" or "/" or "%")
            {
                string op = Next().Text;
                left = new BinaryExpr(op, left, ParseUnary());
            }
            return left;
        }

        private Expr ParseUnary()
        {
            if (Peek.Kind == TokKind.Op && Peek.Text is "-" or "+" or "!")
                return new UnaryExpr(Next().Text, ParseUnary());
            return ParsePostfix();
        }

        private Expr ParsePostfix()
        {
            Expr expr = ParsePrimary();
            while (Peek.Kind == TokKind.Dot)
            {
                Next();
                string member = Expect(TokKind.Id).Text;
                expr = new SwizzleOrFieldExpr(expr, member);
            }
            return expr;
        }

        private Expr ParsePrimary()
        {
            if (Peek.Kind == TokKind.Num)
                return new NumExpr(float.Parse(Next().Text, NumberStyles.Float, CultureInfo.InvariantCulture));
            if (Peek.Kind == TokKind.LParen)
            {
                Next();
                Expr inner = ParseTernary();
                Expect(TokKind.RParen);
                return inner;
            }
            if (Peek.Kind == TokKind.Id)
            {
                string name = Next().Text;
                if (name == "true") return new BoolExpr(true);
                if (name == "false") return new BoolExpr(false);
                if (Peek.Kind == TokKind.Dot && PeekAhead(1).Kind == TokKind.Id && PeekAhead(2).Kind == TokKind.LParen)
                {
                    Next();
                    return ParseCall(name, Next().Text);
                }
                if (Peek.Kind == TokKind.LParen) return ParseCall(null, name);
                return new IdExpr(name);
            }
            throw new FormatException($"Unexpected SkSL token '{Peek.Text}'.");
        }

        private CallExpr ParseCall(string? obj, string name)
        {
            Expect(TokKind.LParen);
            var args = new List<Expr>();
            if (Peek.Kind != TokKind.RParen)
            {
                args.Add(ParseTernary());
                while (Peek.Kind == TokKind.Comma) { Next(); args.Add(ParseTernary()); }
            }
            Expect(TokKind.RParen);
            return new CallExpr(obj, name, args);
        }

        private Tok Expect(TokKind kind)
        {
            Tok t = Peek;
            if (t.Kind != kind) throw new FormatException($"Expected {kind}, got '{t.Text}'.");
            return Next();
        }

        private bool IsType(string t) =>
            _structNames.Contains(t) ||
            t is "float" or "float2" or "float3" or "float4" or "half" or "half2" or "half3" or "half4"
               or "vec2" or "vec3" or "vec4" or "int" or "bool" or "mat2" or "mat3" or "float2x2" or "float3x3" or "shader";

        private static List<Tok> Tokenize(string src)
        {
            var list = new List<Tok>();
            int i = 0;
            while (i < src.Length)
            {
                char c = src[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < src.Length && src[i + 1] == '/') { while (i < src.Length && src[i] != '\n') i++; continue; }
                if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == '/')) i++;
                    if (i + 1 < src.Length) i += 2;
                    else throw new FormatException("Unterminated SkSL block comment.");
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int s = i;
                    while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                    list.Add(new Tok(TokKind.Id, src[s..i]));
                    continue;
                }
                if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < src.Length && char.IsAsciiDigit(src[i + 1])))
                {
                    int s = i;
                    while (i < src.Length && (char.IsAsciiDigit(src[i]) || src[i] == '.')) i++;
                    if (i < src.Length && src[i] is 'e' or 'E')
                    {
                        i++;
                        if (i < src.Length && src[i] is '+' or '-') i++;
                        while (i < src.Length && char.IsAsciiDigit(src[i])) i++;
                    }
                    int numEnd = i;
                    if (i < src.Length && src[i] is 'f' or 'F') i++;
                    list.Add(new Tok(TokKind.Num, src[s..numEnd]));
                    continue;
                }
                if (i + 1 < src.Length && src.AsSpan(i, 2) is "<=" or ">=" or "==" or "!=" or "&&" or "||" or "+=" or "-=" or "*=" or "/=" or "++" or "--")
                {
                    list.Add(new Tok(TokKind.Op, src.Substring(i, 2)));
                    i += 2;
                    continue;
                }
                TokKind k = c switch
                {
                    '(' => TokKind.LParen, ')' => TokKind.RParen,
                    '{' => TokKind.LBrace, '}' => TokKind.RBrace,
                    ',' => TokKind.Comma, ';' => TokKind.Semi,
                    '.' => TokKind.Dot, '?' => TokKind.Question, ':' => TokKind.Colon,
                    '+' or '-' or '*' or '/' or '%' or '<' or '>' or '=' or '!' => TokKind.Op,
                    _ => TokKind.Eof
                };
                if (k == TokKind.Eof)
                    throw new FormatException($"Unexpected SkSL character '{c}' at index {i}.");
                list.Add(new Tok(k, c.ToString()));
                i++;
            }
            list.Add(new Tok(TokKind.Eof, ""));
            return list;
        }
    }
}
