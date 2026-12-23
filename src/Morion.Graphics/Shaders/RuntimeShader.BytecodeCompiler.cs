namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    private sealed class SkslBytecodeCompiler
    {
        private const int MaxRegs = 128;

        private sealed class LoopScope
        {
            public readonly List<int> BreakJumps = [];
            public readonly List<int> ContinueJumps = [];
        }

        private readonly List<BcInstr> _code = [];
        private readonly string[] _slotNames;
        private readonly Dictionary<string, int> _childMap = new(StringComparer.Ordinal);
        private readonly List<string> _childNames = [];
        private readonly Stack<LoopScope> _loops = new();
        private int _tempTop;
        private int _maxTemp;
        private bool _supported = true;

        private SkslBytecodeCompiler(string[] slotNames)
        {
            _slotNames = slotNames;
            _tempTop = slotNames.Length;
            _maxTemp = _tempTop;
        }

        public static SkslBytecodeProgram? TryCompile(BlockStmt mainBody, string[] slotNames, Dictionary<string, byte> uniformArities)
        {
            if (slotNames.Length > MaxRegs - 16) return null;
            var compiler = new SkslBytecodeCompiler(slotNames);
            compiler.EmitStmt(mainBody);
            if (!compiler._supported || compiler._maxTemp > MaxRegs) return null;
            return new SkslBytecodeProgram([.. compiler._code], slotNames, [.. compiler._childNames], compiler._maxTemp, uniformArities);
        }

        private byte AllocTemp()
        {
            int reg = _tempTop++;
            if (reg >= MaxRegs) { _supported = false; return 0; }
            if (_tempTop > _maxTemp) _maxTemp = _tempTop;
            return (byte)reg;
        }

        private void EmitStmt(Stmt stmt)
        {
            if (!_supported) return;
            switch (stmt)
            {
                case BlockStmt blk:
                    for (int i = 0; i < blk.Statements.Count; i++) EmitStmt(blk.Statements[i]);
                    break;

                case AssignStmt assign:
                    EmitAssign(assign);
                    break;

                case IfStmt ifs:
                    EmitIf(ifs);
                    break;

                case LoopStmt loop:
                    EmitLoop(loop);
                    break;

                default:
                    _supported = false;
                    break;
            }
        }

        private void EmitAssign(AssignStmt s)
        {
            if (s.DirectFlow == FlowSignal.Break)
            {
                if (_loops.Count == 0) { _supported = false; return; }
                _loops.Peek().BreakJumps.Add(_code.Count);
                _code.Add(new BcInstr(BcOp.Jump, 0));
                return;
            }
            if (s.DirectFlow == FlowSignal.Continue)
            {
                if (_loops.Count == 0) { _supported = false; return; }
                _loops.Peek().ContinueJumps.Add(_code.Count);
                _code.Add(new BcInstr(BcOp.Jump, 0));
                return;
            }

            int savedTop = _tempTop;
            byte valReg;
            if (s.Expression is not null)
            {
                valReg = EmitExpr(s.Expression);
            }
            else
            {
                valReg = AllocTemp();
                _code.Add(new BcInstr(BcOp.LoadConst, valReg, immF: 0f));
            }

            if (s.IsReturn)
            {
                _code.Add(new BcInstr(BcOp.Return, 0, a: valReg));
                _tempTop = savedTop;
                return;
            }

            if (s.TargetVar is not null)
            {
                if (s.TargetSlot < 0) { _supported = false; return; }
                byte target = (byte)s.TargetSlot;
                BcOp op = s.Op switch
                {
                    AssignOp.Set => BcOp.Mov,
                    AssignOp.Add => BcOp.Add,
                    AssignOp.Sub => BcOp.Sub,
                    AssignOp.Mul => BcOp.Mul,
                    _ => BcOp.Div
                };
                if (op == BcOp.Mov)
                {
                    _code.Add(new BcInstr(BcOp.Mov, target, a: valReg));
                }
                else
                {
                    _code.Add(new BcInstr(op, target, a: target, b: valReg));
                }
            }
            _tempTop = savedTop;
        }

        private void EmitIf(IfStmt ifs)
        {
            int saved = _tempTop;
            byte cReg = EmitExpr(ifs.Cond);
            _tempTop = saved;

            int jmpFalse = _code.Count;
            _code.Add(new BcInstr(BcOp.JumpIfFalse, 0, a: cReg));
            EmitStmt(ifs.ThenBranch);

            if (ifs.ElseBranch is not null)
            {
                int jmpEnd = _code.Count;
                _code.Add(new BcInstr(BcOp.Jump, 0));
                PatchJump(jmpFalse, _code.Count);
                EmitStmt(ifs.ElseBranch);
                PatchJump(jmpEnd, _code.Count);
            }
            else
            {
                PatchJump(jmpFalse, _code.Count);
            }
        }

        private void EmitLoop(LoopStmt loop)
        {
            if (loop.Init is not null) EmitStmt(loop.Init);

            int savedBeforeGuard = _tempTop;
            byte guardReg = AllocTemp();
            _code.Add(new BcInstr(BcOp.LoadConst, guardReg, immF: MaxLoopIterations));

            int condPc = _code.Count;
            int exitJump = -1;
            if (loop.Cond is not null)
            {
                int savedCond = _tempTop;
                byte cReg = EmitExpr(loop.Cond);
                _tempTop = savedCond;
                exitJump = _code.Count;
                _code.Add(new BcInstr(BcOp.JumpIfFalse, 0, a: cReg));
            }

            var scope = new LoopScope();
            _loops.Push(scope);
            EmitStmt(loop.Body);
            _loops.Pop();

            int stepPc = _code.Count;
            for (int i = 0; i < scope.ContinueJumps.Count; i++) PatchJump(scope.ContinueJumps[i], stepPc);

            if (loop.Step is not null) EmitStmt(loop.Step);

            _code.Add(new BcInstr(BcOp.LoopDecJump, 0, a: guardReg, imm: (short)condPc));

            int endPc = _code.Count;
            if (exitJump >= 0) PatchJump(exitJump, endPc);
            for (int i = 0; i < scope.BreakJumps.Count; i++) PatchJump(scope.BreakJumps[i], endPc);

            _tempTop = savedBeforeGuard;
        }

        private void PatchJump(int pc, int targetPc)
        {
            BcInstr old = _code[pc];
            _code[pc] = new BcInstr(old.Op, old.Dst, old.A, old.B, old.C, old.Aux, (short)targetPc, old.ImmF);
        }

        private byte EmitExpr(Expr expr)
        {
            if (!_supported) return 0;
            switch (expr)
            {
                case NumExpr num:
                {
                    byte r = AllocTemp();
                    _code.Add(new BcInstr(BcOp.LoadConst, r, immF: num.Value));
                    return r;
                }
                case BoolExpr b:
                {
                    byte r = AllocTemp();
                    _code.Add(new BcInstr(BcOp.LoadConst, r, immF: b.Value ? 1f : 0f));
                    return r;
                }
                case IdExpr id:
                {
                    if (id.Slot < 0) { _supported = false; return 0; }
                    return (byte)id.Slot;
                }
                case UnaryExpr un:
                {
                    byte inner = EmitExpr(un.Inner);
                    byte dst = inner >= _slotNames.Length ? inner : AllocTemp();
                    if (un.Op == UnaryOp.Identity)
                    {
                        if (dst != inner) _code.Add(new BcInstr(BcOp.Mov, dst, a: inner));
                        return dst;
                    }
                    _code.Add(new BcInstr(un.Op == UnaryOp.Neg ? BcOp.Neg : BcOp.Not, dst, a: inner));
                    return dst;
                }
                case SwizzleOrFieldExpr sw:
                {
                    if (!sw.IsPureSwizzle) { _supported = false; return 0; }
                    byte target = EmitExpr(sw.Target);
                    byte dst = target >= _slotNames.Length ? target : AllocTemp();
                    short packed = (short)(sw.L0 | (sw.L1 << 2) | (sw.L2 << 4) | (sw.L3 << 6));
                    _code.Add(new BcInstr(BcOp.Swizzle, dst, a: target, aux: sw.Len, imm: packed));
                    return dst;
                }
                case BinaryExpr bin:
                    return EmitBinary(bin);

                case TernaryExpr tern:
                {
                    byte dst = AllocTemp();
                    int saved = _tempTop;
                    byte cReg = EmitExpr(tern.Cond);
                    _tempTop = saved;
                    int jmpFalse = _code.Count;
                    _code.Add(new BcInstr(BcOp.JumpIfFalse, 0, a: cReg));
                    byte tReg = EmitExpr(tern.ThenExpr);
                    _code.Add(new BcInstr(BcOp.Mov, dst, a: tReg));
                    _tempTop = saved;
                    int jmpEnd = _code.Count;
                    _code.Add(new BcInstr(BcOp.Jump, 0));
                    PatchJump(jmpFalse, _code.Count);
                    byte fReg = EmitExpr(tern.ElseExpr);
                    _code.Add(new BcInstr(BcOp.Mov, dst, a: fReg));
                    _tempTop = saved;
                    PatchJump(jmpEnd, _code.Count);
                    return dst;
                }
                case CallExpr call:
                    return EmitCall(call);

                default:
                    _supported = false;
                    return 0;
            }
        }

        private byte EmitBinary(BinaryExpr bin)
        {
            if (bin.Op is BinaryOp.And or BinaryOp.Or)
            {
                byte dst = AllocTemp();
                int saved = _tempTop;
                byte leftReg = EmitExpr(bin.Left);
                _code.Add(new BcInstr(BcOp.LoadConst, dst, immF: bin.Op == BinaryOp.And ? 0f : 1f));
                int shortCircuit = _code.Count;
                _code.Add(new BcInstr(bin.Op == BinaryOp.And ? BcOp.JumpIfFalse : BcOp.JumpIfTrue, 0, a: leftReg));
                _tempTop = saved;
                byte rightReg = EmitExpr(bin.Right);
                byte halfReg = AllocTemp();
                _code.Add(new BcInstr(BcOp.LoadConst, halfReg, immF: 0.5f));
                _code.Add(new BcInstr(BcOp.Gt, dst, a: rightReg, b: halfReg));
                _tempTop = saved;
                PatchJump(shortCircuit, _code.Count);
                return dst;
            }

            byte a = EmitExpr(bin.Left);
            byte b = EmitExpr(bin.Right);
            byte res = a >= _slotNames.Length ? a : (b >= _slotNames.Length ? b : AllocTemp());
            BcOp op = bin.Op switch
            {
                BinaryOp.Add => BcOp.Add,
                BinaryOp.Sub => BcOp.Sub,
                BinaryOp.Mul => BcOp.Mul,
                BinaryOp.Div => BcOp.Div,
                BinaryOp.Mod => BcOp.Mod,
                BinaryOp.Lt => BcOp.Lt,
                BinaryOp.Gt => BcOp.Gt,
                BinaryOp.Le => BcOp.Le,
                BinaryOp.Ge => BcOp.Ge,
                BinaryOp.Eq => BcOp.Eq,
                _ => BcOp.Ne
            };
            _code.Add(new BcInstr(op, res, a: a, b: b));
            return res;
        }

        private byte EmitCall(CallExpr call)
        {
            if (call.Obj is not null)
            {
                if (call.Name != "eval" || call.Args.Count != 1) { _supported = false; return 0; }
                if (!_childMap.TryGetValue(call.Obj, out int childIdx))
                {
                    childIdx = _childNames.Count;
                    _childMap[call.Obj] = childIdx;
                    _childNames.Add(call.Obj);
                }
                byte cReg = EmitExpr(call.Args[0]);
                byte dst = cReg >= _slotNames.Length ? cReg : AllocTemp();
                _code.Add(new BcInstr(BcOp.EvalChild, dst, a: cReg, imm: (short)childIdx));
                return dst;
            }

            if (call.Builtin is BuiltinOp.Mat2 or BuiltinOp.Mat3 or BuiltinOp.Unknown)
            {
                _supported = false;
                return 0;
            }

            if (call.Builtin is BuiltinOp.Vec2 or BuiltinOp.Vec3 or BuiltinOp.Vec4)
            {
                byte dim = call.Builtin switch { BuiltinOp.Vec2 => 2, BuiltinOp.Vec3 => 3, _ => 4 };
                if (call.Args.Count == 0 || call.Args.Count > 4) { _supported = false; return 0; }
                int saved = _tempTop;
                Span<byte> aRegs = stackalloc byte[4];
                for (int i = 0; i < call.Args.Count; i++) aRegs[i] = EmitExpr(call.Args[i]);
                _tempTop = saved;
                byte dst = AllocTemp();
                if (call.Args.Count == 4)
                {
                    _code.Add(new BcInstr(BcOp.ConstructVec4, dst, a: aRegs[0], b: aRegs[1], c: aRegs[2], aux: dim, imm: aRegs[3]));
                }
                else
                {
                    _code.Add(new BcInstr(BcOp.ConstructVec, dst, a: (byte)call.Args.Count, b: aRegs[0],
                        c: call.Args.Count >= 2 ? aRegs[1] : (byte)0, aux: dim,
                        imm: call.Args.Count >= 3 ? aRegs[2] : (short)0));
                }
                return dst;
            }

            if (call.Builtin == BuiltinOp.Float)
            {
                if (call.Args.Count == 0)
                {
                    byte r = AllocTemp();
                    _code.Add(new BcInstr(BcOp.LoadConst, r, immF: 0f));
                    return r;
                }
                byte a0 = EmitExpr(call.Args[0]);
                byte dst = a0 >= _slotNames.Length ? a0 : AllocTemp();
                _code.Add(new BcInstr(BcOp.Swizzle, dst, a: a0, aux: 1, imm: 0));
                return dst;
            }

            int argc = call.Args.Count;
            if (argc == 1)
            {
                byte a0 = EmitExpr(call.Args[0]);
                byte dst = a0 >= _slotNames.Length ? a0 : AllocTemp();
                BcOp op1 = call.Builtin switch
                {
                    BuiltinOp.Sin => BcOp.Sin,
                    BuiltinOp.Cos => BcOp.Cos,
                    BuiltinOp.Tan => BcOp.Tan,
                    BuiltinOp.Atan => BcOp.Atan1,
                    BuiltinOp.Sqrt => BcOp.Sqrt,
                    BuiltinOp.Abs => BcOp.Abs,
                    BuiltinOp.Floor => BcOp.Floor,
                    BuiltinOp.Ceiling => BcOp.Ceil,
                    BuiltinOp.Fract => BcOp.Fract,
                    BuiltinOp.Exp => BcOp.Exp,
                    BuiltinOp.Log => BcOp.Log,
                    BuiltinOp.Length => BcOp.Length,
                    BuiltinOp.Normalize => BcOp.Normalize,
                    _ => BcOp.Return
                };
                if (op1 == BcOp.Return) { _supported = false; return 0; }
                _code.Add(new BcInstr(op1, dst, a: a0));
                return dst;
            }

            if (argc == 2)
            {
                byte a0 = EmitExpr(call.Args[0]);
                byte a1 = EmitExpr(call.Args[1]);
                byte dst = a0 >= _slotNames.Length ? a0 : (a1 >= _slotNames.Length ? a1 : AllocTemp());
                BcOp op2 = call.Builtin switch
                {
                    BuiltinOp.Atan => BcOp.Atan2,
                    BuiltinOp.Pow => BcOp.Pow,
                    BuiltinOp.Mod => BcOp.GlslMod,
                    BuiltinOp.Min => BcOp.Min,
                    BuiltinOp.Max => BcOp.Max,
                    BuiltinOp.Step => BcOp.Step,
                    BuiltinOp.Distance => BcOp.Distance,
                    BuiltinOp.Dot => BcOp.Dot,
                    BuiltinOp.Cross => BcOp.Cross,
                    BuiltinOp.Reflect => BcOp.Reflect,
                    _ => BcOp.Return
                };
                if (op2 == BcOp.Return) { _supported = false; return 0; }
                _code.Add(new BcInstr(op2, dst, a: a0, b: a1));
                return dst;
            }

            if (argc == 3)
            {
                byte a0 = EmitExpr(call.Args[0]);
                byte a1 = EmitExpr(call.Args[1]);
                byte a2 = EmitExpr(call.Args[2]);
                byte dst = a0 >= _slotNames.Length ? a0 : AllocTemp();
                BcOp op3 = call.Builtin switch
                {
                    BuiltinOp.Clamp => BcOp.Clamp,
                    BuiltinOp.Mix => BcOp.Mix,
                    BuiltinOp.SmoothStep => BcOp.SmoothStep,
                    _ => BcOp.Return
                };
                if (op3 == BcOp.Return) { _supported = false; return 0; }
                _code.Add(new BcInstr(op3, dst, a: a0, b: a1, c: a2));
                return dst;
            }

            _supported = false;
            return 0;
        }
    }
}
