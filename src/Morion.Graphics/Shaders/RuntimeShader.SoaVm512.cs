using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Shaders;

public sealed partial class RuntimeShader
{
    internal sealed partial class SkslBytecodeRunner
    {
        private bool ExecuteRowSoa512(int y, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit;
            Vector512<float>[]? pooledRegs = usePool ? ArrayPool<Vector512<float>>.Shared.Rent(n * 4) : null;
            byte[]? pooledArity = usePool ? ArrayPool<byte>.Shared.Rent(n) : null;

            try
            {
                Span<Vector512<float>> rx = usePool ? pooledRegs.AsSpan(0, n) : stackalloc Vector512<float>[n];
                Span<Vector512<float>> ry = usePool ? pooledRegs.AsSpan(n, n) : stackalloc Vector512<float>[n];
                Span<Vector512<float>> rz = usePool ? pooledRegs.AsSpan(n * 2, n) : stackalloc Vector512<float>[n];
                Span<Vector512<float>> rw = usePool ? pooledRegs.AsSpan(n * 3, n) : stackalloc Vector512<float>[n];
                Span<byte> ar = usePool ? pooledArity.AsSpan(0, n) : stackalloc byte[n];
                Span<Vector4> scalarRegs = stackalloc Vector4[n];
                Span<byte> scalarAr = stackalloc byte[n];

                Vector512<float> lanes = Vector512.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 11f, 12f, 13f, 14f, 15f);
                float sy = offsetY + y + 0.5f;
                Vector512<float> vSy = Vector512.Create(sy);
                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                int row = y * width * 4;
                ref byte dstBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), row);

                bool rowAlpha = false;
                int x = 0;
                int batchesTried = 0;
                int batchesDiverged = 0;

