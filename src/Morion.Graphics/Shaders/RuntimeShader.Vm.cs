using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    internal readonly struct Val
    {
        public readonly float X, Y, Z, W;
        public readonly int Arity;
        public readonly float[]? Mat; // 2x2 (len=4) or 3x3 (len=9) column-major
        public readonly Dictionary<string, Val>? Fields;

        public Val(float x, float y, float z, float w, int arity, float[]? mat = null, Dictionary<string, Val>? fields = null)
        {
            X = x; Y = y; Z = z; W = w; Arity = arity; Mat = mat; Fields = fields;
        }

        public static Val Scalar(float v) => new(v, v, v, v, 1);
        public static Val Vec2(float x, float y) => new(x, y, 0f, 0f, 2);
        public static Val Vec3(float x, float y, float z) => new(x, y, z, 1f, 3);
        public static Val Vec4(float x, float y, float z, float w) => new(x, y, z, w, 4);
        public static Val Matrix(float[] m, int arity) => new(m[0], m[1], 0f, 0f, arity, m);
        public static Val Struct(Dictionary<string, Val> fields) => new(0f, 0f, 0f, 0f, 0, fields: fields);

        public Val Clone()
        {
            if (Fields is not null)
            {
                var fCopy = new Dictionary<string, Val>(Fields.Count, StringComparer.Ordinal);
                foreach (var kv in Fields) fCopy[kv.Key] = kv.Value.Clone();
                return Struct(fCopy);
            }
            return Mat is not null ? Matrix([.. Mat], Arity) : this;
        }
    }

    private enum TokKind { Id, Num, Op, LParen, RParen, LBrace, RBrace, Comma, Semi, Dot, Question, Colon, Eof }
    private readonly record struct Tok(TokKind Kind, string Text);

    internal enum UnaryOp : byte { Identity, Neg, Not }
    internal enum BinaryOp : byte { Add, Sub, Mul, Div, Mod, Lt, Gt, Le, Ge, Eq, Ne, And, Or }
    internal enum AssignOp : byte { Set, Add, Sub, Mul, Div }
    internal enum BuiltinOp : byte
    {
        Unknown, Float, Vec2, Vec3, Vec4, Mat2, Mat3,
        Sin, Cos, Tan, Atan, Sqrt, Abs, Floor, Ceiling, Fract, Exp, Log,
        Pow, Mod, Min, Max, Step, Clamp, Mix, SmoothStep,
        Length, Distance, Dot, Cross, Normalize, Reflect
    }

    internal abstract class Expr
    {
        public abstract Val Eval(SkslCtx ctx);
        public virtual void BindSlots(Dictionary<string, int> slots) { }
    }

    private sealed class NumExpr(float v) : Expr
    {
        private readonly Val _cached = Val.Scalar(v);
        internal float Value => v;
        public override Val Eval(SkslCtx ctx) => _cached;
    }

    private sealed class BoolExpr(bool v) : Expr
    {
        private readonly Val _cached = Val.Scalar(v ? 1f : 0f);
        internal bool Value => v;
        public override Val Eval(SkslCtx ctx) => _cached;
    }

    private sealed class IdExpr(string name) : Expr
    {
        private int _slot = -1;
        internal int Slot => _slot;
        internal string Name => name;
        public override void BindSlots(Dictionary<string, int> slots)
        {
            if (!slots.TryGetValue(name, out _slot))
            {
                _slot = slots.Count;
                slots[name] = _slot;
            }
        }

        public override Val Eval(SkslCtx ctx) =>
            ctx.InRootScope && _slot >= 0 ? ctx.MainSlots[_slot] : ctx.GetVar(name);
    }

    private sealed class UnaryExpr(string op, Expr inner) : Expr
    {
        private readonly UnaryOp _op = op switch { "-" => UnaryOp.Neg, "!" => UnaryOp.Not, _ => UnaryOp.Identity };
        internal UnaryOp Op => _op;
        internal Expr Inner => inner;

        public override void BindSlots(Dictionary<string, int> slots) => inner.BindSlots(slots);

        public override Val Eval(SkslCtx ctx)
        {
            Val v = inner.Eval(ctx);
            if (_op == UnaryOp.Neg)
            {
                if (v.Mat is not null)
                {
                    float[] neg = new float[v.Mat.Length];
                    for (int i = 0; i < v.Mat.Length; i++) neg[i] = -v.Mat[i];
                    return Val.Matrix(neg, v.Arity);
                }
                return new Val(-v.X, -v.Y, -v.Z, -v.W, v.Arity);
            }
            return _op == UnaryOp.Not ? Val.Scalar(v.X > 0.5f ? 0f : 1f) : v;
        }
    }

    private sealed class SwizzleOrFieldExpr : Expr
    {
        private readonly Expr _target;
        private readonly string _member;
        private readonly bool _isPureSwizzle;
        private readonly byte _len;
        private readonly byte _l0, _l1, _l2, _l3;

        internal Expr Target => _target;
        internal bool IsPureSwizzle => _isPureSwizzle;
        internal byte Len => _len;
        internal byte L0 => _l0;
        internal byte L1 => _l1;
        internal byte L2 => _l2;
        internal byte L3 => _l3;

        public SwizzleOrFieldExpr(Expr target, string member)
        {
            _target = target;
            _member = member;
            if (member.Length is >= 1 and <= 4 && TryParseSwizzle(member, out _l0, out _l1, out _l2, out _l3))
            {
                _isPureSwizzle = true;
                _len = (byte)member.Length;
            }
        }

        public override void BindSlots(Dictionary<string, int> slots) => _target.BindSlots(slots);

        public override Val Eval(SkslCtx ctx)
        {
            Val v = _target.Eval(ctx);
            if (v.Fields is not null && v.Fields.TryGetValue(_member, out Val fVal))
                return fVal;

            if (_isPureSwizzle)
            {
                return _len switch
                {
                    1 => Val.Scalar(Pick(in v, _l0)),
                    2 => Val.Vec2(Pick(in v, _l0), Pick(in v, _l1)),
                    3 => Val.Vec3(Pick(in v, _l0), Pick(in v, _l1), Pick(in v, _l2)),
                    _ => Val.Vec4(Pick(in v, _l0), Pick(in v, _l1), Pick(in v, _l2), Pick(in v, _l3))
                };
            }

            return Val.Scalar(0f);
        }

        private static bool TryParseSwizzle(string m, out byte l0, out byte l1, out byte l2, out byte l3)
        {
            l0 = l1 = l2 = l3 = 0;
            for (int i = 0; i < m.Length; i++)
            {
                byte lane = m[i] switch
                {
                    'x' or 'r' => 0,
                    'y' or 'g' => 1,
                    'z' or 'b' => 2,
                    'w' or 'a' => 3,
                    _ => 255
                };
                if (lane == 255) return false;
                if (i == 0) l0 = lane;
                else if (i == 1) l1 = lane;
                else if (i == 2) l2 = lane;
                else l3 = lane;
            }
            return true;
        }

        private static float Pick(in Val v, byte lane) => lane switch
        {
            0 => v.X,
            1 => v.Y,
            2 => v.Z,
            _ => v.W
        };
    }

    private sealed class BinaryExpr(string op, Expr left, Expr right) : Expr
    {
        private readonly BinaryOp _op = op switch
        {
            "+" => BinaryOp.Add, "-" => BinaryOp.Sub, "*" => BinaryOp.Mul, "/" => BinaryOp.Div, "%" => BinaryOp.Mod,
            "<" => BinaryOp.Lt, ">" => BinaryOp.Gt, "<=" => BinaryOp.Le, ">=" => BinaryOp.Ge,
            "==" => BinaryOp.Eq, "!=" => BinaryOp.Ne, "&&" => BinaryOp.And, "||" => BinaryOp.Or,
            _ => BinaryOp.Add
        };
        internal BinaryOp Op => _op;
        internal Expr Left => left;
        internal Expr Right => right;

        public override void BindSlots(Dictionary<string, int> slots)
        {
            left.BindSlots(slots);
            right.BindSlots(slots);
        }

        public override Val Eval(SkslCtx ctx)
        {
            if (_op == BinaryOp.And) return Val.Scalar((left.Eval(ctx).X > 0.5f && right.Eval(ctx).X > 0.5f) ? 1f : 0f);
            if (_op == BinaryOp.Or) return Val.Scalar((left.Eval(ctx).X > 0.5f || right.Eval(ctx).X > 0.5f) ? 1f : 0f);

            Val a = left.Eval(ctx), b = right.Eval(ctx);
            if (a.Mat is not null || b.Mat is not null)
            {
                if (_op == BinaryOp.Mul)
                {
                    if (a.Mat is not null && b.Mat is not null) return MulMatMat(a.Mat, a.Arity, b.Mat, b.Arity);
                    if (a.Mat is not null) return b.Arity == 1 ? ScaleMat(a.Mat, a.Arity, b.X) : MulMatVec(a.Mat, a.Arity, b);
                    return a.Arity == 1 ? ScaleMat(b.Mat!, b.Arity, a.X) : MulVecMat(a, b.Mat!, b.Arity);
                }
                if (_op == BinaryOp.Add && a.Mat is not null && b.Mat is not null && a.Arity == b.Arity)
                    return AddSubMat(a.Mat, b.Mat, a.Arity, sign: 1f);
                if (_op == BinaryOp.Sub && a.Mat is not null && b.Mat is not null && a.Arity == b.Arity)
                    return AddSubMat(a.Mat, b.Mat, a.Arity, sign: -1f);
            }

            int arity = Math.Max(a.Arity, b.Arity);
            return _op switch
            {
                BinaryOp.Add => new Val(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W, arity),
                BinaryOp.Sub => new Val(a.X - b.X, a.Y - b.Y, a.Z - b.Z, a.W - b.W, arity),
                BinaryOp.Mul => new Val(a.X * b.X, a.Y * b.Y, a.Z * b.Z, a.W * b.W, arity),
                BinaryOp.Div => new Val(SafeDiv(a.X, b.X), SafeDiv(a.Y, b.Y), SafeDiv(a.Z, b.Z), SafeDiv(a.W, b.W), arity),
                BinaryOp.Mod => new Val(SafeMod(a.X, b.X), SafeMod(a.Y, b.Y), SafeMod(a.Z, b.Z), SafeMod(a.W, b.W), arity),
                BinaryOp.Lt => Val.Scalar(a.X < b.X ? 1f : 0f),
                BinaryOp.Gt => Val.Scalar(a.X > b.X ? 1f : 0f),
                BinaryOp.Le => Val.Scalar(a.X <= b.X ? 1f : 0f),
                BinaryOp.Ge => Val.Scalar(a.X >= b.X ? 1f : 0f),
                BinaryOp.Eq => Val.Scalar(VecEqual(in a, in b, arity) ? 1f : 0f),
                _ => Val.Scalar(!VecEqual(in a, in b, arity) ? 1f : 0f)
            };
        }

        private static bool VecEqual(in Val a, in Val b, int arity)
        {
            if (MathF.Abs(a.X - b.X) >= 1e-6f) return false;
            if (arity >= 2 && MathF.Abs(a.Y - b.Y) >= 1e-6f) return false;
            if (arity >= 3 && MathF.Abs(a.Z - b.Z) >= 1e-6f) return false;
            if (arity >= 4 && MathF.Abs(a.W - b.W) >= 1e-6f) return false;
            return true;
        }

        private static Val ScaleMat(float[] m, int dim, float s)
        {
            float[] res = new float[m.Length];
            for (int i = 0; i < m.Length; i++) res[i] = m[i] * s;
            return Val.Matrix(res, dim);
        }

        private static Val AddSubMat(float[] a, float[] b, int dim, float sign)
        {
            int n = Math.Min(a.Length, b.Length);
            float[] res = new float[n];
            for (int i = 0; i < n; i++) res[i] = a[i] + (sign * b[i]);
            return Val.Matrix(res, dim);
        }

        private static Val MulMatMat(float[] a, int dimA, float[] b, int dimB)
        {
            int dim = Math.Min(dimA, dimB);
            if (dim == 2 && a.Length >= 4 && b.Length >= 4)
            {
                float[] r =
                [
                    (a[0] * b[0]) + (a[2] * b[1]),
                    (a[1] * b[0]) + (a[3] * b[1]),
                    (a[0] * b[2]) + (a[2] * b[3]),
                    (a[1] * b[2]) + (a[3] * b[3])
                ];
                return Val.Matrix(r, 2);
            }
            if (dim == 3 && a.Length >= 9 && b.Length >= 9)
            {
                float[] r = new float[9];
                for (int col = 0; col < 3; col++)
                {
                    for (int row = 0; row < 3; row++)
                    {
                        r[(col * 3) + row] =
                            (a[row] * b[col * 3]) +
                            (a[3 + row] * b[(col * 3) + 1]) +
                            (a[6 + row] * b[(col * 3) + 2]);
                    }
                }
                return Val.Matrix(r, 3);
            }
            return Val.Matrix(a, dimA);
        }

        private static Val MulVecMat(Val v, float[] m, int matDim)
        {
            if (matDim == 2 && m.Length >= 4)
                return Val.Vec2((v.X * m[0]) + (v.Y * m[1]), (v.X * m[2]) + (v.Y * m[3]));
            if (matDim == 3 && m.Length >= 9)
                return Val.Vec3(
                    (v.X * m[0]) + (v.Y * m[1]) + (v.Z * m[2]),
                    (v.X * m[3]) + (v.Y * m[4]) + (v.Z * m[5]),
                    (v.X * m[6]) + (v.Y * m[7]) + (v.Z * m[8]));
            return v;
        }

        private static Val MulMatVec(float[] m, int matDim, Val v)
        {
            if (matDim == 2 && m.Length >= 4)
                return Val.Vec2((m[0] * v.X) + (m[2] * v.Y), (m[1] * v.X) + (m[3] * v.Y));
            if (matDim == 3 && m.Length >= 9)
                return Val.Vec3(
                    (m[0] * v.X) + (m[3] * v.Y) + (m[6] * v.Z),
                    (m[1] * v.X) + (m[4] * v.Y) + (m[7] * v.Z),
                    (m[2] * v.X) + (m[5] * v.Y) + (m[8] * v.Z));
            return v;
        }

        private static float SafeDiv(float n, float d) => MathF.Abs(d) < 1e-7f ? 0f : n / d;
        private static float SafeMod(float n, float d) => MathF.Abs(d) < 1e-7f ? 0f : n % d;
    }

    private sealed class TernaryExpr(Expr cond, Expr tExpr, Expr fExpr) : Expr
    {
        internal Expr Cond => cond;
        internal Expr ThenExpr => tExpr;
        internal Expr ElseExpr => fExpr;
        public override void BindSlots(Dictionary<string, int> slots)
        {
            cond.BindSlots(slots);
            tExpr.BindSlots(slots);
            fExpr.BindSlots(slots);
        }

        public override Val Eval(SkslCtx ctx) => cond.Eval(ctx).X > 0.5f ? tExpr.Eval(ctx) : fExpr.Eval(ctx);
    }

    private sealed class CallExpr(string? obj, string name, List<Expr> args) : Expr
    {
        private readonly BuiltinOp _builtin = name switch
        {
            "float" or "half" or "int" => BuiltinOp.Float,
            "float2" or "vec2" or "half2" => BuiltinOp.Vec2,
            "float3" or "vec3" or "half3" => BuiltinOp.Vec3,
            "float4" or "vec4" or "half4" => BuiltinOp.Vec4,
            "mat2" or "float2x2" or "half2x2" => BuiltinOp.Mat2,
            "mat3" or "float3x3" or "half3x3" => BuiltinOp.Mat3,
            "sin" => BuiltinOp.Sin, "cos" => BuiltinOp.Cos, "tan" => BuiltinOp.Tan, "atan" => BuiltinOp.Atan,
            "sqrt" => BuiltinOp.Sqrt, "abs" => BuiltinOp.Abs, "floor" => BuiltinOp.Floor, "ceil" => BuiltinOp.Ceiling,
            "fract" => BuiltinOp.Fract, "exp" => BuiltinOp.Exp, "log" => BuiltinOp.Log,
            "pow" => BuiltinOp.Pow, "mod" => BuiltinOp.Mod, "min" => BuiltinOp.Min, "max" => BuiltinOp.Max, "step" => BuiltinOp.Step,
            "clamp" => BuiltinOp.Clamp, "mix" => BuiltinOp.Mix, "smoothstep" => BuiltinOp.SmoothStep,
            "length" => BuiltinOp.Length, "distance" => BuiltinOp.Distance, "dot" => BuiltinOp.Dot,
            "cross" => BuiltinOp.Cross, "normalize" => BuiltinOp.Normalize, "reflect" => BuiltinOp.Reflect,
            _ => BuiltinOp.Unknown
        };
        internal string? Obj => obj;
        internal string Name => name;
        internal List<Expr> Args => args;
        internal BuiltinOp Builtin => _builtin;

        public override void BindSlots(Dictionary<string, int> slots)
        {
            for (int i = 0; i < args.Count; i++) args[i].BindSlots(slots);
        }

        public override Val Eval(SkslCtx ctx)
        {
            if (obj is not null && name == "eval" && args.Count == 1)
            {
                Val coord = args[0].Eval(ctx);
                ColorF sampled = ctx.EvalChild(obj, coord.X, coord.Y);
                return Val.Vec4(sampled.R, sampled.G, sampled.B, sampled.A);
            }

            if (ctx.HasCustomTypesOrFuncs)
            {
                if (ctx.TryCallUserFunction(name, args, out Val fnRes)) return fnRes;
                if (ctx.TryConstructStruct(name, args, out Val stRes)) return stRes;
            }

            return _builtin switch
            {
                BuiltinOp.Float => args.Count > 0 ? Val.Scalar(args[0].Eval(ctx).X) : Val.Scalar(0f),
                BuiltinOp.Vec2 => BuildVec(2, args, ctx),
                BuiltinOp.Vec3 => BuildVec(3, args, ctx),
                BuiltinOp.Vec4 => BuildVec(4, args, ctx),
                BuiltinOp.Mat2 => BuildMat(2, args, ctx),
                BuiltinOp.Mat3 => BuildMat(3, args, ctx),
                BuiltinOp.Sin => UnaryMath(args[0].Eval(ctx), BuiltinOp.Sin),
                BuiltinOp.Cos => UnaryMath(args[0].Eval(ctx), BuiltinOp.Cos),
                BuiltinOp.Tan => UnaryMath(args[0].Eval(ctx), BuiltinOp.Tan),
                BuiltinOp.Atan => args.Count >= 2 ? BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Atan) : UnaryMath(args[0].Eval(ctx), BuiltinOp.Atan),
                BuiltinOp.Sqrt => UnaryMath(args[0].Eval(ctx), BuiltinOp.Sqrt),
                BuiltinOp.Abs => UnaryMath(args[0].Eval(ctx), BuiltinOp.Abs),
                BuiltinOp.Floor => UnaryMath(args[0].Eval(ctx), BuiltinOp.Floor),
                BuiltinOp.Ceiling => UnaryMath(args[0].Eval(ctx), BuiltinOp.Ceiling),
                BuiltinOp.Fract => UnaryMath(args[0].Eval(ctx), BuiltinOp.Fract),
                BuiltinOp.Exp => UnaryMath(args[0].Eval(ctx), BuiltinOp.Exp),
                BuiltinOp.Log => UnaryMath(args[0].Eval(ctx), BuiltinOp.Log),
                BuiltinOp.Pow => BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Pow),
                BuiltinOp.Mod => BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Mod),
                BuiltinOp.Min => BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Min),
                BuiltinOp.Max => BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Max),
                BuiltinOp.Step => BinaryMath(args[0].Eval(ctx), args[1].Eval(ctx), BuiltinOp.Step),
                BuiltinOp.Clamp => TernaryMath(args[0].Eval(ctx), args[1].Eval(ctx), args[2].Eval(ctx), BuiltinOp.Clamp),
                BuiltinOp.Mix => TernaryMath(args[0].Eval(ctx), args[1].Eval(ctx), args[2].Eval(ctx), BuiltinOp.Mix),
                BuiltinOp.SmoothStep => TernaryMath(args[0].Eval(ctx), args[1].Eval(ctx), args[2].Eval(ctx), BuiltinOp.SmoothStep),
                BuiltinOp.Length => Val.Scalar(LengthOf(args[0].Eval(ctx))),
                BuiltinOp.Distance => Val.Scalar(LengthOf(Diff(args[0].Eval(ctx), args[1].Eval(ctx)))),
                BuiltinOp.Dot => Val.Scalar(DotOf(args[0].Eval(ctx), args[1].Eval(ctx))),
                BuiltinOp.Cross => CrossOf(args[0].Eval(ctx), args[1].Eval(ctx)),
                BuiltinOp.Normalize => NormalizeOf(args[0].Eval(ctx)),
                BuiltinOp.Reflect => ReflectOf(args[0].Eval(ctx), args[1].Eval(ctx)),
                _ => Val.Scalar(0f)
            };
        }

        private static Val BuildVec(int dim, List<Expr> args, SkslCtx ctx)
        {
            Span<float> buf = stackalloc float[4];
            int idx = 0;
            for (int i = 0; i < args.Count && idx < dim; i++)
            {
                Val v = args[i].Eval(ctx);
                if (v.Arity == 1 && args.Count == 1)
                    return dim switch { 2 => Val.Vec2(v.X, v.X), 3 => Val.Vec3(v.X, v.X, v.X), _ => Val.Vec4(v.X, v.X, v.X, v.X) };
                buf[idx++] = v.X;
                if (v.Arity >= 2 && idx < dim) buf[idx++] = v.Y;
                if (v.Arity >= 3 && idx < dim) buf[idx++] = v.Z;
                if (v.Arity >= 4 && idx < dim) buf[idx++] = v.W;
            }
            return dim switch { 2 => Val.Vec2(buf[0], buf[1]), 3 => Val.Vec3(buf[0], buf[1], buf[2]), _ => Val.Vec4(buf[0], buf[1], buf[2], buf[3]) };
        }

        private static Val BuildMat(int dim, List<Expr> args, SkslCtx ctx)
        {
            int count = dim * dim;
            float[] m = new float[count];
            if (args.Count == 1)
            {
                float d = args[0].Eval(ctx).X;
                for (int r = 0; r < dim; r++) m[(r * dim) + r] = d;
                return Val.Matrix(m, dim);
            }
            int idx = 0;
            foreach (Expr a in args)
            {
                Val v = a.Eval(ctx);
                if (idx < count) m[idx++] = v.X;
                if (v.Arity >= 2 && idx < count) m[idx++] = v.Y;
                if (v.Arity >= 3 && idx < count) m[idx++] = v.Z;
                if (v.Arity >= 4 && idx < count) m[idx++] = v.W;
            }
            return Val.Matrix(m, dim);
        }

        private static Val UnaryMath(in Val v, BuiltinOp op)
        {
            if (v.Arity <= 1) return Val.Scalar(ApplyUnary(v.X, op));
            return new Val(ApplyUnary(v.X, op), ApplyUnary(v.Y, op),
                v.Arity >= 3 ? ApplyUnary(v.Z, op) : 0f,
                v.Arity >= 4 ? ApplyUnary(v.W, op) : 0f, v.Arity);
        }

        private static float ApplyUnary(float x, BuiltinOp op) => op switch
        {
            BuiltinOp.Sin => MathF.Sin(x),
            BuiltinOp.Cos => MathF.Cos(x),
            BuiltinOp.Tan => MathF.Tan(x),
            BuiltinOp.Atan => MathF.Atan(x),
            BuiltinOp.Sqrt => MathF.Sqrt(MathF.Max(0f, x)),
            BuiltinOp.Abs => MathF.Abs(x),
            BuiltinOp.Floor => MathF.Floor(x),
            BuiltinOp.Ceiling => MathF.Ceiling(x),
            BuiltinOp.Fract => x - MathF.Floor(x),
            BuiltinOp.Exp => MathF.Exp(x),
            _ => MathF.Log(MathF.Max(1e-6f, x))
        };

        private static Val BinaryMath(in Val a, in Val b, BuiltinOp op)
        {
            int arity = Math.Max(a.Arity, b.Arity);
            if (arity <= 1) return Val.Scalar(ApplyBinary(a.X, b.X, op));
            return new Val(ApplyBinary(a.X, b.X, op), ApplyBinary(a.Y, b.Y, op),
                arity >= 3 ? ApplyBinary(a.Z, b.Z, op) : 0f,
                arity >= 4 ? ApplyBinary(a.W, b.W, op) : 0f, arity);
        }

        private static float ApplyBinary(float a, float b, BuiltinOp op) => op switch
        {
            BuiltinOp.Atan => MathF.Atan2(a, b),
            BuiltinOp.Pow => MathF.Pow(MathF.Max(0f, a), b),
            BuiltinOp.Mod => MathF.Abs(b) < 1e-6f ? 0f : a - (b * MathF.Floor(a / b)),
            BuiltinOp.Min => MathF.Min(a, b),
            BuiltinOp.Max => MathF.Max(a, b),
            _ => b < a ? 0f : 1f
        };

        private static Val TernaryMath(in Val a, in Val b, in Val c, BuiltinOp op)
        {
            int arity = Math.Max(a.Arity, Math.Max(b.Arity, c.Arity));
            if (arity <= 1) return Val.Scalar(ApplyTernary(a.X, b.X, c.X, op));
            return new Val(ApplyTernary(a.X, b.X, c.X, op), ApplyTernary(a.Y, b.Y, c.Y, op),
                arity >= 3 ? ApplyTernary(a.Z, b.Z, c.Z, op) : 0f,
                arity >= 4 ? ApplyTernary(a.W, b.W, c.W, op) : 0f, arity);
        }

        private static float ApplyTernary(float a, float b, float c, BuiltinOp op) => op switch
        {
            BuiltinOp.Clamp => Math.Clamp(a, b, c),
            BuiltinOp.Mix => a + ((b - a) * c),
            _ => SmoothStep(a, b, c)
        };

        private static float SmoothStep(float e0, float e1, float x)
        {
            float denom = e1 - e0;
            if (MathF.Abs(denom) < 1e-12f) return x >= e1 ? 1f : 0f;
            float t = Math.Clamp((x - e0) / denom, 0f, 1f);
            return t * t * (3f - (2f * t));
        }

        private static float LengthOf(Val v) => v.Arity switch
        {
            1 => MathF.Abs(v.X),
            2 => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y)),
            3 => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z)),
            _ => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z) + (v.W * v.W))
        };

        private static Val Diff(Val a, Val b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z, a.W - b.W, Math.Max(a.Arity, b.Arity));
        private static float DotOf(Val a, Val b) => Math.Max(a.Arity, b.Arity) switch
        {
            2 => (a.X * b.X) + (a.Y * b.Y),
            3 => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z),
            4 => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z) + (a.W * b.W),
            _ => a.X * b.X
        };
        private static Val CrossOf(Val a, Val b) =>
            Val.Vec3((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));
        private static Val NormalizeOf(Val v)
        {
            float len = LengthOf(v);
            if (len < 1e-6f) return v;
            float inv = 1f / len;
            return new(v.X * inv, v.Y * inv, v.Z * inv, v.W * inv, v.Arity);
        }
        private static Val ReflectOf(Val i, Val n)
        {
            float d2 = 2f * DotOf(n, i);
            return new(i.X - d2 * n.X, i.Y - d2 * n.Y, i.Z - d2 * n.Z, i.W - d2 * n.W, i.Arity);
        }
    }

    internal enum FlowSignal { None, Return, Break, Continue }

    internal abstract class Stmt
    {
        public abstract FlowSignal Execute(SkslCtx ctx, out Val returnVal);
        public virtual void BindSlots(Dictionary<string, int> slots) { }
    }

    internal sealed class BlockStmt(List<Stmt> body) : Stmt
    {
        internal List<Stmt> Statements => body;
        public override void BindSlots(Dictionary<string, int> slots)
        {
            for (int i = 0; i < body.Count; i++) body[i].BindSlots(slots);
        }

        public override FlowSignal Execute(SkslCtx ctx, out Val returnVal)
        {
            returnVal = default;
            for (int i = 0; i < body.Count; i++)
            {
                FlowSignal sig = body[i].Execute(ctx, out returnVal);
                if (sig != FlowSignal.None) return sig;
            }
            return FlowSignal.None;
        }
    }

    private sealed class AssignStmt(string? targetVar, string op, Expr? expr, bool isReturn, FlowSignal directFlow = FlowSignal.None) : Stmt
    {
        private readonly AssignOp _op = op switch
        {
            "+=" => AssignOp.Add, "-=" => AssignOp.Sub, "*=" => AssignOp.Mul, "/=" => AssignOp.Div, _ => AssignOp.Set
        };
        private int _targetSlot = -1;
        internal int TargetSlot => _targetSlot;
        internal string? TargetVar => targetVar;
        internal AssignOp Op => _op;
        internal Expr? Expression => expr;
        internal bool IsReturn => isReturn;
        internal FlowSignal DirectFlow => directFlow;

        public override void BindSlots(Dictionary<string, int> slots)
        {
            expr?.BindSlots(slots);
            if (targetVar is not null && !slots.TryGetValue(targetVar, out _targetSlot))
            {
                _targetSlot = slots.Count;
                slots[targetVar] = _targetSlot;
            }
        }

        public override FlowSignal Execute(SkslCtx ctx, out Val returnVal)
        {
            returnVal = default;
            if (directFlow != FlowSignal.None) return directFlow;
            if (isReturn)
            {
                returnVal = expr?.Eval(ctx) ?? Val.Scalar(0f);
                return FlowSignal.Return;
            }
            Val rhs = expr?.Eval(ctx) ?? Val.Scalar(0f);
            if (targetVar is not null)
            {
                if (ctx.InRootScope && _targetSlot >= 0)
                {
                    if (_op == AssignOp.Set)
                    {
                        ctx.MainSlots[_targetSlot] = rhs.Clone();
                    }
                    else
                    {
                        Val cur = ctx.MainSlots[_targetSlot];
                        ctx.MainSlots[_targetSlot] = ApplyCompound(cur, rhs, _op);
                    }
                }
                else
                {
                    Val cur = ctx.GetVar(targetVar);
                    Val next = _op == AssignOp.Set ? rhs.Clone() : ApplyCompound(cur, rhs, _op);
                    ctx.SetVar(targetVar, next);
                }
            }
            return FlowSignal.None;
        }

        private static Val ApplyCompound(in Val cur, in Val rhs, AssignOp op) => op switch
        {
            AssignOp.Add => new Val(cur.X + rhs.X, cur.Y + rhs.Y, cur.Z + rhs.Z, cur.W + rhs.W, Math.Max(cur.Arity, rhs.Arity)),
            AssignOp.Sub => new Val(cur.X - rhs.X, cur.Y - rhs.Y, cur.Z - rhs.Z, cur.W - rhs.W, Math.Max(cur.Arity, rhs.Arity)),
            AssignOp.Mul => new Val(cur.X * rhs.X, cur.Y * rhs.Y, cur.Z * rhs.Z, cur.W * rhs.W, Math.Max(cur.Arity, rhs.Arity)),
            _ => new Val(rhs.X != 0f ? cur.X / rhs.X : 0f, rhs.Y != 0f ? cur.Y / rhs.Y : 0f, rhs.Z != 0f ? cur.Z / rhs.Z : 0f, rhs.W != 0f ? cur.W / rhs.W : 0f, Math.Max(cur.Arity, rhs.Arity))
        };
    }

    private sealed class IfStmt(Expr cond, Stmt thenBranch, Stmt? elseBranch) : Stmt
    {
        internal Expr Cond => cond;
        internal Stmt ThenBranch => thenBranch;
        internal Stmt? ElseBranch => elseBranch;
        public override void BindSlots(Dictionary<string, int> slots)
        {
            cond.BindSlots(slots);
            thenBranch.BindSlots(slots);
            elseBranch?.BindSlots(slots);
        }

        public override FlowSignal Execute(SkslCtx ctx, out Val returnVal)
        {
            returnVal = default;
            if (cond.Eval(ctx).X > 0.5f) return thenBranch.Execute(ctx, out returnVal);
            return elseBranch is not null ? elseBranch.Execute(ctx, out returnVal) : FlowSignal.None;
        }
    }

    private sealed class LoopStmt(Stmt? init, Expr? cond, Stmt? step, Stmt body) : Stmt
    {
        internal Stmt? Init => init;
        internal Expr? Cond => cond;
        internal Stmt? Step => step;
        internal Stmt Body => body;
        public override void BindSlots(Dictionary<string, int> slots)
        {
            init?.BindSlots(slots);
            cond?.BindSlots(slots);
            step?.BindSlots(slots);
            body.BindSlots(slots);
        }

        public override FlowSignal Execute(SkslCtx ctx, out Val returnVal)
        {
            returnVal = default;
            init?.Execute(ctx, out _);
            for (int iter = 0; iter < MaxLoopIterations; iter++)
            {
                if (cond is not null && cond.Eval(ctx).X <= 0.5f) break;
                FlowSignal sig = body.Execute(ctx, out returnVal);
                if (sig == FlowSignal.Return) return FlowSignal.Return;
                if (sig == FlowSignal.Break) break;
                step?.Execute(ctx, out _);
            }
            return FlowSignal.None;
        }
    }
}
