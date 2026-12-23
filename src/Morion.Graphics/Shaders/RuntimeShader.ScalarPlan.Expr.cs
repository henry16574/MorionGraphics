namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    private sealed partial class SkslScalarPlanCompiler
    {
        private int EmitCondMask(Expr expr)
        {
            if (!_supported) return _nodeMaskFalse;
            switch (expr)
            {
                case BoolExpr b:
                    return b.Value ? _nodeMaskTrue : _nodeMaskFalse;
                case NumExpr n:
                    return n.Value > 0.5f ? _nodeMaskTrue : _nodeMaskFalse;
                case UnaryExpr { Op: UnaryOp.Not } un:
                    return EmitMaskNot(EmitCondMask(un.Inner));
                case BinaryExpr { Op: BinaryOp.And } and:
                {
                    int lm = EmitCondMask(and.Left);
                    if (TryGetConstMask(lm, out bool cl) && !cl) return _nodeMaskFalse;
                    _branchDepth++;
                    int rm = EmitCondMask(and.Right);
                    _branchDepth--;
                    return EmitMaskAnd(lm, rm);
                }
                case BinaryExpr { Op: BinaryOp.Or } or:
                {
                    int lm = EmitCondMask(or.Left);
                    if (TryGetConstMask(lm, out bool cl) && cl) return _nodeMaskTrue;
                    _branchDepth++;
                    int rm = EmitCondMask(or.Right);
                    _branchDepth--;
                    return EmitMaskOr(lm, rm);
                }
                case BinaryExpr bin when bin.Op is BinaryOp.Lt or BinaryOp.Gt or BinaryOp.Le or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Ne:
                    return EmitCompareMask(bin);
                default:
                {
                    VecReg v = EmitExpr(expr);
                    if (TryGetConstFloat(v.R0, out float cf)) return cf > 0.5f ? _nodeMaskTrue : _nodeMaskFalse;
                    return EmitOp(ScalarOp.MaskGtImm, v.R0, imm0: 0.5f);
                }
            }
        }

        private int EmitCompareMask(BinaryExpr bin)
        {
            VecReg a = EmitExpr(bin.Left);
            VecReg b = EmitExpr(bin.Right);
            if (!_supported) return _nodeMaskFalse;

            if (bin.Op is BinaryOp.Eq or BinaryOp.Ne)
            {
                byte ar = Math.Max(a.Arity, b.Arity);
                int eq = EmitOp(ScalarOp.MaskEq, a.Lane(0, _nodeZero, _nodeOne), b.Lane(0, _nodeZero, _nodeOne));
                for (int ch = 1; ch < ar; ch++)
                {
                    int chEq = EmitOp(ScalarOp.MaskEq, a.Lane(ch, _nodeZero, _nodeOne), b.Lane(ch, _nodeZero, _nodeOne));
                    eq = EmitMaskAnd(eq, chEq);
                }
                return bin.Op == BinaryOp.Eq ? eq : EmitMaskNot(eq);
            }

            int ax = a.R0, bx = b.R0;
            if (TryGetConstFloat(ax, out float fa) && TryGetConstFloat(bx, out float fb))
            {
                bool res = bin.Op switch
                {
                    BinaryOp.Lt => fa < fb,
                    BinaryOp.Gt => fa > fb,
                    BinaryOp.Le => fa <= fb,
                    _ => fa >= fb
                };
                return res ? _nodeMaskTrue : _nodeMaskFalse;
            }

            ScalarOp op = bin.Op switch
            {
                BinaryOp.Lt => ScalarOp.MaskLt,
                BinaryOp.Gt => ScalarOp.MaskGt,
                BinaryOp.Le => ScalarOp.MaskLe,
                _ => ScalarOp.MaskGe
            };
            return EmitOp(op, ax, bx);
        }

        private VecReg EmitExpr(Expr expr)
        {
            if (!_supported) return VecReg.Scalar(_nodeZero);
            switch (expr)
            {
                case NumExpr num:
                    return VecReg.Scalar(EmitConst(num.Value));
                case BoolExpr b:
                    return VecReg.Scalar(b.Value ? _nodeOne : _nodeZero);
                case IdExpr id:
                    if (id.Slot < 0 || id.Slot >= _vars.Length) { _supported = false; return VecReg.Scalar(_nodeZero); }
                    return _vars[id.Slot];
                case UnaryExpr un:
                    if (un.Op == UnaryOp.Identity) return EmitExpr(un.Inner);
                    if (un.Op == UnaryOp.Not)
                    {
                        int m = EmitMaskNot(EmitCondMask(un.Inner));
                        return VecReg.Scalar(TryGetConstMask(m, out bool cm) ? (cm ? _nodeOne : _nodeZero) : EmitOp(ScalarOp.MaskToFloat, m));
                    }
                    return EmitUnaryVec(ScalarOp.Neg, EmitExpr(un.Inner));
                case SwizzleOrFieldExpr sw:
                {
                    if (!sw.IsPureSwizzle) { _supported = false; return VecReg.Scalar(_nodeZero); }
                    VecReg t = EmitExpr(sw.Target);
                    return sw.Len switch
                    {
                        1 => VecReg.Scalar(t.Lane(sw.L0, _nodeZero, _nodeOne)),
                        2 => VecReg.Vec2(t.Lane(sw.L0, _nodeZero, _nodeOne), t.Lane(sw.L1, _nodeZero, _nodeOne), _nodeZero),
                        3 => VecReg.Vec3(t.Lane(sw.L0, _nodeZero, _nodeOne), t.Lane(sw.L1, _nodeZero, _nodeOne), t.Lane(sw.L2, _nodeZero, _nodeOne), _nodeOne),
                        _ => VecReg.Vec4(t.Lane(sw.L0, _nodeZero, _nodeOne), t.Lane(sw.L1, _nodeZero, _nodeOne), t.Lane(sw.L2, _nodeZero, _nodeOne), t.Lane(sw.L3, _nodeZero, _nodeOne))
                    };
                }
                case BinaryExpr bin:
                    if (bin.Op is BinaryOp.Lt or BinaryOp.Gt or BinaryOp.Le or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Ne or BinaryOp.And or BinaryOp.Or)
                    {
                        int m = EmitCondMask(bin);
                        return VecReg.Scalar(TryGetConstMask(m, out bool cm) ? (cm ? _nodeOne : _nodeZero) : EmitOp(ScalarOp.MaskToFloat, m));
                    }
                    return EmitBinaryVec(bin.Op switch
                    {
                        BinaryOp.Add => ScalarOp.Add,
                        BinaryOp.Sub => ScalarOp.Sub,
                        BinaryOp.Mul => ScalarOp.Mul,
                        BinaryOp.Div => ScalarOp.SafeDiv,
                        _ => ScalarOp.SafeMod
                    }, EmitExpr(bin.Left), EmitExpr(bin.Right));
                case TernaryExpr tern:
                {
                    int cm = EmitCondMask(tern.Cond);
                    if (TryGetConstMask(cm, out bool b)) return EmitExpr(b ? tern.ThenExpr : tern.ElseExpr);
                    _branchDepth++;
                    VecReg tv = EmitExpr(tern.ThenExpr);
                    VecReg fv = EmitExpr(tern.ElseExpr);
                    _branchDepth--;
                    byte ar = Math.Max(tv.Arity, fv.Arity);
                    int r0 = EmitSelect(cm, tv.Lane(0, _nodeZero, _nodeOne), fv.Lane(0, _nodeZero, _nodeOne));
                    if (ar == 1) return VecReg.Scalar(r0);
                    int r1 = EmitSelect(cm, tv.Lane(1, _nodeZero, _nodeOne), fv.Lane(1, _nodeZero, _nodeOne));
                    if (ar == 2) return VecReg.Vec2(r0, r1, _nodeZero);
                    int r2 = EmitSelect(cm, tv.Lane(2, _nodeZero, _nodeOne), fv.Lane(2, _nodeZero, _nodeOne));
                    if (ar == 3) return VecReg.Vec3(r0, r1, r2, _nodeOne);
                    int r3 = EmitSelect(cm, tv.Lane(3, _nodeZero, _nodeOne), fv.Lane(3, _nodeZero, _nodeOne));
                    return VecReg.Vec4(r0, r1, r2, r3);
                }
                case CallExpr call:
                    return EmitCall(call);
                default:
                    _supported = false;
                    return VecReg.Scalar(_nodeZero);
            }
        }

        private VecReg EmitCall(CallExpr call)
        {
            if (call.Obj is not null)
            {
                if (call.Name != "eval" || call.Args.Count != 1 || _branchDepth > 0)
                {
                    _supported = false;
                    return VecReg.Scalar(_nodeZero);
                }
                if (!_childMap.TryGetValue(call.Obj, out int childIdx))
                {
                    childIdx = _childNames.Count;
                    _childMap[call.Obj] = childIdx;
                    _childNames.Add(call.Obj);
                }
                VecReg coord = EmitExpr(call.Args[0]);
                int evalNode = EmitOp(ScalarOp.EvalChild, coord.Lane(0, _nodeZero, _nodeOne), coord.Lane(1, _nodeZero, _nodeOne), aux: childIdx);
                int r = AddRaw(new IrNode(IrNodeKind.ChildChannel, a: evalNode, aux: 0));
                int g = AddRaw(new IrNode(IrNodeKind.ChildChannel, a: evalNode, aux: 1));
                int b = AddRaw(new IrNode(IrNodeKind.ChildChannel, a: evalNode, aux: 2));
                int a = AddRaw(new IrNode(IrNodeKind.ChildChannel, a: evalNode, aux: 3));
                return VecReg.Vec4(r, g, b, a);
            }

            if (call.Builtin is BuiltinOp.Mat2 or BuiltinOp.Mat3 or BuiltinOp.Unknown)
            {
                _supported = false;
                return VecReg.Scalar(_nodeZero);
            }

            if (call.Builtin == BuiltinOp.Float)
            {
                return call.Args.Count == 0 ? VecReg.Scalar(_nodeZero) : VecReg.Scalar(EmitExpr(call.Args[0]).R0);
            }

            if (call.Builtin is BuiltinOp.Vec2 or BuiltinOp.Vec3 or BuiltinOp.Vec4)
            {
                return EmitConstructVec(call.Builtin switch { BuiltinOp.Vec2 => 2, BuiltinOp.Vec3 => 3, _ => 4 }, call.Args);
            }

            int argc = call.Args.Count;
            if (argc == 1)
            {
                VecReg v = EmitExpr(call.Args[0]);
                if (call.Builtin == BuiltinOp.Length) return VecReg.Scalar(EmitLength(v));
                if (call.Builtin == BuiltinOp.Normalize) return EmitNormalize(v);
                ScalarOp op = call.Builtin switch
                {
                    BuiltinOp.Sin => ScalarOp.Sin,
                    BuiltinOp.Cos => ScalarOp.Cos,
                    BuiltinOp.Tan => ScalarOp.Tan,
                    BuiltinOp.Atan => ScalarOp.Atan1,
                    BuiltinOp.Sqrt => ScalarOp.Sqrt,
                    BuiltinOp.Abs => ScalarOp.Abs,
                    BuiltinOp.Floor => ScalarOp.Floor,
                    BuiltinOp.Ceiling => ScalarOp.Ceil,
                    BuiltinOp.Fract => ScalarOp.Fract,
                    BuiltinOp.Exp => ScalarOp.Exp,
                    BuiltinOp.Log => ScalarOp.Log,
                    _ => (ScalarOp)255
                };
                if ((byte)op == 255) { _supported = false; return VecReg.Scalar(_nodeZero); }
                return EmitUnaryVec(op, v);
            }

            if (argc == 2)
            {
                VecReg a = EmitExpr(call.Args[0]);
                VecReg b = EmitExpr(call.Args[1]);
                if (call.Builtin == BuiltinOp.Distance) return VecReg.Scalar(EmitLength(EmitBinaryVec(ScalarOp.Sub, a, b)));
                if (call.Builtin == BuiltinOp.Dot) return VecReg.Scalar(EmitDot(a, b));
                if (call.Builtin == BuiltinOp.Cross) return EmitCross(a, b);
                if (call.Builtin == BuiltinOp.Reflect) return EmitReflect(a, b);
                ScalarOp op = call.Builtin switch
                {
                    BuiltinOp.Atan => ScalarOp.Atan2,
                    BuiltinOp.Pow => ScalarOp.Pow,
                    BuiltinOp.Mod => ScalarOp.GlslMod,
                    BuiltinOp.Min => ScalarOp.Min,
                    BuiltinOp.Max => ScalarOp.Max,
                    BuiltinOp.Step => ScalarOp.Step,
                    _ => (ScalarOp)255
                };
                if ((byte)op == 255) { _supported = false; return VecReg.Scalar(_nodeZero); }
                return EmitBinaryVec(op, a, b);
            }

            if (argc == 3)
            {
                ScalarOp op = call.Builtin switch
                {
                    BuiltinOp.Clamp => ScalarOp.Clamp,
                    BuiltinOp.Mix => ScalarOp.Mix,
                    BuiltinOp.SmoothStep => ScalarOp.SmoothStep,
                    _ => (ScalarOp)255
                };
                if ((byte)op == 255) { _supported = false; return VecReg.Scalar(_nodeZero); }
                return EmitTernaryVec(op, EmitExpr(call.Args[0]), EmitExpr(call.Args[1]), EmitExpr(call.Args[2]));
            }

            _supported = false;
            return VecReg.Scalar(_nodeZero);
        }

        private VecReg EmitConstructVec(int dim, List<Expr> args)
        {
            if (args.Count == 0 || args.Count > 4) { _supported = false; return VecReg.Scalar(_nodeZero); }
            if (args.Count == 1)
            {
                VecReg v0 = EmitExpr(args[0]);
                if (v0.Arity == 1)
                {
                    return dim switch
                    {
                        2 => VecReg.Vec2(v0.R0, v0.R0, _nodeZero),
                        3 => VecReg.Vec3(v0.R0, v0.R0, v0.R0, _nodeOne),
                        _ => VecReg.Vec4(v0.R0, v0.R0, v0.R0, v0.R0)
                    };
                }
            }

            Span<int> lanes = stackalloc int[4];
            lanes[0] = lanes[1] = lanes[2] = _nodeZero;
            lanes[3] = dim == 3 ? _nodeOne : _nodeZero;
            int idx = 0;
            for (int i = 0; i < args.Count && idx < dim; i++)
            {
                VecReg a = EmitExpr(args[i]);
                for (int ch = 0; ch < a.Arity && idx < dim; ch++)
                {
                    lanes[idx++] = a.Lane(ch, _nodeZero, _nodeOne);
                }
            }
            return dim switch
            {
                2 => VecReg.Vec2(lanes[0], lanes[1], _nodeZero),
                3 => VecReg.Vec3(lanes[0], lanes[1], lanes[2], _nodeOne),
                _ => VecReg.Vec4(lanes[0], lanes[1], lanes[2], lanes[3])
            };
        }

        private VecReg EmitUnaryVec(ScalarOp op, VecReg v)
        {
            int r0 = EmitOp(op, v.R0);
            if (v.Arity <= 1) return VecReg.Scalar(r0);
            int r1 = EmitOp(op, v.R1);
            if (v.Arity == 2) return VecReg.Vec2(r0, r1, _nodeZero);
            int r2 = EmitOp(op, v.R2);
            if (v.Arity == 3) return VecReg.Vec3(r0, r1, r2, _nodeOne);
            return VecReg.Vec4(r0, r1, r2, EmitOp(op, v.R3));
        }

        private VecReg EmitBinaryVec(ScalarOp op, VecReg a, VecReg b)
        {
            byte ar = Math.Max(a.Arity, b.Arity);
            int r0 = EmitOp(op, a.Lane(0, _nodeZero, _nodeOne), b.Lane(0, _nodeZero, _nodeOne));
            if (ar <= 1) return VecReg.Scalar(r0);
            int r1 = EmitOp(op, a.Lane(1, _nodeZero, _nodeOne), b.Lane(1, _nodeZero, _nodeOne));
            if (ar == 2) return VecReg.Vec2(r0, r1, _nodeZero);
            int r2 = EmitOp(op, a.Lane(2, _nodeZero, _nodeOne), b.Lane(2, _nodeZero, _nodeOne));
            if (ar == 3) return VecReg.Vec3(r0, r1, r2, _nodeOne);
            return VecReg.Vec4(r0, r1, r2, EmitOp(op, a.Lane(3, _nodeZero, _nodeOne), b.Lane(3, _nodeZero, _nodeOne)));
        }

        private VecReg EmitTernaryVec(ScalarOp op, VecReg a, VecReg b, VecReg c)
        {
            byte ar = Math.Max(a.Arity, Math.Max(b.Arity, c.Arity));
            int r0 = EmitOp(op, a.Lane(0, _nodeZero, _nodeOne), b.Lane(0, _nodeZero, _nodeOne), c.Lane(0, _nodeZero, _nodeOne));
            if (ar <= 1) return VecReg.Scalar(r0);
            int r1 = EmitOp(op, a.Lane(1, _nodeZero, _nodeOne), b.Lane(1, _nodeZero, _nodeOne), c.Lane(1, _nodeZero, _nodeOne));
            if (ar == 2) return VecReg.Vec2(r0, r1, _nodeZero);
            int r2 = EmitOp(op, a.Lane(2, _nodeZero, _nodeOne), b.Lane(2, _nodeZero, _nodeOne), c.Lane(2, _nodeZero, _nodeOne));
            if (ar == 3) return VecReg.Vec3(r0, r1, r2, _nodeOne);
            return VecReg.Vec4(r0, r1, r2, EmitOp(op, a.Lane(3, _nodeZero, _nodeOne), b.Lane(3, _nodeZero, _nodeOne), c.Lane(3, _nodeZero, _nodeOne)));
        }

        private int EmitDot(VecReg a, VecReg b)
        {
            byte ar = Math.Max(a.Arity, b.Arity);
            int acc = EmitOp(ScalarOp.Mul, a.Lane(0, _nodeZero, _nodeOne), b.Lane(0, _nodeZero, _nodeOne));
            for (int ch = 1; ch < ar; ch++)
            {
                int prod = EmitOp(ScalarOp.Mul, a.Lane(ch, _nodeZero, _nodeOne), b.Lane(ch, _nodeZero, _nodeOne));
                acc = EmitOp(ScalarOp.Add, acc, prod);
            }
            return acc;
        }

        private int EmitLength(VecReg v)
        {
            if (v.Arity <= 1) return EmitOp(ScalarOp.Abs, v.R0);
            return EmitOp(ScalarOp.Sqrt, EmitDot(v, v));
        }

        private VecReg EmitCross(VecReg a, VecReg b)
        {
            int ax = a.Lane(0, _nodeZero, _nodeOne), ay = a.Lane(1, _nodeZero, _nodeOne), az = a.Lane(2, _nodeZero, _nodeOne);
            int bx = b.Lane(0, _nodeZero, _nodeOne), by = b.Lane(1, _nodeZero, _nodeOne), bz = b.Lane(2, _nodeZero, _nodeOne);
            int rx = EmitOp(ScalarOp.Sub, EmitOp(ScalarOp.Mul, ay, bz), EmitOp(ScalarOp.Mul, az, by));
            int ry = EmitOp(ScalarOp.Sub, EmitOp(ScalarOp.Mul, az, bx), EmitOp(ScalarOp.Mul, ax, bz));
            int rz = EmitOp(ScalarOp.Sub, EmitOp(ScalarOp.Mul, ax, by), EmitOp(ScalarOp.Mul, ay, bx));
            return VecReg.Vec3(rx, ry, rz, _nodeOne);
        }

        private VecReg EmitNormalize(VecReg v)
        {
            int len = EmitLength(v);
            int eps = EmitConst(1e-6f);
            int valid = EmitOp(ScalarOp.MaskGeImm, len, imm0: 1e-6f);
            int safeLen = EmitOp(ScalarOp.Max, len, eps);
            int inv = EmitSelect(valid, EmitOp(ScalarOp.SafeDiv, _nodeOne, safeLen), _nodeOne);
            return EmitBinaryVec(ScalarOp.Mul, v, VecReg.Scalar(inv));
        }

        private VecReg EmitReflect(VecReg i, VecReg n)
        {
            int d2 = EmitOp(ScalarOp.Mul, EmitConst(2f), EmitDot(n, i));
            return EmitBinaryVec(ScalarOp.Sub, i, EmitBinaryVec(ScalarOp.Mul, VecReg.Scalar(d2), n));
        }
    }
}
