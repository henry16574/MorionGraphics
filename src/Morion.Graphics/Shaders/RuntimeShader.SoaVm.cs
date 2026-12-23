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
        private const int StackallocRegLimit = 32;

        private bool TryExecuteRowSoa(
            int y, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba, out bool rowAlpha)
        {
            rowAlpha = false;
            if (Avx512F.IsSupported && BitConverter.IsLittleEndian && width >= 16)
            {
                rowAlpha = ExecuteRowSoa512(y, width, offsetX, offsetY, invMat, rgba);
                return true;
            }
            if (Avx2.IsSupported && Fma.IsSupported && BitConverter.IsLittleEndian && width >= 8)
            {
                rowAlpha = ExecuteRowSoa256(y, width, offsetX, offsetY, invMat, rgba);
                return true;
            }
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 4)
            {
                rowAlpha = ExecuteRowSoa128(y, width, offsetX, offsetY, invMat, rgba);
                return true;
            }
            return false;
        }

        private bool ExecuteRowSoa256(int y, int width, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
        {
            int n = _regCount;
            bool usePool = n > StackallocRegLimit;
            Vector256<float>[]? pooledRegs = usePool ? ArrayPool<Vector256<float>>.Shared.Rent(n * 4) : null;
            byte[]? pooledArity = usePool ? ArrayPool<byte>.Shared.Rent(n) : null;

            try
            {
                Span<Vector256<float>> rx = usePool ? pooledRegs.AsSpan(0, n) : stackalloc Vector256<float>[n];
                Span<Vector256<float>> ry = usePool ? pooledRegs.AsSpan(n, n) : stackalloc Vector256<float>[n];
                Span<Vector256<float>> rz = usePool ? pooledRegs.AsSpan(n * 2, n) : stackalloc Vector256<float>[n];
                Span<Vector256<float>> rw = usePool ? pooledRegs.AsSpan(n * 3, n) : stackalloc Vector256<float>[n];
                Span<byte> ar = usePool ? pooledArity.AsSpan(0, n) : stackalloc byte[n];
                Span<Vector4> scalarRegs = stackalloc Vector4[n];
                Span<byte> scalarAr = stackalloc byte[n];

                Vector256<float> lanes = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
                float sy = offsetY + y + 0.5f;
                Vector256<float> vSy = Vector256.Create(sy);
                bool hasInv = invMat.HasValue;
                Transform2D inv = invMat.GetValueOrDefault();
                int row = y * width * 4;
                ref byte dstBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rgba), row);

                bool rowAlpha = false;
                int x = 0;
                int batchesTried = 0;
                int batchesDiverged = 0;

                for (; x + 8 <= width; x += 8)
                {
                    if (batchesTried >= 4 && batchesDiverged > 2) break;

                    Vector256<float> sx = Vector256.Create(offsetX + x + 0.5f) + lanes;
                    Vector256<float> lx, ly;
                    if (hasInv)
                    {
                        lx = Fma.MultiplyAdd(Vector256.Create(inv.M11), sx, Fma.MultiplyAdd(Vector256.Create(inv.M21), vSy, Vector256.Create(inv.Tx)));
                        ly = Fma.MultiplyAdd(Vector256.Create(inv.M12), sx, Fma.MultiplyAdd(Vector256.Create(inv.M22), vSy, Vector256.Create(inv.Ty)));
                    }
                    else
                    {
                        lx = sx;
                        ly = vSy;
                    }

                    batchesTried++;
                    if (ExecuteBatch256(lx, ly, rx, ry, rz, rw, ar, out Vector256<float> outR, out Vector256<float> outG, out Vector256<float> outB, out Vector256<float> outA))
                    {
                        Vector256<float> v0 = Vector256<float>.Zero, v1 = Vector256<float>.One, v255 = Vector256.Create(255f);
                        Vector256<int> rI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outR, v0), v1) * v255);
                        Vector256<int> gI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outG, v0), v1) * v255);
                        Vector256<int> bI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outB, v0), v1) * v255);
                        Vector256<int> aI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outA, v0), v1) * v255);
                        Vector256<int> packed = Avx2.Or(Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)), Avx2.Or(Avx2.ShiftLeftLogical(bI, 16), Avx2.ShiftLeftLogical(aI, 24)));
                        packed.AsByte().StoreUnsafe(ref Unsafe.Add(ref dstBase, x << 2));
                        if (Avx2.MoveMask(Avx2.CompareEqual(aI, Vector256.Create(255)).AsByte()) != -1)
                            rowAlpha = true;
                    }
                    else
                    {
                        batchesDiverged++;
                        for (int k = 0; k < 8; k++)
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
                if (pooledRegs is not null) ArrayPool<Vector256<float>>.Shared.Return(pooledRegs);
                if (pooledArity is not null) ArrayPool<byte>.Shared.Return(pooledArity);
            }
        }

        private bool ExecuteBatch256(
            Vector256<float> lx, Vector256<float> ly,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw,
            Span<byte> ar,
            out Vector256<float> outR, out Vector256<float> outG, out Vector256<float> outB, out Vector256<float> outA)
        {
            outR = outG = outB = outA = Vector256<float>.Zero;
            int initLen = _initVals.Length;
            for (int i = 1; i < initLen; i++)
            {
                Vector4 iv = _initVals[i];
                rx[i] = Vector256.Create(iv.X);
                ry[i] = Vector256.Create(iv.Y);
                rz[i] = Vector256.Create(iv.Z);
                rw[i] = Vector256.Create(iv.W);
                ar[i] = _initArities[i];
            }
            rx[0] = lx; ry[0] = ly; rz[0] = Vector256<float>.Zero; rw[0] = Vector256<float>.Zero; ar[0] = 2;

            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vOne = Vector256<float>.One;
            Vector256<float> vHalf = Vector256.Create(0.5f);
            Vector256<float> vEps = Vector256.Create(1e-6f);
            Vector256<float> vDivEps = Vector256.Create(1e-7f);
            Vector256<float> vAbsMask = Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));

            BcInstr[] code = _code;
            int pc = 0;
            while ((uint)pc < (uint)code.Length)
            {
                ref readonly BcInstr ins = ref code[pc];
                switch (ins.Op)
                {
                    case BcOp.LoadConst:
                    {
                        Vector256<float> v = Vector256.Create(ins.ImmF);
                        rx[ins.Dst] = v; ry[ins.Dst] = v; rz[ins.Dst] = v; rw[ins.Dst] = v;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Mov:
                        rx[ins.Dst] = rx[ins.A]; ry[ins.Dst] = ry[ins.A]; rz[ins.Dst] = rz[ins.A]; rw[ins.Dst] = rw[ins.A];
                        ar[ins.Dst] = ar[ins.A];
                        pc++; break;
                    case BcOp.Neg:
                        rx[ins.Dst] = -rx[ins.A]; ry[ins.Dst] = -ry[ins.A]; rz[ins.Dst] = -rz[ins.A]; rw[ins.Dst] = -rw[ins.A];
                        ar[ins.Dst] = ar[ins.A];
                        pc++; break;
                    case BcOp.Not:
                    {
                        Vector256<float> v = Avx.BlendVariable(vOne, vZero, Avx.CompareGreaterThan(rx[ins.A], vHalf));
                        rx[ins.Dst] = v; ry[ins.Dst] = v; rz[ins.Dst] = v; rw[ins.Dst] = v;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Add:
                        rx[ins.Dst] = rx[ins.A] + rx[ins.B]; ry[ins.Dst] = ry[ins.A] + ry[ins.B];
                        rz[ins.Dst] = rz[ins.A] + rz[ins.B]; rw[ins.Dst] = rw[ins.A] + rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]);
                        pc++; break;
                    case BcOp.Sub:
                        rx[ins.Dst] = rx[ins.A] - rx[ins.B]; ry[ins.Dst] = ry[ins.A] - ry[ins.B];
                        rz[ins.Dst] = rz[ins.A] - rz[ins.B]; rw[ins.Dst] = rw[ins.A] - rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]);
                        pc++; break;
                    case BcOp.Mul:
                        rx[ins.Dst] = rx[ins.A] * rx[ins.B]; ry[ins.Dst] = ry[ins.A] * ry[ins.B];
                        rz[ins.Dst] = rz[ins.A] * rz[ins.B]; rw[ins.Dst] = rw[ins.A] * rw[ins.B];
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]);
                        pc++; break;
                    case BcOp.Div:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        rx[ins.Dst] = SafeDiv256(rx[ins.A], rx[ins.B], vDivEps);
                        if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst]; }
                        else
                        {
                            ry[ins.Dst] = SafeDiv256(ry[ins.A], ry[ins.B], vDivEps);
                            rz[ins.Dst] = SafeDiv256(rz[ins.A], rz[ins.B], vDivEps);
                            rw[ins.Dst] = SafeDiv256(rw[ins.A], rw[ins.B], vDivEps);
                        }
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.Mod:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        rx[ins.Dst] = SafeMod256(rx[ins.A], rx[ins.B], vDivEps);
                        if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst]; }
                        else
                        {
                            ry[ins.Dst] = SafeMod256(ry[ins.A], ry[ins.B], vDivEps);
                            rz[ins.Dst] = SafeMod256(rz[ins.A], rz[ins.B], vDivEps);
                            rw[ins.Dst] = SafeMod256(rw[ins.A], rw[ins.B], vDivEps);
                        }
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.Lt: StoreBool256(ins.Dst, Avx.CompareLessThan(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Gt: StoreBool256(ins.Dst, Avx.CompareGreaterThan(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Le: StoreBool256(ins.Dst, Avx.CompareLessThanOrEqual(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Ge: StoreBool256(ins.Dst, Avx.CompareGreaterThanOrEqual(rx[ins.A], rx[ins.B]), rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.Eq:
                    case BcOp.Ne:
                    {
                        byte eqAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector256<float> eq = Avx.CompareLessThan(Avx.And(rx[ins.A] - rx[ins.B], vAbsMask), vEps);
                        if (eqAr >= 2) eq = Avx.And(eq, Avx.CompareLessThan(Avx.And(ry[ins.A] - ry[ins.B], vAbsMask), vEps));
                        if (eqAr >= 3) eq = Avx.And(eq, Avx.CompareLessThan(Avx.And(rz[ins.A] - rz[ins.B], vAbsMask), vEps));
                        if (eqAr >= 4) eq = Avx.And(eq, Avx.CompareLessThan(Avx.And(rw[ins.A] - rw[ins.B], vAbsMask), vEps));
                        Vector256<float> v = ins.Op == BcOp.Eq
                            ? Avx.And(eq, vOne)
                            : Avx.BlendVariable(vOne, vZero, eq);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = v;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }

                    case BcOp.Swizzle:
                    {
                        byte len = ins.Aux; int lanes = ins.Imm;
                        Vector256<float> vx = rx[ins.A], vy = ry[ins.A], vz = rz[ins.A], vw = rw[ins.A];
                        Vector256<float> s0 = Pick256(vx, vy, vz, vw, lanes & 3);
                        if (len == 1) { rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = s0; }
                        else if (len == 2) { rx[ins.Dst] = s0; ry[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = rw[ins.Dst] = vZero; }
                        else if (len == 3) { rx[ins.Dst] = s0; ry[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 4) & 3); rw[ins.Dst] = vOne; }
                        else { rx[ins.Dst] = s0; ry[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 2) & 3); rz[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 4) & 3); rw[ins.Dst] = Pick256(vx, vy, vz, vw, (lanes >> 6) & 3); }
                        ar[ins.Dst] = len;
                        pc++; break;
                    }
                    case BcOp.ConstructVec: ExecConstructVec256(in ins, rx, ry, rz, rw, ar); pc++; break;
                    case BcOp.ConstructVec4: ExecConstructVec4_256(in ins, rx, ry, rz, rw, ar); pc++; break;

                    case BcOp.Sin:
                    {
                        byte aAr = ar[ins.A];
                        Vector256<float> sx = SkslSimdMath.Sin256(rx[ins.A]);
                        rx[ins.Dst] = sx;
                        if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = sx; }
                        else
                        {
                            ry[ins.Dst] = SkslSimdMath.Sin256(ry[ins.A]);
                            rz[ins.Dst] = aAr >= 3 ? SkslSimdMath.Sin256(rz[ins.A]) : vZero;
                            rw[ins.Dst] = aAr >= 4 ? SkslSimdMath.Sin256(rw[ins.A]) : vZero;
                        }
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.Cos:
                    {
                        byte aAr = ar[ins.A];
                        Vector256<float> cx = SkslSimdMath.Cos256(rx[ins.A]);
                        rx[ins.Dst] = cx;
                        if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = cx; }
                        else
                        {
                            ry[ins.Dst] = SkslSimdMath.Cos256(ry[ins.A]);
                            rz[ins.Dst] = aAr >= 3 ? SkslSimdMath.Cos256(rz[ins.A]) : vZero;
                            rw[ins.Dst] = aAr >= 4 ? SkslSimdMath.Cos256(rw[ins.A]) : vZero;
                        }
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.Tan:
                    case BcOp.Atan1:
                    case BcOp.Sqrt:
                    case BcOp.Floor:
                    case BcOp.Ceil:
                    case BcOp.Fract:
                    case BcOp.Exp:
                    case BcOp.Log:
                        ExecUnaryMath256(in ins, rx, ry, rz, rw, ar);
                        pc++; break;
                    case BcOp.Abs:
                        rx[ins.Dst] = Avx.And(rx[ins.A], vAbsMask); ry[ins.Dst] = Avx.And(ry[ins.A], vAbsMask);
                        rz[ins.Dst] = Avx.And(rz[ins.A], vAbsMask); rw[ins.Dst] = Avx.And(rw[ins.A], vAbsMask);
                        ar[ins.Dst] = ar[ins.A];
                        pc++; break;
                    case BcOp.Atan2:
                    case BcOp.Pow:
                    case BcOp.GlslMod:
                    case BcOp.Step:
                        ExecBinaryMath256(in ins, rx, ry, rz, rw, ar);
                        pc++; break;
                    case BcOp.Min:
                        rx[ins.Dst] = Avx.Min(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Avx.Min(ry[ins.A], ry[ins.B]);
                        rz[ins.Dst] = Avx.Min(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Avx.Min(rw[ins.A], rw[ins.B]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]);
                        pc++; break;
                    case BcOp.Max:
                        rx[ins.Dst] = Avx.Max(rx[ins.A], rx[ins.B]); ry[ins.Dst] = Avx.Max(ry[ins.A], ry[ins.B]);
                        rz[ins.Dst] = Avx.Max(rz[ins.A], rz[ins.B]); rw[ins.Dst] = Avx.Max(rw[ins.A], rw[ins.B]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], ar[ins.B]);
                        pc++; break;
                    case BcOp.Clamp:
                        rx[ins.Dst] = Avx.Min(rx[ins.C], Avx.Max(rx[ins.B], rx[ins.A]));
                        ry[ins.Dst] = Avx.Min(ry[ins.C], Avx.Max(ry[ins.B], ry[ins.A]));
                        rz[ins.Dst] = Avx.Min(rz[ins.C], Avx.Max(rz[ins.B], rz[ins.A]));
                        rw[ins.Dst] = Avx.Min(rw[ins.C], Avx.Max(rw[ins.B], rw[ins.A]));
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C]));
                        pc++; break;
                    case BcOp.Mix:
                        rx[ins.Dst] = Fma.MultiplyAdd(rx[ins.B] - rx[ins.A], rx[ins.C], rx[ins.A]);
                        ry[ins.Dst] = Fma.MultiplyAdd(ry[ins.B] - ry[ins.A], ry[ins.C], ry[ins.A]);
                        rz[ins.Dst] = Fma.MultiplyAdd(rz[ins.B] - rz[ins.A], rz[ins.C], rz[ins.A]);
                        rw[ins.Dst] = Fma.MultiplyAdd(rw[ins.B] - rw[ins.A], rw[ins.C], rw[ins.A]);
                        ar[ins.Dst] = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C]));
                        pc++; break;
                    case BcOp.SmoothStep:
                        ExecSmoothStep256(in ins, rx, ry, rz, rw, ar);
                        pc++; break;
                    case BcOp.Length:
                    {
                        Vector256<float> l = VecLength256(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], ar[ins.A]);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = l;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Distance:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector256<float> l = VecLength256(rx[ins.A] - rx[ins.B], ry[ins.A] - ry[ins.B], rz[ins.A] - rz[ins.B], rw[ins.A] - rw[ins.B], aAr);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = l;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Dot:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector256<float> d = VecDot256(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], aAr);
                        rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = d;
                        ar[ins.Dst] = 1;
                        pc++; break;
                    }
                    case BcOp.Cross:
                    {
                        Vector256<float> ax = rx[ins.A], ay = ry[ins.A], az = rz[ins.A];
                        Vector256<float> bx = rx[ins.B], by = ry[ins.B], bz = rz[ins.B];
                        rx[ins.Dst] = (ay * bz) - (az * by);
                        ry[ins.Dst] = (az * bx) - (ax * bz);
                        rz[ins.Dst] = (ax * by) - (ay * bx);
                        rw[ins.Dst] = vOne;
                        ar[ins.Dst] = 3;
                        pc++; break;
                    }
                    case BcOp.Normalize:
                    {
                        byte aAr = ar[ins.A];
                        Vector256<float> vx = rx[ins.A], vy = ry[ins.A], vz = rz[ins.A], vw = rw[ins.A];
                        Vector256<float> len = VecLength256(vx, vy, vz, vw, aAr);
                        Vector256<float> safe = Avx.CompareLessThan(len, vEps);
                        Vector256<float> invL = Avx.BlendVariable(vOne / Avx.Max(len, vEps), vOne, safe);
                        rx[ins.Dst] = vx * invL; ry[ins.Dst] = vy * invL; rz[ins.Dst] = vz * invL; rw[ins.Dst] = vw * invL;
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.Reflect:
                    {
                        byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
                        Vector256<float> ix = rx[ins.A], iy = ry[ins.A], iz = rz[ins.A], iw = rw[ins.A];
                        Vector256<float> nx = rx[ins.B], ny = ry[ins.B], nz = rz[ins.B], nw = rw[ins.B];
                        Vector256<float> d2 = Vector256.Create(2f) * VecDot256(nx, ny, nz, nw, ix, iy, iz, iw, aAr);
                        rx[ins.Dst] = Fma.MultiplyAddNegated(d2, nx, ix);
                        ry[ins.Dst] = Fma.MultiplyAddNegated(d2, ny, iy);
                        rz[ins.Dst] = Fma.MultiplyAddNegated(d2, nz, iz);
                        rw[ins.Dst] = Fma.MultiplyAddNegated(d2, nw, iw);
                        ar[ins.Dst] = aAr;
                        pc++; break;
                    }
                    case BcOp.EvalChild:
                    {
                        Shader? child = _children[ins.Imm];
                        Vector256<float> cx = rx[ins.A], cy = ry[ins.A];
                        if (child is null)
                        {
                            rx[ins.Dst] = ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = vZero;
                        }
                        else
                        {
                            Span<float> rBuf = stackalloc float[8], gBuf = stackalloc float[8], bBuf = stackalloc float[8], aBuf = stackalloc float[8];
                            for (int k = 0; k < 8; k++)
                            {
                                ColorF c = child.Sample(cx.GetElement(k), cy.GetElement(k));
                                rBuf[k] = c.R; gBuf[k] = c.G; bBuf[k] = c.B; aBuf[k] = c.A;
                            }
                            rx[ins.Dst] = Vector256.Create<float>(rBuf);
                            ry[ins.Dst] = Vector256.Create<float>(gBuf);
                            rz[ins.Dst] = Vector256.Create<float>(bBuf);
                            rw[ins.Dst] = Vector256.Create<float>(aBuf);
                        }
                        ar[ins.Dst] = 4;
                        pc++; break;
                    }
                    case BcOp.Jump:
                        pc = ins.Imm;
                        break;
                    case BcOp.JumpIfFalse:
                    {
                        int m = Avx.MoveMask(Avx.CompareGreaterThan(rx[ins.A], vHalf));
                        if (m == 0) pc = ins.Imm;
                        else if (m == 0xFF) pc++;
                        else return false;
                        break;
                    }
                    case BcOp.JumpIfTrue:
                    {
                        int m = Avx.MoveMask(Avx.CompareGreaterThan(rx[ins.A], vHalf));
                        if (m == 0xFF) pc = ins.Imm;
                        else if (m == 0) pc++;
                        else return false;
                        break;
                    }
                    case BcOp.LoopDecJump:
                    {
                        Vector256<float> rem = rx[ins.A] - vOne;
                        rx[ins.A] = ry[ins.A] = rz[ins.A] = rw[ins.A] = rem;
                        int m = Avx.MoveMask(Avx.CompareGreaterThan(rem, vHalf));
                        if (m == 0xFF) pc = ins.Imm;
                        else if (m == 0) pc++;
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
        private static void StoreBool256(
            byte dst, Vector256<float> cmp,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            Vector256<float> v = Avx.And(cmp, Vector256<float>.One);
            rx[dst] = ry[dst] = rz[dst] = rw[dst] = v;
            ar[dst] = 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> Pick256(Vector256<float> x, Vector256<float> y, Vector256<float> z, Vector256<float> w, int lane) =>
            lane switch { 0 => x, 1 => y, 2 => z, _ => w };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> SafeDiv256(Vector256<float> n, Vector256<float> d, Vector256<float> vEps)
        {
            Vector256<float> absD = Avx.And(d, Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)));
            Vector256<float> valid = Avx.CompareGreaterThanOrEqual(absD, vEps);
            return Avx.And(n / d, valid);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> SafeMod256(Vector256<float> n, Vector256<float> d, Vector256<float> vEps)
        {
            Vector256<float> absD = Avx.And(d, Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)));
            Vector256<float> valid = Avx.CompareGreaterThanOrEqual(absD, vEps);
            Vector256<float> q = Avx.RoundToZero(n / d);
            return Avx.And(Fma.MultiplyAddNegated(q, d, n), valid);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> VecLength256(Vector256<float> x, Vector256<float> y, Vector256<float> z, Vector256<float> w, byte arity) => arity switch
        {
            1 => Avx.And(x, Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu))),
            2 => Avx.Sqrt(Fma.MultiplyAdd(y, y, x * x)),
            3 => Avx.Sqrt(Fma.MultiplyAdd(z, z, Fma.MultiplyAdd(y, y, x * x))),
            _ => Avx.Sqrt(Fma.MultiplyAdd(w, w, Fma.MultiplyAdd(z, z, Fma.MultiplyAdd(y, y, x * x))))
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> VecDot256(
            Vector256<float> ax, Vector256<float> ay, Vector256<float> az, Vector256<float> aw,
            Vector256<float> bx, Vector256<float> by, Vector256<float> bz, Vector256<float> bw, byte arity) => arity switch
        {
            2 => Fma.MultiplyAdd(ay, by, ax * bx),
            3 => Fma.MultiplyAdd(az, bz, Fma.MultiplyAdd(ay, by, ax * bx)),
            4 => Fma.MultiplyAdd(aw, bw, Fma.MultiplyAdd(az, bz, Fma.MultiplyAdd(ay, by, ax * bx))),
            _ => ax * bx
        };

        private static void ExecUnaryMath256(
            in BcInstr ins,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            byte aAr = ar[ins.A];
            rx[ins.Dst] = ApplyUnary256(ins.Op, rx[ins.A]);
            if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst]; }
            else
            {
                ry[ins.Dst] = ApplyUnary256(ins.Op, ry[ins.A]);
                rz[ins.Dst] = aAr >= 3 ? ApplyUnary256(ins.Op, rz[ins.A]) : Vector256<float>.Zero;
                rw[ins.Dst] = aAr >= 4 ? ApplyUnary256(ins.Op, rw[ins.A]) : Vector256<float>.Zero;
            }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> ApplyUnary256(BcOp op, Vector256<float> x)
        {
            switch (op)
            {
                case BcOp.Sqrt: return Avx.Sqrt(Avx.Max(Vector256<float>.Zero, x));
                case BcOp.Floor: return Avx.Floor(x);
                case BcOp.Ceil: return Avx.Ceiling(x);
                case BcOp.Fract: return x - Avx.Floor(x);
                case BcOp.Exp: return SkslSimdMath.Exp256(x);
                case BcOp.Log: return SkslSimdMath.Log256(x);
                case BcOp.Tan:
                {
                    SkslSimdMath.SinCos256(x, out Vector256<float> s, out Vector256<float> c);
                    return s / c;
                }
                default: // Atan1
                {
                    Span<float> buf = stackalloc float[8];
                    for (int k = 0; k < 8; k++) buf[k] = MathF.Atan(x.GetElement(k));
                    return Vector256.Create<float>(buf);
                }
            }
        }

        private static void ExecBinaryMath256(
            in BcInstr ins,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            byte aAr = Math.Max(ar[ins.A], ar[ins.B]);
            rx[ins.Dst] = ApplyBinary256(ins.Op, rx[ins.A], rx[ins.B]);
            if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst]; }
            else
            {
                ry[ins.Dst] = ApplyBinary256(ins.Op, ry[ins.A], ry[ins.B]);
                rz[ins.Dst] = aAr >= 3 ? ApplyBinary256(ins.Op, rz[ins.A], rz[ins.B]) : Vector256<float>.Zero;
                rw[ins.Dst] = aAr >= 4 ? ApplyBinary256(ins.Op, rw[ins.A], rw[ins.B]) : Vector256<float>.Zero;
            }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> ApplyBinary256(BcOp op, Vector256<float> a, Vector256<float> b)
        {
            switch (op)
            {
                case BcOp.Pow: return SkslSimdMath.Pow256(a, b);
                case BcOp.GlslMod:
                {
                    Vector256<float> absB = Avx.And(b, Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)));
                    Vector256<float> valid = Avx.CompareGreaterThanOrEqual(absB, Vector256.Create(1e-6f));
                    return Avx.And(Fma.MultiplyAddNegated(b, Avx.Floor(a / b), a), valid);
                }
                case BcOp.Step: return Avx.BlendVariable(Vector256<float>.One, Vector256<float>.Zero, Avx.CompareLessThan(b, a));
                default: // Atan2
                {
                    Span<float> buf = stackalloc float[8];
                    for (int k = 0; k < 8; k++) buf[k] = MathF.Atan2(a.GetElement(k), b.GetElement(k));
                    return Vector256.Create<float>(buf);
                }
            }
        }

        private static void ExecSmoothStep256(
            in BcInstr ins,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            byte aAr = Math.Max(ar[ins.A], Math.Max(ar[ins.B], ar[ins.C]));
            rx[ins.Dst] = SmoothStep256(rx[ins.A], rx[ins.B], rx[ins.C]);
            if (aAr <= 1) { ry[ins.Dst] = rz[ins.Dst] = rw[ins.Dst] = rx[ins.Dst]; }
            else
            {
                ry[ins.Dst] = SmoothStep256(ry[ins.A], ry[ins.B], ry[ins.C]);
                rz[ins.Dst] = aAr >= 3 ? SmoothStep256(rz[ins.A], rz[ins.B], rz[ins.C]) : Vector256<float>.Zero;
                rw[ins.Dst] = aAr >= 4 ? SmoothStep256(rw[ins.A], rw[ins.B], rw[ins.C]) : Vector256<float>.Zero;
            }
            ar[ins.Dst] = aAr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> SmoothStep256(Vector256<float> e0, Vector256<float> e1, Vector256<float> v)
        {
            Vector256<float> diff = e1 - e0;
            Vector256<float> neg = Avx.CompareLessThan(diff, Vector256<float>.Zero);
            Vector256<float> absDiff = Avx.Max(Vector256.Create(1e-12f), Avx.BlendVariable(diff, -diff, neg));
            Vector256<float> denom = Avx.BlendVariable(absDiff, -absDiff, neg);
            Vector256<float> t = Avx.Min(Vector256<float>.One, Avx.Max(Vector256<float>.Zero, (v - e0) / denom));
            return t * t * Fma.MultiplyAddNegated(Vector256.Create(2f), t, Vector256.Create(3f));
        }

        private static void ExecConstructVec256(
            in BcInstr ins,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            int dim = ins.Aux; int argc = ins.A;
            if (argc == 1 && ar[ins.B] <= 1)
            {
                Vector256<float> s = rx[ins.B];
                rx[ins.Dst] = s; ry[ins.Dst] = s;
                rz[ins.Dst] = dim >= 3 ? s : Vector256<float>.Zero;
                rw[ins.Dst] = dim >= 4 ? s : (dim == 3 ? Vector256<float>.One : Vector256<float>.Zero);
                ar[ins.Dst] = (byte)dim;
                return;
            }
            Vector256<float> c0 = Vector256<float>.Zero, c1 = c0, c2 = c0, c3 = dim == 3 ? Vector256<float>.One : c0;
            int idx = 0;
            UnpackArg256(rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], ar[ins.B], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (argc >= 2 && idx < dim) UnpackArg256(rx[ins.C], ry[ins.C], rz[ins.C], rw[ins.C], ar[ins.C], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (argc >= 3 && idx < dim) { byte r3 = (byte)ins.Imm; UnpackArg256(rx[r3], ry[r3], rz[r3], rw[r3], ar[r3], dim, ref c0, ref c1, ref c2, ref c3, ref idx); }
            rx[ins.Dst] = c0; ry[ins.Dst] = c1; rz[ins.Dst] = c2; rw[ins.Dst] = c3; ar[ins.Dst] = (byte)dim;
        }

        private static void ExecConstructVec4_256(
            in BcInstr ins,
            Span<Vector256<float>> rx, Span<Vector256<float>> ry, Span<Vector256<float>> rz, Span<Vector256<float>> rw, Span<byte> ar)
        {
            byte dim = ins.Aux; byte r3 = (byte)ins.Imm;
            if (dim == 4 && ar[ins.A] <= 1 && ar[ins.B] <= 1 && ar[ins.C] <= 1 && ar[r3] <= 1)
            {
                Vector256<float> v0 = rx[ins.A], v1 = rx[ins.B], v2 = rx[ins.C], v3 = rx[r3];
                rx[ins.Dst] = v0; ry[ins.Dst] = v1; rz[ins.Dst] = v2; rw[ins.Dst] = v3;
                ar[ins.Dst] = 4; return;
            }
            Vector256<float> c0 = Vector256<float>.Zero, c1 = c0, c2 = c0, c3 = dim == 3 ? Vector256<float>.One : c0;
            int idx = 0;
            UnpackArg256(rx[ins.A], ry[ins.A], rz[ins.A], rw[ins.A], ar[ins.A], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg256(rx[ins.B], ry[ins.B], rz[ins.B], rw[ins.B], ar[ins.B], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg256(rx[ins.C], ry[ins.C], rz[ins.C], rw[ins.C], ar[ins.C], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            if (idx < dim) UnpackArg256(rx[r3], ry[r3], rz[r3], rw[r3], ar[r3], dim, ref c0, ref c1, ref c2, ref c3, ref idx);
            rx[ins.Dst] = c0; ry[ins.Dst] = c1; rz[ins.Dst] = c2; rw[ins.Dst] = c3; ar[ins.Dst] = dim;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UnpackArg256(
            Vector256<float> x, Vector256<float> y, Vector256<float> z, Vector256<float> w, byte arity, int dim,
            ref Vector256<float> c0, ref Vector256<float> c1, ref Vector256<float> c2, ref Vector256<float> c3, ref int idx)
        {
            if (idx < dim) SetLane256(idx++, x, ref c0, ref c1, ref c2, ref c3);
            if (arity >= 2 && idx < dim) SetLane256(idx++, y, ref c0, ref c1, ref c2, ref c3);
            if (arity >= 3 && idx < dim) SetLane256(idx++, z, ref c0, ref c1, ref c2, ref c3);
            if (arity >= 4 && idx < dim) SetLane256(idx++, w, ref c0, ref c1, ref c2, ref c3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetLane256(int i, Vector256<float> v, ref Vector256<float> c0, ref Vector256<float> c1, ref Vector256<float> c2, ref Vector256<float> c3)
        {
            if (i == 0) c0 = v;
            else if (i == 1) c1 = v;
            else if (i == 2) c2 = v;
            else c3 = v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ExecuteScalarPixelToRow(
            int x, float sy, float offsetX, bool hasInv, in Transform2D inv,
            Span<Vector4> regs, Span<byte> arities, byte[] rgba, int row)
        {
            float sx = offsetX + x + 0.5f;
            float lx = sx, ly = sy;
            if (hasInv)
            {
                PointF lp = inv.TransformPoint(new PointF(sx, sy));
                lx = lp.X; ly = lp.Y;
            }
            Color c = ExecutePixelCore(lx, ly, regs, arities).ToColor();
            int o = row + (x * 4);
            rgba[o] = c.R; rgba[o + 1] = c.G; rgba[o + 2] = c.B; rgba[o + 3] = c.A;
            return c.A < 255;
        }
    }
}
