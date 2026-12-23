using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    internal sealed partial class SkslScalarRunner
    {
        #region AVX2 + FMA 8-wide

        private bool ExecuteRows256(int yStart, int yEnd, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit256;
            Vector256<float>[]? pooled = usePool ? ArrayPool<Vector256<float>>.Shared.Rent(n) : null;
            bool hasTail = (width & 7) != 0;
            float[]? pooledScalar = hasTail && n > 128 ? ArrayPool<float>.Shared.Rent(n) : null;

            try
            {
                Span<Vector256<float>> regs = usePool ? pooled.AsSpan(0, n) : stackalloc Vector256<float>[n];
                ref Vector256<float> rBase = ref MemoryMarshal.GetReference(regs);

                float[] initConsts = _initConsts;
                for (int i = 0; i < initConsts.Length; i++)
                    Unsafe.Add(ref rBase, 2 + i) = Vector256.Create(initConsts[i]);

                Span<float> sRegs = hasTail
                    ? (pooledScalar is not null ? pooledScalar.AsSpan(0, n) : stackalloc float[n])
                    : default;
                ref float srBase = ref (hasTail ? ref MemoryMarshal.GetReference(sRegs) : ref Unsafe.NullRef<float>());
                if (hasTail)
                {
                    for (int i = 0; i < initConsts.Length; i++)
                        Unsafe.Add(ref srBase, 2 + i) = initConsts[i];
                }

                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                bool hasRot = hasInv && (inv.M12 != 0f || inv.M21 != 0f);
                ScalarInstr[] rowCode = _rowCode;
                ScalarInstr[] pixelCode = _pixelCode;

                Vector256<float> vLanes = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> vOne = Vector256<float>.One;
                Vector256<float> v255 = Vector256.Create(255f);
                Vector256<int> vAlpha255 = Vector256.Create(255);
                Vector256<int> vConstAlphaShifted = Vector256.Create((int)_constAlphaByte << 24);
                bool hasConstAlpha = _hasConstAlpha;
                bool hasAlpha = hasConstAlpha && _constAlphaByte < 255;

                Vector256<float> vM11 = hasInv ? Vector256.Create(inv.M11) : vOne;
                Vector256<float> vM12 = hasInv ? Vector256.Create(inv.M12) : vZero;
                Vector256<float> vM21 = hasInv ? Vector256.Create(inv.M21) : vZero;
                Vector256<float> vM22 = hasInv ? Vector256.Create(inv.M22) : vOne;
                Vector256<float> vTx = hasInv ? Vector256.Create(inv.Tx) : vZero;
                Vector256<float> vTy = hasInv ? Vector256.Create(inv.Ty) : vZero;

                ref byte rgbaBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                int rowStride = width << 2;
                int vecLimit = width - 7;
                int outR = _outR, outG = _outG, outB = _outB, outA = _outA;

                for (int y = yStart; y < yEnd; y++)
                {
                    float sy = offsetY + y + 0.5f;
                    ref byte dstRow = ref Unsafe.Add(ref rgbaBase, y * rowStride);

                    if (!hasRot)
                    {
                        float lyScalar = hasInv ? (inv.M22 * sy) + inv.Ty : sy;
                        Unsafe.Add(ref rBase, 1) = Vector256.Create(lyScalar);
                        if (rowCode.Length > 0) ExecuteBlock256(ref rBase, rowCode);

                        for (int x = 0; x < vecLimit; x += 8)
                        {
                            Vector256<float> sx = Vector256.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = hasInv ? Fma.MultiplyAdd(vM11, sx, vTx) : sx;
                            if (pixelCode.Length > 0) ExecuteBlock256(ref rBase, pixelCode);

                            Vector256<int> rI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outR), vZero), vOne) * v255);
                            Vector256<int> gI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outG), vZero), vOne) * v255);
                            Vector256<int> bI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outB), vZero), vOne) * v255);
                            Vector256<int> packed;
                            if (hasConstAlpha)
                            {
                                packed = Avx2.Or(
                                    Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)),
                                    Avx2.Or(Avx2.ShiftLeftLogical(bI, 16), vConstAlphaShifted));
                            }
                            else
                            {
                                Vector256<int> aI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outA), vZero), vOne) * v255);
                                packed = Avx2.Or(
                                    Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)),
                                    Avx2.Or(Avx2.ShiftLeftLogical(bI, 16), Avx2.ShiftLeftLogical(aI, 24)));
                                if (!hasAlpha && Avx2.MoveMask(Avx2.CompareEqual(aI, vAlpha255).AsByte()) != -1) hasAlpha = true;
                            }
                            packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
                        }

                        if (hasTail)
                        {
                            Unsafe.Add(ref srBase, 1) = lyScalar;
                            if (rowCode.Length > 0) ExecuteBlockScalar(ref srBase, rowCode);
                            for (int x = width & ~7; x < width; x++)
                            {
                                float sx = offsetX + x + 0.5f;
                                srBase = hasInv ? (inv.M11 * sx) + inv.Tx : sx;
                                if (pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, pixelCode);
                                if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                            }
                        }
                    }
                    else
                    {
                        Vector256<float> vSy = Vector256.Create(sy);
                        Vector256<float> baseX = Fma.MultiplyAdd(vM21, vSy, vTx);
                        Vector256<float> baseY = Fma.MultiplyAdd(vM22, vSy, vTy);

                        for (int x = 0; x < vecLimit; x += 8)
                        {
                            Vector256<float> sx = Vector256.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = Fma.MultiplyAdd(vM11, sx, baseX);
                            Unsafe.Add(ref rBase, 1) = Fma.MultiplyAdd(vM12, sx, baseY);
                            if (rowCode.Length > 0) ExecuteBlock256(ref rBase, rowCode);
                            if (pixelCode.Length > 0) ExecuteBlock256(ref rBase, pixelCode);

                            Vector256<int> rI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outR), vZero), vOne) * v255);
                            Vector256<int> gI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outG), vZero), vOne) * v255);
                            Vector256<int> bI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outB), vZero), vOne) * v255);
                            Vector256<int> packed;
                            if (hasConstAlpha)
                            {
                                packed = Avx2.Or(
                                    Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)),
                                    Avx2.Or(Avx2.ShiftLeftLogical(bI, 16), vConstAlphaShifted));
                            }
                            else
                            {
                                Vector256<int> aI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Unsafe.Add(ref rBase, outA), vZero), vOne) * v255);
                                packed = Avx2.Or(
                                    Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)),
                                    Avx2.Or(Avx2.ShiftLeftLogical(bI, 16), Avx2.ShiftLeftLogical(aI, 24)));
                                if (!hasAlpha && Avx2.MoveMask(Avx2.CompareEqual(aI, vAlpha255).AsByte()) != -1) hasAlpha = true;
                            }
                            packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
                        }

                        if (hasTail)
                        {
                            for (int x = width & ~7; x < width; x++)
                            {
                                float sx = offsetX + x + 0.5f;
                                srBase = (inv.M11 * sx) + (inv.M21 * sy) + inv.Tx;
                                Unsafe.Add(ref srBase, 1) = (inv.M12 * sx) + (inv.M22 * sy) + inv.Ty;
                                if (rowCode.Length > 0) ExecuteBlockScalar(ref srBase, rowCode);
                                if (pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, pixelCode);
                                if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                            }
                        }
                    }
                }
                return hasAlpha;
            }
            finally
            {
                if (pooled is not null) ArrayPool<Vector256<float>>.Shared.Return(pooled);
                if (pooledScalar is not null) ArrayPool<float>.Shared.Return(pooledScalar);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ExecuteBlock256(ref Vector256<float> rBase, ScalarInstr[] code)
        {
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vOne = Vector256<float>.One;
            Vector256<float> vAbsMask = Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            Vector256<float> vAllOnes = Vector256.Create(BitConverter.Int32BitsToSingle(-1));

            ref ScalarInstr cBase = ref MemoryMarshal.GetArrayDataReference(code);
            int len = code.Length;
            for (int i = 0; i < len; i++)
            {
                ref readonly ScalarInstr ins = ref Unsafe.Add(ref cBase, i);
                switch (ins.Op)
                {
                    case ScalarOp.AddImm: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Vector256.Create(ins.Imm0); break;
                    case ScalarOp.SubFromImm: Unsafe.Add(ref rBase, ins.Dst) = Vector256.Create(ins.Imm0) - Unsafe.Add(ref rBase, ins.A); break;
                    case ScalarOp.MulImm: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Vector256.Create(ins.Imm0); break;
                    case ScalarOp.AffineImm: Unsafe.Add(ref rBase, ins.Dst) = Fma.MultiplyAdd(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0), Vector256.Create(ins.Imm1)); break;
                    case ScalarOp.FmaImm: Unsafe.Add(ref rBase, ins.Dst) = Fma.MultiplyAdd(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Add: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Sub: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Mul: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Fma: Unsafe.Add(ref rBase, ins.Dst) = Fma.MultiplyAdd(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Fnma: Unsafe.Add(ref rBase, ins.Dst) = Fma.MultiplyAddNegated(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Neg: Unsafe.Add(ref rBase, ins.Dst) = -Unsafe.Add(ref rBase, ins.A); break;
                    case ScalarOp.Abs: Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Unsafe.Add(ref rBase, ins.A), vAbsMask); break;
                    case ScalarOp.Sqrt: Unsafe.Add(ref rBase, ins.Dst) = Avx.Sqrt(Avx.Max(vZero, Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Floor: Unsafe.Add(ref rBase, ins.Dst) = Avx.Floor(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Ceil: Unsafe.Add(ref rBase, ins.Dst) = Avx.Ceiling(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Fract: { Vector256<float> v = Unsafe.Add(ref rBase, ins.A); Unsafe.Add(ref rBase, ins.Dst) = v - Avx.Floor(v); break; }
                    case ScalarOp.Sin: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Sin256(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Cos: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Cos256(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Clamp01: Unsafe.Add(ref rBase, ins.Dst) = Avx.Min(vOne, Avx.Max(vZero, Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Min: Unsafe.Add(ref rBase, ins.Dst) = Avx.Min(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Max: Unsafe.Add(ref rBase, ins.Dst) = Avx.Max(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Clamp: Unsafe.Add(ref rBase, ins.Dst) = Avx.Min(Unsafe.Add(ref rBase, ins.C), Avx.Max(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Mix: { Vector256<float> a = Unsafe.Add(ref rBase, ins.A); Unsafe.Add(ref rBase, ins.Dst) = Fma.MultiplyAdd(Unsafe.Add(ref rBase, ins.B) - a, Unsafe.Add(ref rBase, ins.C), a); break; }
                    case ScalarOp.Select: Unsafe.Add(ref rBase, ins.Dst) = Avx.BlendVariable(Unsafe.Add(ref rBase, ins.C), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.MaskLtImm: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareLessThan(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0)); break;
                    case ScalarOp.MaskGtImm: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareGreaterThan(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0)); break;
                    case ScalarOp.MaskLeImm: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareLessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0)); break;
                    case ScalarOp.MaskGeImm: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareGreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector256.Create(ins.Imm0)); break;
                    case ScalarOp.MaskLt: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareLessThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskGt: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareGreaterThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskLe: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareLessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskGe: Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareGreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskAnd: Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskOr: Unsafe.Add(ref rBase, ins.Dst) = Avx.Or(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskAndNot: Unsafe.Add(ref rBase, ins.Dst) = Vector256.AndNot(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskNot: Unsafe.Add(ref rBase, ins.Dst) = Avx.Xor(Unsafe.Add(ref rBase, ins.A), vAllOnes); break;
                    case ScalarOp.MaskToFloat: Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Unsafe.Add(ref rBase, ins.A), vOne); break;
                    default: ExecuteRareOp256(ref rBase, in ins); break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ExecuteRareOp256(ref Vector256<float> rBase, in ScalarInstr ins)
        {
            Vector256<float> vAbsMask = Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            switch (ins.Op)
            {
                case ScalarOp.SafeDiv:
                {
                    Vector256<float> b = Unsafe.Add(ref rBase, ins.B);
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Unsafe.Add(ref rBase, ins.A) / b, Avx.CompareGreaterThanOrEqual(Avx.And(b, vAbsMask), Vector256.Create(1e-7f)));
                    break;
                }
                case ScalarOp.SafeMod:
                {
                    Vector256<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Fma.MultiplyAddNegated(Avx.RoundToZero(a / b), b, a), Avx.CompareGreaterThanOrEqual(Avx.And(b, vAbsMask), Vector256.Create(1e-7f)));
                    break;
                }
                case ScalarOp.GlslMod:
                {
                    Vector256<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.And(Fma.MultiplyAddNegated(b, Avx.Floor(a / b), a), Avx.CompareGreaterThanOrEqual(Avx.And(b, vAbsMask), Vector256.Create(1e-6f)));
                    break;
                }
                case ScalarOp.Tan:
                    SkslSimdMath.SinCos256(Unsafe.Add(ref rBase, ins.A), out Vector256<float> ts, out Vector256<float> tc);
                    Unsafe.Add(ref rBase, ins.Dst) = ts / tc;
                    break;
                case ScalarOp.Exp: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Exp256(Unsafe.Add(ref rBase, ins.A)); break;
                case ScalarOp.Log: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Log256(Unsafe.Add(ref rBase, ins.A)); break;
                case ScalarOp.Pow: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Pow256(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                case ScalarOp.Step:
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.BlendVariable(Vector256<float>.One, Vector256<float>.Zero, Avx.CompareLessThan(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A)));
                    break;
                case ScalarOp.SmoothStep:
                {
                    Vector256<float> e0 = Unsafe.Add(ref rBase, ins.A), e1 = Unsafe.Add(ref rBase, ins.B), v = Unsafe.Add(ref rBase, ins.C);
                    Vector256<float> diff = e1 - e0;
                    Vector256<float> neg = Avx.CompareLessThan(diff, Vector256<float>.Zero);
                    Vector256<float> absD = Avx.Max(Vector256.Create(1e-12f), Avx.BlendVariable(diff, -diff, neg));
                    Vector256<float> denom = Avx.BlendVariable(absD, -absD, neg);
                    Vector256<float> t = Avx.Min(Vector256<float>.One, Avx.Max(Vector256<float>.Zero, (v - e0) / denom));
                    Unsafe.Add(ref rBase, ins.Dst) = t * t * Fma.MultiplyAddNegated(Vector256.Create(2f), t, Vector256.Create(3f));
                    break;
                }
                case ScalarOp.MaskEq:
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareLessThan(Avx.And(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector256.Create(1e-6f));
                    break;
                case ScalarOp.MaskNe:
                    Unsafe.Add(ref rBase, ins.Dst) = Avx.CompareGreaterThanOrEqual(Avx.And(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector256.Create(1e-6f));
                    break;
                case ScalarOp.Atan1:
                {
                    Vector256<float> v = Unsafe.Add(ref rBase, ins.A);
                    Span<float> buf = stackalloc float[8];
                    for (int k = 0; k < 8; k++) buf[k] = MathF.Atan(v.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector256.Create<float>(buf);
                    break;
                }
                case ScalarOp.Atan2:
                {
                    Vector256<float> va = Unsafe.Add(ref rBase, ins.A), vb = Unsafe.Add(ref rBase, ins.B);
                    Span<float> buf = stackalloc float[8];
                    for (int k = 0; k < 8; k++) buf[k] = MathF.Atan2(va.GetElement(k), vb.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector256.Create<float>(buf);
                    break;
                }
                case ScalarOp.EvalChild:
                {
                    Shader? child = _children[ins.Aux];
                    if (child is null)
                    {
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.Dst + 1) = Unsafe.Add(ref rBase, ins.Dst + 2) = Unsafe.Add(ref rBase, ins.Dst + 3) = Vector256<float>.Zero;
                    }
                    else
                    {
                        Vector256<float> cx = Unsafe.Add(ref rBase, ins.A), cy = Unsafe.Add(ref rBase, ins.B);
                        Span<float> rB = stackalloc float[8], gB = stackalloc float[8], bB = stackalloc float[8], aB = stackalloc float[8];
                        for (int k = 0; k < 8; k++)
                        {
                            ColorF c = child.Sample(cx.GetElement(k), cy.GetElement(k));
                            rB[k] = c.R; gB[k] = c.G; bB[k] = c.B; aB[k] = c.A;
                        }
                        Unsafe.Add(ref rBase, ins.Dst) = Vector256.Create<float>(rB);
                        Unsafe.Add(ref rBase, ins.Dst + 1) = Vector256.Create<float>(gB);
                        Unsafe.Add(ref rBase, ins.Dst + 2) = Vector256.Create<float>(bB);
                        Unsafe.Add(ref rBase, ins.Dst + 3) = Vector256.Create<float>(aB);
                    }
                    break;
                }
            }
        }

        #endregion

        #region Vector128 4-wide (ARM64 AdvSimd / SSE2)

        private bool ExecuteRows128(int yStart, int yEnd, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit128;
            Vector128<float>[]? pooled = usePool ? ArrayPool<Vector128<float>>.Shared.Rent(n) : null;
            bool hasTail = (width & 3) != 0;
            float[]? pooledScalar = hasTail && n > 128 ? ArrayPool<float>.Shared.Rent(n) : null;

            try
            {
                Span<Vector128<float>> regs = usePool ? pooled.AsSpan(0, n) : stackalloc Vector128<float>[n];
                ref Vector128<float> rBase = ref MemoryMarshal.GetReference(regs);

                float[] initConsts = _initConsts;
                for (int i = 0; i < initConsts.Length; i++)
                    Unsafe.Add(ref rBase, 2 + i) = Vector128.Create(initConsts[i]);

                Span<float> sRegs = hasTail
                    ? (pooledScalar is not null ? pooledScalar.AsSpan(0, n) : stackalloc float[n])
                    : default;
                ref float srBase = ref (hasTail ? ref MemoryMarshal.GetReference(sRegs) : ref Unsafe.NullRef<float>());
                if (hasTail)
                {
                    for (int i = 0; i < initConsts.Length; i++)
                        Unsafe.Add(ref srBase, 2 + i) = initConsts[i];
                }

                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                bool hasRot = hasInv && (inv.M12 != 0f || inv.M21 != 0f);
                ScalarInstr[] rowCode = _rowCode;
                ScalarInstr[] pixelCode = _pixelCode;

                Vector128<float> vLanes = Vector128.Create(0f, 1f, 2f, 3f);
                Vector128<float> vZero = Vector128<float>.Zero;
                Vector128<float> vOne = Vector128<float>.One;
                Vector128<float> v255 = Vector128.Create(255f);
                Vector128<int> vAlpha255 = Vector128.Create(255);
                Vector128<int> vConstAlphaShifted = Vector128.Create((int)_constAlphaByte << 24);
                bool hasConstAlpha = _hasConstAlpha;
                bool hasAlpha = hasConstAlpha && _constAlphaByte < 255;

                Vector128<float> vM11 = hasInv ? Vector128.Create(inv.M11) : vOne;
                Vector128<float> vM12 = hasInv ? Vector128.Create(inv.M12) : vZero;
                Vector128<float> vM21 = hasInv ? Vector128.Create(inv.M21) : vZero;
                Vector128<float> vM22 = hasInv ? Vector128.Create(inv.M22) : vOne;
                Vector128<float> vTx = hasInv ? Vector128.Create(inv.Tx) : vZero;
                Vector128<float> vTy = hasInv ? Vector128.Create(inv.Ty) : vZero;

                ref byte rgbaBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                int rowStride = width << 2;
                int vecLimit = width - 3;
                int outR = _outR, outG = _outG, outB = _outB, outA = _outA;

                for (int y = yStart; y < yEnd; y++)
                {
                    float sy = offsetY + y + 0.5f;
                    ref byte dstRow = ref Unsafe.Add(ref rgbaBase, y * rowStride);

                    if (!hasRot)
                    {
                        float lyScalar = hasInv ? (inv.M22 * sy) + inv.Ty : sy;
                        Unsafe.Add(ref rBase, 1) = Vector128.Create(lyScalar);
                        if (rowCode.Length > 0) ExecuteBlock128(ref rBase, rowCode);

                        for (int x = 0; x < vecLimit; x += 4)
                        {
                            Vector128<float> sx = Vector128.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = hasInv ? SkslSimdMath.Fma128(vM11, sx, vTx) : sx;
                            if (pixelCode.Length > 0) ExecuteBlock128(ref rBase, pixelCode);
                            if (PackAndStore128(ref rBase, outR, outG, outB, outA, vZero, vOne, v255, vAlpha255, hasConstAlpha, vConstAlphaShifted, ref Unsafe.Add(ref dstRow, x << 2)))
                                hasAlpha = true;
                        }

                        if (hasTail)
                        {
                            Unsafe.Add(ref srBase, 1) = lyScalar;
                            if (rowCode.Length > 0) ExecuteBlockScalar(ref srBase, rowCode);
                            for (int x = width & ~3; x < width; x++)
                            {
                                float sx = offsetX + x + 0.5f;
                                srBase = hasInv ? (inv.M11 * sx) + inv.Tx : sx;
                                if (pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, pixelCode);
                                if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                            }
                        }
                    }
                    else
                    {
                        Vector128<float> vSy = Vector128.Create(sy);
                        Vector128<float> baseX = SkslSimdMath.Fma128(vM21, vSy, vTx);
                        Vector128<float> baseY = SkslSimdMath.Fma128(vM22, vSy, vTy);

                        for (int x = 0; x < vecLimit; x += 4)
                        {
                            Vector128<float> sx = Vector128.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = SkslSimdMath.Fma128(vM11, sx, baseX);
                            Unsafe.Add(ref rBase, 1) = SkslSimdMath.Fma128(vM12, sx, baseY);
                            if (rowCode.Length > 0) ExecuteBlock128(ref rBase, rowCode);
                            if (pixelCode.Length > 0) ExecuteBlock128(ref rBase, pixelCode);
                            if (PackAndStore128(ref rBase, outR, outG, outB, outA, vZero, vOne, v255, vAlpha255, hasConstAlpha, vConstAlphaShifted, ref Unsafe.Add(ref dstRow, x << 2)))
                                hasAlpha = true;
                        }

                        if (hasTail)
                        {
                            for (int x = width & ~3; x < width; x++)
                            {
                                float sx = offsetX + x + 0.5f;
                                srBase = (inv.M11 * sx) + (inv.M21 * sy) + inv.Tx;
                                Unsafe.Add(ref srBase, 1) = (inv.M12 * sx) + (inv.M22 * sy) + inv.Ty;
                                if (rowCode.Length > 0) ExecuteBlockScalar(ref srBase, rowCode);
                                if (pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, pixelCode);
                                if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                            }
                        }
                    }
                }
                return hasAlpha;
            }
            finally
            {
                if (pooled is not null) ArrayPool<Vector128<float>>.Shared.Return(pooled);
                if (pooledScalar is not null) ArrayPool<float>.Shared.Return(pooledScalar);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool PackAndStore128(
            ref Vector128<float> rBase, int outR, int outG, int outB, int outA,
            Vector128<float> vZero, Vector128<float> vOne, Vector128<float> v255,
            Vector128<int> vAlpha255, bool hasConstAlpha, Vector128<int> vConstAlphaShifted,
            ref byte dst)
        {
            Vector128<float> rf = Vector128.Min(vOne, Vector128.Max(vZero, Unsafe.Add(ref rBase, outR))) * v255;
            Vector128<float> gf = Vector128.Min(vOne, Vector128.Max(vZero, Unsafe.Add(ref rBase, outG))) * v255;
            Vector128<float> bf = Vector128.Min(vOne, Vector128.Max(vZero, Unsafe.Add(ref rBase, outB))) * v255;
            Vector128<int> rI = RoundToInt32_128(rf);
            Vector128<int> gI = RoundToInt32_128(gf);
            Vector128<int> bI = RoundToInt32_128(bf);
            if (hasConstAlpha)
            {
                Vector128<int> packed = rI | Vector128.ShiftLeft(gI, 8) | Vector128.ShiftLeft(bI, 16) | vConstAlphaShifted;
                packed.AsByte().StoreUnsafe(ref dst);
                return false;
            }
            Vector128<int> aI = RoundToInt32_128(Vector128.Min(vOne, Vector128.Max(vZero, Unsafe.Add(ref rBase, outA))) * v255);
            Vector128<int> p = rI | Vector128.ShiftLeft(gI, 8) | Vector128.ShiftLeft(bI, 16) | Vector128.ShiftLeft(aI, 24);
            p.AsByte().StoreUnsafe(ref dst);
            return aI != vAlpha255;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> RoundToInt32_128(Vector128<float> v) =>
            AdvSimd.IsSupported
                ? AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(v))
                : (Sse2.IsSupported ? Sse2.ConvertToVector128Int32(v) : Vector128.ConvertToInt32(SkslSimdMath.Round128(v)));

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ExecuteBlock128(ref Vector128<float> rBase, ScalarInstr[] code)
        {
            Vector128<float> vZero = Vector128<float>.Zero;
            Vector128<float> vOne = Vector128<float>.One;
            Vector128<float> vAbsMask = Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            Vector128<float> vAllOnes = Vector128.Create(BitConverter.Int32BitsToSingle(-1));

            ref ScalarInstr cBase = ref MemoryMarshal.GetArrayDataReference(code);
            int len = code.Length;
            for (int i = 0; i < len; i++)
            {
                ref readonly ScalarInstr ins = ref Unsafe.Add(ref cBase, i);
                switch (ins.Op)
                {
                    case ScalarOp.AddImm: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Vector128.Create(ins.Imm0); break;
                    case ScalarOp.SubFromImm: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Create(ins.Imm0) - Unsafe.Add(ref rBase, ins.A); break;
                    case ScalarOp.MulImm: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Vector128.Create(ins.Imm0); break;
                    case ScalarOp.AffineImm: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Fma128(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0), Vector128.Create(ins.Imm1)); break;
                    case ScalarOp.FmaImm: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Fma128(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Add: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Sub: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Mul: Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Unsafe.Add(ref rBase, ins.B); break;
                    case ScalarOp.Fma: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Fma128(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Fnma: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Fma128(-Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Neg: Unsafe.Add(ref rBase, ins.Dst) = -Unsafe.Add(ref rBase, ins.A); break;
                    case ScalarOp.Abs: Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), vAbsMask); break;
                    case ScalarOp.Sqrt: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Sqrt(Vector128.Max(vZero, Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Floor: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Floor128(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Ceil: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Ceil128(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Fract: { Vector128<float> v = Unsafe.Add(ref rBase, ins.A); Unsafe.Add(ref rBase, ins.Dst) = v - SkslSimdMath.Floor128(v); break; }
                    case ScalarOp.Sin: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Sin128(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Cos: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Cos128(Unsafe.Add(ref rBase, ins.A)); break;
                    case ScalarOp.Clamp01: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Min(vOne, Vector128.Max(vZero, Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Min: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Min(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Max: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Max(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.Clamp: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Min(Unsafe.Add(ref rBase, ins.C), Vector128.Max(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A))); break;
                    case ScalarOp.Mix: { Vector128<float> a = Unsafe.Add(ref rBase, ins.A); Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Fma128(Unsafe.Add(ref rBase, ins.B) - a, Unsafe.Add(ref rBase, ins.C), a); break; }
                    case ScalarOp.Select: Unsafe.Add(ref rBase, ins.Dst) = Vector128.ConditionalSelect(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.MaskLtImm: Unsafe.Add(ref rBase, ins.Dst) = Vector128.LessThan(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0)); break;
                    case ScalarOp.MaskGtImm: Unsafe.Add(ref rBase, ins.Dst) = Vector128.GreaterThan(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0)); break;
                    case ScalarOp.MaskLeImm: Unsafe.Add(ref rBase, ins.Dst) = Vector128.LessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0)); break;
                    case ScalarOp.MaskGeImm: Unsafe.Add(ref rBase, ins.Dst) = Vector128.GreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector128.Create(ins.Imm0)); break;
                    case ScalarOp.MaskLt: Unsafe.Add(ref rBase, ins.Dst) = Vector128.LessThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskGt: Unsafe.Add(ref rBase, ins.Dst) = Vector128.GreaterThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskLe: Unsafe.Add(ref rBase, ins.Dst) = Vector128.LessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskGe: Unsafe.Add(ref rBase, ins.Dst) = Vector128.GreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskAnd: Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskOr: Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseOr(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskAndNot: Unsafe.Add(ref rBase, ins.Dst) = Vector128.AndNot(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                    case ScalarOp.MaskNot: Unsafe.Add(ref rBase, ins.Dst) = Vector128.Xor(Unsafe.Add(ref rBase, ins.A), vAllOnes); break;
                    case ScalarOp.MaskToFloat: Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), vOne); break;
                    default: ExecuteRareOp128(ref rBase, in ins); break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ExecuteRareOp128(ref Vector128<float> rBase, in ScalarInstr ins)
        {
            Vector128<float> vAbsMask = Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            switch (ins.Op)
            {
                case ScalarOp.SafeDiv:
                {
                    Vector128<float> b = Unsafe.Add(ref rBase, ins.B);
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) / b, Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(b, vAbsMask), Vector128.Create(1e-7f)));
                    break;
                }
                case ScalarOp.SafeMod:
                {
                    Vector128<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Vector128<float> q = Vector128.Truncate(a / b);
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(SkslSimdMath.Fma128(-q, b, a), Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(b, vAbsMask), Vector128.Create(1e-7f)));
                    break;
                }
                case ScalarOp.GlslMod:
                {
                    Vector128<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.BitwiseAnd(SkslSimdMath.Fma128(-b, SkslSimdMath.Floor128(a / b), a), Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(b, vAbsMask), Vector128.Create(1e-6f)));
                    break;
                }
                case ScalarOp.Tan:
                    SkslSimdMath.SinCos128(Unsafe.Add(ref rBase, ins.A), out Vector128<float> ts, out Vector128<float> tc);
                    Unsafe.Add(ref rBase, ins.Dst) = ts / tc;
                    break;
                case ScalarOp.Exp: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Exp128(Unsafe.Add(ref rBase, ins.A)); break;
                case ScalarOp.Log: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Log128(Unsafe.Add(ref rBase, ins.A)); break;
                case ScalarOp.Pow: Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Pow128(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B)); break;
                case ScalarOp.Step:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.ConditionalSelect(Vector128.LessThan(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A)), Vector128<float>.Zero, Vector128<float>.One);
                    break;
                case ScalarOp.SmoothStep:
                {
                    Vector128<float> e0 = Unsafe.Add(ref rBase, ins.A), e1 = Unsafe.Add(ref rBase, ins.B), v = Unsafe.Add(ref rBase, ins.C);
                    Vector128<float> diff = e1 - e0;
                    Vector128<float> neg = Vector128.LessThan(diff, Vector128<float>.Zero);
                    Vector128<float> absD = Vector128.Max(Vector128.Create(1e-12f), Vector128.ConditionalSelect(neg, -diff, diff));
                    Vector128<float> denom = Vector128.ConditionalSelect(neg, -absD, absD);
                    Vector128<float> t = Vector128.Min(Vector128<float>.One, Vector128.Max(Vector128<float>.Zero, (v - e0) / denom));
                    Unsafe.Add(ref rBase, ins.Dst) = t * t * SkslSimdMath.Fma128(Vector128.Create(-2f), t, Vector128.Create(3f));
                    break;
                }
                case ScalarOp.MaskEq:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.LessThan(Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector128.Create(1e-6f));
                    break;
                case ScalarOp.MaskNe:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector128.Create(1e-6f));
                    break;
                case ScalarOp.Atan1:
                {
                    Vector128<float> v = Unsafe.Add(ref rBase, ins.A);
                    Span<float> buf = stackalloc float[4];
                    for (int k = 0; k < 4; k++) buf[k] = MathF.Atan(v.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.Create<float>(buf);
                    break;
                }
                case ScalarOp.Atan2:
                {
                    Vector128<float> va = Unsafe.Add(ref rBase, ins.A), vb = Unsafe.Add(ref rBase, ins.B);
                    Span<float> buf = stackalloc float[4];
                    for (int k = 0; k < 4; k++) buf[k] = MathF.Atan2(va.GetElement(k), vb.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector128.Create<float>(buf);
                    break;
                }
                case ScalarOp.EvalChild:
                {
                    Shader? child = _children[ins.Aux];
                    if (child is null)
                    {
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.Dst + 1) = Unsafe.Add(ref rBase, ins.Dst + 2) = Unsafe.Add(ref rBase, ins.Dst + 3) = Vector128<float>.Zero;
                    }
                    else
                    {
                        Vector128<float> cx = Unsafe.Add(ref rBase, ins.A), cy = Unsafe.Add(ref rBase, ins.B);
                        Span<float> rB = stackalloc float[4], gB = stackalloc float[4], bB = stackalloc float[4], aB = stackalloc float[4];
                        for (int k = 0; k < 4; k++)
                        {
                            ColorF c = child.Sample(cx.GetElement(k), cy.GetElement(k));
                            rB[k] = c.R; gB[k] = c.G; bB[k] = c.B; aB[k] = c.A;
                        }
                        Unsafe.Add(ref rBase, ins.Dst) = Vector128.Create<float>(rB);
                        Unsafe.Add(ref rBase, ins.Dst + 1) = Vector128.Create<float>(gB);
                        Unsafe.Add(ref rBase, ins.Dst + 2) = Vector128.Create<float>(bB);
                        Unsafe.Add(ref rBase, ins.Dst + 3) = Vector128.Create<float>(aB);
                    }
                    break;
                }
            }
        }

        #endregion
    }
}
