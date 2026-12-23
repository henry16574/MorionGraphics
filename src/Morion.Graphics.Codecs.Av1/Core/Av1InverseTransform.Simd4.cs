// Ported from dav1d 1.4.1 src/itx_1d.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Clamp128(Vector128<int> v, Vector128<int> min, Vector128<int> max) =>
        Sse41.Min(max, Sse41.Max(min, v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
        Vector128<int> t1 = Sse2.UnpackHigh(r0, r1);
        Vector128<int> t2 = Sse2.UnpackLow(r2, r3);
        Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4Bytes(byte* dst, Vector128<int> res)
    {
        Vector128<byte> d4 = Vector128.Create(Unsafe.ReadUnaligned<uint>(dst), 0u, 0u, 0u).AsByte();
        Vector128<int> px = Sse41.ConvertToVector128Int32(d4);
        Vector128<int> sum = Clamp128(
            Sse2.Add(px, Sse2.ShiftRightArithmetic(Sse2.Add(res, Vector128.Create(8)), 4)),
            Vector128<int>.Zero, Vector128.Create(255));
        Vector128<short> p16 = Sse2.PackSignedSaturate(sum, sum);
        Unsafe.WriteUnaligned(dst, Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ShiftRightVar128(Vector128<int> v, int shift) => shift switch
    {
        0 => v,
        1 => Sse2.ShiftRightArithmetic(v, 1),
        _ => Sse2.ShiftRightArithmetic(v, 2)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvDct4_128(Vector128<int>* c, int o, int s, Vector128<int> min, Vector128<int> max)
    {
        Vector128<int> in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        Vector128<int> v181 = Vector128.Create(181), v128 = Vector128.Create(128);
        Vector128<int> v1567 = Vector128.Create(1567), vM312 = Vector128.Create(3784 - 4096), v2048 = Vector128.Create(2048);

        Vector128<int> t0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(Sse2.Add(in0, in2), v181), v128), 8);
        Vector128<int> t1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(Sse2.Subtract(in0, in2), v181), v128), 8);
        Vector128<int> t2 = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(in1, v1567), Sse41.MultiplyLow(in3, vM312)), v2048), 12), in3);
        Vector128<int> t3 = Sse2.Add(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(in1, vM312), Sse41.MultiplyLow(in3, v1567)), v2048), 12), in1);

        c[o] = Clamp128(Sse2.Add(t0, t3), min, max);
        c[o + s] = Clamp128(Sse2.Add(t1, t2), min, max);
        c[o + (2 * s)] = Clamp128(Sse2.Subtract(t1, t2), min, max);
        c[o + (3 * s)] = Clamp128(Sse2.Subtract(t0, t3), min, max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvAdst4_128(Vector128<int>* c, int o, int s)
    {
        Vector128<int> i0 = c[o], i1 = c[o + s], i2 = c[o + (2 * s)], i3 = c[o + (3 * s)];
        Vector128<int> v1321 = Vector128.Create(1321);
        Vector128<int> v2482 = Vector128.Create(2482);
        Vector128<int> v3803 = Vector128.Create(3803);
        Vector128<int> v3344 = Vector128.Create(3344);
        Vector128<int> v209 = Vector128.Create(209);
        Vector128<int> v2048 = Vector128.Create(2048);
        Vector128<int> v128 = Vector128.Create(128);

        Vector128<int> r0 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse2.Add(
                Sse2.Add(Sse41.MultiplyLow(i0, v1321), Sse41.MultiplyLow(i1, v3344)),
                Sse2.Add(Sse41.MultiplyLow(i2, v3803), Sse41.MultiplyLow(i3, v2482))), v2048), 12);
        Vector128<int> r1 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse2.Subtract(
                Sse2.Add(Sse41.MultiplyLow(i0, v2482), Sse41.MultiplyLow(i1, v3344)),
                Sse2.Add(Sse41.MultiplyLow(i2, v1321), Sse41.MultiplyLow(i3, v3803))), v2048), 12);
        Vector128<int> r2 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse41.MultiplyLow(Sse2.Add(Sse2.Subtract(i0, i2), i3), v209), v128), 8);
        Vector128<int> r3 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse2.Subtract(
                Sse2.Add(Sse41.MultiplyLow(i0, v3803), Sse41.MultiplyLow(i2, v2482)),
                Sse2.Add(Sse41.MultiplyLow(i3, v1321), Sse41.MultiplyLow(i1, v3344))), v2048), 12);

        c[o] = r0;
        c[o + s] = r1;
        c[o + (2 * s)] = r2;
        c[o + (3 * s)] = r3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvIdentity4_128(Vector128<int>* c, int o, int s)
    {
        Vector128<int> v1697 = Vector128.Create(1697), v2048 = Vector128.Create(2048);
        for (int i = 0; i < 4; i++)
        {
            Vector128<int> v = c[o + (i * s)];
            c[o + (i * s)] = Sse2.Add(v, Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(v, v1697), v2048), 12));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1d4Vec128(Vector128<int>* c, int o, int s, Transform1d kind, Vector128<int> min, Vector128<int> max)
    {
        switch (kind)
        {
            case Transform1d.Dct:
                InvDct4_128(c, o, s, min, max);
                break;
            case Transform1d.Adst:
                InvAdst4_128(c, o, s);
                break;
            case Transform1d.FlipAdst:
                InvAdst4_128(c, o, s);
                (c[o], c[o + (3 * s)]) = (c[o + (3 * s)], c[o]);
                (c[o + s], c[o + (2 * s)]) = (c[o + (2 * s)], c[o + s]);
                break;
            default:
                InvIdentity4_128(c, o, s);
                break;
        }
    }

    /// <summary>SSE4.1 全暫存器 4×4 逆變換與融合殘差寫回（零暫存陣列配置）。</summary>
    private static bool TryAddInverseTransform4x4ByteSse41(
        byte* dst, int stride, int* pCoeff, int shift, int rnd, Transform1d hKind, Transform1d vKind)
    {
        if (!Sse41.IsSupported) return false;
        Vector128<int> vMin = Vector128.Create((int)short.MinValue);
        Vector128<int> vMax = Vector128.Create((int)short.MaxValue);
        Vector128<int> vRnd = Vector128.Create(rnd);

        Vector128<int>* v = stackalloc Vector128<int>[4];
        v[0] = Sse2.LoadVector128(pCoeff + 0);
        v[1] = Sse2.LoadVector128(pCoeff + 4);
        v[2] = Sse2.LoadVector128(pCoeff + 8);
        v[3] = Sse2.LoadVector128(pCoeff + 12);
        Unsafe.InitBlockUnaligned(pCoeff, 0, 16 * 4);

        Run1d4Vec128(v, 0, 1, hKind, vMin, vMax);
        for (int i = 0; i < 4; i++)
            v[i] = Clamp128(ShiftRightVar128(Sse2.Add(v[i], vRnd), shift), vMin, vMax);

        Transpose4x4(ref v[0], ref v[1], ref v[2], ref v[3]);
        Run1d4Vec128(v, 0, 1, vKind, vMin, vMax);

        Add4Bytes(dst + (0 * stride), v[0]);
        Add4Bytes(dst + (1 * stride), v[1]);
        Add4Bytes(dst + (2 * stride), v[2]);
        Add4Bytes(dst + (3 * stride), v[3]);
        return true;
    }

    /// <summary>AVX2 4×8 / 8×4 / 4×16 / 16×4 矩形小塊（DCT_DCT 主路徑，全暫存器轉置零配置）。</summary>
    private static bool TryAddInverseTransformRect4ByteAvx2(
        byte* dst, int stride, int* pCoeff, int w, int h, int shift, int rnd,
        bool isRect2, Transform1d hKind, Transform1d vKind)
    {
        if (!Avx2.IsSupported || hKind != Transform1d.Dct || vKind != Transform1d.Dct)
            return false;

        Vector128<int> vMin128 = Vector128.Create((int)short.MinValue);
        Vector128<int> vMax128 = Vector128.Create((int)short.MaxValue);
        Vector128<int> vRnd128 = Vector128.Create(rnd);
        Vector128<int> v181 = Vector128.Create(181), v128 = Vector128.Create(128);

        if (w == 4 && h == 8)
        {
            Vector256<int>* v = stackalloc Vector256<int>[4];
            for (int x = 0; x < 4; x++)
            {
                Vector256<int> ld = Avx.LoadVector256(pCoeff + (x * 8));
                v[x] = isRect2 ? Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(ld, Vector256.Create(181)), Vector256.Create(128)), 8) : ld;
            }
            Unsafe.InitBlockUnaligned(pCoeff, 0, 32 * 4);

            InvDct4_256(v, 0, 1, Vector256.Create((int)short.MinValue), Vector256.Create((int)short.MaxValue));
            Vector256<int> vRnd256 = Vector256.Create(rnd);
            Vector256<int> vMin256 = Vector256.Create((int)short.MinValue), vMax256 = Vector256.Create((int)short.MaxValue);
            for (int x = 0; x < 4; x++)
                v[x] = Clamp256(ShiftRightVar256(Avx2.Add(v[x], vRnd256), shift), vMin256, vMax256);

            // Split into 8 rows of 4 ints (transposed into 4 columns of 8 ints).
            Vector128<int>* col = stackalloc Vector128<int>[8];
            Vector128<int> lo0 = v[0].GetLower(), lo1 = v[1].GetLower(), lo2 = v[2].GetLower(), lo3 = v[3].GetLower();
            Vector128<int> hi0 = v[0].GetUpper(), hi1 = v[1].GetUpper(), hi2 = v[2].GetUpper(), hi3 = v[3].GetUpper();
            Transpose4x4(ref lo0, ref lo1, ref lo2, ref lo3);
            Transpose4x4(ref hi0, ref hi1, ref hi2, ref hi3);
            col[0] = lo0; col[1] = lo1; col[2] = lo2; col[3] = lo3;
            col[4] = hi0; col[5] = hi1; col[6] = hi2; col[7] = hi3;
            InvDct8_128(col, vMin128, vMax128);
            for (int y = 0; y < 8; y++)
                Add4Bytes(dst + (y * stride), col[y]);
            return true;
        }

        if (w == 8 && h == 4)
        {
            Vector128<int>* v = stackalloc Vector128<int>[8];
            for (int x = 0; x < 8; x++)
            {
                Vector128<int> ld = Sse2.LoadVector128(pCoeff + (x * 4));
                v[x] = isRect2 ? Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(ld, v181), v128), 8) : ld;
            }
            Unsafe.InitBlockUnaligned(pCoeff, 0, 32 * 4);

            InvDct8_128(v, vMin128, vMax128);
            for (int x = 0; x < 8; x++)
                v[x] = Clamp128(ShiftRightVar128(Sse2.Add(v[x], vRnd128), shift), vMin128, vMax128);

            Vector256<int>* col = stackalloc Vector256<int>[4];
            Vector128<int> l0 = v[0], l1 = v[1], l2 = v[2], l3 = v[3];
            Vector128<int> r0 = v[4], r1 = v[5], r2 = v[6], r3 = v[7];
            Transpose4x4(ref l0, ref l1, ref l2, ref l3);
            Transpose4x4(ref r0, ref r1, ref r2, ref r3);
            col[0] = Vector256.Create(l0, r0);
            col[1] = Vector256.Create(l1, r1);
            col[2] = Vector256.Create(l2, r2);
            col[3] = Vector256.Create(l3, r3);

            InvDct4_256(col, 0, 1, Vector256.Create((int)short.MinValue), Vector256.Create((int)short.MaxValue));
            for (int y = 0; y < 4; y++)
                Add8Bytes(dst + (y * stride), col[y]);
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvDct8_128(Vector128<int>* c, Vector128<int> min, Vector128<int> max)
    {
        InvDct4_128(c, 0, 2, min, max);
        Vector128<int> in1 = c[1], in3 = c[3], in5 = c[5], in7 = c[7];
        Vector128<int> v799 = Vector128.Create(799), vM79 = Vector128.Create(4017 - 4096), v2048 = Vector128.Create(2048);
        Vector128<int> v1703 = Vector128.Create(1703), v1138 = Vector128.Create(1138), v1024 = Vector128.Create(1024);
        Vector128<int> v181 = Vector128.Create(181), v128 = Vector128.Create(128);

        Vector128<int> t4a = Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(in1, v799), Sse41.MultiplyLow(in7, vM79)), v2048), 12), in7);
        Vector128<int> t5a = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(in5, v1703), Sse41.MultiplyLow(in3, v1138)), v1024), 11);
        Vector128<int> t6a = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(in5, v1138), Sse41.MultiplyLow(in3, v1703)), v1024), 11);
        Vector128<int> t7a = Sse2.Add(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(in1, vM79), Sse41.MultiplyLow(in7, v799)), v2048), 12), in1);

        Vector128<int> t4 = Clamp128(Sse2.Add(t4a, t5a), min, max);
        t5a = Clamp128(Sse2.Subtract(t4a, t5a), min, max);
        Vector128<int> t7 = Clamp128(Sse2.Add(t7a, t6a), min, max);
        t6a = Clamp128(Sse2.Subtract(t7a, t6a), min, max);
        Vector128<int> t5 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(Sse2.Subtract(t6a, t5a), v181), v128), 8);
        Vector128<int> t6 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(Sse2.Add(t6a, t5a), v181), v128), 8);

        Vector128<int> t0 = c[0], t1 = c[2], t2 = c[4], t3 = c[6];
        c[0] = Clamp128(Sse2.Add(t0, t7), min, max); c[1] = Clamp128(Sse2.Add(t1, t6), min, max);
        c[2] = Clamp128(Sse2.Add(t2, t5), min, max); c[3] = Clamp128(Sse2.Add(t3, t4), min, max);
        c[4] = Clamp128(Sse2.Subtract(t3, t4), min, max); c[5] = Clamp128(Sse2.Subtract(t2, t5), min, max);
        c[6] = Clamp128(Sse2.Subtract(t1, t6), min, max); c[7] = Clamp128(Sse2.Subtract(t0, t7), min, max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4BytesConstant(byte* dst, int stride, int h, int dc)
    {
        bool add = dc > 0;
        byte mag = (byte)(add ? dc : -dc);
        Vector128<byte> vMag = Vector128.Create(mag);
        for (int y = 0; y < h; y++)
        {
            byte* r = dst + (y * stride);
            Vector128<byte> pv = Vector128.Create(Unsafe.ReadUnaligned<uint>(r), 0u, 0u, 0u).AsByte();
            Vector128<byte> rv = add ? Sse2.AddSaturate(pv, vMag) : Sse2.SubtractSaturate(pv, vMag);
            Unsafe.WriteUnaligned(r, rv.AsUInt32().ToScalar());
        }
    }
}
