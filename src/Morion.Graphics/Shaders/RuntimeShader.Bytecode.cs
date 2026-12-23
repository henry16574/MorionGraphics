using System.Numerics;
using System.Runtime.CompilerServices;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    internal enum BcOp : byte
    {
        LoadConst,
        Mov,
        Neg,
        Not,
        Add,
        Sub,
        Mul,
        Div,
        Mod,
        Lt,
        Gt,
        Le,
        Ge,
        Eq,
        Ne,
        Swizzle,
        ConstructVec,
        ConstructVec4,
        Sin,
        Cos,
        Tan,
        Atan1,
        Atan2,
        Sqrt,
        Abs,
        Floor,
        Ceil,
        Fract,
        Exp,
        Log,
        Pow,
        GlslMod,
        Min,
        Max,
        Step,
        Clamp,
        Mix,
        SmoothStep,
        Length,
        Distance,
        Dot,
        Cross,
        Normalize,
        Reflect,
        EvalChild,
        Jump,
        JumpIfFalse,
        JumpIfTrue,
        LoopDecJump,
        Return
    }

    internal readonly struct BcInstr
    {
        public readonly BcOp Op;
        public readonly byte Dst;
        public readonly byte A;
        public readonly byte B;
        public readonly byte C;
        public readonly byte Aux;
        public readonly short Imm;
        public readonly float ImmF;

        public BcInstr(BcOp op, byte dst, byte a = 0, byte b = 0, byte c = 0, byte aux = 0, short imm = 0, float immF = 0f)
        {
            Op = op;
            Dst = dst;
            A = a;
            B = b;
            C = c;
            Aux = aux;
            Imm = imm;
            ImmF = immF;
        }
    }

    internal sealed class SkslBytecodeProgram
    {
        private readonly BcInstr[] _code;
        private readonly string[] _slotNames;
        private readonly string[] _childNames;
        private readonly int _regCount;
        private readonly Dictionary<string, byte> _uniformArities;

        public SkslBytecodeProgram(BcInstr[] code, string[] slotNames, string[] childNames, int regCount, Dictionary<string, byte> uniformArities)
        {
            _code = code;
            _slotNames = slotNames;
            _childNames = childNames;
            _regCount = regCount;
            _uniformArities = uniformArities;
        }

        public SkslBytecodeRunner CreateRunner(
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs,
            IReadOnlyDictionary<string, Shader> children)
        {
            var initVals = new Vector4[_slotNames.Length];
            var initArities = new byte[_slotNames.Length];
            for (int i = 1; i < _slotNames.Length; i++)
            {
                string name = _slotNames[i];
                if (floats.TryGetValue(name, out float f))
                {
                    initVals[i] = new Vector4(f);
                    initArities[i] = 1;
                }
                else if (vecs.TryGetValue(name, out ColorF c))
                {
                    byte ar = _uniformArities.TryGetValue(name, out byte decl) ? decl : (byte)4;
                    initVals[i] = ar switch
                    {
                        1 => new Vector4(c.R),
                        2 => new Vector4(c.R, c.G, 0f, 0f),
                        3 => new Vector4(c.R, c.G, c.B, 1f),
                        _ => new Vector4(c.R, c.G, c.B, c.A)
                    };
                    initArities[i] = ar;
                }
                else
                {
                    initVals[i] = Vector4.Zero;
                    initArities[i] = _uniformArities.TryGetValue(name, out byte decl) ? decl : (byte)1;
                }
            }

            var resolvedChildren = _childNames.Length == 0 ? [] : new Shader?[_childNames.Length];
            for (int i = 0; i < _childNames.Length; i++)
            {
                children.TryGetValue(_childNames[i], out resolvedChildren[i]);
            }

            return new SkslBytecodeRunner(_code, initVals, initArities, resolvedChildren, _regCount);
        }
    }

    internal sealed partial class SkslBytecodeRunner
    {
        private readonly BcInstr[] _code;
        private readonly Vector4[] _initVals;
        private readonly byte[] _initArities;
        private readonly Shader?[] _children;
        private readonly int _regCount;

        internal SkslBytecodeRunner(BcInstr[] code, Vector4[] initVals, byte[] initArities, Shader?[] children, int regCount)
        {
            _code = code;
            _initVals = initVals;
            _initArities = initArities;
            _children = children;
            _regCount = regCount;
        }

        public ColorF ExecuteAt(float x, float y)
        {
            Span<Vector4> regs = stackalloc Vector4[_regCount];
            Span<byte> arities = stackalloc byte[_regCount];
            return ExecutePixelCore(x, y, regs, arities);
        }

        public bool ExecuteRow(int y, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            if (TryExecuteRowSoa(y, width, offsetX, offsetY, invMat, rgba, out bool soaAlpha))
                return soaAlpha;

            Span<Vector4> regs = stackalloc Vector4[_regCount];
            Span<byte> arities = stackalloc byte[_regCount];
            bool rowAlpha = false;
            float sy = offsetY + y + 0.5f;
            int row = y * width * 4;
            bool hasInv = invMat.HasValue;
            Transform2D inv = invMat.GetValueOrDefault();

            for (int x = 0; x < width; x++)
            {
                float sx = offsetX + x + 0.5f;
                float lx = sx;
                float ly = sy;
                if (hasInv)
                {
                    PointF lp = inv.TransformPoint(new PointF(sx, sy));
                    lx = lp.X;
                    ly = lp.Y;
                }

                Color c = ExecutePixelCore(lx, ly, regs, arities).ToColor();
                int o = row + (x * 4);
                rgba[o] = c.R;
                rgba[o + 1] = c.G;
                rgba[o + 2] = c.B;
                rgba[o + 3] = c.A;
                if (c.A < 255) rowAlpha = true;
            }
            return rowAlpha;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ColorF ExecutePixelCore(float x, float y, Span<Vector4> regs, Span<byte> arities)
        {
            _initVals.CopyTo(regs);
            _initArities.CopyTo(arities);
            regs[0] = new Vector4(x, y, 0f, 0f);
            arities[0] = 2;

            BcInstr[] code = _code;
            int pc = 0;
            while ((uint)pc < (uint)code.Length)
            {
                ref readonly BcInstr ins = ref code[pc];
                switch (ins.Op)
                {
                    case BcOp.LoadConst:
                        regs[ins.Dst] = new Vector4(ins.ImmF);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Mov:
                        regs[ins.Dst] = regs[ins.A];
                        arities[ins.Dst] = arities[ins.A];
                        pc++;
                        break;

                    case BcOp.Neg:
                        regs[ins.Dst] = -regs[ins.A];
                        arities[ins.Dst] = arities[ins.A];
                        pc++;
                        break;

                    case BcOp.Not:
                        regs[ins.Dst] = new Vector4(regs[ins.A].X > 0.5f ? 0f : 1f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Add:
                        regs[ins.Dst] = regs[ins.A] + regs[ins.B];
                        arities[ins.Dst] = Math.Max(arities[ins.A], arities[ins.B]);
                        pc++;
                        break;

                    case BcOp.Sub:
                        regs[ins.Dst] = regs[ins.A] - regs[ins.B];
                        arities[ins.Dst] = Math.Max(arities[ins.A], arities[ins.B]);
                        pc++;
                        break;

                    case BcOp.Mul:
                        regs[ins.Dst] = regs[ins.A] * regs[ins.B];
                        arities[ins.Dst] = Math.Max(arities[ins.A], arities[ins.B]);
                        pc++;
                        break;

                    case BcOp.Div:
                    {
                        Vector4 a = regs[ins.A], b = regs[ins.B];
                        byte ar = Math.Max(arities[ins.A], arities[ins.B]);
                        regs[ins.Dst] = ar <= 1
                            ? new Vector4(SafeDiv(a.X, b.X))
                            : new Vector4(SafeDiv(a.X, b.X), SafeDiv(a.Y, b.Y), SafeDiv(a.Z, b.Z), SafeDiv(a.W, b.W));
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.Mod:
                    {
                        Vector4 a = regs[ins.A], b = regs[ins.B];
                        byte ar = Math.Max(arities[ins.A], arities[ins.B]);
                        regs[ins.Dst] = ar <= 1
                            ? new Vector4(SafeMod(a.X, b.X))
                            : new Vector4(SafeMod(a.X, b.X), SafeMod(a.Y, b.Y), SafeMod(a.Z, b.Z), SafeMod(a.W, b.W));
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.Lt:
                        regs[ins.Dst] = new Vector4(regs[ins.A].X < regs[ins.B].X ? 1f : 0f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Gt:
                        regs[ins.Dst] = new Vector4(regs[ins.A].X > regs[ins.B].X ? 1f : 0f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Le:
                        regs[ins.Dst] = new Vector4(regs[ins.A].X <= regs[ins.B].X ? 1f : 0f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Ge:
                        regs[ins.Dst] = new Vector4(regs[ins.A].X >= regs[ins.B].X ? 1f : 0f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Eq:
                    {
                        Vector4 a = regs[ins.A], b = regs[ins.B];
                        byte ar = Math.Max(arities[ins.A], arities[ins.B]);
                        bool eq = MathF.Abs(a.X - b.X) < 1e-6f &&
                            (ar < 2 || MathF.Abs(a.Y - b.Y) < 1e-6f) &&
                            (ar < 3 || MathF.Abs(a.Z - b.Z) < 1e-6f) &&
                            (ar < 4 || MathF.Abs(a.W - b.W) < 1e-6f);
                        regs[ins.Dst] = new Vector4(eq ? 1f : 0f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;
                    }

                    case BcOp.Ne:
                    {
                        Vector4 a = regs[ins.A], b = regs[ins.B];
                        byte ar = Math.Max(arities[ins.A], arities[ins.B]);
                        bool eq = MathF.Abs(a.X - b.X) < 1e-6f &&
                            (ar < 2 || MathF.Abs(a.Y - b.Y) < 1e-6f) &&
                            (ar < 3 || MathF.Abs(a.Z - b.Z) < 1e-6f) &&
                            (ar < 4 || MathF.Abs(a.W - b.W) < 1e-6f);
                        regs[ins.Dst] = new Vector4(eq ? 0f : 1f);
                        arities[ins.Dst] = 1;
                        pc++;
                        break;
                    }

                    case BcOp.Swizzle:
                    {
                        Vector4 v = regs[ins.A];
                        byte len = ins.Aux;
                        int lanes = ins.Imm;
                        float s0 = PickLane(v, lanes & 3);
                        if (len == 1)
                        {
                            regs[ins.Dst] = new Vector4(s0);
                            arities[ins.Dst] = 1;
                        }
                        else if (len == 2)
                        {
                            regs[ins.Dst] = new Vector4(s0, PickLane(v, (lanes >> 2) & 3), 0f, 0f);
                            arities[ins.Dst] = 2;
                        }
                        else if (len == 3)
                        {
                            regs[ins.Dst] = new Vector4(s0, PickLane(v, (lanes >> 2) & 3), PickLane(v, (lanes >> 4) & 3), 1f);
                            arities[ins.Dst] = 3;
                        }
                        else
                        {
                            regs[ins.Dst] = new Vector4(s0, PickLane(v, (lanes >> 2) & 3), PickLane(v, (lanes >> 4) & 3), PickLane(v, (lanes >> 6) & 3));
                            arities[ins.Dst] = 4;
                        }
                        pc++;
                        break;
                    }

                    case BcOp.ConstructVec:
                        ExecConstructVec(in ins, regs, arities);
                        pc++;
                        break;

                    case BcOp.ConstructVec4:
                        ExecConstructVec4(in ins, regs, arities);
                        pc++;
                        break;

                    case BcOp.Sin:
                    {
                        Vector4 v = regs[ins.A];
                        byte ar = arities[ins.A];
                        regs[ins.Dst] = ar <= 1
                            ? new Vector4(MathF.Sin(v.X))
                            : new Vector4(MathF.Sin(v.X), MathF.Sin(v.Y), ar >= 3 ? MathF.Sin(v.Z) : 0f, ar >= 4 ? MathF.Sin(v.W) : 0f);
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.Cos:
                    {
                        Vector4 v = regs[ins.A];
                        byte ar = arities[ins.A];
                        regs[ins.Dst] = ar <= 1
                            ? new Vector4(MathF.Cos(v.X))
                            : new Vector4(MathF.Cos(v.X), MathF.Cos(v.Y), ar >= 3 ? MathF.Cos(v.Z) : 0f, ar >= 4 ? MathF.Cos(v.W) : 0f);
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.Tan:
                    case BcOp.Atan1:
                    case BcOp.Sqrt:
                    case BcOp.Floor:
                    case BcOp.Ceil:
                    case BcOp.Fract:
                    case BcOp.Exp:
                    case BcOp.Log:
                        ExecUnaryMath(in ins, regs, arities);
                        pc++;
                        break;

                    case BcOp.Abs:
                        regs[ins.Dst] = Vector4.Abs(regs[ins.A]);
                        arities[ins.Dst] = arities[ins.A];
                        pc++;
                        break;

                    case BcOp.Atan2:
                    case BcOp.Pow:
                    case BcOp.GlslMod:
                    case BcOp.Step:
                        ExecBinaryMath(in ins, regs, arities);
                        pc++;
                        break;

                    case BcOp.Min:
                        regs[ins.Dst] = Vector4.Min(regs[ins.A], regs[ins.B]);
                        arities[ins.Dst] = Math.Max(arities[ins.A], arities[ins.B]);
                        pc++;
                        break;

                    case BcOp.Max:
                        regs[ins.Dst] = Vector4.Max(regs[ins.A], regs[ins.B]);
                        arities[ins.Dst] = Math.Max(arities[ins.A], arities[ins.B]);
                        pc++;
                        break;

                    case BcOp.Clamp:
                        regs[ins.Dst] = Vector4.Clamp(regs[ins.A], regs[ins.B], regs[ins.C]);
                        arities[ins.Dst] = Math.Max(arities[ins.A], Math.Max(arities[ins.B], arities[ins.C]));
                        pc++;
                        break;

                    case BcOp.Mix:
                        regs[ins.Dst] = regs[ins.A] + ((regs[ins.B] - regs[ins.A]) * regs[ins.C]);
                        arities[ins.Dst] = Math.Max(arities[ins.A], Math.Max(arities[ins.B], arities[ins.C]));
                        pc++;
                        break;

                    case BcOp.SmoothStep:
                        ExecSmoothStep(in ins, regs, arities);
                        pc++;
                        break;

                    case BcOp.Length:
                        regs[ins.Dst] = new Vector4(VecLength(regs[ins.A], arities[ins.A]));
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Distance:
                        regs[ins.Dst] = new Vector4(VecLength(regs[ins.A] - regs[ins.B], Math.Max(arities[ins.A], arities[ins.B])));
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Dot:
                        regs[ins.Dst] = new Vector4(VecDot(regs[ins.A], regs[ins.B], Math.Max(arities[ins.A], arities[ins.B])));
                        arities[ins.Dst] = 1;
                        pc++;
                        break;

                    case BcOp.Cross:
                    {
                        Vector4 a = regs[ins.A], b = regs[ins.B];
                        regs[ins.Dst] = new Vector4((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X), 1f);
                        arities[ins.Dst] = 3;
                        pc++;
                        break;
                    }

                    case BcOp.Normalize:
                    {
                        Vector4 v = regs[ins.A];
                        byte ar = arities[ins.A];
                        float len = VecLength(v, ar);
                        regs[ins.Dst] = len < 1e-6f ? v : v / len;
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.Reflect:
                    {
                        Vector4 i = regs[ins.A], n = regs[ins.B];
                        byte ar = Math.Max(arities[ins.A], arities[ins.B]);
                        float d2 = 2f * VecDot(n, i, ar);
                        regs[ins.Dst] = i - (d2 * n);
                        arities[ins.Dst] = ar;
                        pc++;
                        break;
                    }

                    case BcOp.EvalChild:
                    {
                        Shader? child = _children[ins.Imm];
                        Vector4 cCoord = regs[ins.A];
                        ColorF sampled = child is not null ? child.Sample(cCoord.X, cCoord.Y) : ColorF.Transparent;
                        regs[ins.Dst] = new Vector4(sampled.R, sampled.G, sampled.B, sampled.A);
                        arities[ins.Dst] = 4;
                        pc++;
                        break;
                    }

                    case BcOp.Jump:
                        pc = ins.Imm;
                        break;

                    case BcOp.JumpIfFalse:
                        pc = regs[ins.A].X > 0.5f ? pc + 1 : ins.Imm;
                        break;

                    case BcOp.JumpIfTrue:
                        pc = regs[ins.A].X > 0.5f ? ins.Imm : pc + 1;
                        break;

                    case BcOp.LoopDecJump:
                    {
                        float rem = regs[ins.A].X - 1f;
                        regs[ins.A] = new Vector4(rem);
                        pc = rem > 0.5f ? ins.Imm : pc + 1;
                        break;
                    }

                    case BcOp.Return:
                    {
                        Vector4 ret = regs[ins.A];
                        return new ColorF(ret.X, ret.Y, ret.Z, ret.W).Clamp01();
                    }
                }
            }

            return ColorF.Transparent;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float PickLane(Vector4 v, int lane) => lane switch
        {
            0 => v.X,
            1 => v.Y,
            2 => v.Z,
            _ => v.W
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SafeDiv(float n, float d) => MathF.Abs(d) < 1e-7f ? 0f : n / d;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SafeMod(float n, float d) => MathF.Abs(d) < 1e-7f ? 0f : n % d;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyUnaryScalar(BcOp op, float x) => op switch
        {
            BcOp.Tan => MathF.Tan(x),
            BcOp.Atan1 => MathF.Atan(x),
            BcOp.Sqrt => MathF.Sqrt(MathF.Max(0f, x)),
            BcOp.Floor => MathF.Floor(x),
            BcOp.Ceil => MathF.Ceiling(x),
            BcOp.Fract => x - MathF.Floor(x),
            BcOp.Exp => MathF.Exp(x),
            _ => MathF.Log(MathF.Max(1e-6f, x))
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecUnaryMath(in BcInstr ins, Span<Vector4> regs, Span<byte> arities)
        {
            Vector4 v = regs[ins.A];
            byte ar = arities[ins.A];
            if (ar <= 1)
            {
                regs[ins.Dst] = new Vector4(ApplyUnaryScalar(ins.Op, v.X));
                arities[ins.Dst] = 1;
                return;
            }
            regs[ins.Dst] = new Vector4(
                ApplyUnaryScalar(ins.Op, v.X),
                ApplyUnaryScalar(ins.Op, v.Y),
                ar >= 3 ? ApplyUnaryScalar(ins.Op, v.Z) : 0f,
                ar >= 4 ? ApplyUnaryScalar(ins.Op, v.W) : 0f);
            arities[ins.Dst] = ar;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyBinaryScalar(BcOp op, float a, float b) => op switch
        {
            BcOp.Atan2 => MathF.Atan2(a, b),
            BcOp.Pow => MathF.Pow(MathF.Max(0f, a), b),
            BcOp.GlslMod => MathF.Abs(b) < 1e-6f ? 0f : a - (b * MathF.Floor(a / b)),
            _ => b < a ? 0f : 1f
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecBinaryMath(in BcInstr ins, Span<Vector4> regs, Span<byte> arities)
        {
            Vector4 a = regs[ins.A], b = regs[ins.B];
            byte ar = Math.Max(arities[ins.A], arities[ins.B]);
            if (ar <= 1)
            {
                regs[ins.Dst] = new Vector4(ApplyBinaryScalar(ins.Op, a.X, b.X));
                arities[ins.Dst] = 1;
                return;
            }
            regs[ins.Dst] = new Vector4(
                ApplyBinaryScalar(ins.Op, a.X, b.X),
                ApplyBinaryScalar(ins.Op, a.Y, b.Y),
                ar >= 3 ? ApplyBinaryScalar(ins.Op, a.Z, b.Z) : 0f,
                ar >= 4 ? ApplyBinaryScalar(ins.Op, a.W, b.W) : 0f);
            arities[ins.Dst] = ar;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplySmoothStepScalar(float e0, float e1, float v)
        {
            float denom = e1 - e0;
            if (MathF.Abs(denom) < 1e-12f) return v >= e1 ? 1f : 0f;
            float t = Math.Clamp((v - e0) / denom, 0f, 1f);
            return t * t * (3f - (2f * t));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecSmoothStep(in BcInstr ins, Span<Vector4> regs, Span<byte> arities)
        {
            Vector4 a = regs[ins.A], b = regs[ins.B], c = regs[ins.C];
            byte ar = Math.Max(arities[ins.A], Math.Max(arities[ins.B], arities[ins.C]));
            if (ar <= 1)
            {
                regs[ins.Dst] = new Vector4(ApplySmoothStepScalar(a.X, b.X, c.X));
                arities[ins.Dst] = 1;
                return;
            }
            regs[ins.Dst] = new Vector4(
                ApplySmoothStepScalar(a.X, b.X, c.X),
                ApplySmoothStepScalar(a.Y, b.Y, c.Y),
                ar >= 3 ? ApplySmoothStepScalar(a.Z, b.Z, c.Z) : 0f,
                ar >= 4 ? ApplySmoothStepScalar(a.W, b.W, c.W) : 0f);
            arities[ins.Dst] = ar;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float VecLength(Vector4 v, byte arity) => arity switch
        {
            1 => MathF.Abs(v.X),
            2 => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y)),
            3 => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z)),
            _ => v.Length()
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float VecDot(Vector4 a, Vector4 b, byte arity) => arity switch
        {
            2 => (a.X * b.X) + (a.Y * b.Y),
            3 => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z),
            4 => Vector4.Dot(a, b),
            _ => a.X * b.X
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecConstructVec(in BcInstr ins, Span<Vector4> regs, Span<byte> arities)
        {
            int dim = ins.Aux;
            int argCount = ins.A;
            if (argCount == 1 && arities[ins.B] <= 1)
            {
                float s = regs[ins.B].X;
                regs[ins.Dst] = dim switch
                {
                    2 => new Vector4(s, s, 0f, 0f),
                    3 => new Vector4(s, s, s, 1f),
                    _ => new Vector4(s)
                };
                arities[ins.Dst] = (byte)dim;
                return;
            }

            Span<float> buf = stackalloc float[4];
            buf.Clear();
            int idx = 0;
            UnpackArg(regs[ins.B], arities[ins.B], buf, dim, ref idx);
            if (argCount >= 2 && idx < dim) UnpackArg(regs[ins.C], arities[ins.C], buf, dim, ref idx);
            if (argCount >= 3 && idx < dim) UnpackArg(regs[(byte)ins.Imm], arities[(byte)ins.Imm], buf, dim, ref idx);
            regs[ins.Dst] = new Vector4(buf[0], buf[1], dim >= 3 ? buf[2] : 0f, dim >= 4 ? buf[3] : (dim == 3 ? 1f : 0f));
            arities[ins.Dst] = (byte)dim;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecConstructVec4(in BcInstr ins, Span<Vector4> regs, Span<byte> arities)
        {
            byte dim = ins.Aux;
            if (dim == 4 && arities[ins.A] <= 1 && arities[ins.B] <= 1 && arities[ins.C] <= 1 && arities[(byte)ins.Imm] <= 1)
            {
                regs[ins.Dst] = new Vector4(regs[ins.A].X, regs[ins.B].X, regs[ins.C].X, regs[(byte)ins.Imm].X);
                arities[ins.Dst] = 4;
                return;
            }

            Span<float> buf = stackalloc float[4];
            buf.Clear();
            int idx = 0;
            UnpackArg(regs[ins.A], arities[ins.A], buf, dim, ref idx);
            if (idx < dim) UnpackArg(regs[ins.B], arities[ins.B], buf, dim, ref idx);
            if (idx < dim) UnpackArg(regs[ins.C], arities[ins.C], buf, dim, ref idx);
            if (idx < dim) UnpackArg(regs[(byte)ins.Imm], arities[(byte)ins.Imm], buf, dim, ref idx);
            regs[ins.Dst] = new Vector4(buf[0], buf[1], dim >= 3 ? buf[2] : 0f, dim >= 4 ? buf[3] : (dim == 3 ? 1f : 0f));
            arities[ins.Dst] = dim;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UnpackArg(Vector4 v, byte arity, Span<float> buf, int dim, ref int idx)
        {
            if (idx < dim) buf[idx++] = v.X;
            if (arity >= 2 && idx < dim) buf[idx++] = v.Y;
            if (arity >= 3 && idx < dim) buf[idx++] = v.Z;
            if (arity >= 4 && idx < dim) buf[idx++] = v.W;
        }
    }
}
