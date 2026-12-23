using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    internal sealed partial class SkslScalarPlan
    {
        private const int MaxRuntimeRegs = 255;

        private readonly struct OptNode(
            IrNodeKind kind,
            ScalarOp op = default,
            int a = -1,
            int b = -1,
            int c = -1,
            int aux = 0,
            float imm0 = 0f,
            float imm1 = 0f,
            byte dep = 0)
        {
            public readonly IrNodeKind Kind = kind;
            public readonly ScalarOp Op = op;
            public readonly int A = a;
            public readonly int B = b;
            public readonly int C = c;
            public readonly int Aux = aux;
            public readonly float Imm0 = imm0;
            public readonly float Imm1 = imm1;
            public readonly byte Dep = dep; // 0=Const, 1=Row(Y), 2=Pixel(X/Child)
        }

        private readonly record struct CseKey(ScalarOp Op, int A, int B, int C, int Aux, int Imm0Bits, int Imm1Bits);

        /// <summary>
        /// 針對當前 Uniform 與子著色器綁定進行特化編譯：執行常數折疊、代數化簡、GVN/CSE、
        /// 單次使用 FMA/Affine 融合、列不變量（Y-only）提取與暫存器壓縮驗證。
        /// </summary>
        public SkslScalarRunner? TryBind(
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs,
            IReadOnlyDictionary<string, Shader> children)
        {
            var opt = new List<OptNode>(_nodes.Length);
            var constMap = new Dictionary<int, int>(32);
            var cseMap = new Dictionary<CseKey, int>(64);
            int[] remap = new int[_nodes.Length];
            int maskFalseId = -1, maskTrueId = -1;

            int AddConst(float v)
            {
                if (v == 0f) v = 0f;
                int bits = BitConverter.SingleToInt32Bits(v);
                if (constMap.TryGetValue(bits, out int ex)) return ex;
                int id = opt.Count;
                opt.Add(new OptNode(IrNodeKind.ConstFloat, imm0: v, dep: 0));
                constMap[bits] = id;
                return id;
            }

            int AddMaskConst(bool v)
            {
                if (v)
                {
                    if (maskTrueId < 0) { maskTrueId = opt.Count; opt.Add(new OptNode(IrNodeKind.ConstMask, aux: 1, dep: 0)); }
                    return maskTrueId;
                }
                if (maskFalseId < 0) { maskFalseId = opt.Count; opt.Add(new OptNode(IrNodeKind.ConstMask, aux: 0, dep: 0)); }
                return maskFalseId;
            }

            bool IsConstF(int id, out float v)
            {
                if ((uint)id < (uint)opt.Count && opt[id].Kind == IrNodeKind.ConstFloat) { v = opt[id].Imm0; return true; }
                v = 0f; return false;
            }

            bool IsConstM(int id, out bool v)
            {
                if ((uint)id < (uint)opt.Count && opt[id].Kind == IrNodeKind.ConstMask) { v = opt[id].Aux != 0; return true; }
                v = false; return false;
            }

            byte DepOf(int id) => (uint)id < (uint)opt.Count ? opt[id].Dep : (byte)0;

            int EmitCse(ScalarOp op, int a = -1, int b = -1, int c = -1, int aux = 0, float imm0 = 0f, float imm1 = 0f, byte dep = 2)
            {
                if (imm0 == 0f) imm0 = 0f;
                if (imm1 == 0f) imm1 = 0f;
                if (op != ScalarOp.EvalChild)
                {
                    var key = new CseKey(op, a, b, c, aux, BitConverter.SingleToInt32Bits(imm0), BitConverter.SingleToInt32Bits(imm1));
                    if (cseMap.TryGetValue(key, out int ex)) return ex;
                    int id = opt.Count;
                    opt.Add(new OptNode(IrNodeKind.Op, op, a, b, c, aux, imm0, imm1, dep));
                    cseMap[key] = id;
                    return id;
                }
                int evalId = opt.Count;
                opt.Add(new OptNode(IrNodeKind.Op, op, a, b, c, aux, imm0, imm1, dep: 2));
                return evalId;
            }

            int EmitMulImm(int a, float k)
            {
                if (k == 0f) return AddConst(0f);
                if (k == 1f) return a;
                if (k == -1f) return EmitNeg(a);
                if (IsConstF(a, out float fa)) return AddConst(fa * k);
                OptNode na = opt[a];
                if (na.Kind == IrNodeKind.Op)
                {
                    // (x * c1) * c2 -> x * (c1 * c2)
                    if (na.Op == ScalarOp.MulImm) return EmitMulImm(na.A, na.Imm0 * k);
                    // (x + c1) * c2 -> (x * c2) + (c1 * c2)，利於 CSE 共用 (x * c2)
                    if (na.Op == ScalarOp.AddImm) return EmitAddImm(EmitMulImm(na.A, k), na.Imm0 * k);
                    // (-x) * k -> x * (-k)
                    if (na.Op == ScalarOp.Neg) return EmitMulImm(na.A, -k);
                }
                return EmitCse(ScalarOp.MulImm, a, imm0: k, dep: DepOf(a));
            }

            int EmitAddImm(int a, float k)
            {
                if (k == 0f) return a;
                if (IsConstF(a, out float fa)) return AddConst(fa + k);
                OptNode na = opt[a];
                if (na.Kind == IrNodeKind.Op && na.Op == ScalarOp.AddImm) return EmitAddImm(na.A, na.Imm0 + k);
                return EmitCse(ScalarOp.AddImm, a, imm0: k, dep: DepOf(a));
            }

            int EmitNeg(int a)
            {
                if (IsConstF(a, out float fa)) return AddConst(-fa);
                OptNode na = opt[a];
                if (na.Kind == IrNodeKind.Op)
                {
                    if (na.Op == ScalarOp.Neg) return na.A;
                    if (na.Op == ScalarOp.MulImm) return EmitMulImm(na.A, -na.Imm0);
                }
                return EmitCse(ScalarOp.Neg, a, dep: DepOf(a));
            }

            // 第 1 階段：前向常數折疊 + 代數化簡 + GVN/CSE
            for (int i = 0; i < _nodes.Length; i++)
            {
                ref readonly IrNode n = ref _nodes[i];
                switch (n.Kind)
                {
                    case IrNodeKind.CoordX:
                        remap[i] = opt.Count;
                        opt.Add(new OptNode(IrNodeKind.CoordX, dep: 2));
                        break;

                    case IrNodeKind.CoordY:
                        remap[i] = opt.Count;
                        opt.Add(new OptNode(IrNodeKind.CoordY, dep: 1));
                        break;

                    case IrNodeKind.ConstFloat:
                        remap[i] = AddConst(n.Imm0);
                        break;

                    case IrNodeKind.ConstMask:
                        remap[i] = AddMaskConst(n.Aux != 0);
                        break;

                    case IrNodeKind.Uniform:
                    {
                        int slotIdx = n.Aux >> 2;
                        int ch = n.Aux & 3;
                        UniformSlotInfo info = _uniforms[slotIdx];
                        if (!info.IsDeclared && vecs.ContainsKey(info.Name))
                        {
                            // 未宣告型別的向量 uniform 退回 Bytecode 路徑以確保完全相容
                            return null;
                        }
                        float uVal = ResolveUniformChannel(info.Name, ch, floats, vecs);
                        remap[i] = AddConst(uVal);
                        break;
                    }

                    case IrNodeKind.ChildChannel:
                    {
                        int evalId = remap[n.A];
                        remap[i] = opt.Count;
                        opt.Add(new OptNode(IrNodeKind.ChildChannel, a: evalId, aux: n.Aux, dep: 2));
                        break;
                    }

                    case IrNodeKind.Op:
                        remap[i] = SimplifyOp(in n, remap, opt, AddConst, AddMaskConst, IsConstF, IsConstM, DepOf, EmitCse, EmitMulImm, EmitAddImm, EmitNeg);
                        break;
                }
            }

            // 頂層回傳通道剝除多餘 Clamp01（輸出打包恆執行 [0, 1] 夾限）
            int outR = StripReturnClamp01(remap[_outR], opt, EmitCse);
            int outG = StripReturnClamp01(remap[_outG], opt, EmitCse);
            int outB = StripReturnClamp01(remap[_outB], opt, EmitCse);
            int outA = StripReturnClamp01(remap[_outA], opt, EmitCse);

            // 第 2 階段：統計存活節點與使用次數（DCE + 單次使用 FMA/Affine 融合）
            bool[] live = ComputeLiveness(opt, outR, outG, outB, outA);
            int[] useCount = ComputeUseCounts(opt, live, outR, outG, outB, outA);
            FuseSingleUseFmaAndAffine(opt, live, useCount, outR, outG, outB, outA);
            live = ComputeLiveness(opt, outR, outG, outB, outA);

            // 第 3 階段：壓縮暫存器編號並切分 InitConsts / RowCode / PixelCode
            return BuildRunner(opt, live, outR, outG, outB, outA, children);
        }

        private static float ResolveUniformChannel(
            string name,
            int channel,
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs)
        {
            if (floats.TryGetValue(name, out float f)) return f;
            if (vecs.TryGetValue(name, out ColorF c))
            {
                return channel switch { 0 => c.R, 1 => c.G, 2 => c.B, _ => c.A };
            }
            return 0f;
        }

        private delegate int AddConstFn(float v);
        private delegate int AddMaskFn(bool v);
        private delegate bool IsConstFFn(int id, out float v);
        private delegate bool IsConstMFn(int id, out bool v);
        private delegate byte DepOfFn(int id);
        private delegate int EmitCseFn(ScalarOp op, int a = -1, int b = -1, int c = -1, int aux = 0, float imm0 = 0f, float imm1 = 0f, byte dep = 2);
        private delegate int EmitImmFn(int a, float k);
        private delegate int EmitUnaryFn(int a);

        private static int SimplifyOp(
            in IrNode n,
            int[] remap,
            List<OptNode> opt,
            AddConstFn addConst,
            AddMaskFn addMask,
            IsConstFFn isConstF,
            IsConstMFn isConstM,
            DepOfFn depOf,
            EmitCseFn emitCse,
            EmitImmFn emitMulImm,
            EmitImmFn emitAddImm,
            EmitUnaryFn emitNeg)
        {
            int a = n.A >= 0 ? remap[n.A] : -1;
            int b = n.B >= 0 ? remap[n.B] : -1;
            int c = n.C >= 0 ? remap[n.C] : -1;
            byte depAB = Math.Max(depOf(a), depOf(b));
            byte depABC = Math.Max(depAB, depOf(c));

            switch (n.Op)
            {
                case ScalarOp.Neg:
                    return emitNeg(a);

                case ScalarOp.Abs:
                case ScalarOp.Sqrt:
                case ScalarOp.Floor:
                case ScalarOp.Ceil:
                case ScalarOp.Fract:
                case ScalarOp.Sin:
                case ScalarOp.Cos:
                case ScalarOp.Tan:
                case ScalarOp.Atan1:
                case ScalarOp.Exp:
                case ScalarOp.Log:
                case ScalarOp.Clamp01:
                    if (isConstF(a, out float fu)) return addConst(EvalConstUnary(n.Op, fu));
                    return emitCse(n.Op, a, dep: depOf(a));

                case ScalarOp.Add:
                    if (isConstF(a, out float faA) && isConstF(b, out float fbA)) return addConst(faA + fbA);
                    if (isConstF(b, out float fbAdd)) return emitAddImm(a, fbAdd);
                    if (isConstF(a, out float faAdd)) return emitAddImm(b, faAdd);
                    if (a > b) (a, b) = (b, a);
                    return emitCse(ScalarOp.Add, a, b, dep: depAB);

                case ScalarOp.Sub:
                    if (a == b) return addConst(0f);
                    if (isConstF(a, out float faS) && isConstF(b, out float fbS)) return addConst(faS - fbS);
                    if (isConstF(b, out float fbSub)) return emitAddImm(a, -fbSub);
                    if (isConstF(a, out float faSub)) return faSub == 0f ? emitNeg(b) : emitCse(ScalarOp.SubFromImm, b, imm0: faSub, dep: depOf(b));
                    // 當 a 逐像素變動而 b 為列不變量時，轉為 a + (-b) 讓取負保留於 RowCode 並允許 PixelCode 執行 FMA 融合
                    if (depOf(a) == 2 && depOf(b) == 1)
                    {
                        int nb = emitNeg(b);
                        return emitCse(ScalarOp.Add, a < nb ? a : nb, a < nb ? nb : a, dep: 2);
                    }
                    return emitCse(ScalarOp.Sub, a, b, dep: depAB);

                case ScalarOp.Mul:
                    if (isConstF(a, out float faM) && isConstF(b, out float fbM)) return addConst(faM * fbM);
                    if (isConstF(b, out float fbMul)) return emitMulImm(a, fbMul);
                    if (isConstF(a, out float faMul)) return emitMulImm(b, faMul);
                    if (a > b) (a, b) = (b, a);
                    return emitCse(ScalarOp.Mul, a, b, dep: depAB);

                case ScalarOp.SafeDiv:
                    if (isConstF(b, out float fbD))
                    {
                        if (MathF.Abs(fbD) < 1e-7f) return addConst(0f);
                        if (isConstF(a, out float faD)) return addConst(faD / fbD);
                        return emitMulImm(a, 1f / fbD);
                    }
                    if (isConstF(a, out float faZero) && faZero == 0f) return addConst(0f);
                    return emitCse(ScalarOp.SafeDiv, a, b, dep: depAB);

                case ScalarOp.SafeMod:
                case ScalarOp.GlslMod:
                case ScalarOp.Min:
                case ScalarOp.Max:
                case ScalarOp.Pow:
                case ScalarOp.Atan2:
                case ScalarOp.Step:
                    if (isConstF(a, out float fa2) && isConstF(b, out float fb2)) return addConst(EvalConstBinary(n.Op, fa2, fb2));
                    if (n.Op is ScalarOp.Min or ScalarOp.Max)
                    {
                        if (a == b) return a;
                        if (a > b) (a, b) = (b, a);
                    }
                    return emitCse(n.Op, a, b, dep: depAB);

                case ScalarOp.Clamp:
                    if (isConstF(a, out float ca) && isConstF(b, out float cb) && isConstF(c, out float cc))
                        return addConst(Math.Clamp(ca, cb, cc));
                    if (isConstF(b, out float cLo) && isConstF(c, out float cHi) && cLo == 0f && cHi == 1f)
                        return emitCse(ScalarOp.Clamp01, a, dep: depOf(a));
                    return emitCse(ScalarOp.Clamp, a, b, c, dep: depABC);

                case ScalarOp.Mix:
                    if (isConstF(a, out float ma) && isConstF(b, out float mb) && isConstF(c, out float mc))
                        return addConst(ma + ((mb - ma) * mc));
                    if (isConstF(c, out float mt))
                    {
                        if (mt == 0f) return a;
                        if (mt == 1f) return b;
                    }
                    return emitCse(ScalarOp.Mix, a, b, c, dep: depABC);

                case ScalarOp.SmoothStep:
                    if (isConstF(a, out float s0) && isConstF(b, out float s1) && isConstF(c, out float sx))
                    {
                        float d = s1 - s0;
                        if (MathF.Abs(d) < 1e-12f) return addConst(sx >= s1 ? 1f : 0f);
                        float t = Math.Clamp((sx - s0) / d, 0f, 1f);
                        return addConst(t * t * (3f - (2f * t)));
                    }
                    return emitCse(ScalarOp.SmoothStep, a, b, c, dep: depABC);

                case ScalarOp.Select:
                    if (b == c) return b;
                    if (isConstM(a, out bool sm)) return sm ? b : c;
                    return emitCse(ScalarOp.Select, a, b, c, dep: depABC);

                case ScalarOp.MaskLt:
                case ScalarOp.MaskGt:
                case ScalarOp.MaskLe:
                case ScalarOp.MaskGe:
                    if (isConstF(a, out float la) && isConstF(b, out float lb))
                    {
                        bool cmp = n.Op switch
                        {
                            ScalarOp.MaskLt => la < lb,
                            ScalarOp.MaskGt => la > lb,
                            ScalarOp.MaskLe => la <= lb,
                            _ => la >= lb
                        };
                        return addMask(cmp);
                    }
                    if (isConstF(b, out float immR))
                    {
                        ScalarOp immOp = n.Op switch
                        {
                            ScalarOp.MaskLt => ScalarOp.MaskLtImm,
                            ScalarOp.MaskGt => ScalarOp.MaskGtImm,
                            ScalarOp.MaskLe => ScalarOp.MaskLeImm,
                            _ => ScalarOp.MaskGeImm
                        };
                        return emitCse(immOp, a, imm0: immR, dep: depOf(a));
                    }
                    if (isConstF(a, out float immL))
                    {
                        ScalarOp revOp = n.Op switch
                        {
                            ScalarOp.MaskLt => ScalarOp.MaskGtImm,
                            ScalarOp.MaskGt => ScalarOp.MaskLtImm,
                            ScalarOp.MaskLe => ScalarOp.MaskGeImm,
                            _ => ScalarOp.MaskLeImm
                        };
                        return emitCse(revOp, b, imm0: immL, dep: depOf(b));
                    }
                    return emitCse(n.Op, a, b, dep: depAB);

                case ScalarOp.MaskLtImm:
                case ScalarOp.MaskGtImm:
                case ScalarOp.MaskLeImm:
                case ScalarOp.MaskGeImm:
                    if (isConstF(a, out float fci))
                    {
                        bool cmp = n.Op switch
                        {
                            ScalarOp.MaskLtImm => fci < n.Imm0,
                            ScalarOp.MaskGtImm => fci > n.Imm0,
                            ScalarOp.MaskLeImm => fci <= n.Imm0,
                            _ => fci >= n.Imm0
                        };
                        return addMask(cmp);
                    }
                    return emitCse(n.Op, a, imm0: n.Imm0, dep: depOf(a));

                case ScalarOp.MaskEq:
                case ScalarOp.MaskNe:
                    if (isConstF(a, out float ea) && isConstF(b, out float eb))
                        return addMask(n.Op == ScalarOp.MaskEq ? MathF.Abs(ea - eb) < 1e-6f : MathF.Abs(ea - eb) >= 1e-6f);
                    if (a > b) (a, b) = (b, a);
                    return emitCse(n.Op, a, b, dep: depAB);

                case ScalarOp.MaskAnd:
                    if (a == b) return a;
                    if (isConstM(a, out bool ma1)) return ma1 ? b : addMask(false);
                    if (isConstM(b, out bool mb1)) return mb1 ? a : addMask(false);
                    if (a > b) (a, b) = (b, a);
                    return emitCse(ScalarOp.MaskAnd, a, b, dep: depAB);

                case ScalarOp.MaskOr:
                    if (a == b) return a;
                    if (isConstM(a, out bool mo1)) return mo1 ? addMask(true) : b;
                    if (isConstM(b, out bool mo2)) return mo2 ? addMask(true) : a;
                    if (a > b) (a, b) = (b, a);
                    return emitCse(ScalarOp.MaskOr, a, b, dep: depAB);

                case ScalarOp.MaskAndNot:
                    if (a == b) return addMask(false);
                    if (isConstM(a, out bool mn1)) return mn1 ? emitCse(ScalarOp.MaskNot, b, dep: depOf(b)) : addMask(false);
                    if (isConstM(b, out bool mn2)) return mn2 ? addMask(false) : a;
                    return emitCse(ScalarOp.MaskAndNot, a, b, dep: depAB);

                case ScalarOp.MaskNot:
                    if (isConstM(a, out bool mnot)) return addMask(!mnot);
                    if (opt[a].Kind == IrNodeKind.Op && opt[a].Op == ScalarOp.MaskNot) return opt[a].A;
                    return emitCse(ScalarOp.MaskNot, a, dep: depOf(a));

                case ScalarOp.MaskToFloat:
                    if (isConstM(a, out bool mtf)) return addConst(mtf ? 1f : 0f);
                    return emitCse(ScalarOp.MaskToFloat, a, dep: depOf(a));

                case ScalarOp.EvalChild:
                    return emitCse(ScalarOp.EvalChild, a, b, aux: n.Aux, dep: 2);

                default:
                    return emitCse(n.Op, a, b, c, n.Aux, n.Imm0, n.Imm1, depABC);
            }
        }

        private static int StripReturnClamp01(int id, List<OptNode> opt, EmitCseFn emitCse)
        {
            OptNode n = opt[id];
            if (n.Kind != IrNodeKind.Op) return id;
            if (n.Op == ScalarOp.Clamp01) return n.A;
            if (n.Op == ScalarOp.Select)
            {
                int bt = StripReturnClamp01(n.B, opt, emitCse);
                int bf = StripReturnClamp01(n.C, opt, emitCse);
                if (bt != n.B || bf != n.C)
                {
                    if (bt == bf) return bt;
                    byte dep = Math.Max(opt[n.A].Dep, Math.Max(opt[bt].Dep, opt[bf].Dep));
                    return emitCse(ScalarOp.Select, n.A, bt, bf, dep: dep);
                }
            }
            return id;
        }

        private static bool[] ComputeLiveness(List<OptNode> opt, int outR, int outG, int outB, int outA)
        {
            bool[] live = new bool[opt.Count];
            live[outR] = true;
            live[outG] = true;
            live[outB] = true;
            live[outA] = true;
            for (int i = opt.Count - 1; i >= 0; i--)
            {
                if (!live[i]) continue;
                OptNode n = opt[i];
                if (n.A >= 0) live[n.A] = true;
                if (n.B >= 0) live[n.B] = true;
                if (n.C >= 0) live[n.C] = true;
            }
            return live;
        }

        private static int[] ComputeUseCounts(List<OptNode> opt, bool[] live, int outR, int outG, int outB, int outA)
        {
            int[] uses = new int[opt.Count];
            uses[outR]++; uses[outG]++; uses[outB]++; uses[outA]++;
            for (int i = 0; i < opt.Count; i++)
            {
                if (!live[i]) continue;
                OptNode n = opt[i];
                if (n.A >= 0) uses[n.A]++;
                if (n.B >= 0) uses[n.B]++;
                if (n.C >= 0) uses[n.C]++;
            }
            return uses;
        }

        private static void FuseSingleUseFmaAndAffine(
            List<OptNode> opt, bool[] live, int[] uses, int outR, int outG, int outB, int outA)
        {
            for (int i = 0; i < opt.Count; i++)
            {
                if (!live[i] || opt[i].Kind != IrNodeKind.Op) continue;
                OptNode n = opt[i];

                if (n.Op == ScalarOp.AddImm && uses[n.A] == 1 && opt[n.A].Kind == IrNodeKind.Op && opt[n.A].Op == ScalarOp.MulImm && opt[n.A].Dep == n.Dep)
                {
                    OptNode m = opt[n.A];
                    opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.AffineImm, a: m.A, imm0: m.Imm0, imm1: n.Imm0, dep: n.Dep);
                }
                else if (n.Op == ScalarOp.Add)
                {
                    if (uses[n.A] == 1 && opt[n.A].Kind == IrNodeKind.Op && opt[n.A].Op == ScalarOp.MulImm && opt[n.A].Dep == n.Dep)
                    {
                        OptNode m = opt[n.A];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.FmaImm, a: m.A, b: n.B, imm0: m.Imm0, dep: n.Dep);
                    }
                    else if (uses[n.B] == 1 && opt[n.B].Kind == IrNodeKind.Op && opt[n.B].Op == ScalarOp.MulImm && opt[n.B].Dep == n.Dep)
                    {
                        OptNode m = opt[n.B];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.FmaImm, a: m.A, b: n.A, imm0: m.Imm0, dep: n.Dep);
                    }
                    else if (uses[n.A] == 1 && opt[n.A].Kind == IrNodeKind.Op && opt[n.A].Op == ScalarOp.Mul && opt[n.A].Dep == n.Dep)
                    {
                        OptNode m = opt[n.A];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.Fma, a: m.A, b: m.B, c: n.B, dep: n.Dep);
                    }
                    else if (uses[n.B] == 1 && opt[n.B].Kind == IrNodeKind.Op && opt[n.B].Op == ScalarOp.Mul && opt[n.B].Dep == n.Dep)
                    {
                        OptNode m = opt[n.B];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.Fma, a: m.A, b: m.B, c: n.A, dep: n.Dep);
                    }
                }
                else if (n.Op == ScalarOp.Sub)
                {
                    if (uses[n.B] == 1 && opt[n.B].Kind == IrNodeKind.Op && opt[n.B].Op == ScalarOp.MulImm && opt[n.B].Dep == n.Dep)
                    {
                        OptNode m = opt[n.B];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.FmaImm, a: m.A, b: n.A, imm0: -m.Imm0, dep: n.Dep);
                    }
                    else if (uses[n.B] == 1 && opt[n.B].Kind == IrNodeKind.Op && opt[n.B].Op == ScalarOp.Mul && opt[n.B].Dep == n.Dep)
                    {
                        OptNode m = opt[n.B];
                        opt[i] = new OptNode(IrNodeKind.Op, ScalarOp.Fnma, a: m.A, b: m.B, c: n.A, dep: n.Dep);
                    }
                }
            }

            _ = outR; _ = outG; _ = outB; _ = outA;
        }

        private SkslScalarRunner? BuildRunner(
            List<OptNode> opt,
            bool[] live,
            int outR,
            int outG,
            int outB,
            int outA,
            IReadOnlyDictionary<string, Shader> children)
        {
            // 暫存器配置：0 = coord.x, 1 = coord.y, 2..constEnd-1 = 常數初值, 其後依序為 Row 與 Pixel SSA 暫存器
            int[] regOf = new int[opt.Count];
            Array.Fill(regOf, -1);

            var initConsts = new List<float>(16);
            int nextReg = 2;

            for (int i = 0; i < opt.Count; i++)
            {
                if (!live[i]) continue;
                OptNode n = opt[i];
                if (n.Kind == IrNodeKind.CoordX) regOf[i] = 0;
                else if (n.Kind == IrNodeKind.CoordY) regOf[i] = 1;
                else if (n.Kind == IrNodeKind.ConstFloat)
                {
                    if (nextReg >= MaxRuntimeRegs) return null;
                    regOf[i] = nextReg++;
                    initConsts.Add(n.Imm0);
                }
                else if (n.Kind == IrNodeKind.ConstMask)
                {
                    // 常數遮罩理論上應已全數折疊，保守寫入對應位元樣式
                    if (nextReg >= MaxRuntimeRegs) return null;
                    regOf[i] = nextReg++;
                    initConsts.Add(n.Aux != 0 ? BitConverter.Int32BitsToSingle(-1) : 0f);
                }
            }

            var rowCode = new List<ScalarInstr>(16);
            var pixelCode = new List<ScalarInstr>(32);

            // 先配置所有列不變量指令（Dep == 1），再配置逐像素指令（Dep == 2）
            for (int pass = 1; pass <= 2; pass++)
            {
                List<ScalarInstr> targetCode = pass == 1 ? rowCode : pixelCode;
                for (int i = 0; i < opt.Count; i++)
                {
                    if (!live[i]) continue;
                    OptNode n = opt[i];
                    if (n.Kind == IrNodeKind.ChildChannel)
                    {
                        if (pass == 2) regOf[i] = regOf[n.A] + n.Aux;
                        continue;
                    }
                    int opPass = n.Dep == 0 ? 1 : n.Dep;
                    if (n.Kind != IrNodeKind.Op || opPass != pass) continue;

                    int dst;
                    if (n.Op == ScalarOp.EvalChild)
                    {
                        if (nextReg + 4 > MaxRuntimeRegs) return null;
                        dst = nextReg;
                        nextReg += 4;
                    }
                    else
                    {
                        if (nextReg >= MaxRuntimeRegs) return null;
                        dst = nextReg++;
                    }
                    regOf[i] = dst;

                    int ra = n.A >= 0 ? regOf[n.A] : 0;
                    int rb = n.B >= 0 ? regOf[n.B] : 0;
                    int rc = n.C >= 0 ? regOf[n.C] : 0;
                    if ((uint)ra >= (uint)nextReg || (uint)rb >= (uint)nextReg || (uint)rc >= (uint)nextReg)
                        return null;

                    targetCode.Add(new ScalarInstr(n.Op, (byte)dst, (byte)ra, (byte)rb, (byte)rc, (byte)n.Aux, n.Imm0, n.Imm1));
                }
            }

            int rR = regOf[outR], rG = regOf[outG], rB = regOf[outB], rA = regOf[outA];
            if ((uint)rR >= (uint)nextReg || (uint)rG >= (uint)nextReg || (uint)rB >= (uint)nextReg || (uint)rA >= (uint)nextReg)
                return null;

            bool hasConstAlpha = opt[outA].Kind == IrNodeKind.ConstFloat;
            byte constAlphaByte = hasConstAlpha ? (byte)Math.Clamp((int)MathF.Round(Math.Clamp(opt[outA].Imm0, 0f, 1f) * 255f), 0, 255) : (byte)0;

            var childShaders = _childNames.Length == 0 ? Array.Empty<Shader?>() : new Shader?[_childNames.Length];
            for (int i = 0; i < _childNames.Length; i++)
            {
                children.TryGetValue(_childNames[i], out childShaders[i]);
            }

            return new SkslScalarRunner(
                [.. rowCode],
                [.. pixelCode],
                [.. initConsts],
                childShaders,
                nextReg,
                (byte)rR,
                (byte)rG,
                (byte)rB,
                (byte)rA,
                hasConstAlpha,
                constAlphaByte);
        }

        private static float EvalConstUnary(ScalarOp op, float x) => op switch
        {
            ScalarOp.Abs => MathF.Abs(x),
            ScalarOp.Sqrt => MathF.Sqrt(MathF.Max(0f, x)),
            ScalarOp.Floor => MathF.Floor(x),
            ScalarOp.Ceil => MathF.Ceiling(x),
            ScalarOp.Fract => x - MathF.Floor(x),
            ScalarOp.Sin => MathF.Sin(x),
            ScalarOp.Cos => MathF.Cos(x),
            ScalarOp.Tan => MathF.Tan(x),
            ScalarOp.Atan1 => MathF.Atan(x),
            ScalarOp.Exp => MathF.Exp(x),
            ScalarOp.Log => MathF.Log(MathF.Max(1e-6f, x)),
            ScalarOp.Clamp01 => Math.Clamp(x, 0f, 1f),
            _ => x
        };

        private static float EvalConstBinary(ScalarOp op, float a, float b) => op switch
        {
            ScalarOp.SafeMod => MathF.Abs(b) < 1e-7f ? 0f : a % b,
            ScalarOp.GlslMod => MathF.Abs(b) < 1e-6f ? 0f : a - (b * MathF.Floor(a / b)),
            ScalarOp.Min => MathF.Min(a, b),
            ScalarOp.Max => MathF.Max(a, b),
            ScalarOp.Pow => MathF.Pow(MathF.Max(0f, a), b),
            ScalarOp.Atan2 => MathF.Atan2(a, b),
            ScalarOp.Step => b < a ? 0f : 1f,
            _ => 0f
        };
    }
}
