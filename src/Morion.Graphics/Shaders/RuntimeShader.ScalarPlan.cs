namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    /// <summary>純標量化 SSA SIMD 運算碼（每道指令只處理單一純量通道，消除向量寬度浪費與動態 arity 檢查）。</summary>
    internal enum ScalarOp : byte
    {
        Neg,
        Abs,
        Sqrt,
        Floor,
        Ceil,
        Fract,
        Sin,
        Cos,
        Tan,
        Atan1,
        Exp,
        Log,
        Clamp01,

        AddImm,
        SubFromImm,
        MulImm,
        AffineImm, // a * imm0 + imm1
        FmaImm,    // a * imm0 + b

        Add,
        Sub,
        Mul,
        SafeDiv,
        SafeMod,
        GlslMod,
        Min,
        Max,
        Pow,
        Atan2,
        Step,

        Fma,        // a * b + c
        Fnma,       // c - a * b
        Clamp,      // clamp(a, b, c)
        Mix,        // a + (b - a) * c
        SmoothStep, // smoothstep(e0=a, e1=b, x=c)
        Select,     // mask(a) ? b : c

        MaskLt,
        MaskGt,
        MaskLe,
        MaskGe,
        MaskEq,
        MaskNe,
        MaskLtImm,
        MaskGtImm,
        MaskLeImm,
        MaskGeImm,
        MaskAnd,
        MaskOr,
        MaskAndNot, // a & ~b
        MaskNot,
        MaskToFloat,

        EvalChild   // children[aux].Sample(a, b) -> dst..dst+3
    }

    /// <summary>16 位元組精簡固定寬度標量指令（每 64B 快取行容納 4 道指令）。</summary>
    internal readonly struct ScalarInstr(
        ScalarOp op,
        byte dst,
        byte a = 0,
        byte b = 0,
        byte c = 0,
        byte aux = 0,
        float imm0 = 0f,
        float imm1 = 0f)
    {
        public readonly ScalarOp Op = op;
        public readonly byte Dst = dst;
        public readonly byte A = a;
        public readonly byte B = b;
        public readonly byte C = c;
        public readonly byte Aux = aux;
        public readonly float Imm0 = imm0;
        public readonly float Imm1 = imm1;
    }

    internal enum IrNodeKind : byte
    {
        Op,
        CoordX,
        CoordY,
        ConstFloat,
        ConstMask,
        Uniform,
        ChildChannel
    }

    internal readonly struct IrNode(
        IrNodeKind kind,
        ScalarOp op = default,
        int a = -1,
        int b = -1,
        int c = -1,
        int aux = 0,
        float imm0 = 0f,
        float imm1 = 0f)
    {
        public readonly IrNodeKind Kind = kind;
        public readonly ScalarOp Op = op;
        public readonly int A = a;
        public readonly int B = b;
        public readonly int C = c;
        public readonly int Aux = aux;
        public readonly float Imm0 = imm0;
        public readonly float Imm1 = imm1;
    }

    internal readonly struct UniformSlotInfo(int slotIndex, string name, byte declaredArity, bool isDeclared)
    {
        public readonly int SlotIndex = slotIndex;
        public readonly string Name = name;
        public readonly byte DeclaredArity = declaredArity;
        public readonly bool IsDeclared = isDeclared;
    }

    internal sealed partial class SkslScalarPlan
    {
        private readonly IrNode[] _nodes;
        private readonly UniformSlotInfo[] _uniforms;
        private readonly string[] _childNames;
        private readonly int _outR;
        private readonly int _outG;
        private readonly int _outB;
        private readonly int _outA;

        public SkslScalarPlan(
            IrNode[] nodes,
            UniformSlotInfo[] uniforms,
            string[] childNames,
            int outR,
            int outG,
            int outB,
            int outA)
        {
            _nodes = nodes;
            _uniforms = uniforms;
            _childNames = childNames;
            _outR = outR;
            _outG = outG;
            _outB = outB;
            _outA = outA;
        }
    }

    /// <summary>
    /// 通用 SkSL AST 至標量化 SSA IR 編譯器：支援固定範圍 for 迴圈展開、謂詞化 if/else 與提早 return 轉換、
    /// 零成本 swizzle/向量建構與幾何內建函式純量展開。
    /// </summary>
    private sealed partial class SkslScalarPlanCompiler
    {
        private const int MaxUnrollIterations = 32;
        private const int MaxIrNodes = 2048;

        private readonly struct VecReg(int r0, int r1, int r2, int r3, byte arity)
        {
            public readonly int R0 = r0;
            public readonly int R1 = r1;
            public readonly int R2 = r2;
            public readonly int R3 = r3;
            public readonly byte Arity = arity;

            public static VecReg Scalar(int r) => new(r, r, r, r, 1);
            public static VecReg Vec2(int x, int y, int zero) => new(x, y, zero, zero, 2);
            public static VecReg Vec3(int x, int y, int z, int one) => new(x, y, z, one, 3);
            public static VecReg Vec4(int x, int y, int z, int w) => new(x, y, z, w, 4);

            public int Lane(int ch, int zero, int one) => Arity switch
            {
                1 => R0,
                2 => ch == 0 ? R0 : ch == 1 ? R1 : zero,
                3 => ch == 0 ? R0 : ch == 1 ? R1 : ch == 2 ? R2 : one,
                _ => ch == 0 ? R0 : ch == 1 ? R1 : ch == 2 ? R2 : R3
            };
        }

        private readonly List<IrNode> _nodes = new(64);
        private readonly Dictionary<int, int> _constMap = new(32);
        private readonly string[] _slotNames;
        private readonly Dictionary<string, byte> _uniformArities;
        private readonly Dictionary<string, int> _childMap = new(StringComparer.Ordinal);
        private readonly List<string> _childNames = [];
        private readonly int _nodeCoordX;
        private readonly int _nodeCoordY;
        private readonly int _nodeZero;
        private readonly int _nodeOne;
        private readonly int _nodeMaskFalse;
        private readonly int _nodeMaskTrue;

        private VecReg[] _vars;
        private int _execMask = -1;     // -1 表示所有 lane 皆處於啟用狀態
        private int _retMask = -1;      // -1 表示尚無任何 lane return
        private VecReg _retVal;
        private bool _branchReturned;
        private int _branchDepth;
        private bool _supported = true;

        private SkslScalarPlanCompiler(string[] slotNames, Dictionary<string, byte> uniformArities)
        {
            _slotNames = slotNames;
            _uniformArities = uniformArities;

            _nodeCoordX = AddRaw(new IrNode(IrNodeKind.CoordX));
            _nodeCoordY = AddRaw(new IrNode(IrNodeKind.CoordY));
            _nodeZero = EmitConst(0f);
            _nodeOne = EmitConst(1f);
            _nodeMaskFalse = AddRaw(new IrNode(IrNodeKind.ConstMask, aux: 0));
            _nodeMaskTrue = AddRaw(new IrNode(IrNodeKind.ConstMask, aux: 1));
            _retVal = VecReg.Vec4(_nodeZero, _nodeZero, _nodeZero, _nodeZero);

            _vars = new VecReg[slotNames.Length];
            _vars[0] = VecReg.Vec2(_nodeCoordX, _nodeCoordY, _nodeZero);
            for (int i = 1; i < slotNames.Length; i++)
            {
                string name = slotNames[i];
                if (uniformArities.TryGetValue(name, out byte arity) && arity is >= 1 and <= 4)
                {
                    int r0 = AddRaw(new IrNode(IrNodeKind.Uniform, aux: (i << 2) | 0));
                    int r1 = arity >= 2 ? AddRaw(new IrNode(IrNodeKind.Uniform, aux: (i << 2) | 1)) : r0;
                    int r2 = arity >= 3 ? AddRaw(new IrNode(IrNodeKind.Uniform, aux: (i << 2) | 2)) : _nodeZero;
                    int r3 = arity >= 4 ? AddRaw(new IrNode(IrNodeKind.Uniform, aux: (i << 2) | 3)) : (arity == 3 ? _nodeOne : _nodeZero);
                    _vars[i] = arity switch
                    {
                        1 => VecReg.Scalar(r0),
                        2 => VecReg.Vec2(r0, r1, _nodeZero),
                        3 => VecReg.Vec3(r0, r1, r2, _nodeOne),
                        _ => VecReg.Vec4(r0, r1, r2, r3)
                    };
                }
                else
                {
                    int r0 = AddRaw(new IrNode(IrNodeKind.Uniform, aux: (i << 2) | 0));
                    _vars[i] = VecReg.Scalar(r0);
                }
            }
        }

        public static SkslScalarPlan? TryCompile(
            BlockStmt mainBody,
            string[] slotNames,
            Dictionary<string, byte> uniformArities)
        {
            if (slotNames.Length == 0 || slotNames.Length > 128) return null;
            var compiler = new SkslScalarPlanCompiler(slotNames, uniformArities);
            compiler.EmitStmt(mainBody);
            if (!compiler._supported || compiler._nodes.Count > MaxIrNodes) return null;

            int outR, outG, outB, outA;
            if (compiler._branchReturned)
            {
                outR = compiler._retVal.Lane(0, compiler._nodeZero, compiler._nodeOne);
                outG = compiler._retVal.Lane(1, compiler._nodeZero, compiler._nodeOne);
                outB = compiler._retVal.Lane(2, compiler._nodeZero, compiler._nodeOne);
                outA = compiler._retVal.Lane(3, compiler._nodeZero, compiler._nodeOne);
            }
            else if (compiler._retMask != -1)
            {
                // 未命中任何 return 的 lane 依照 AST VM 慣例回傳 Transparent (0,0,0,0)
                outR = compiler.EmitSelect(compiler._retMask, compiler._retVal.Lane(0, compiler._nodeZero, compiler._nodeOne), compiler._nodeZero);
                outG = compiler.EmitSelect(compiler._retMask, compiler._retVal.Lane(1, compiler._nodeZero, compiler._nodeOne), compiler._nodeZero);
                outB = compiler.EmitSelect(compiler._retMask, compiler._retVal.Lane(2, compiler._nodeZero, compiler._nodeOne), compiler._nodeZero);
                outA = compiler.EmitSelect(compiler._retMask, compiler._retVal.Lane(3, compiler._nodeZero, compiler._nodeOne), compiler._nodeZero);
            }
            else
            {
                outR = outG = outB = outA = compiler._nodeZero;
            }

            if (!compiler._supported || compiler._nodes.Count > MaxIrNodes) return null;

            var uniforms = new UniformSlotInfo[slotNames.Length];
            for (int i = 0; i < slotNames.Length; i++)
            {
                string name = slotNames[i];
                bool declared = uniformArities.TryGetValue(name, out byte ar);
                uniforms[i] = new UniformSlotInfo(i, name, declared ? ar : (byte)1, declared);
            }

            return new SkslScalarPlan([.. compiler._nodes], uniforms, [.. compiler._childNames], outR, outG, outB, outA);
        }

        private int AddRaw(in IrNode node)
        {
            int id = _nodes.Count;
            if (id >= MaxIrNodes) { _supported = false; return 0; }
            _nodes.Add(node);
            return id;
        }

        private int EmitConst(float value)
        {
            if (value == 0f) value = 0f; // 正規化 -0.0f
            int bits = BitConverter.SingleToInt32Bits(value);
            if (_constMap.TryGetValue(bits, out int existing)) return existing;
            int id = AddRaw(new IrNode(IrNodeKind.ConstFloat, imm0: value));
            _constMap[bits] = id;
            return id;
        }

        private bool TryGetConstFloat(int id, out float value)
        {
            if ((uint)id < (uint)_nodes.Count && _nodes[id].Kind == IrNodeKind.ConstFloat)
            {
                value = _nodes[id].Imm0;
                return true;
            }
            value = 0f;
            return false;
        }

        private bool TryGetConstMask(int id, out bool value)
        {
            if ((uint)id < (uint)_nodes.Count && _nodes[id].Kind == IrNodeKind.ConstMask)
            {
                value = _nodes[id].Aux != 0;
                return true;
            }
            value = false;
            return false;
        }

        private int EmitOp(ScalarOp op, int a = -1, int b = -1, int c = -1, int aux = 0, float imm0 = 0f, float imm1 = 0f) =>
            AddRaw(new IrNode(IrNodeKind.Op, op, a, b, c, aux, imm0, imm1));

        private int EmitSelect(int mask, int whenTrue, int whenFalse)
        {
            if (whenTrue == whenFalse) return whenTrue;
            if (TryGetConstMask(mask, out bool cm)) return cm ? whenTrue : whenFalse;
            return EmitOp(ScalarOp.Select, mask, whenTrue, whenFalse);
        }

        private int EmitMaskAnd(int a, int b)
        {
            if (a == b) return a;
            if (TryGetConstMask(a, out bool ca)) return ca ? b : _nodeMaskFalse;
            if (TryGetConstMask(b, out bool cb)) return cb ? a : _nodeMaskFalse;
            return EmitOp(ScalarOp.MaskAnd, a, b);
        }

        private int EmitMaskOr(int a, int b)
        {
            if (a == b) return a;
            if (TryGetConstMask(a, out bool ca)) return ca ? _nodeMaskTrue : b;
            if (TryGetConstMask(b, out bool cb)) return cb ? _nodeMaskTrue : a;
            return EmitOp(ScalarOp.MaskOr, a, b);
        }

        private int EmitMaskAndNot(int a, int b)
        {
            if (a == b) return _nodeMaskFalse;
            if (TryGetConstMask(a, out bool ca)) return ca ? EmitMaskNot(b) : _nodeMaskFalse;
            if (TryGetConstMask(b, out bool cb)) return cb ? _nodeMaskFalse : a;
            return EmitOp(ScalarOp.MaskAndNot, a, b);
        }

        private int EmitMaskNot(int a)
        {
            if (TryGetConstMask(a, out bool ca)) return ca ? _nodeMaskFalse : _nodeMaskTrue;
            return EmitOp(ScalarOp.MaskNot, a);
        }

        private void EmitStmt(Stmt stmt)
        {
            if (!_supported || _branchReturned) return;
            switch (stmt)
            {
                case BlockStmt blk:
                    for (int i = 0; i < blk.Statements.Count && _supported && !_branchReturned; i++)
                        EmitStmt(blk.Statements[i]);
                    break;

                case AssignStmt assign:
                    EmitAssign(assign);
                    break;

                case IfStmt ifs:
                    EmitIf(ifs);
                    break;

                case LoopStmt loop:
                    EmitUnrolledLoop(loop);
                    break;

                default:
                    _supported = false;
                    break;
            }
        }

        private void EmitAssign(AssignStmt s)
        {
            if (s.DirectFlow != FlowSignal.None)
            {
                _supported = false;
                return;
            }

            VecReg val = s.Expression is not null ? EmitExpr(s.Expression) : VecReg.Scalar(_nodeZero);
            if (!_supported) return;

            if (s.IsReturn)
            {
                EmitReturn(val);
                return;
            }

            if (s.TargetVar is null) return;
            if (s.TargetSlot < 0 || s.TargetSlot >= _vars.Length) { _supported = false; return; }

            if (s.Op == AssignOp.Set)
            {
                _vars[s.TargetSlot] = val;
            }
            else
            {
                VecReg cur = _vars[s.TargetSlot];
                ScalarOp op = s.Op switch
                {
                    AssignOp.Add => ScalarOp.Add,
                    AssignOp.Sub => ScalarOp.Sub,
                    AssignOp.Mul => ScalarOp.Mul,
                    _ => ScalarOp.SafeDiv
                };
                _vars[s.TargetSlot] = EmitBinaryVec(op, cur, val);
            }
        }

        private void EmitReturn(VecReg val)
        {
            VecReg ret4 = VecReg.Vec4(
                val.Lane(0, _nodeZero, _nodeOne),
                val.Lane(1, _nodeZero, _nodeOne),
                val.Lane(2, _nodeZero, _nodeOne),
                val.Lane(3, _nodeZero, _nodeOne));

            if (_execMask == -1)
            {
                if (_retMask == -1)
                {
                    _retVal = ret4;
                }
                else
                {
                    // 先前已 return 的 lane 保留 _retVal，其餘 lane 套用本次 return
                    _retVal = VecReg.Vec4(
                        EmitSelect(_retMask, _retVal.R0, ret4.R0),
                        EmitSelect(_retMask, _retVal.R1, ret4.R1),
                        EmitSelect(_retMask, _retVal.R2, ret4.R2),
                        EmitSelect(_retMask, _retVal.R3, ret4.R3));
                }
                _retMask = _nodeMaskTrue;
                _branchReturned = true;
                return;
            }

            if (_retMask == -1)
            {
                _retVal = ret4;
                _retMask = _execMask;
            }
            else
            {
                int returningNow = EmitMaskAndNot(_execMask, _retMask);
                _retVal = VecReg.Vec4(
                    EmitSelect(returningNow, ret4.R0, _retVal.R0),
                    EmitSelect(returningNow, ret4.R1, _retVal.R1),
                    EmitSelect(returningNow, ret4.R2, _retVal.R2),
                    EmitSelect(returningNow, ret4.R3, _retVal.R3));
                _retMask = EmitMaskOr(_retMask, returningNow);
            }
            _branchReturned = true;
        }

        private void EmitIf(IfStmt ifs)
        {
            int condMask = EmitCondMask(ifs.Cond);
            if (!_supported) return;

            if (TryGetConstMask(condMask, out bool cm))
            {
                if (cm) EmitStmt(ifs.ThenBranch);
                else if (ifs.ElseBranch is not null) EmitStmt(ifs.ElseBranch);
                return;
            }

            VecReg[] preVars = (VecReg[])_vars.Clone();
            int outerExec = _execMask;

            int thenExec = outerExec == -1 ? condMask : EmitMaskAnd(outerExec, condMask);
            _execMask = thenExec;
            _branchReturned = false;
            _branchDepth++;
            EmitStmt(ifs.ThenBranch);
            bool thenReturned = _branchReturned;
            VecReg[] thenVars = _vars;

            if (ifs.ElseBranch is not null)
            {
                _vars = (VecReg[])preVars.Clone();
                _branchReturned = false;
                _execMask = outerExec == -1 ? EmitMaskNot(condMask) : EmitMaskAndNot(outerExec, condMask);
                EmitStmt(ifs.ElseBranch);
                bool elseReturned = _branchReturned;
                VecReg[] elseVars = _vars;

                _branchDepth--;
                _execMask = outerExec;

                if (thenReturned && elseReturned)
                {
                    _branchReturned = true;
                    _vars = preVars;
                    return;
                }

                _branchReturned = false;
                if (thenReturned)
                {
                    _vars = elseVars;
                }
                else if (elseReturned)
                {
                    _vars = thenVars;
                }
                else
                {
                    MergeVars(condMask, thenVars, elseVars, preVars);
                    _vars = preVars;
                }
            }
            else
            {
                _branchDepth--;
                _execMask = outerExec;
                _branchReturned = false;
                if (thenReturned)
                {
                    // 所有進入 then 的 lane 皆已 return，存活到 if 之後的 lane 必定未進入 then
                    _vars = preVars;
                }
                else
                {
                    MergeVars(condMask, thenVars, preVars, preVars);
                    _vars = preVars;
                }
            }
        }

        private void MergeVars(int condMask, VecReg[] whenTrue, VecReg[] whenFalse, VecReg[] target)
        {
            for (int i = 0; i < target.Length; i++)
            {
                VecReg a = whenTrue[i];
                VecReg b = whenFalse[i];
                if (a.Arity == b.Arity && a.R0 == b.R0 && a.R1 == b.R1 && a.R2 == b.R2 && a.R3 == b.R3)
                {
                    target[i] = a;
                    continue;
                }

                byte arity = Math.Max(a.Arity, b.Arity);
                int r0 = EmitSelect(condMask, a.Lane(0, _nodeZero, _nodeOne), b.Lane(0, _nodeZero, _nodeOne));
                if (arity == 1)
                {
                    target[i] = VecReg.Scalar(r0);
                }
                else
                {
                    int r1 = EmitSelect(condMask, a.Lane(1, _nodeZero, _nodeOne), b.Lane(1, _nodeZero, _nodeOne));
                    if (arity == 2)
                    {
                        target[i] = VecReg.Vec2(r0, r1, _nodeZero);
                    }
                    else
                    {
                        int r2 = EmitSelect(condMask, a.Lane(2, _nodeZero, _nodeOne), b.Lane(2, _nodeZero, _nodeOne));
                        if (arity == 3)
                        {
                            target[i] = VecReg.Vec3(r0, r1, r2, _nodeOne);
                        }
                        else
                        {
                            int r3 = EmitSelect(condMask, a.Lane(3, _nodeZero, _nodeOne), b.Lane(3, _nodeZero, _nodeOne));
                            target[i] = VecReg.Vec4(r0, r1, r2, r3);
                        }
                    }
                }
            }
        }

        private void EmitUnrolledLoop(LoopStmt loop)
        {
            if (loop.Init is not AssignStmt { Op: AssignOp.Set, IsReturn: false, DirectFlow: FlowSignal.None, TargetVar: not null } init ||
                init.TargetSlot < 0 || init.Expression is null ||
                loop.Cond is not BinaryExpr cond ||
                loop.Step is not AssignStmt { IsReturn: false, DirectFlow: FlowSignal.None } step ||
                step.TargetSlot != init.TargetSlot ||
                step.Op is not (AssignOp.Add or AssignOp.Sub) ||
                step.Expression is null)
            {
                _supported = false;
                return;
            }

            if (!TryEvalConstScalar(init.Expression, out float startVal) ||
                !TryEvalConstScalar(step.Expression, out float rawStep) ||
                rawStep == 0f)
            {
                _supported = false;
                return;
            }

            int loopSlot = init.TargetSlot;
            float delta = step.Op == AssignOp.Add ? rawStep : -rawStep;

            BinaryOp cmpOp;
            float endVal;
            if (cond.Left is IdExpr leftId && leftId.Slot == loopSlot && TryEvalConstScalar(cond.Right, out endVal))
            {
                cmpOp = cond.Op;
            }
            else if (cond.Right is IdExpr rightId && rightId.Slot == loopSlot && TryEvalConstScalar(cond.Left, out endVal))
            {
                cmpOp = cond.Op switch
                {
                    BinaryOp.Lt => BinaryOp.Gt,
                    BinaryOp.Le => BinaryOp.Ge,
                    BinaryOp.Gt => BinaryOp.Lt,
                    BinaryOp.Ge => BinaryOp.Le,
                    BinaryOp.Ne => BinaryOp.Ne,
                    _ => BinaryOp.Add
                };
            }
            else
            {
                _supported = false;
                return;
            }

            if (cmpOp is not (BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Ne) ||
                StmtContainsFlowOrMutatesSlot(loop.Body, loopSlot))
            {
                _supported = false;
                return;
            }

            // 預先模擬迴圈次數確認有限且 <= MaxUnrollIterations
            int count = 0;
            float sim = startVal;
            while (EvalLoopCond(sim, cmpOp, endVal))
            {
                count++;
                if (count > MaxUnrollIterations) { _supported = false; return; }
                sim += delta;
            }

            float cur = startVal;
            for (int iter = 0; iter < count && _supported; iter++)
            {
                _vars[loopSlot] = VecReg.Scalar(EmitConst(cur));
                EmitStmt(loop.Body);
                cur += delta;
            }
            _vars[loopSlot] = VecReg.Scalar(EmitConst(cur));
        }

        private static bool EvalLoopCond(float cur, BinaryOp op, float end) => op switch
        {
            BinaryOp.Lt => cur < end,
            BinaryOp.Le => cur <= end,
            BinaryOp.Gt => cur > end,
            BinaryOp.Ge => cur >= end,
            _ => MathF.Abs(cur - end) >= 1e-6f
        };

        private static bool StmtContainsFlowOrMutatesSlot(Stmt stmt, int slot) => stmt switch
        {
            BlockStmt blk => blk.Statements.Exists(s => StmtContainsFlowOrMutatesSlot(s, slot)),
            AssignStmt a => a.IsReturn || a.DirectFlow != FlowSignal.None || (a.TargetVar is not null && a.TargetSlot == slot),
            IfStmt ifs => StmtContainsFlowOrMutatesSlot(ifs.ThenBranch, slot) ||
                          (ifs.ElseBranch is not null && StmtContainsFlowOrMutatesSlot(ifs.ElseBranch, slot)),
            LoopStmt lp => (lp.Init is not null && StmtContainsFlowOrMutatesSlot(lp.Init, slot)) ||
                           (lp.Step is not null && StmtContainsFlowOrMutatesSlot(lp.Step, slot)) ||
                           StmtContainsFlowOrMutatesSlot(lp.Body, slot),
            _ => true
        };

        private bool TryEvalConstScalar(Expr expr, out float value)
        {
            switch (expr)
            {
                case NumExpr num:
                    value = num.Value;
                    return true;
                case BoolExpr b:
                    value = b.Value ? 1f : 0f;
                    return true;
                case UnaryExpr { Op: UnaryOp.Neg } un when TryEvalConstScalar(un.Inner, out float inner):
                    value = -inner;
                    return true;
                case UnaryExpr { Op: UnaryOp.Identity } un:
                    return TryEvalConstScalar(un.Inner, out value);
                case IdExpr id when id.Slot >= 0 && id.Slot < _vars.Length && TryGetConstFloat(_vars[id.Slot].R0, out value):
                    return true;
                default:
                    value = 0f;
                    return false;
            }
        }
    }
}
