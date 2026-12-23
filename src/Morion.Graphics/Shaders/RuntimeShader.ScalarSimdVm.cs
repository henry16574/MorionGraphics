using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    /// <summary>
    /// 零 GC、無邊界檢查的純標量化 SSA SIMD 執行引擎（AVX-512F 16-wide / AVX2 8-wide / Vector128 4-wide / 標量尾端），
    /// 支援整圖常數預廣播、列不變量提取與無分歧謂詞分支執行。
    /// </summary>
    internal sealed partial class SkslScalarRunner
    {
        private const int StackallocRegLimit512 = 64;
        private const int StackallocRegLimit256 = 96;
        private const int StackallocRegLimit128 = 128;

        private readonly ScalarInstr[] _rowCode;
        private readonly ScalarInstr[] _pixelCode;
        private readonly float[] _initConsts;
        private readonly Shader?[] _children;
        private readonly int _regCount;
        private readonly byte _outR;
        private readonly byte _outG;
        private readonly byte _outB;
        private readonly byte _outA;
        private readonly bool _hasConstAlpha;
        private readonly byte _constAlphaByte;

        public SkslScalarRunner(
            ScalarInstr[] rowCode,
            ScalarInstr[] pixelCode,
            float[] initConsts,
            Shader?[] children,
            int regCount,
            byte outR,
            byte outG,
            byte outB,
            byte outA,
            bool hasConstAlpha,
            byte constAlphaByte)
        {
            _rowCode = rowCode;
            _pixelCode = pixelCode;
            _initConsts = initConsts;
            _children = children;
            _regCount = regCount;
            _outR = outR;
            _outG = outG;
            _outB = outB;
            _outA = outA;
            _hasConstAlpha = hasConstAlpha;
            _constAlphaByte = constAlphaByte;
        }

        /// <summary>以單執行緒批次渲染整張影像（常數僅預載一次，無每列重複配置與廣播開銷）。</summary>
        public bool ExecuteImage(int width, int height, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            if (BitConverter.IsLittleEndian)
            {
                if (Avx512F.IsSupported && width >= 16)
                    return ExecuteRows512(0, height, width, offsetX, offsetY, invMat, rgba);
                if (Avx2.IsSupported && Fma.IsSupported && width >= 8)
                    return ExecuteRows256(0, height, width, offsetX, offsetY, invMat, rgba);
                if (Vector128.IsHardwareAccelerated && width >= 4)
                    return ExecuteRows128(0, height, width, offsetX, offsetY, invMat, rgba);
            }
            return ExecuteRowsScalar(0, height, width, offsetX, offsetY, invMat, rgba);
        }

        /// <summary>渲染指定列區間（供平行排程以條帶方式呼叫，避免逐列重建暫存器檔）。</summary>
        public bool ExecuteRowRange(int yStart, int yEnd, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            if (BitConverter.IsLittleEndian)
            {
                if (Avx512F.IsSupported && width >= 16)
                    return ExecuteRows512(yStart, yEnd, width, offsetX, offsetY, invMat, rgba);
                if (Avx2.IsSupported && Fma.IsSupported && width >= 8)
                    return ExecuteRows256(yStart, yEnd, width, offsetX, offsetY, invMat, rgba);
                if (Vector128.IsHardwareAccelerated && width >= 4)
                    return ExecuteRows128(yStart, yEnd, width, offsetX, offsetY, invMat, rgba);
            }
            return ExecuteRowsScalar(yStart, yEnd, width, offsetX, offsetY, invMat, rgba);
        }

        #region AVX-512F 16-wide

        private bool ExecuteRows512(int yStart, int yEnd, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit512;
            Vector512<float>[]? pooled = usePool ? ArrayPool<Vector512<float>>.Shared.Rent(n) : null;
            bool hasTail = (width & 15) != 0;
            float[]? pooledScalar = hasTail && n > 128 ? ArrayPool<float>.Shared.Rent(n) : null;

            try
            {
                Span<Vector512<float>> regs = usePool ? pooled.AsSpan(0, n) : stackalloc Vector512<float>[n];
                ref Vector512<float> rBase = ref MemoryMarshal.GetReference(regs);

                float[] initConsts = _initConsts;
                for (int i = 0; i < initConsts.Length; i++)
                {
                    Unsafe.Add(ref rBase, 2 + i) = Vector512.Create(initConsts[i]);
                }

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

                Vector512<float> vLanes = Vector512.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 11f, 12f, 13f, 14f, 15f);
                Vector512<float> vZero = Vector512<float>.Zero;
                Vector512<float> vOne = Vector512<float>.One;
                Vector512<float> v255 = Vector512.Create(255f);
                Vector512<int> vAlpha255 = Vector512.Create(255);
                Vector512<int> vConstAlphaShifted = Vector512.Create((int)_constAlphaByte << 24);
                bool hasConstAlpha = _hasConstAlpha;
                bool hasAlpha = hasConstAlpha && _constAlphaByte < 255;

                Vector512<float> vM11 = hasInv ? Vector512.Create(inv.M11) : vOne;
                Vector512<float> vM12 = hasInv ? Vector512.Create(inv.M12) : vZero;
                Vector512<float> vM21 = hasInv ? Vector512.Create(inv.M21) : vZero;
                Vector512<float> vM22 = hasInv ? Vector512.Create(inv.M22) : vOne;
                Vector512<float> vTx = hasInv ? Vector512.Create(inv.Tx) : vZero;
                Vector512<float> vTy = hasInv ? Vector512.Create(inv.Ty) : vZero;

                ref byte rgbaBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                int rowStride = width << 2;
                int vecLimit = width - 15;
                int outR = _outR, outG = _outG, outB = _outB, outA = _outA;

                for (int y = yStart; y < yEnd; y++)
                {
                    float sy = offsetY + y + 0.5f;
                    ref byte dstRow = ref Unsafe.Add(ref rgbaBase, y * rowStride);

                    if (!hasRot)
                    {
                        float lyScalar = hasInv ? (inv.M22 * sy) + inv.Ty : sy;
                        Unsafe.Add(ref rBase, 1) = Vector512.Create(lyScalar);
                        if (rowCode.Length > 0) ExecuteBlock512(ref rBase, rowCode);

                        for (int x = 0; x < vecLimit; x += 16)
                        {
                            Vector512<float> sx = Vector512.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = hasInv ? Avx512F.FusedMultiplyAdd(vM11, sx, vTx) : sx;
                            if (pixelCode.Length > 0) ExecuteBlock512(ref rBase, pixelCode);

                            Vector512<int> rI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outR), vZero), vOne) * v255);
                            Vector512<int> gI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outG), vZero), vOne) * v255);
                            Vector512<int> bI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outB), vZero), vOne) * v255);
                            Vector512<int> packed;
                            if (hasConstAlpha)
                            {
                                packed = Avx512F.Or(
                                    Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)),
                                    Avx512F.Or(Avx512F.ShiftLeftLogical(bI, 16), vConstAlphaShifted));
                            }
                            else
                            {
                                Vector512<int> aI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outA), vZero), vOne) * v255);
                                packed = Avx512F.Or(
                                    Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)),
                                    Avx512F.Or(Avx512F.ShiftLeftLogical(bI, 16), Avx512F.ShiftLeftLogical(aI, 24)));
                                if (!hasAlpha && aI != vAlpha255) hasAlpha = true;
                            }
                            packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
                        }

                        if (hasTail)
                        {
                            Unsafe.Add(ref srBase, 1) = lyScalar;
                            if (rowCode.Length > 0) ExecuteBlockScalar(ref srBase, rowCode);
                            for (int x = width & ~15; x < width; x++)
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
                        Vector512<float> vSy = Vector512.Create(sy);
                        Vector512<float> baseX = Avx512F.FusedMultiplyAdd(vM21, vSy, vTx);
                        Vector512<float> baseY = Avx512F.FusedMultiplyAdd(vM22, vSy, vTy);

                        for (int x = 0; x < vecLimit; x += 16)
                        {
                            Vector512<float> sx = Vector512.Create(offsetX + x + 0.5f) + vLanes;
                            rBase = Avx512F.FusedMultiplyAdd(vM11, sx, baseX);
                            Unsafe.Add(ref rBase, 1) = Avx512F.FusedMultiplyAdd(vM12, sx, baseY);
                            if (rowCode.Length > 0) ExecuteBlock512(ref rBase, rowCode);
                            if (pixelCode.Length > 0) ExecuteBlock512(ref rBase, pixelCode);

                            Vector512<int> rI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outR), vZero), vOne) * v255);
                            Vector512<int> gI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outG), vZero), vOne) * v255);
                            Vector512<int> bI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outB), vZero), vOne) * v255);
                            Vector512<int> packed;
                            if (hasConstAlpha)
                            {
                                packed = Avx512F.Or(
                                    Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)),
                                    Avx512F.Or(Avx512F.ShiftLeftLogical(bI, 16), vConstAlphaShifted));
                            }
                            else
                            {
                                Vector512<int> aI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Unsafe.Add(ref rBase, outA), vZero), vOne) * v255);
                                packed = Avx512F.Or(
                                    Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)),
                                    Avx512F.Or(Avx512F.ShiftLeftLogical(bI, 16), Avx512F.ShiftLeftLogical(aI, 24)));
                                if (!hasAlpha && aI != vAlpha255) hasAlpha = true;
                            }
                            packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstRow, x << 2));
                        }

                        if (hasTail)
                        {
                            for (int x = width & ~15; x < width; x++)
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
                if (pooled is not null) ArrayPool<Vector512<float>>.Shared.Return(pooled);
                if (pooledScalar is not null) ArrayPool<float>.Shared.Return(pooledScalar);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ExecuteBlock512(ref Vector512<float> rBase, ScalarInstr[] code)
        {
            Vector512<float> vZero = Vector512<float>.Zero;
            Vector512<float> vOne = Vector512<float>.One;
            Vector512<float> vAbsMask = Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            Vector512<float> vAllOnes = Vector512.Create(BitConverter.Int32BitsToSingle(-1));

            ref ScalarInstr cBase = ref MemoryMarshal.GetArrayDataReference(code);
            int len = code.Length;
            for (int i = 0; i < len; i++)
            {
                ref readonly ScalarInstr ins = ref Unsafe.Add(ref cBase, i);
                switch (ins.Op)
                {
                    case ScalarOp.AddImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Vector512.Create(ins.Imm0);
                        break;
                    case ScalarOp.SubFromImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.Create(ins.Imm0) - Unsafe.Add(ref rBase, ins.A);
                        break;
                    case ScalarOp.MulImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Vector512.Create(ins.Imm0);
                        break;
                    case ScalarOp.AffineImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.FusedMultiplyAdd(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0), Vector512.Create(ins.Imm1));
                        break;
                    case ScalarOp.FmaImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.FusedMultiplyAdd(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.Add:
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) + Unsafe.Add(ref rBase, ins.B);
                        break;
                    case ScalarOp.Sub:
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B);
                        break;
                    case ScalarOp.Mul:
                        Unsafe.Add(ref rBase, ins.Dst) = Unsafe.Add(ref rBase, ins.A) * Unsafe.Add(ref rBase, ins.B);
                        break;
                    case ScalarOp.Fma:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.FusedMultiplyAdd(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C));
                        break;
                    case ScalarOp.Fnma:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.FusedMultiplyAddNegated(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C));
                        break;
                    case ScalarOp.Neg:
                        Unsafe.Add(ref rBase, ins.Dst) = -Unsafe.Add(ref rBase, ins.A);
                        break;
                    case ScalarOp.Abs:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), vAbsMask);
                        break;
                    case ScalarOp.Sqrt:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.Sqrt(Avx512F.Max(vZero, Unsafe.Add(ref rBase, ins.A)));
                        break;
                    case ScalarOp.Floor:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.RoundScale(Unsafe.Add(ref rBase, ins.A), 0x09);
                        break;
                    case ScalarOp.Ceil:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.RoundScale(Unsafe.Add(ref rBase, ins.A), 0x0A);
                        break;
                    case ScalarOp.Fract:
                    {
                        Vector512<float> v = Unsafe.Add(ref rBase, ins.A);
                        Unsafe.Add(ref rBase, ins.Dst) = v - Avx512F.RoundScale(v, 0x09);
                        break;
                    }
                    case ScalarOp.Sin:
                        Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Sin512(Unsafe.Add(ref rBase, ins.A));
                        break;
                    case ScalarOp.Cos:
                        Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Cos512(Unsafe.Add(ref rBase, ins.A));
                        break;
                    case ScalarOp.Clamp01:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.Min(vOne, Avx512F.Max(vZero, Unsafe.Add(ref rBase, ins.A)));
                        break;
                    case ScalarOp.Min:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.Min(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.Max:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.Max(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.Clamp:
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.Min(Unsafe.Add(ref rBase, ins.C), Avx512F.Max(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A)));
                        break;
                    case ScalarOp.Mix:
                    {
                        Vector512<float> a = Unsafe.Add(ref rBase, ins.A);
                        Unsafe.Add(ref rBase, ins.Dst) = Avx512F.FusedMultiplyAdd(Unsafe.Add(ref rBase, ins.B) - a, Unsafe.Add(ref rBase, ins.C), a);
                        break;
                    }
                    case ScalarOp.Select:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.ConditionalSelect(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.C));
                        break;
                    case ScalarOp.MaskLtImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.LessThan(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0));
                        break;
                    case ScalarOp.MaskGtImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.GreaterThan(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0));
                        break;
                    case ScalarOp.MaskLeImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.LessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0));
                        break;
                    case ScalarOp.MaskGeImm:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.GreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Vector512.Create(ins.Imm0));
                        break;
                    case ScalarOp.MaskLt:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.LessThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskGt:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.GreaterThan(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskLe:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.LessThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskGe:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.GreaterThanOrEqual(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskAnd:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskOr:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseOr(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskAndNot:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.AndNot(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                        break;
                    case ScalarOp.MaskNot:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.Xor(Unsafe.Add(ref rBase, ins.A), vAllOnes);
                        break;
                    case ScalarOp.MaskToFloat:
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A), vOne);
                        break;
                    default:
                        ExecuteRareOp512(ref rBase, in ins);
                        break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ExecuteRareOp512(ref Vector512<float> rBase, in ScalarInstr ins)
        {
            Vector512<float> vAbsMask = Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
            switch (ins.Op)
            {
                case ScalarOp.SafeDiv:
                {
                    Vector512<float> b = Unsafe.Add(ref rBase, ins.B);
                    Vector512<float> valid = Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(b, vAbsMask), Vector512.Create(1e-7f));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) / b, valid);
                    break;
                }
                case ScalarOp.SafeMod:
                {
                    Vector512<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Vector512<float> valid = Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(b, vAbsMask), Vector512.Create(1e-7f));
                    Vector512<float> q = Avx512F.RoundScale(a / b, 0x0B);
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Avx512F.FusedMultiplyAddNegated(q, b, a), valid);
                    break;
                }
                case ScalarOp.GlslMod:
                {
                    Vector512<float> a = Unsafe.Add(ref rBase, ins.A), b = Unsafe.Add(ref rBase, ins.B);
                    Vector512<float> valid = Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(b, vAbsMask), Vector512.Create(1e-6f));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.BitwiseAnd(Avx512F.FusedMultiplyAddNegated(b, Avx512F.RoundScale(a / b, 0x09), a), valid);
                    break;
                }
                case ScalarOp.Tan:
                    SkslSimdMath.SinCos512(Unsafe.Add(ref rBase, ins.A), out Vector512<float> ts, out Vector512<float> tc);
                    Unsafe.Add(ref rBase, ins.Dst) = ts / tc;
                    break;
                case ScalarOp.Exp:
                    Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Exp512(Unsafe.Add(ref rBase, ins.A));
                    break;
                case ScalarOp.Log:
                    Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Log512(Unsafe.Add(ref rBase, ins.A));
                    break;
                case ScalarOp.Pow:
                    Unsafe.Add(ref rBase, ins.Dst) = SkslSimdMath.Pow512(Unsafe.Add(ref rBase, ins.A), Unsafe.Add(ref rBase, ins.B));
                    break;
                case ScalarOp.Step:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.ConditionalSelect(
                        Vector512.LessThan(Unsafe.Add(ref rBase, ins.B), Unsafe.Add(ref rBase, ins.A)),
                        Vector512<float>.Zero, Vector512<float>.One);
                    break;
                case ScalarOp.SmoothStep:
                {
                    Vector512<float> e0 = Unsafe.Add(ref rBase, ins.A), e1 = Unsafe.Add(ref rBase, ins.B), v = Unsafe.Add(ref rBase, ins.C);
                    Vector512<float> diff = e1 - e0;
                    Vector512<float> neg = Vector512.LessThan(diff, Vector512<float>.Zero);
                    Vector512<float> absD = Avx512F.Max(Vector512.Create(1e-12f), Vector512.ConditionalSelect(neg, -diff, diff));
                    Vector512<float> denom = Vector512.ConditionalSelect(neg, -absD, absD);
                    Vector512<float> t = Avx512F.Min(Vector512<float>.One, Avx512F.Max(Vector512<float>.Zero, (v - e0) / denom));
                    Unsafe.Add(ref rBase, ins.Dst) = t * t * Avx512F.FusedMultiplyAddNegated(Vector512.Create(2f), t, Vector512.Create(3f));
                    break;
                }
                case ScalarOp.MaskEq:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.LessThan(Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector512.Create(1e-6f));
                    break;
                case ScalarOp.MaskNe:
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(Unsafe.Add(ref rBase, ins.A) - Unsafe.Add(ref rBase, ins.B), vAbsMask), Vector512.Create(1e-6f));
                    break;
                case ScalarOp.Atan1:
                {
                    Vector512<float> v = Unsafe.Add(ref rBase, ins.A);
                    Span<float> buf = stackalloc float[16];
                    for (int k = 0; k < 16; k++) buf[k] = MathF.Atan(v.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.Create<float>(buf);
                    break;
                }
                case ScalarOp.Atan2:
                {
                    Vector512<float> va = Unsafe.Add(ref rBase, ins.A), vb = Unsafe.Add(ref rBase, ins.B);
                    Span<float> buf = stackalloc float[16];
                    for (int k = 0; k < 16; k++) buf[k] = MathF.Atan2(va.GetElement(k), vb.GetElement(k));
                    Unsafe.Add(ref rBase, ins.Dst) = Vector512.Create<float>(buf);
                    break;
                }
                case ScalarOp.EvalChild:
                {
                    Shader? child = _children[ins.Aux];
                    if (child is null)
                    {
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512<float>.Zero;
                        Unsafe.Add(ref rBase, ins.Dst + 1) = Vector512<float>.Zero;
                        Unsafe.Add(ref rBase, ins.Dst + 2) = Vector512<float>.Zero;
                        Unsafe.Add(ref rBase, ins.Dst + 3) = Vector512<float>.Zero;
                    }
                    else
                    {
                        Vector512<float> cx = Unsafe.Add(ref rBase, ins.A), cy = Unsafe.Add(ref rBase, ins.B);
                        Span<float> rB = stackalloc float[16], gB = stackalloc float[16], bB = stackalloc float[16], aB = stackalloc float[16];
                        for (int k = 0; k < 16; k++)
                        {
                            ColorF c = child.Sample(cx.GetElement(k), cy.GetElement(k));
                            rB[k] = c.R; gB[k] = c.G; bB[k] = c.B; aB[k] = c.A;
                        }
                        Unsafe.Add(ref rBase, ins.Dst) = Vector512.Create<float>(rB);
                        Unsafe.Add(ref rBase, ins.Dst + 1) = Vector512.Create<float>(gB);
                        Unsafe.Add(ref rBase, ins.Dst + 2) = Vector512.Create<float>(bB);
                        Unsafe.Add(ref rBase, ins.Dst + 3) = Vector512.Create<float>(aB);
                    }
                    break;
                }
            }
        }

        #endregion

        #region Scalar Tail & Small-Width Executor

        private bool ExecuteRowsScalar(int yStart, int yEnd, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > 128;
            float[]? pooled = usePool ? ArrayPool<float>.Shared.Rent(n) : null;
            try
            {
                Span<float> sRegs = usePool ? pooled.AsSpan(0, n) : stackalloc float[n];
                ref float srBase = ref MemoryMarshal.GetReference(sRegs);
                float[] initConsts = _initConsts;
                for (int i = 0; i < initConsts.Length; i++) Unsafe.Add(ref srBase, 2 + i) = initConsts[i];

                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                bool hasRot = hasInv && (inv.M12 != 0f || inv.M21 != 0f);
                ref byte rgbaBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                int rowStride = width << 2;
                bool hasAlpha = _hasConstAlpha && _constAlphaByte < 255;

                for (int y = yStart; y < yEnd; y++)
                {
                    float sy = offsetY + y + 0.5f;
                    ref byte dstRow = ref Unsafe.Add(ref rgbaBase, y * rowStride);
                    if (!hasRot)
                    {
                        Unsafe.Add(ref srBase, 1) = hasInv ? (inv.M22 * sy) + inv.Ty : sy;
                        if (_rowCode.Length > 0) ExecuteBlockScalar(ref srBase, _rowCode);
                        for (int x = 0; x < width; x++)
                        {
                            float sx = offsetX + x + 0.5f;
                            srBase = hasInv ? (inv.M11 * sx) + inv.Tx : sx;
                            if (_pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, _pixelCode);
                            if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                        }
                    }
                    else
                    {
                        for (int x = 0; x < width; x++)
                        {
                            float sx = offsetX + x + 0.5f;
                            srBase = (inv.M11 * sx) + (inv.M21 * sy) + inv.Tx;
                            Unsafe.Add(ref srBase, 1) = (inv.M12 * sx) + (inv.M22 * sy) + inv.Ty;
                            if (_rowCode.Length > 0) ExecuteBlockScalar(ref srBase, _rowCode);
                            if (_pixelCode.Length > 0) ExecuteBlockScalar(ref srBase, _pixelCode);
                            if (StoreScalarPixel(ref srBase, ref Unsafe.Add(ref dstRow, x << 2))) hasAlpha = true;
                        }
                    }
                }
                return hasAlpha;
            }
            finally
            {
                if (pooled is not null) ArrayPool<float>.Shared.Return(pooled);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool StoreScalarPixel(ref float srBase, ref byte dst)
        {
            byte r = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Unsafe.Add(ref srBase, _outR), 0f, 1f) * 255f), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Unsafe.Add(ref srBase, _outG), 0f, 1f) * 255f), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Unsafe.Add(ref srBase, _outB), 0f, 1f) * 255f), 0, 255);
            byte a = _hasConstAlpha
                ? _constAlphaByte
                : (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Unsafe.Add(ref srBase, _outA), 0f, 1f) * 255f), 0, 255);
            dst = r;
            Unsafe.Add(ref dst, 1) = g;
            Unsafe.Add(ref dst, 2) = b;
            Unsafe.Add(ref dst, 3) = a;
            return a < 255;
        }

        private void ExecuteBlockScalar(ref float rBase, ScalarInstr[] code)
        {
            ref ScalarInstr cBase = ref MemoryMarshal.GetArrayDataReference(code);
            int len = code.Length;
            for (int i = 0; i < len; i++)
            {
                ref readonly ScalarInstr ins = ref Unsafe.Add(ref cBase, i);
                float a = Unsafe.Add(ref rBase, ins.A);
                float b = Unsafe.Add(ref rBase, ins.B);
                switch (ins.Op)
                {
                    case ScalarOp.Neg: Unsafe.Add(ref rBase, ins.Dst) = -a; break;
                    case ScalarOp.Abs: Unsafe.Add(ref rBase, ins.Dst) = MathF.Abs(a); break;
                    case ScalarOp.Sqrt: Unsafe.Add(ref rBase, ins.Dst) = MathF.Sqrt(MathF.Max(0f, a)); break;
                    case ScalarOp.Floor: Unsafe.Add(ref rBase, ins.Dst) = MathF.Floor(a); break;
                    case ScalarOp.Ceil: Unsafe.Add(ref rBase, ins.Dst) = MathF.Ceiling(a); break;
                    case ScalarOp.Fract: Unsafe.Add(ref rBase, ins.Dst) = a - MathF.Floor(a); break;
                    case ScalarOp.Sin: Unsafe.Add(ref rBase, ins.Dst) = MathF.Sin(a); break;
                    case ScalarOp.Cos: Unsafe.Add(ref rBase, ins.Dst) = MathF.Cos(a); break;
                    case ScalarOp.Tan: Unsafe.Add(ref rBase, ins.Dst) = MathF.Tan(a); break;
                    case ScalarOp.Atan1: Unsafe.Add(ref rBase, ins.Dst) = MathF.Atan(a); break;
                    case ScalarOp.Exp: Unsafe.Add(ref rBase, ins.Dst) = MathF.Exp(a); break;
                    case ScalarOp.Log: Unsafe.Add(ref rBase, ins.Dst) = MathF.Log(MathF.Max(1e-6f, a)); break;
                    case ScalarOp.Clamp01: Unsafe.Add(ref rBase, ins.Dst) = Math.Clamp(a, 0f, 1f); break;
                    case ScalarOp.AddImm: Unsafe.Add(ref rBase, ins.Dst) = a + ins.Imm0; break;
                    case ScalarOp.SubFromImm: Unsafe.Add(ref rBase, ins.Dst) = ins.Imm0 - a; break;
                    case ScalarOp.MulImm: Unsafe.Add(ref rBase, ins.Dst) = a * ins.Imm0; break;
                    case ScalarOp.AffineImm: Unsafe.Add(ref rBase, ins.Dst) = MathF.FusedMultiplyAdd(a, ins.Imm0, ins.Imm1); break;
                    case ScalarOp.FmaImm: Unsafe.Add(ref rBase, ins.Dst) = MathF.FusedMultiplyAdd(a, ins.Imm0, b); break;
                    case ScalarOp.Add: Unsafe.Add(ref rBase, ins.Dst) = a + b; break;
                    case ScalarOp.Sub: Unsafe.Add(ref rBase, ins.Dst) = a - b; break;
                    case ScalarOp.Mul: Unsafe.Add(ref rBase, ins.Dst) = a * b; break;
                    case ScalarOp.SafeDiv: Unsafe.Add(ref rBase, ins.Dst) = MathF.Abs(b) < 1e-7f ? 0f : a / b; break;
                    case ScalarOp.SafeMod: Unsafe.Add(ref rBase, ins.Dst) = MathF.Abs(b) < 1e-7f ? 0f : a % b; break;
                    case ScalarOp.GlslMod: Unsafe.Add(ref rBase, ins.Dst) = MathF.Abs(b) < 1e-6f ? 0f : a - (b * MathF.Floor(a / b)); break;
                    case ScalarOp.Min: Unsafe.Add(ref rBase, ins.Dst) = MathF.Min(a, b); break;
                    case ScalarOp.Max: Unsafe.Add(ref rBase, ins.Dst) = MathF.Max(a, b); break;
                    case ScalarOp.Pow: Unsafe.Add(ref rBase, ins.Dst) = MathF.Pow(MathF.Max(0f, a), b); break;
                    case ScalarOp.Atan2: Unsafe.Add(ref rBase, ins.Dst) = MathF.Atan2(a, b); break;
                    case ScalarOp.Step: Unsafe.Add(ref rBase, ins.Dst) = b < a ? 0f : 1f; break;
                    case ScalarOp.Fma: Unsafe.Add(ref rBase, ins.Dst) = MathF.FusedMultiplyAdd(a, b, Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Fnma: Unsafe.Add(ref rBase, ins.Dst) = MathF.FusedMultiplyAdd(-a, b, Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Clamp: Unsafe.Add(ref rBase, ins.Dst) = Math.Clamp(a, b, Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.Mix: Unsafe.Add(ref rBase, ins.Dst) = a + ((b - a) * Unsafe.Add(ref rBase, ins.C)); break;
                    case ScalarOp.SmoothStep:
                    {
                        float x = Unsafe.Add(ref rBase, ins.C);
                        float d = b - a;
                        if (MathF.Abs(d) < 1e-12f) Unsafe.Add(ref rBase, ins.Dst) = x >= b ? 1f : 0f;
                        else { float t = Math.Clamp((x - a) / d, 0f, 1f); Unsafe.Add(ref rBase, ins.Dst) = t * t * (3f - (2f * t)); }
                        break;
                    }
                    case ScalarOp.Select:
                        Unsafe.Add(ref rBase, ins.Dst) = BitConverter.SingleToInt32Bits(a) != 0 ? b : Unsafe.Add(ref rBase, ins.C);
                        break;
                    case ScalarOp.MaskLt: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a < b ? -1 : 0); break;
                    case ScalarOp.MaskGt: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a > b ? -1 : 0); break;
                    case ScalarOp.MaskLe: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a <= b ? -1 : 0); break;
                    case ScalarOp.MaskGe: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a >= b ? -1 : 0); break;
                    case ScalarOp.MaskEq: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(MathF.Abs(a - b) < 1e-6f ? -1 : 0); break;
                    case ScalarOp.MaskNe: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(MathF.Abs(a - b) >= 1e-6f ? -1 : 0); break;
                    case ScalarOp.MaskLtImm: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a < ins.Imm0 ? -1 : 0); break;
                    case ScalarOp.MaskGtImm: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a > ins.Imm0 ? -1 : 0); break;
                    case ScalarOp.MaskLeImm: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a <= ins.Imm0 ? -1 : 0); break;
                    case ScalarOp.MaskGeImm: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(a >= ins.Imm0 ? -1 : 0); break;
                    case ScalarOp.MaskAnd: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) & BitConverter.SingleToInt32Bits(b)); break;
                    case ScalarOp.MaskOr: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) | BitConverter.SingleToInt32Bits(b)); break;
                    case ScalarOp.MaskAndNot: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) & ~BitConverter.SingleToInt32Bits(b)); break;
                    case ScalarOp.MaskNot: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.Int32BitsToSingle(~BitConverter.SingleToInt32Bits(a)); break;
                    case ScalarOp.MaskToFloat: Unsafe.Add(ref rBase, ins.Dst) = BitConverter.SingleToInt32Bits(a) != 0 ? 1f : 0f; break;
                    case ScalarOp.EvalChild:
                    {
                        Shader? child = _children[ins.Aux];
                        ColorF c = child is not null ? child.Sample(a, b) : ColorF.Transparent;
                        Unsafe.Add(ref rBase, ins.Dst) = c.R;
                        Unsafe.Add(ref rBase, ins.Dst + 1) = c.G;
                        Unsafe.Add(ref rBase, ins.Dst + 2) = c.B;
                        Unsafe.Add(ref rBase, ins.Dst + 3) = c.A;
                        break;
                    }
                }
            }
        }

        #endregion
    }
}