                for (; x + 16 <= width; x += 16)
                {
                    if (batchesTried >= 4 && batchesDiverged > 2) break;

                    Vector512<float> sx = Vector512.Create(offsetX + x + 0.5f) + lanes;
                    Vector512<float> lx, ly;
                    if (hasInv)
                    {
                        lx = Avx512F.FusedMultiplyAdd(Vector512.Create(inv.M11), sx, Avx512F.FusedMultiplyAdd(Vector512.Create(inv.M21), vSy, Vector512.Create(inv.Tx)));
                        ly = Avx512F.FusedMultiplyAdd(Vector512.Create(inv.M12), sx, Avx512F.FusedMultiplyAdd(Vector512.Create(inv.M22), vSy, Vector512.Create(inv.Ty)));
                    }
                    else
                    {
                        lx = sx;
                        ly = vSy;
                    }

                    batchesTried++;
                    if (ExecuteBatch512(lx, ly, rx, ry, rz, rw, ar, out Vector512<float> outR, out Vector512<float> outG, out Vector512<float> outB, out Vector512<float> outA))
                    {
                        Vector512<float> v0 = Vector512<float>.Zero, v1 = Vector512<float>.One, v255 = Vector512.Create(255f);
                        Vector512<int> rI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(outR, v0), v1) * v255);
                        Vector512<int> gI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(outG, v0), v1) * v255);
                        Vector512<int> bI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(outB, v0), v1) * v255);
                        Vector512<int> aI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(outA, v0), v1) * v255);
                        Vector512<int> packed = Avx512F.Or(Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)), Avx512F.Or(Avx512F.ShiftLeftLogical(bI, 16), Avx512F.ShiftLeftLogical(aI, 24)));
                        packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstBase, x << 2));
                        if (aI != Vector512.Create(255)) rowAlpha = true;
                    }
                    else
                    {
                        batchesDiverged++;
                        for (int k = 0; k < 16; k++)
                        {
                            if (ExecuteScalarPixelToRow(x + k, sy, offsetX, hasInv, in inv, scalarRegs, scalarAr, rgba, row))
                                rowAlpha = true;
                        }
                    }
                }

                for (; x < width; x++)
                {
                    if (ExecuteScalarPixelToRow(x, sy, offsetX, hasInv, in inv, scalarRegs, scalarAr, rgba, row))
                        rowAlpha = true;
                }

                return rowAlpha;
            }
            finally
            {
                if (pooledRegs is not null) ArrayPool<Vector512<float>>.Shared.Return(pooledRegs);
                if (pooledArity is not null) ArrayPool<byte>.Shared.Return(pooledArity);
            }
        }

        private bool ExecuteBatch512(
            Vector512<float> lx, Vector512<float> ly,
            Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw,
            Span<byte> ar,
            out Vector512<float> outR, out Vector512<float> outG, out Vector512<float> outB, out Vector512<float> outA)
        {
            outR = outG = outB = outA = Vector512<float>.Zero;
            int initLen = _initVals.Length;
            for (int i = 1; i < initLen; i++)
            {
                Vector4 iv = _initVals[i];
                rx[i] = Vector512.Create(iv.X); ry[i] = Vector512.Create(iv.Y); rz[i] = Vector512.Create(iv.Z); rw[i] = Vector512.Create(iv.W);
                ar[i] = _initArities[i];
            }
            rx[0] = lx; ry[0] = ly; rz[0] = Vector512<float>.Zero; rw[0] = Vector512<float>.Zero; ar[0] = 2;

            Vector512<float> vZero = Vector512<float>.Zero, vOne = Vector512<float>.One, vHalf = Vector512.Create(0.5f);
            Vector512<float> vEps = Vector512.Create(1e-6f), vDivEps = Vector512.Create(1e-7f);
            Vector512<float> vAbsMask = Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));

            BcInstr[] code = _code;
            int pc = 0;
            while ((uint)pc < (uint)code.Length)
            {
                ref readonly BcInstr ins = ref code[pc];
                switch (ins.Op)
                {
                    case BcOp.LoadConst:
                    {
                        Vector512<float> v = Vector512.Create(ins.ImmF);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break;
                    }
                    case BcOp.Mov:
                        rx[ins.Dst] = rx[ins.A]; ry[ins.Dst] = ry[ins.A]; rz[ins.Dst] = rz[ins.A]; rw[ins.Dst] = rw[ins.A]; ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Neg:
                        rx[ins.Dst] = -rx[ins.A]; ry[ins.Dst] = -ry[ins.A]; rz[ins.Dst] = -rz[ins.A]; rw[ins.Dst] = -rw[ins.A]; ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Not:
                    {
                        Vector512<float> v = Vector512.ConditionalSelect(Vector512.GreaterThan(rx[ins.A], vHalf), vZero, vOne);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break;
                    }
                    case BcOp.Add:
                        rx[ins.Dst] = rx[ins.A] + rx[ins.B]; ry[ins.Dst] = ry[ins.A] + ry[ins.B]; rz[ins.Dst] = rz[ins.A] + rz[ins.B]; rw[ins.Dst] = rw[ins.A] + rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Sub:
                        rx[ins.Dst] = rx[ins.A] - rx[ins.B]; ry[ins.Dst] = ry[ins.A] - ry[ins.B]; rz[ins.Dst] = rz[ins.A] - rz[ins.B]; rw[ins.Dst] = rw[ins.A] - rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Mul:
                        rx[ins.Dst] = rx[ins.A] * rx[ins.B]; ry[ins.Dst] = ry[ins.A] * ry[ins.B]; rz[ins.Dst] = rz[ins.A] * rz[ins.B]; rw[ins.Dst] = rw[ins.A] * rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Div:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        rx[ins.Dst] = SafeDiv512(rx[ins.A], rx[ins.B], vDivEps, vAbsMask);
                        if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
                        else { ry[ins.Dst] = SafeDiv512(ry[ins.A], ry[ins.B], vDivEps, vAbsMask); rz[ins.Dst] = SafeDiv512(rz[ins.A], rz[ins.B], vDivEps, vAbsMask); rw[ins.Dst] = SafeDiv512(rw[ins.A], rw[ins.B], vDivEps, vAbsMask); }
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Mod:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        rx[ins.Dst] = SafeMod512(rx[ins.A], rx[ins.B], vDivEps, vAbsMask);
                        if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
                        else { ry[ins.Dst] = SafeMod512(ry[ins.A], ry[ins.B], vDivEps, vAbsMask); rz[ins.Dst] = SafeMod512(rz[ins.A], rz[ins.B], vDivEps, vAbsMask); rw[ins.Dst] = SafeMod512(rw[ins.A], rw[ins.B], vDivEps, vAbsMask); }
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Lt: StoreBool512(ins.Dst, Vector512.LessThan(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Gt: StoreBool512(ins.Dst, Vector512.GreaterThan(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Le: StoreBool512(ins.Dst, Vector512.LessThanOrEqual(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Ge: StoreBool512(ins.Dst, Vector512.GreaterThanOrEqual(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Eq:
                    case BcOp.Ne:
                    {
                        byte eqAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector512<float> eq = Vector512.LessThan(Vector512.BitwiseAnd(rx[ins.A] - rx[ins.B], vAbsMask), vEps);
                        if (eqAr >= 2) eq = Vector512.BitwiseAnd(eq, Vector512.LessThan(Vector512.BitwiseAnd(ry[ins.A] - ry[ins.B], vAbsMask), vEps));
                        if (eqAr >= 3) eq = Vector512.BitwiseAnd(eq, Vector512.LessThan(Vector512.BitwiseAnd(rz[ins.A] - rz[ins.B], vAbsMask), vEps));
                        if (eqAr >= 4) eq = Vector512.BitwiseAnd(eq, Vector512.LessThan(Vector512.BitwiseAnd(rw[ins.A] - rw[ins.B], vAbsMask), vEps));
                        Vector512<float> v = ins.Op == BcOp.Eq
                            ? Vector512.BitwiseAnd(eq, vOne)
                            : Vector512.ConditionalSelect(eq, vZero, vOne);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Swizzle:
                    {
                        byte len = ins.Aux; int lanes = ins.Imm;
                        Vector512<float> vx = rx[ins.A], vy = ry[ins.A], vz = rz[ins.A], vw = rw[ins.A];
                        Vector512<float> s0 = Pick512(vx, vy, vz, vw, lanes & 3);
                        if (len == 1) rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = s0;
                        else if (len == 2) { rx[ins.Dst] = s0; ry[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = rw[ins.Dst] = vZero; }
                        else if (len == 3) { rx[ins.Dst] = s0; ry[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 4) & 3); rw[ins.Dst] = vOne; }
                        else { rx[ins.Dst] = s0; ry[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 4) & 3); rw[ins.Dst] = Pick512(vx, vy, vz, vw, (lanes >> 6) & 3); }
                        ar[ins.Dst] = len; pc++; break;
                    }
                    case BcOp.ConstructVec: ExecConstructVec512(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.ConstructVec4: ExecConstructVec4_512(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Sin:
                    {
                        byte aAr = ar[ins.A];
                        Vector512<float> sx = SkslSimdMath.Sin512(rx[ins.A]); rx[ins.Dst] = sx;
                        if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = sx;
                        else
                        {
                            ry[ins.Dst] = SkslSimdMath.Sin512(ry[ins.A]);
                            rz[ins.Dst] = aAr >= 3 ? SkslSimdMath.Sin512(rz[ins.A]) : vZero;
                            rw[ins.Dst] = aAr >= 4 ? SkslSimdMath.Sin512(rw[ins.A]) : vZero;
                        }
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Cos:
                    {
                        byte aAr = ar[ins.A];
                        Vector512<float> cx = SkslSimdMath.Cos512(rx[ins.A]); rx[ins.Dst] = cx;
                        if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = cx;
                        else
                        {
                            ry[ins.Dst] = SkslSimdMath.Cos512(ry[ins.A]);
                            rz[ins.Dst] = aAr >= 3 ? SkslSimdMath.Cos512(rz[ins.A]) : vZero;
                            rw[ins.Dst] = aAr >= 4 ? SkslSimdMath.Cos512(rw[ins.A]) : vZero;
                        }
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Tan: case BcOp.Atan1: case BcOp.Sqrt: case BcOp.Floor: case BcOp.Ceil: case BcOp.Fract: case BcOp.Exp: case BcOp.Log:
                        ExecUnaryMath512(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Abs:
                        rx[ins.Dst] = Vector512.BitwiseAnd(rx[ins.A], vAbsMask); ry[ins.Dst] = Vector512.BitwiseAnd(ry[ins.A], vAbsMask);
                        rz[ins.Dst] = Vector512.BitwiseAnd(rz[ins.A], vAbsMask); rw[ins.Dst] = Vector512.BitwiseAnd(rw[ins.A], vAbsMask);
                        ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Atan2: case BcOp.Pow: case BcOp.GlslMod: case BcOp.Step:
                        ExecBinaryMath512(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Min:
                        rx[ins.Dst] = Avx512F.Min(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Avx512F.Min(ry[ins.A], ry[ins.B]);
                        rz[ins.Dst] = Avx512F.Min(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Avx512F.Min(rw[ins.A], rw[ins.B]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Max:
                        rx[ins.Dst] = Avx512F.Max(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Avx512F.Max(ry[ins.A], ry[ins.B]);
                        rz[ins.Dst] = Avx512F.Max(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Avx512F.Max(rw[ins.A], rw[ins.B]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Clamp:
                        rx[ins.Dst] = Avx512F.Min(rx[ins.C], Avx512F.Max(rx[ins.B], rx[ins.A]));
                        ry[ins.Dst] = Avx512F.Min(ry[ins.C], Avx512F.Max(ry[ins.B], ry[ins.A]));
                        rz[ins.Dst] = Avx512F.Min(rz[ins.C], Avx512F.Max(rz[ins.B], rz[ins.A]));
                        rw[ins.Dst] = Avx512F.Min(rw[ins.C], Avx512F.Max(rw[ins.B], rw[ins.A]));
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C])); pc++; break;
                    case BcOp.Mix:
                        rx[ins.Dst] = Avx512F.FusedMultiplyAdd(rx[ins.B] - rx[ins.A], rx[ins.C], rx[ins.A]);
                        ry[ins.Dst] = Avx512F.FusedMultiplyAdd(ry[ins.B] - ry[ins.A], ry[ins.C], ry[ins.A]);
                        rz[ins.Dst] = Avx512F.FusedMultiplyAdd(rz[ins.B] - rz[ins.A], rz[ins.C], rz[ins.A]);
                        rw[ins.Dst] = Avx512F.FusedMultiplyAdd(rw[ins.B] - rw[ins.A], rw[ins.C], rw[ins.A]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C])); pc++; break;
                    case BcOp.SmoothStep:
                        ExecSmoothStep512(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Length:
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = VecLength512(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], ar[ins.A], vAbsMask);
                        ar[ins.Dst] = 1; pc++; break;
                    case BcOp.Distance:
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = VecLength512(rx[ins.A] - rx[ins.B], ry[ins.A] - ry[ins.B], rz[ins.A] - rz[ins.B], rw[ins.A] - rw[ins.B], Math.Max(ar[ins.A], ar[ins.B]), vAbsMask);
                        ar[ins.Dst] = 1; pc++; break;
                    case BcOp.Dot:
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = VecDot512(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], Math.Max(ar[ins.A], ar[ins.B]));
                        ar[ins.Dst] = 1; pc++; break;
                    case BcOp.Cross:
                    {
                        Vector512<float> ax = rx[ins.A], ay = ry[ins.A], az = rz[ins.A];
                        Vector512<float> bx = rx[ins.B], by = ry[ins.B], bz = rz[ins.B];
                        rx[ins.Dst] = (ay * bz) - (az * by); ry[ins.Dst] = (az * bx) - (ax * bz); rz[ins.Dst] = (ax * by) - (ay * bx); rw[ins.Dst] = vOne;
                        ar[ins.Dst] = 3; pc++; break;
                    }
                    case BcOp.Normalize:
                    {
                        byte aAr = ar[ins.A];
                        Vector512<float> vx = rx[ins.A], vy = ry[ins.A], vz = rz[ins.A], vw = rw[ins.A];
                        Vector512<float> len = VecLength512(vx, vy, vz, vw, aAr, vAbsMask);
                        Vector512<float> invL = Vector512.ConditionalSelect(Vector512.LessThan(len, vEps), vOne, vOne / Avx512F.Max(len, vEps));
                        rx[ins.Dst] = vx * invL; ry[ins.Dst] = vy * invL; rz[ins.Dst] = vz * invL; rw[ins.Dst] = vw * invL;
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Reflect:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector512<float> ix = rx[ins.A], iy = ry[ins.A], iz = rz[ins.A], iw = rw[ins.A];
                        Vector512<float> nx = rx[ins.B], ny = ry[ins.B], nz = rz[ins.B], nw = rw[ins.B];
                        Vector512<float> d2 = Vector512.Create(2f) * VecDot512(nx, ny, nz, nw, ix, iy, iz, iw, aAr);
                        rx[ins.Dst] = Avx512F.FusedMultiplyAddNegated(d2, nx, ix);
                        ry[ins.Dst] = Avx512F.FusedMultiplyAddNegated(d2, ny, iy);
                        rz[ins.Dst] = Avx512F.FusedMultiplyAddNegated(d2, nz, iz);
                        rw[ins.Dst] = Avx512F.FusedMultiplyAddNegated(d2, nw, iw);
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.EvalChild:
                    {
                        Shader? child = _children[ins.Imm];
                        if (child is null) { rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = vZero; }
                        else
                        {
                            Vector512<float> cx = rx[ins.A], cy = ry[ins.A];
                            Span<float> rB = stackalloc float[16], gB = stackalloc float[16], bB = stackalloc float[16], aB = stackalloc float[16];
                            for (int k = 0; k < 16; k++)
                            {
                                ColorF c = child.Sample(cx.GetElement(k), cy.GetElement(k));
                                rB[k] = c.R; gB[k] = c.G; bB[k] = c.B; aB[k] = c.A;
                            }
                            rx[ins.Dst] = Vector512.Create<float>(rB); ry[ins.Dst] = Vector512.Create<float>(gB);
                            rz[ins.Dst] = Vector512.Create<float>(bB); rw[ins.Dst] = Vector512.Create<float>(aB);
                        }
                        ar[ins.Dst] = 4; pc++; break;
                    }
                    case BcOp.Jump: pc = ins.Imm; break;
                    case BcOp.JumpIfFalse:
                    {
                        uint m = (uint)Vector512.GreaterThan(rx[ins.A], vHalf).ExtractMostSignificantBits();
                        if (m == 0u) pc = ins.Imm;
                        else if (m == 0xFFFFu) pc++;
                        else return false;
                        break;
                    }
                    case BcOp.JumpIfTrue:
                    {
                        uint m = (uint)Vector512.GreaterThan(rx[ins.A], vHalf).ExtractMostSignificantBits();
                        if (m == 0xFFFFu) pc = ins.Imm;
                        else if (m == 0u) pc++;
                        else return false;
                        break;
                    }
                    case BcOp.LoopDecJump:
                    {
                        Vector512<float> rem = rx[ins.A] - vOne;
                        rx[ins.A] = ry[ins.A] = rz[ins.A] = rw[ins.A] = rem;
                        uint m = (uint)Vector512.GreaterThan(rem, vHalf).ExtractMostSignificantBits();
                        if (m == 0xFFFFu) pc = ins.Imm;
                        else if (m == 0u) pc++;
                        else return false;
                        break;
                    }
                    case BcOp.Return:
                        outR = rx[ins.A]; outG = ry[ins.A]; outB = rz[ins.A]; outA = rw[ins.A];
                        return true;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreBool512(byte dst, Vector512<float> cmp, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            Vector512<float> v = Vector512.BitwiseAnd(cmp, Vector512<float>.One);
            rx[dst] = ry[dst] = rz[dst] = rw[dst] = v; ar[dst] = 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> Pick512(Vector512<float> x, Vector512<float> y, Vector512<float> z, Vector512<float> w, int lane) =>
            lane switch { 0 => x, 1 => y, 2 => z, _ => w };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> SafeDiv512(Vector512<float> n, Vector512<float> d, Vector512<float> vEps, Vector512<float> vAbsMask) =>
            Vector512.BitwiseAnd(n / d, Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(d, vAbsMask), vEps));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> SafeMod512(Vector512<float> n, Vector512<float> d, Vector512<float> vEps, Vector512<float> vAbsMask) =>
            Vector512.BitwiseAnd(Avx512F.FusedMultiplyAddNegated(Avx512F.RoundScale(n / d, 0x0B), d, n), Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(d, vAbsMask), vEps));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> VecLength512(Vector512<float> x, Vector512<float> y, Vector512<float> z, Vector512<float> w, byte arity, Vector512<float> vAbsMask) => arity switch
        {
            1 => Vector512.BitwiseAnd(x, vAbsMask),
            2 => Avx512F.Sqrt(Avx512F.FusedMultiplyAdd(y, y, x * x)),
            3 => Avx512F.Sqrt(Avx512F.FusedMultiplyAdd(z, z, Avx512F.FusedMultiplyAdd(y, y, x * x))),
            _ => Avx512F.Sqrt(Avx512F.FusedMultiplyAdd(w, w, Avx512F.FusedMultiplyAdd(z, z, Avx512F.FusedMultiplyAdd(y, y, x * x))))
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> VecDot512(
            Vector512<float> ax, Vector512<float> ay, Vector512<float> az, Vector512<float> aw,
            Vector512<float> bx, Vector512<float> by, Vector512<float> bz, Vector512<float> bw, byte arity) => arity switch
        {
            2 => Avx512F.FusedMultiplyAdd(ay, by, ax * bx),
            3 => Avx512F.FusedMultiplyAdd(az, bz, Avx512F.FusedMultiplyAdd(ay, by, ax * bx)),
            4 => Avx512F.FusedMultiplyAdd(aw, bw, Avx512F.FusedMultiplyAdd(az, bz, Avx512F.FusedMultiplyAdd(ay, by, ax * bx))),
            _ => ax * bx
        };

        private static void ExecUnaryMath512(in BcInstr ins, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            byte aAr = ar[ins.A]; rx[ins.Dst] = ApplyUnary512(ins.Op, rx[ins.A]);
            if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
            else { ry[ins.Dst] = ApplyUnary512(ins.Op, ry[ins.A]); rz[ins.Dst] = aAr >= 3 ? ApplyUnary512(ins.Op, rz[ins.A]) : Vector512<float>.Zero; rw[ins.Dst] = aAr >= 4 ? ApplyUnary512(ins.Op, rw[ins.A]) : Vector512<float>.Zero; }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> ApplyUnary512(BcOp op, Vector512<float> x)
        {
            switch (op)
            {
                case BcOp.Sqrt: return Avx512F.Sqrt(Avx512F.Max(Vector512<float>.Zero, x));
                case BcOp.Floor: return Avx512F.RoundScale(x, 0x09);
                case BcOp.Ceil: return Avx512F.RoundScale(x, 0x0A);
                case BcOp.Fract: return x - Avx512F.RoundScale(x, 0x09);
                case BcOp.Exp: return SkslSimdMath.Exp512(x);
                case BcOp.Log: return SkslSimdMath.Log512(x);
                case BcOp.Tan: SkslSimdMath.SinCos512(x, out Vector512<float> s, out Vector512<float> c); return s / c;
                default:
                    Span<float> buf = stackalloc float[16];
                    for (int k = 0; k < 16; k++) buf[k] = MathF.Atan(x.GetElement(k));
                    return Vector512.Create<float>(buf);
            }
        }

        private static void ExecBinaryMath512(in BcInstr ins, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            byte aAr = Math.Max(ar[ins.A], ar[ins.B]); rx[ins.Dst] = ApplyBinary512(ins.Op, rx[ins.A], rx[ins.B]);
            if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
            else { ry[ins.Dst] = ApplyBinary512(ins.Op, ry[ins.A], ry[ins.B]); rz[ins.Dst] = aAr >= 3 ? ApplyBinary512(ins.Op, rz[ins.A], rz[ins.B]) : Vector512<float>.Zero; rw[ins.Dst] = aAr >= 4 ? ApplyBinary512(ins.Op, rw[ins.A], rw[ins.B]) : Vector512<float>.Zero; }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> ApplyBinary512(BcOp op, Vector512<float> a, Vector512<float> b)
        {
            switch (op)
            {
                case BcOp.Pow: return SkslSimdMath.Pow512(a, b);
                case BcOp.GlslMod:
                    return Vector512.BitwiseAnd(
                        Avx512F.FusedMultiplyAddNegated(b, Avx512F.RoundScale(a / b, 0x09), a),
                        Vector512.GreaterThanOrEqual(Vector512.BitwiseAnd(b, Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu))), Vector512.Create(1e-6f)));
                case BcOp.Step: return Vector512.ConditionalSelect(Vector512.LessThan(b, a), Vector512<float>.Zero, Vector512<float>.One);
                default:
                    Span<float> buf = stackalloc float[16];
                    for (int k = 0; k < 16; k++) buf[k] = MathF.Atan2(a.GetElement(k), b.GetElement(k));
                    return Vector512.Create<float>(buf);
            }
        }

        private static void ExecSmoothStep512(in BcInstr ins, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            byte aAr = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C]));
            rx[ins.Dst] = SmoothStep512(rx[ins.A], rx[ins.B], rx[ins.C]);
            if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
            else { ry[ins.Dst] = SmoothStep512(ry[ins.A], ry[ins.B], ry[ins.C]); rz[ins.Dst] = aAr >= 3 ? SmoothStep512(rz[ins.A], rz[ins.B], rz[ins.C]) : Vector512<float>.Zero; rw[ins.Dst] = aAr >= 4 ? SmoothStep512(rw[ins.A], rw[ins.B], rw[ins.C]) : Vector512<float>.Zero; }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> SmoothStep512(Vector512<float> e0, Vector512<float> e1, Vector512<float> v)
        {
            Vector512<float> diff = e1 - e0;
            Vector512<float> neg = Vector512.LessThan(diff, Vector512<float>.Zero);
            Vector512<float> absDiff = Avx512F.Max(Vector512.Create(1e-12f), Vector512.ConditionalSelect(neg, -diff, diff));
            Vector512<float> denom = Vector512.ConditionalSelect(neg, -absDiff, absDiff);
            Vector512<float> t = Avx512F.Min(Vector512<float>.One, Avx512F.Max(Vector512<float>.Zero, (v - e0) / denom));
            return t * t * Avx512F.FusedMultiplyAddNegated(Vector512.Create(2f), t, Vector512.Create(3f));
        }

        private static void ExecConstructVec512(in BcInstr ins, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            int dim = ins.Aux; int argc = ins.A;
            if (argc == 1 && ar[ins.B] <= 1)
            {
                Vector512<float> s = rx[ins.B];
                rx[ins.Dst] = ry[ins.Dst] = s; rz[ins.Dst] = dim >= 3 ? s : Vector512<float>.Zero; rw[ins.Dst] = dim >= 4 ? s : (dim == 3 ? Vector512<float>.One : Vector512<float>.Zero);
                ar[ins.Dst] = (byte)dim; return;
            }
            Vector512<float> c0 = Vector512<float>.Zero, c1 = c0, c2 = c0, c3 = dim == 3 ? Vector512<float>.One : c0;
            int idx = 0;
            UnpackArg512(rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], ar[ins.B], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (argc >= 2 && idx < dim) UnpackArg512(rx[ins.C], ry[ins.C], rz[ins.C], rw[ins.C], ar[ins.C], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (argc >= 3 && idx < dim) { byte r3 = (byte)ins.Imm; UnpackArg512(rx[r3], ry[r3], rz[r3], rw[r3], ar[r3], dim, ref c0, ref c1, ref c2, ref c3, ref idx); }
            rx[ins.Dst] = c0; ry[ins.Dst] = c1; rz[ins.Dst] = c2; rw[ins.Dst] = c3; ar[ins.Dst] = (byte)dim;
        }

        private static void ExecConstructVec4_512(in BcInstr ins, Span<Vector512<float>> rx, Span<Vector512<float>> ry, Span<Vector512<float>> rz, Span<Vector512<float>> rw, Span<byte> ar)
        {
            byte dim = ins.Aux; byte r3 = (byte)ins.Imm;
            if (dim == 4 && ar[ins.A] <= 1 && ar[ins.B] <= 1 && ar[ins.C] <= 1 && ar[r3] <= 1)
            {
                Vector512<float> v0 = rx[ins.A], v1 = rx[ins.B], v2 = rx[ins.C], v3 = rx[r3];
                rx[ins.Dst] = v0; ry[ins.Dst] = v1; rz[ins.Dst] = v2; rw[ins.Dst] = v3; ar[ins.Dst] = 4; return;
            }
            Vector512<float> c0 = Vector512<float>.Zero, c1 = c0, c2 = c0, c3 = dim == 3 ? Vector512<float>.One : c0;
            int idx = 0;
            UnpackArg512(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], ar[ins.A], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg512(rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], ar[ins.B], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg512(rx[ins.C], ry[ins.C], rz[ins.C], rw[ins.C], ar[ins.C], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg512(rx[r3], ry[r3], rz[r3], rw[r3], ar[r3], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            rx[ins.Dst] = c0; ry[ins.Dst] = c1; rz[ins.Dst] = c2; rw[ins.Dst] = c3; ar[ins.Dst] = dim;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UnpackArg512(Vector512<float> x, Vector512<float> y, Vector512<float> z, Vector512<float> w, byte arity, int dim, ref Vector512<float> c0, ref Vector512<float> c1, ref Vector512<float> c2, ref Vector512<float> c3, ref int idx)
        {
            if (idx < dim) { if (idx == 0) c0 = x; else if (idx == 1) c1 = x; else if (idx == 2) c2 = x; else c3 = x; idx++; }
            if (arity >= 2 && idx < dim) { if (idx == 0) c0 = y; else if (idx == 1) c1 = y; else if (idx == 2) c2 = y; else c3 = y; idx++; }
            if (arity >= 3 && idx < dim) { if (idx == 0) c0 = z; else if (idx == 1) c1 = z; else if (idx == 2) c2 = z; else c3 = z; idx++; }
            if (arity >= 4 && idx < dim) { if (idx == 0) c0 = w; else if (idx == 1) c1 = w; else if (idx == 2) c2 = w; else c3 = w; idx++; }
        }

        #region 4-wide Vector128 (ARM64 AdvSimd / SSE2 fallback)

        private bool ExecuteRowSoa128(int y, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit;
            Vector128<float>[]? pooledRegs = usePool ? ArrayPool<Vector128<float>>.Shared.Rent(n * 4) : null;
            byte[]? pooledArity = usePool ? ArrayPool<byte>.Shared.Rent(n) : null;

            try
            {
                Span<Vector128<float>> rx = usePool ? pooledRegs.AsSpan(0, n) : stackalloc Vector128<float>[n];
                Span<Vector128<float>> ry = usePool ? pooledRegs.AsSpan(n, n) : stackalloc Vector128<float>[n];
                Span<Vector128<float>> rz = usePool ? pooledRegs.AsSpan(n * 2, n) : stackalloc Vector128<float>[n];
                Span<Vector128<float>> rw = usePool ? pooledRegs.AsSpan(n * 3, n) : stackalloc Vector128<float>[n];
                Span<byte> ar = usePool ? pooledArity.AsSpan(0, n) : stackalloc byte[n];
                Span<Vector4> scalarRegs = stackalloc Vector4[n];
                Span<byte> scalarAr = stackalloc byte[n];

                Vector128<float> lanes = Vector128.Create(0f, 1f, 2f, 3f);
                float sy = offsetY + y + 0.5f;
                Vector128<float> vSy = Vector128.Create(sy);
                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                int row = y * width * 4;
                ref byte dstBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), row);

                bool rowAlpha = false;
                int x = 0;
                int batchesTried = 0, batchesDiverged = 0;

                for (; x + 4 <= width; x += 4)
                {
                    if (batchesTried >= 4 && batchesDiverged > 2) break;
                    Vector128<float> sx = Vector128.Create(offsetX + x + 0.5f) + lanes;
                    Vector128<float> lx = hasInv ? SkslSimdMath.Fma128(Vector128.Create(inv.M11), sx, SkslSimdMath.Fma128(Vector128.Create(inv.M21), vSy, Vector128.Create(inv.Tx))) : sx;
                    Vector128<float> ly = hasInv ? SkslSimdMath.Fma128(Vector128.Create(inv.M12), sx, SkslSimdMath.Fma128(Vector128.Create(inv.M22), vSy, Vector128.Create(inv.Ty))) : vSy;

                    batchesTried++;
                    if (ExecuteBatch128(lx, ly, rx, ry, rz, rw, ar, out Vector128<float> outR, out Vector128<float> outG, out Vector128<float> outB, out Vector128<float> outA))
                    {
                        Vector128<float> v0 = Vector128<float>.Zero, v1 = Vector128<float>.One, v255 = Vector128.Create(255f);
                        Vector128<float> rf = Vector128.Min(v1, Vector128.Max(v0, outR)) * v255;
                        Vector128<float> gf = Vector128.Min(v1, Vector128.Max(v0, outG)) * v255;
                        Vector128<float> bf = Vector128.Min(v1, Vector128.Max(v0, outB)) * v255;
                        Vector128<float> af = Vector128.Min(v1, Vector128.Max(v0, outA)) * v255;
                        Vector128<int> rI = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(rf)) : (Sse2.IsSupported ? Sse2.ConvertToVector128Int32(rf) : Vector128.ConvertToInt32(SkslSimdMath.Round128(rf)));
                        Vector128<int> gI = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(gf)) : (Sse2.IsSupported ? Sse2.ConvertToVector128Int32(gf) : Vector128.ConvertToInt32(SkslSimdMath.Round128(gf)));
                        Vector128<int> bI = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(bf)) : (Sse2.IsSupported ? Sse2.ConvertToVector128Int32(bf) : Vector128.ConvertToInt32(SkslSimdMath.Round128(bf)));
                        Vector128<int> aI = AdvSimd.IsSupported ? AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(af)) : (Sse2.IsSupported ? Sse2.ConvertToVector128Int32(af) : Vector128.ConvertToInt32(SkslSimdMath.Round128(af)));
                        Vector128<int> packed = rI | Vector128.ShiftLeft(gI, 8) | Vector128.ShiftLeft(bI, 16) | Vector128.ShiftLeft(aI, 24);
                        packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstBase, x << 2));
                        if (aI != Vector128.Create(255)) rowAlpha = true;
                    }
                    else
                    {
                        batchesDiverged++;
                        for (int k = 0; k < 4; k++)
                            if (ExecuteScalarPixelToRow(x + k, sy, offsetX, hasInv, in inv, scalarRegs, scalarAr, rgba, row)) rowAlpha = true;
                    }
                }
                for (; x < width; x++)
                    if (ExecuteScalarPixelToRow(x, sy, offsetX, hasInv, in inv, scalarRegs, scalarAr, rgba, row)) rowAlpha = true;
                return rowAlpha;
            }
            finally
            {
                if (pooledRegs is not null) ArrayPool<Vector128<float>>.Shared.Return(pooledRegs);
                if (pooledArity is not null) ArrayPool<byte>.Shared.Return(pooledArity);
            }
        }

        private bool ExecuteBatch128(
            Vector128<float> lx, Vector128<float> ly,
            Span<Vector128<float>> rx, Span<Vector128<float>> ry, Span<Vector128<float>> rz, Span<Vector128<float>> rw,
            Span<byte> ar,
            out Vector128<float> outR, out Vector128<float> outG, out Vector128<float> outB, out Vector128<float> outA)
        {
            outR = outG = outB = outA = Vector128<float>.Zero;
            int initLen = _initVals.Length;
            for (int i = 1; i < initLen; i++)
            {
                Vector4 iv = _initVals[i];
                rx[i] = Vector128.Create(iv.X); ry[i] = Vector128.Create(iv.Y); rz[i] = Vector128.Create(iv.Z); rw[i] = Vector128.Create(iv.W);
                ar[i] = _initArities[i];
            }
            rx[0] = lx; ry[0] = ly; rz[0] = Vector128<float>.Zero; rw[0] = Vector128<float>.Zero; ar[0] = 2;

            Vector128<float> vZero = Vector128<float>.Zero, vOne = Vector128<float>.One, vHalf = Vector128.Create(0.5f);
            Vector128<float> vEps = Vector128.Create(1e-6f), vDivEps = Vector128.Create(1e-7f);
            Vector128<float> vAbsMask = Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));

            BcInstr[] code = _code;
            int pc = 0;
            while ((uint)pc < (uint)code.Length)
            {
                ref readonly BcInstr ins = ref code[pc];
                switch (ins.Op)
                {
                    case BcOp.LoadConst:
                    {
                        Vector128<float> v = Vector128.Create(ins.ImmF);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break;
                    }
                    case BcOp.Mov:
                        rx[ins.Dst] = rx[ins.A]; ry[ins.Dst] = ry[ins.A]; rz[ins.Dst] = rz[ins.A]; rw[ins.Dst] = rw[ins.A]; ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Neg:
                        rx[ins.Dst] = -rx[ins.A]; ry[ins.Dst] = -ry[ins.A]; rz[ins.Dst] = -rz[ins.A]; rw[ins.Dst] = -rw[ins.A]; ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Not:
                    {
                        Vector128<float> v = Vector128.ConditionalSelect(Vector128.GreaterThan(rx[ins.A], vHalf), vZero, vOne);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break;
                    }
                    case BcOp.Add:
                        rx[ins.Dst] = rx[ins.A] + rx[ins.B]; ry[ins.Dst] = ry[ins.A] + ry[ins.B]; rz[ins.Dst] = rz[ins.A] + rz[ins.B]; rw[ins.Dst] = rw[ins.A] + rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Sub:
                        rx[ins.Dst] = rx[ins.A] - rx[ins.B]; ry[ins.Dst] = ry[ins.A] - ry[ins.B]; rz[ins.Dst] = rz[ins.A] - rz[ins.B]; rw[ins.Dst] = rw[ins.A] - rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Mul:
                        rx[ins.Dst] = rx[ins.A] * rx[ins.B]; ry[ins.Dst] = ry[ins.A] * ry[ins.B]; rz[ins.Dst] = rz[ins.A] * rz[ins.B]; rw[ins.Dst] = rw[ins.A] * rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Div:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        rx[ins.Dst] = Vector128.BitwiseAnd(rx[ins.A] / rx[ins.B], Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(rx[ins.B], vAbsMask), vDivEps));
                        if (aAr <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst];
                        else
                        {
                            ry[ins.Dst] = Vector128.BitwiseAnd(ry[ins.A] / ry[ins.B], Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(ry[ins.B], vAbsMask), vDivEps));
                            rz[ins.Dst] = Vector128.BitwiseAnd(rz[ins.A] / rz[ins.B], Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(rz[ins.B], vAbsMask), vDivEps));
                            rw[ins.Dst] = Vector128.BitwiseAnd(rw[ins.A] / rw[ins.B], Vector128.GreaterThanOrEqual(Vector128.BitwiseAnd(rw[ins.B], vAbsMask), vDivEps));
                        }
                        ar[ins.Dst] = aAr; pc++; break;
                    }
                    case BcOp.Lt: { Vector128<float> v = Vector128.BitwiseAnd(Vector128.LessThan(rx[ins.A], rx[ins.B]), vOne); rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break; }
                    case BcOp.Gt: { Vector128<float> v = Vector128.BitwiseAnd(Vector128.GreaterThan(rx[ins.A], rx[ins.B]), vOne); rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break; }
                    case BcOp.Le: { Vector128<float> v = Vector128.BitwiseAnd(Vector128.LessThanOrEqual(rx[ins.A], rx[ins.B]), vOne); rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break; }
                    case BcOp.Ge: { Vector128<float> v = Vector128.BitwiseAnd(Vector128.GreaterThanOrEqual(rx[ins.A], rx[ins.B]), vOne); rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v; ar[ins.Dst] = 1; pc++; break; }
                    case BcOp.Eq:
                    case BcOp.Ne:
                    {
                        byte eqAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector128<float> eq = Vector128.LessThan(Vector128.BitwiseAnd(rx[ins.A] - rx[ins.B], vAbsMask), vEps);
                        if (eqAr >= 2) eq = Vector128.BitwiseAnd(eq, Vector128.LessThan(Vector128.BitwiseAnd(ry[ins.A] - ry[ins.B], vAbsMask), vEps));
                        if (eqAr >= 3) eq = Vector128.BitwiseAnd(eq, Vector128.LessThan(Vector128.BitwiseAnd(rz[ins.A] - rz[ins.B], vAbsMask), vEps));
                        if (eqAr >= 4) eq = Vector128.BitwiseAnd(eq, Vector128.LessThan(Vector128.BitwiseAnd(rw[ins.A] - rw[ins.B], vAbsMask), vEps));
                        Vector128<float> v = ins.Op == BcOp.Eq
                            ? Vector128.BitwiseAnd(eq, vOne)
                            : Vector128.ConditionalSelect(eq, vZero, vOne);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Swizzle:
                    {
                        byte len = ins.Aux; int lanes = ins.Imm;
                        Vector128<float> vx = rx[ins.A], vy = ry[ins.A], vz = rz[ins.A], vw = rw[ins.A];
                        Vector128<float> s0 = (lanes & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw };
                        if (len == 1) rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = s0;
                        else if (len == 2) { rx[ins.Dst] = s0; ry[ins.Dst] = ((lanes >> 2) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; rz[ins.Dst] = rw[ins.Dst] = vZero; }
                        else if (len == 3) { rx[ins.Dst] = s0; ry[ins.Dst] = ((lanes >> 2) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; rz[ins.Dst] = ((lanes >> 4) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; rw[ins.Dst] = vOne; }
                        else { rx[ins.Dst] = s0; ry[ins.Dst] = ((lanes >> 2) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; rz[ins.Dst] = ((lanes >> 4) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; rw[ins.Dst] = ((lanes >> 6) & 3) switch { 0 => vx, 1 => vy, 2 => vz, _ => vw }; }
                        ar[ins.Dst] = len; pc++; break;
                    }
                    case BcOp.ConstructVec4 when ins.Aux == 4 && ar[ins.A] <= 1 && ar[ins.B] <= 1 && ar[ins.C] <= 1 && ar[(byte)ins.Imm] <= 1:
                    {
                        Vector128<float> v0 = rx[ins.A], v1 = rx[ins.B], v2 = rx[ins.C], v3 = rx[(byte)ins.Imm];
                        rx[ins.Dst] = v0; ry[ins.Dst] = v1; rz[ins.Dst] = v2; rw[ins.Dst] = v3; ar[ins.Dst] = 4; pc++; break;
                    }
                    case BcOp.Sin:
                    {
                        Vector128<float> s128 = SkslSimdMath.Sin128(rx[ins.A]); rx[ins.Dst] = s128;
                        if (ar[ins.A] <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = s128;
                        else { ry[ins.Dst] = SkslSimdMath.Sin128(ry[ins.A]); rz[ins.Dst] = ar[ins.A] >= 3 ? SkslSimdMath.Sin128(rz[ins.A]) : vZero; rw[ins.Dst] = ar[ins.A] >= 4 ? SkslSimdMath.Sin128(rw[ins.A]) : vZero; }
                        ar[ins.Dst] = ar[ins.A]; pc++; break;
                    }
                    case BcOp.Cos:
                    {
                        Vector128<float> c128 = SkslSimdMath.Cos128(rx[ins.A]); rx[ins.Dst] = c128;
                        if (ar[ins.A] <= 1) ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = c128;
                        else { ry[ins.Dst] = SkslSimdMath.Cos128(ry[ins.A]); rz[ins.Dst] = ar[ins.A] >= 3 ? SkslSimdMath.Cos128(rz[ins.A]) : vZero; rw[ins.Dst] = ar[ins.A] >= 4 ? SkslSimdMath.Cos128(rw[ins.A]) : vZero; }
                        ar[ins.Dst] = ar[ins.A]; pc++; break;
                    }
                    case BcOp.Abs:
                        rx[ins.Dst] = Vector128.BitwiseAnd(rx[ins.A], vAbsMask); ry[ins.Dst] = Vector128.BitwiseAnd(ry[ins.A], vAbsMask); rz[ins.Dst] = Vector128.BitwiseAnd(rz[ins.A], vAbsMask); rw[ins.Dst] = Vector128.BitwiseAnd(rw[ins.A], vAbsMask); ar[ins.Dst] = ar[ins.A]; pc++; break;
                    case BcOp.Min:
                        rx[ins.Dst] = Vector128.Min(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Vector128.Min(ry[ins.A], ry[ins.B]); rz[ins.Dst] = Vector128.Min(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Vector128.Min(rw[ins.A], rw[ins.B]); ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Max:
                        rx[ins.Dst] = Vector128.Max(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Vector128.Max(ry[ins.A], ry[ins.B]); rz[ins.Dst] = Vector128.Max(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Vector128.Max(rw[ins.A], rw[ins.B]); ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]); pc++; break;
                    case BcOp.Clamp:
                        rx[ins.Dst] = Vector128.Min(rx[ins.C], Vector128.Max(rx[ins.B], rx[ins.A])); ry[ins.Dst] = Vector128.Min(ry[ins.C], Vector128.Max(ry[ins.B], ry[ins.A]));
                        rz[ins.Dst] = Vector128.Min(rz[ins.C], Vector128.Max(rz[ins.B], rz[ins.A])); rw[ins.Dst] = Vector128.Min(rw[ins.C], Vector128.Max(rw[ins.B], rw[ins.A]));
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C])); pc++; break;
                    case BcOp.Mix:
                        rx[ins.Dst] = SkslSimdMath.Fma128(rx[ins.B] - rx[ins.A], rx[ins.C], rx[ins.A]); ry[ins.Dst] = SkslSimdMath.Fma128(ry[ins.B] - ry[ins.A], ry[ins.C], ry[ins.A]);
                        rz[ins.Dst] = SkslSimdMath.Fma128(rz[ins.B] - rz[ins.A], rz[ins.C], rz[ins.A]); rw[ins.Dst] = SkslSimdMath.Fma128(rw[ins.B] - rw[ins.A], rw[ins.C], rw[ins.A]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C])); pc++; break;
                    case BcOp.Jump: pc = ins.Imm; break;
                    case BcOp.JumpIfFalse:
                    {
                        uint m = Vector128.GreaterThan(rx[ins.A], vHalf).ExtractMostSignificantBits();
                        if (m == 0u) pc = ins.Imm; else if (m == 0xFu) pc++; else return false;
                        break;
                    }
                    case BcOp.JumpIfTrue:
                    {
                        uint m = Vector128.GreaterThan(rx[ins.A], vHalf).ExtractMostSignificantBits();
                        if (m == 0xFu) pc = ins.Imm; else if (m == 0u) pc++; else return false;
                        break;
                    }
                    case BcOp.LoopDecJump:
                    {
                        Vector128<float> rem = rx[ins.A] - vOne; rx[ins.A] = ry[ins.A] = rz[ins.A] = rw[ins.A] = rem;
                        uint m = Vector128.GreaterThan(rem, vHalf).ExtractMostSignificantBits();
                        if (m == 0xFu) pc = ins.Imm; else if (m == 0u) pc++; else return false;
                        break;
                    }
                    case BcOp.Return:
                        outR = rx[ins.A]; outG = ry[ins.A]; outB = rz[ins.A]; outA = rw[ins.A];
                        return true;
                    default:
                        return false; // Exotic opcodes fall back cleanly to scalar ExecutePixelCore for the 4-pixel batch.
                }
            }
            return true;
        }

        #endregion
    }
}
