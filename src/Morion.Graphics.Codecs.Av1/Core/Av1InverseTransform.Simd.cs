using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Clamp256(Vector256<int> v, Vector256<int> min, Vector256<int> max) =>
        Avx2.Min(max, Avx2.Max(min, v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8(
        ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        Vector256<int> t0 = Avx2.UnpackLow(r0, r1);
        Vector256<int> t1 = Avx2.UnpackHigh(r0, r1);
        Vector256<int> t2 = Avx2.UnpackLow(r2, r3);
        Vector256<int> t3 = Avx2.UnpackHigh(r2, r3);
        Vector256<int> t4 = Avx2.UnpackLow(r4, r5);
        Vector256<int> t5 = Avx2.UnpackHigh(r4, r5);
        Vector256<int> t6 = Avx2.UnpackLow(r6, r7);
        Vector256<int> t7 = Avx2.UnpackHigh(r6, r7);

        Vector256<int> s0 = Avx.Shuffle(t0.AsSingle(), t2.AsSingle(), 0x44).AsInt32();
        Vector256<int> s1 = Avx.Shuffle(t0.AsSingle(), t2.AsSingle(), 0xEE).AsInt32();
        Vector256<int> s2 = Avx.Shuffle(t1.AsSingle(), t3.AsSingle(), 0x44).AsInt32();
        Vector256<int> s3 = Avx.Shuffle(t1.AsSingle(), t3.AsSingle(), 0xEE).AsInt32();
        Vector256<int> s4 = Avx.Shuffle(t4.AsSingle(), t6.AsSingle(), 0x44).AsInt32();
        Vector256<int> s5 = Avx.Shuffle(t4.AsSingle(), t6.AsSingle(), 0xEE).AsInt32();
        Vector256<int> s6 = Avx.Shuffle(t5.AsSingle(), t7.AsSingle(), 0x44).AsInt32();
        Vector256<int> s7 = Avx.Shuffle(t5.AsSingle(), t7.AsSingle(), 0xEE).AsInt32();

        r0 = Avx2.Permute2x128(s0, s4, 0x20);
        r1 = Avx2.Permute2x128(s1, s5, 0x20);
        r2 = Avx2.Permute2x128(s2, s6, 0x20);
        r3 = Avx2.Permute2x128(s3, s7, 0x20);
        r4 = Avx2.Permute2x128(s0, s4, 0x31);
        r5 = Avx2.Permute2x128(s1, s5, 0x31);
        r6 = Avx2.Permute2x128(s2, s6, 0x31);
        r7 = Avx2.Permute2x128(s3, s7, 0x31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add8Bytes(byte* dst, Vector256<int> res)
    {
        Vector128<byte> d8 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(dst), 0UL).AsByte();
        Vector256<int> px = Avx2.ConvertToVector256Int32(d8);
        Vector256<int> sum = Clamp256(Avx2.Add(px, Avx2.ShiftRightArithmetic(Avx2.Add(res, Vector256.Create(8)), 4)),
            Vector256<int>.Zero, Vector256.Create(255));
        Vector128<ushort> u16 = Vector128.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32());
        Unsafe.WriteUnaligned(dst, Vector128.Narrow(u16, Vector128<ushort>.Zero).AsUInt64().ToScalar());
    }

    [SkipLocalsInit]
    private static bool TryAddInverseTransformByteAvx2(
        byte* dst, int stride, int* pCoeff, int w, int h, int shift, int rnd,
        bool isRect2, Transform1d hKind, Transform1d vKind, int* pTmp)
    {
        if (!Avx2.IsSupported || w > 32 || h > 32 || (w < 8) || (h < 8))
            return false;

        Vector256<int> vMin = Vector256.Create((int)short.MinValue);
        Vector256<int> vMax = Vector256.Create((int)short.MaxValue);
        Vector256<int> vRnd = Vector256.Create(rnd);
        Vector256<int> v181 = Vector256.Create(181);
        Vector256<int> v128 = Vector256.Create(128);

        // Fast fully-in-register path for 8x8 blocks (zero temp buffer traffic!)
        if (w == 8 && h == 8)
        {
            Vector256<int>* v = stackalloc Vector256<int>[8];
            for (int x = 0; x < 8; x++)
                v[x] = Avx.LoadVector256(pCoeff + (x * 8));
            Unsafe.InitBlockUnaligned(pCoeff, 0, 64 * 4);

            Run1dVec256(v, 0, 1, 8, hKind, vMin, vMax);
            for (int x = 0; x < 8; x++)
                v[x] = Clamp256(ShiftRightVar256(Avx2.Add(v[x], vRnd), shift), vMin, vMax);

            Transpose8x8(ref v[0], ref v[1], ref v[2], ref v[3], ref v[4], ref v[5], ref v[6], ref v[7]);
            Run1dVec256(v, 0, 1, 8, vKind, vMin, vMax);

            for (int y = 0; y < 8; y++)
                Add8Bytes(dst + (y * stride), v[y]);
            return true;
        }

        // General 8..32 x 8..32 AVX2 path: process 8 rows at a time in H-pass, transpose 8x8 into pTmp,
        // then process 8 columns at a time in V-pass with fused residual add!
        Vector256<int>* hVec = stackalloc Vector256<int>[32];
        for (int y = 0; y < h; y += 8)
        {
            if (isRect2)
            {
                for (int x = 0; x < w; x++)
                    hVec[x] = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(Avx.LoadVector256(pCoeff + (x * h) + y), v181), v128), 8);
            }
            else
            {
                for (int x = 0; x < w; x++)
                    hVec[x] = Avx.LoadVector256(pCoeff + (x * h) + y);
            }

            Run1dVec256(hVec, 0, 1, w, hKind, vMin, vMax);

            for (int x = 0; x < w; x += 8)
            {
                Vector256<int> r0 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 0], vRnd), shift), vMin, vMax);
                Vector256<int> r1 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 1], vRnd), shift), vMin, vMax);
                Vector256<int> r2 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 2], vRnd), shift), vMin, vMax);
                Vector256<int> r3 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 3], vRnd), shift), vMin, vMax);
                Vector256<int> r4 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 4], vRnd), shift), vMin, vMax);
                Vector256<int> r5 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 5], vRnd), shift), vMin, vMax);
                Vector256<int> r6 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 6], vRnd), shift), vMin, vMax);
                Vector256<int> r7 = Clamp256(ShiftRightVar256(Avx2.Add(hVec[x + 7], vRnd), shift), vMin, vMax);
                Transpose8x8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
                int* tDst = pTmp + (y * w) + x;
                Avx.Store(tDst + (0 * w), r0);
                Avx.Store(tDst + (1 * w), r1);
                Avx.Store(tDst + (2 * w), r2);
                Avx.Store(tDst + (3 * w), r3);
                Avx.Store(tDst + (4 * w), r4);
                Avx.Store(tDst + (5 * w), r5);
                Avx.Store(tDst + (6 * w), r6);
                Avx.Store(tDst + (7 * w), r7);
            }
        }

        Unsafe.InitBlockUnaligned(pCoeff, 0, (uint)(w * h * 4));

        for (int x = 0; x < w; x += 8)
        {
            for (int y = 0; y < h; y++)
                hVec[y] = Avx.LoadVector256(pTmp + (y * w) + x);
            Run1dVec256(hVec, 0, 1, h, vKind, vMin, vMax);
            for (int y = 0; y < h; y++)
                Add8Bytes(dst + (y * stride) + x, hVec[y]);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ShiftRightVar256(Vector256<int> v, int shift) => shift switch
    {
        0 => v,
        1 => Avx2.ShiftRightArithmetic(v, 1),
        _ => Avx2.ShiftRightArithmetic(v, 2)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1dVec256(
        Vector256<int>* c, int o, int s, int size, Transform1d kind, Vector256<int> min, Vector256<int> max)
    {
        switch (kind)
        {
            case Transform1d.Dct:
                if (size == 8) InvDct8_256(c, o, s, min, max);
                else if (size == 16) InvDct16_256(c, o, s, min, max);
                else InvDct32_256(c, o, s, min, max);
                break;
            case Transform1d.Adst:
            case Transform1d.FlipAdst:
                bool flip = kind == Transform1d.FlipAdst;
                if (size == 8) InvAdst8_256(c, o, s, min, max, flip);
                else InvAdst16_256(c, o, s, min, max, flip);
                break;
            case Transform1d.Identity:
                if (size == 8) InvIdentity8_256(c, o, s);
                else if (size == 16) InvIdentity16_256(c, o, s);
                else InvIdentity32_256(c, o, s);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul12_256(Vector256<int> a, int ca) =>
        Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(a, Vector256.Create(ca)), Vector256.Create(2048)), 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulAdd12(Vector256<int> a, int ca, Vector256<int> b, int cb) =>
        Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, Vector256.Create(ca)), Avx2.MultiplyLow(b, Vector256.Create(cb))), Vector256.Create(2048)), 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulAdd11(Vector256<int> a, int ca, Vector256<int> b, int cb) =>
        Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, Vector256.Create(ca)), Avx2.MultiplyLow(b, Vector256.Create(cb))), Vector256.Create(1024)), 11);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul181(Vector256<int> a) =>
        Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(a, Vector256.Create(181)), Vector256.Create(128)), 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvDct4_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max)
    {
        Vector256<int> in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        Vector256<int> t0 = Mul181(Avx2.Add(in0, in2));
        Vector256<int> t1 = Mul181(Avx2.Subtract(in0, in2));
        Vector256<int> t2 = Avx2.Subtract(MulAdd12(in1, 1567, in3, 312), in3);
        Vector256<int> t3 = Avx2.Add(MulAdd12(in1, -312, in3, 1567), in1);
        c[o] = Clamp256(Avx2.Add(t0, t3), min, max);
        c[o + s] = Clamp256(Avx2.Add(t1, t2), min, max);
        c[o + (2 * s)] = Clamp256(Avx2.Subtract(t1, t2), min, max);
        c[o + (3 * s)] = Clamp256(Avx2.Subtract(t0, t3), min, max);
    }

    private static void InvDct8_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max)
    {
        InvDct4_256(c, o, s << 1, min, max);
        Vector256<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector256<int> t4a = Avx2.Subtract(MulAdd12(in1, 799, in7, 79), in7);
        Vector256<int> t5a = MulAdd11(in5, 1703, in3, -1138);
        Vector256<int> t6a = MulAdd11(in5, 1138, in3, 1703);
        Vector256<int> t7a = Avx2.Add(MulAdd12(in1, -79, in7, 799), in1);
        Vector256<int> t4 = Clamp256(Avx2.Add(t4a, t5a), min, max);
        t5a = Clamp256(Avx2.Subtract(t4a, t5a), min, max);
        Vector256<int> t7 = Clamp256(Avx2.Add(t7a, t6a), min, max);
        t6a = Clamp256(Avx2.Subtract(t7a, t6a), min, max);
        Vector256<int> t5 = Mul181(Avx2.Subtract(t6a, t5a));
        Vector256<int> t6 = Mul181(Avx2.Add(t6a, t5a));
        Vector256<int> t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        c[o] = Clamp256(Avx2.Add(t0, t7), min, max); c[o + s] = Clamp256(Avx2.Add(t1, t6), min, max);
        c[o + (2 * s)] = Clamp256(Avx2.Add(t2, t5), min, max); c[o + (3 * s)] = Clamp256(Avx2.Add(t3, t4), min, max);
        c[o + (4 * s)] = Clamp256(Avx2.Subtract(t3, t4), min, max); c[o + (5 * s)] = Clamp256(Avx2.Subtract(t2, t5), min, max);
        c[o + (6 * s)] = Clamp256(Avx2.Subtract(t1, t6), min, max); c[o + (7 * s)] = Clamp256(Avx2.Subtract(t0, t7), min, max);
    }

    private static void InvDct16_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max)
    {
        InvDct8_256(c, o, s << 1, min, max);
        Vector256<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector256<int> in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];
        Vector256<int> t8a = Avx2.Subtract(MulAdd12(in1, 401, in15, 20), in15);
        Vector256<int> t9a = MulAdd11(in9, 1583, in7, -1299);
        Vector256<int> t10a = Avx2.Subtract(MulAdd12(in5, 1931, in11, 484), in11);
        Vector256<int> t11a = Avx2.Add(MulAdd12(in13, -176, in3, -1189), in13);
        Vector256<int> t12a = Avx2.Add(MulAdd12(in13, 1189, in3, -176), in3);
        Vector256<int> t13a = Avx2.Add(MulAdd12(in5, -484, in11, 1931), in5);
        Vector256<int> t14a = MulAdd11(in9, 1299, in7, 1583);
        Vector256<int> t15a = Avx2.Add(MulAdd12(in1, -20, in15, 401), in1);

        Vector256<int> t8 = Clamp256(Avx2.Add(t8a, t9a), min, max), t9 = Clamp256(Avx2.Subtract(t8a, t9a), min, max);
        Vector256<int> t10 = Clamp256(Avx2.Subtract(t11a, t10a), min, max), t11 = Clamp256(Avx2.Add(t11a, t10a), min, max);
        Vector256<int> t12 = Clamp256(Avx2.Add(t12a, t13a), min, max), t13 = Clamp256(Avx2.Subtract(t12a, t13a), min, max);
        Vector256<int> t14 = Clamp256(Avx2.Subtract(t15a, t14a), min, max), t15 = Clamp256(Avx2.Add(t15a, t14a), min, max);

        t9a = Avx2.Subtract(MulAdd12(t14, 1567, t9, 312), t9);
        t14a = Avx2.Add(MulAdd12(t14, -312, t9, 1567), t14);
        t10a = Avx2.Subtract(MulAdd12(t13, 312, t10, -1567), t13);
        t13a = Avx2.Subtract(MulAdd12(t13, 1567, t10, 312), t10);

        t8a = Clamp256(Avx2.Add(t8, t11), min, max); t9 = Clamp256(Avx2.Add(t9a, t10a), min, max);
        t10 = Clamp256(Avx2.Subtract(t9a, t10a), min, max); t11a = Clamp256(Avx2.Subtract(t8, t11), min, max);
        t12a = Clamp256(Avx2.Subtract(t15, t12), min, max); t13 = Clamp256(Avx2.Subtract(t14a, t13a), min, max);
        t14 = Clamp256(Avx2.Add(t14a, t13a), min, max); t15a = Clamp256(Avx2.Add(t15, t12), min, max);

        t10a = Mul181(Avx2.Subtract(t13, t10)); t13a = Mul181(Avx2.Add(t13, t10));
        t11 = Mul181(Avx2.Subtract(t12a, t11a)); t12 = Mul181(Avx2.Add(t12a, t11a));

        Vector256<int> t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        Vector256<int> t4 = c[o + (8 * s)], t5 = c[o + (10 * s)], t6 = c[o + (12 * s)], t7 = c[o + (14 * s)];
        c[o] = Clamp256(Avx2.Add(t0, t15a), min, max); c[o + s] = Clamp256(Avx2.Add(t1, t14), min, max);
        c[o + (2 * s)] = Clamp256(Avx2.Add(t2, t13a), min, max); c[o + (3 * s)] = Clamp256(Avx2.Add(t3, t12), min, max);
        c[o + (4 * s)] = Clamp256(Avx2.Add(t4, t11), min, max); c[o + (5 * s)] = Clamp256(Avx2.Add(t5, t10a), min, max);
        c[o + (6 * s)] = Clamp256(Avx2.Add(t6, t9), min, max); c[o + (7 * s)] = Clamp256(Avx2.Add(t7, t8a), min, max);
        c[o + (8 * s)] = Clamp256(Avx2.Subtract(t7, t8a), min, max); c[o + (9 * s)] = Clamp256(Avx2.Subtract(t6, t9), min, max);
        c[o + (10 * s)] = Clamp256(Avx2.Subtract(t5, t10a), min, max); c[o + (11 * s)] = Clamp256(Avx2.Subtract(t4, t11), min, max);
        c[o + (12 * s)] = Clamp256(Avx2.Subtract(t3, t12), min, max); c[o + (13 * s)] = Clamp256(Avx2.Subtract(t2, t13a), min, max);
        c[o + (14 * s)] = Clamp256(Avx2.Subtract(t1, t14), min, max); c[o + (15 * s)] = Clamp256(Avx2.Subtract(t0, t15a), min, max);
    }

    [SkipLocalsInit]
    private static void InvDct32_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max, bool tx64 = false)
    {
        InvDct16_256(c, o, s << 1, min, max);
        Vector256<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector256<int> in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];

        Vector256<int> t16a, t17a, t18a, t19a, t20a, t21a, t22a, t23a;
        Vector256<int> t24a, t25a, t26a, t27a, t28a, t29a, t30a, t31a;
        if (tx64)
        {
            t16a = Mul12_256(in1, 201); t17a = Mul12_256(in15, -2751);
            t18a = Mul12_256(in9, 1751); t19a = Mul12_256(in7, -1380);
            t20a = Mul12_256(in5, 995); t21a = Mul12_256(in11, -2106);
            t22a = Mul12_256(in13, 2440); t23a = Mul12_256(in3, -601);
            t24a = Mul12_256(in3, 4052); t25a = Mul12_256(in13, 3290);
            t26a = Mul12_256(in11, 3513); t27a = Mul12_256(in5, 3973);
            t28a = Mul12_256(in7, 3857); t29a = Mul12_256(in9, 3703);
            t30a = Mul12_256(in15, 3035); t31a = Mul12_256(in1, 4091);
        }
        else
        {
            Vector256<int> in17 = c[o + (17 * s)], in19 = c[o + (19 * s)], in21 = c[o + (21 * s)], in23 = c[o + (23 * s)];
            Vector256<int> in25 = c[o + (25 * s)], in27 = c[o + (27 * s)], in29 = c[o + (29 * s)], in31 = c[o + (31 * s)];

            t16a = Avx2.Subtract(MulAdd12(in1, 201, in31, 5), in31);
            t17a = Avx2.Add(MulAdd12(in17, -1061, in15, -2751), in17);
            t18a = Avx2.Subtract(MulAdd12(in9, 1751, in23, 393), in23);
            t19a = Avx2.Add(MulAdd12(in25, -239, in7, -1380), in25);
            t20a = Avx2.Subtract(MulAdd12(in5, 995, in27, 123), in27);
            t21a = Avx2.Add(MulAdd12(in21, -583, in11, -2106), in21);
            t22a = MulAdd11(in13, 1220, in19, -1645);
            t23a = Avx2.Add(MulAdd12(in29, -44, in3, -601), in29);
            t24a = Avx2.Add(MulAdd12(in29, 601, in3, -44), in3);
            t25a = MulAdd11(in13, 1645, in19, 1220);
            t26a = Avx2.Add(MulAdd12(in21, 2106, in11, -583), in11);
            t27a = Avx2.Add(MulAdd12(in5, -123, in27, 995), in5);
            t28a = Avx2.Add(MulAdd12(in25, 1380, in7, -239), in7);
            t29a = Avx2.Add(MulAdd12(in9, -393, in23, 1751), in9);
            t30a = Avx2.Add(MulAdd12(in17, 2751, in15, -1061), in15);
            t31a = Avx2.Add(MulAdd12(in1, -5, in31, 201), in1);
        }

        Vector256<int> t16 = Clamp256(Avx2.Add(t16a, t17a), min, max), t17 = Clamp256(Avx2.Subtract(t16a, t17a), min, max);
        Vector256<int> t18 = Clamp256(Avx2.Subtract(t19a, t18a), min, max), t19 = Clamp256(Avx2.Add(t19a, t18a), min, max);
        Vector256<int> t20 = Clamp256(Avx2.Add(t20a, t21a), min, max), t21 = Clamp256(Avx2.Subtract(t20a, t21a), min, max);
        Vector256<int> t22 = Clamp256(Avx2.Subtract(t23a, t22a), min, max), t23 = Clamp256(Avx2.Add(t23a, t22a), min, max);
        Vector256<int> t24 = Clamp256(Avx2.Add(t24a, t25a), min, max), t25 = Clamp256(Avx2.Subtract(t24a, t25a), min, max);
        Vector256<int> t26 = Clamp256(Avx2.Subtract(t27a, t26a), min, max), t27 = Clamp256(Avx2.Add(t27a, t26a), min, max);
        Vector256<int> t28 = Clamp256(Avx2.Add(t28a, t29a), min, max), t29 = Clamp256(Avx2.Subtract(t28a, t29a), min, max);
        Vector256<int> t30 = Clamp256(Avx2.Subtract(t31a, t30a), min, max), t31 = Clamp256(Avx2.Add(t31a, t30a), min, max);

        t17a = Avx2.Subtract(MulAdd12(t30, 799, t17, 79), t17);
        t30a = Avx2.Add(MulAdd12(t30, -79, t17, 799), t30);
        t18a = Avx2.Subtract(MulAdd12(t29, 79, t18, -799), t29);
        t29a = Avx2.Subtract(MulAdd12(t29, 799, t18, 79), t18);
        t21a = MulAdd11(t26, 1703, t21, -1138);
        t26a = MulAdd11(t26, 1138, t21, 1703);
        t22a = MulAdd11(t25, -1138, t22, -1703);
        t25a = MulAdd11(t25, 1703, t22, -1138);

        t16a = Clamp256(Avx2.Add(t16, t19), min, max); t17 = Clamp256(Avx2.Add(t17a, t18a), min, max);
        t18 = Clamp256(Avx2.Subtract(t17a, t18a), min, max); t19a = Clamp256(Avx2.Subtract(t16, t19), min, max);
        t20a = Clamp256(Avx2.Subtract(t23, t20), min, max); t21 = Clamp256(Avx2.Subtract(t22a, t21a), min, max);
        t22 = Clamp256(Avx2.Add(t22a, t21a), min, max); t23a = Clamp256(Avx2.Add(t23, t20), min, max);
        t24a = Clamp256(Avx2.Add(t24, t27), min, max); t25 = Clamp256(Avx2.Add(t25a, t26a), min, max);
        t26 = Clamp256(Avx2.Subtract(t25a, t26a), min, max); t27a = Clamp256(Avx2.Subtract(t24, t27), min, max);
        t28a = Clamp256(Avx2.Subtract(t31, t28), min, max); t29 = Clamp256(Avx2.Subtract(t30a, t29a), min, max);
        t30 = Clamp256(Avx2.Add(t30a, t29a), min, max); t31a = Clamp256(Avx2.Add(t31, t28), min, max);

        t18a = Avx2.Subtract(MulAdd12(t29, 1567, t18, 312), t18);
        t29a = Avx2.Add(MulAdd12(t29, -312, t18, 1567), t29);
        t19 = Avx2.Subtract(MulAdd12(t28a, 1567, t19a, 312), t19a);
        t28 = Avx2.Add(MulAdd12(t28a, -312, t19a, 1567), t28a);
        t20 = Avx2.Subtract(MulAdd12(t27a, 312, t20a, -1567), t27a);
        t27 = Avx2.Subtract(MulAdd12(t27a, 1567, t20a, 312), t20a);
        t21a = Avx2.Subtract(MulAdd12(t26, 312, t21, -1567), t26);
        t26a = Avx2.Subtract(MulAdd12(t26, 1567, t21, 312), t21);

        t16 = Clamp256(Avx2.Add(t16a, t23a), min, max); t17a = Clamp256(Avx2.Add(t17, t22), min, max);
        t18 = Clamp256(Avx2.Add(t18a, t21a), min, max); t19a = Clamp256(Avx2.Add(t19, t20), min, max);
        t20a = Clamp256(Avx2.Subtract(t19, t20), min, max); t21 = Clamp256(Avx2.Subtract(t18a, t21a), min, max);
        t22a = Clamp256(Avx2.Subtract(t17, t22), min, max); t23 = Clamp256(Avx2.Subtract(t16a, t23a), min, max);
        t24 = Clamp256(Avx2.Subtract(t31a, t24a), min, max); t25a = Clamp256(Avx2.Subtract(t30, t25), min, max);
        t26 = Clamp256(Avx2.Subtract(t29a, t26a), min, max); t27a = Clamp256(Avx2.Subtract(t28, t27), min, max);
        t28a = Clamp256(Avx2.Add(t28, t27), min, max); t29 = Clamp256(Avx2.Add(t29a, t26a), min, max);
        t30a = Clamp256(Avx2.Add(t30, t25), min, max); t31 = Clamp256(Avx2.Add(t31a, t24a), min, max);

        t20 = Mul181(Avx2.Subtract(t27a, t20a)); t27 = Mul181(Avx2.Add(t27a, t20a));
        t21a = Mul181(Avx2.Subtract(t26, t21)); t26a = Mul181(Avx2.Add(t26, t21));
        t22 = Mul181(Avx2.Subtract(t25a, t22a)); t25 = Mul181(Avx2.Add(t25a, t22a));
        t23a = Mul181(Avx2.Subtract(t24, t23)); t24a = Mul181(Avx2.Add(t24, t23));

        Vector256<int>* odd = stackalloc Vector256<int>[16];
        odd[0] = t31; odd[1] = t30a; odd[2] = t29; odd[3] = t28a;
        odd[4] = t27; odd[5] = t26a; odd[6] = t25; odd[7] = t24a;
        odd[8] = t23a; odd[9] = t22; odd[10] = t21a; odd[11] = t20;
        odd[12] = t19a; odd[13] = t18; odd[14] = t17a; odd[15] = t16;

        Vector256<int>* ev = stackalloc Vector256<int>[16];
        for (int i = 0; i < 16; i++) ev[i] = c[o + (i * 2 * s)];
        for (int i = 0; i < 16; i++)
        {
            Vector256<int> od = odd[i];
            c[o + (i * s)] = Clamp256(Avx2.Add(ev[i], od), min, max);
            c[o + ((31 - i) * s)] = Clamp256(Avx2.Subtract(ev[i], od), min, max);
        }
    }

    private static void InvAdst8_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max, bool flip)
    {
        Vector256<int> in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        Vector256<int> in4 = c[o + (4 * s)], in5 = c[o + (5 * s)], in6 = c[o + (6 * s)], in7 = c[o + (7 * s)];
        Vector256<int> t0a = Avx2.Add(MulAdd12(in7, -20, in0, 401), in7);
        Vector256<int> t1a = Avx2.Subtract(MulAdd12(in7, 401, in0, 20), in0);
        Vector256<int> t2a = Avx2.Add(MulAdd12(in5, -484, in2, 1931), in5);
        Vector256<int> t3a = Avx2.Subtract(MulAdd12(in5, 1931, in2, 484), in2);
        Vector256<int> t4a = MulAdd11(in3, 1299, in4, 1583);
        Vector256<int> t5a = MulAdd11(in3, 1583, in4, -1299);
        Vector256<int> t6a = Avx2.Add(MulAdd12(in1, 1189, in6, -176), in6);
        Vector256<int> t7a = Avx2.Add(MulAdd12(in1, -176, in6, -1189), in1);

        Vector256<int> t0 = Clamp256(Avx2.Add(t0a, t4a), min, max), t1 = Clamp256(Avx2.Add(t1a, t5a), min, max);
        Vector256<int> t2 = Clamp256(Avx2.Add(t2a, t6a), min, max), t3 = Clamp256(Avx2.Add(t3a, t7a), min, max);
        Vector256<int> t4 = Clamp256(Avx2.Subtract(t0a, t4a), min, max), t5 = Clamp256(Avx2.Subtract(t1a, t5a), min, max);
        Vector256<int> t6 = Clamp256(Avx2.Subtract(t2a, t6a), min, max), t7 = Clamp256(Avx2.Subtract(t3a, t7a), min, max);

        t4a = Avx2.Add(MulAdd12(t4, -312, t5, 1567), t4);
        t5a = Avx2.Subtract(MulAdd12(t4, 1567, t5, 312), t5);
        t6a = Avx2.Add(MulAdd12(t7, -312, t6, -1567), t7);
        t7a = Avx2.Add(MulAdd12(t7, 1567, t6, -312), t6);

        Vector256<int> z = Vector256<int>.Zero;
        Vector256<int> r0 = Clamp256(Avx2.Add(t0, t2), min, max), r7 = Avx2.Subtract(z, Clamp256(Avx2.Add(t1, t3), min, max));
        t2 = Clamp256(Avx2.Subtract(t0, t2), min, max); t3 = Clamp256(Avx2.Subtract(t1, t3), min, max);
        Vector256<int> r1 = Avx2.Subtract(z, Clamp256(Avx2.Add(t4a, t6a), min, max)), r6 = Clamp256(Avx2.Add(t5a, t7a), min, max);
        t6 = Clamp256(Avx2.Subtract(t4a, t6a), min, max); t7 = Clamp256(Avx2.Subtract(t5a, t7a), min, max);
        Vector256<int> r3 = Avx2.Subtract(z, Mul181(Avx2.Add(t2, t3))), r4 = Mul181(Avx2.Subtract(t2, t3));
        Vector256<int> r2 = Mul181(Avx2.Add(t6, t7)), r5 = Avx2.Subtract(z, Mul181(Avx2.Subtract(t6, t7)));

        if (flip)
        {
            c[o] = r7; c[o + s] = r6; c[o + (2 * s)] = r5; c[o + (3 * s)] = r4;
            c[o + (4 * s)] = r3; c[o + (5 * s)] = r2; c[o + (6 * s)] = r1; c[o + (7 * s)] = r0;
        }
        else
        {
            c[o] = r0; c[o + s] = r1; c[o + (2 * s)] = r2; c[o + (3 * s)] = r3;
            c[o + (4 * s)] = r4; c[o + (5 * s)] = r5; c[o + (6 * s)] = r6; c[o + (7 * s)] = r7;
        }
    }

    [SkipLocalsInit]
    private static void InvAdst16_256(Vector256<int>* c, int o, int s, Vector256<int> min, Vector256<int> max, bool flip)
    {
        Vector256<int>* inp = stackalloc Vector256<int>[16];
        for (int i = 0; i < 16; i++) inp[i] = c[o + (i * s)];

        Vector256<int> t0 = Avx2.Add(MulAdd12(inp[15], -5, inp[0], 201), inp[15]);
        Vector256<int> t1 = Avx2.Subtract(MulAdd12(inp[15], 201, inp[0], 5), inp[0]);
        Vector256<int> t2 = Avx2.Add(MulAdd12(inp[13], -123, inp[2], 995), inp[13]);
        Vector256<int> t3 = Avx2.Subtract(MulAdd12(inp[13], 995, inp[2], 123), inp[2]);
        Vector256<int> t4 = Avx2.Add(MulAdd12(inp[11], -393, inp[4], 1751), inp[11]);
        Vector256<int> t5 = Avx2.Subtract(MulAdd12(inp[11], 1751, inp[4], 393), inp[4]);
        Vector256<int> t6 = MulAdd11(inp[9], 1645, inp[6], 1220);
        Vector256<int> t7 = MulAdd11(inp[9], 1220, inp[6], -1645);
        Vector256<int> t8 = Avx2.Add(MulAdd12(inp[7], 2751, inp[8], -1061), inp[8]);
        Vector256<int> t9 = Avx2.Add(MulAdd12(inp[7], -1061, inp[8], -2751), inp[7]);
        Vector256<int> t10 = Avx2.Add(MulAdd12(inp[5], 2106, inp[10], -583), inp[10]);
        Vector256<int> t11 = Avx2.Add(MulAdd12(inp[5], -583, inp[10], -2106), inp[5]);
        Vector256<int> t12 = Avx2.Add(MulAdd12(inp[3], 1380, inp[12], -239), inp[12]);
        Vector256<int> t13 = Avx2.Add(MulAdd12(inp[3], -239, inp[12], -1380), inp[3]);
        Vector256<int> t14 = Avx2.Add(MulAdd12(inp[1], 601, inp[14], -44), inp[14]);
        Vector256<int> t15 = Avx2.Add(MulAdd12(inp[1], -44, inp[14], -601), inp[1]);

        Vector256<int> t0a = Clamp256(Avx2.Add(t0, t8), min, max), t1a = Clamp256(Avx2.Add(t1, t9), min, max);
        Vector256<int> t2a = Clamp256(Avx2.Add(t2, t10), min, max), t3a = Clamp256(Avx2.Add(t3, t11), min, max);
        Vector256<int> t4a = Clamp256(Avx2.Add(t4, t12), min, max), t5a = Clamp256(Avx2.Add(t5, t13), min, max);
        Vector256<int> t6a = Clamp256(Avx2.Add(t6, t14), min, max), t7a = Clamp256(Avx2.Add(t7, t15), min, max);
        Vector256<int> t8a = Clamp256(Avx2.Subtract(t0, t8), min, max), t9a = Clamp256(Avx2.Subtract(t1, t9), min, max);
        Vector256<int> t10a = Clamp256(Avx2.Subtract(t2, t10), min, max), t11a = Clamp256(Avx2.Subtract(t3, t11), min, max);
        Vector256<int> t12a = Clamp256(Avx2.Subtract(t4, t12), min, max), t13a = Clamp256(Avx2.Subtract(t5, t13), min, max);
        Vector256<int> t14a = Clamp256(Avx2.Subtract(t6, t14), min, max), t15a = Clamp256(Avx2.Subtract(t7, t15), min, max);

        t8 = Avx2.Add(MulAdd12(t8a, -79, t9a, 799), t8a);
        t9 = Avx2.Subtract(MulAdd12(t8a, 799, t9a, 79), t9a);
        t10 = Avx2.Add(MulAdd12(t10a, 2276, t11a, -690), t11a);
        t11 = Avx2.Add(MulAdd12(t10a, -690, t11a, -2276), t10a);
        t12 = Avx2.Add(MulAdd12(t13a, -79, t12a, -799), t13a);
        t13 = Avx2.Add(MulAdd12(t13a, 799, t12a, -79), t12a);
        t14 = Avx2.Subtract(MulAdd12(t15a, 2276, t14a, 690), t14a);
        t15 = Avx2.Add(MulAdd12(t15a, -690, t14a, 2276), t15a);

        t0 = Clamp256(Avx2.Add(t0a, t4a), min, max); t1 = Clamp256(Avx2.Add(t1a, t5a), min, max);
        t2 = Clamp256(Avx2.Add(t2a, t6a), min, max); t3 = Clamp256(Avx2.Add(t3a, t7a), min, max);
        t4 = Clamp256(Avx2.Subtract(t0a, t4a), min, max); t5 = Clamp256(Avx2.Subtract(t1a, t5a), min, max);
        t6 = Clamp256(Avx2.Subtract(t2a, t6a), min, max); t7 = Clamp256(Avx2.Subtract(t3a, t7a), min, max);
        t8a = Clamp256(Avx2.Add(t8, t12), min, max); t9a = Clamp256(Avx2.Add(t9, t13), min, max);
        t10a = Clamp256(Avx2.Add(t10, t14), min, max); t11a = Clamp256(Avx2.Add(t11, t15), min, max);
        t12a = Clamp256(Avx2.Subtract(t8, t12), min, max); t13a = Clamp256(Avx2.Subtract(t9, t13), min, max);
        t14a = Clamp256(Avx2.Subtract(t10, t14), min, max); t15a = Clamp256(Avx2.Subtract(t11, t15), min, max);

        t4a = Avx2.Add(MulAdd12(t4, -312, t5, 1567), t4);
        t5a = Avx2.Subtract(MulAdd12(t4, 1567, t5, 312), t5);
        t6a = Avx2.Add(MulAdd12(t7, -312, t6, -1567), t7);
        t7a = Avx2.Add(MulAdd12(t7, 1567, t6, -312), t6);
        t12 = Avx2.Add(MulAdd12(t12a, -312, t13a, 1567), t12a);
        t13 = Avx2.Subtract(MulAdd12(t12a, 1567, t13a, 312), t13a);
        t14 = Avx2.Add(MulAdd12(t15a, -312, t14a, -1567), t15a);
        t15 = Avx2.Add(MulAdd12(t15a, 1567, t14a, -312), t14a);

        Vector256<int> z = Vector256<int>.Zero;
        Vector256<int> r0 = Clamp256(Avx2.Add(t0, t2), min, max), r15 = Avx2.Subtract(z, Clamp256(Avx2.Add(t1, t3), min, max));
        t2a = Clamp256(Avx2.Subtract(t0, t2), min, max); t3a = Clamp256(Avx2.Subtract(t1, t3), min, max);
        Vector256<int> r3 = Avx2.Subtract(z, Clamp256(Avx2.Add(t4a, t6a), min, max)), r12 = Clamp256(Avx2.Add(t5a, t7a), min, max);
        t6 = Clamp256(Avx2.Subtract(t4a, t6a), min, max); t7 = Clamp256(Avx2.Subtract(t5a, t7a), min, max);
        Vector256<int> r1 = Avx2.Subtract(z, Clamp256(Avx2.Add(t8a, t10a), min, max)), r14 = Clamp256(Avx2.Add(t9a, t11a), min, max);
        t10 = Clamp256(Avx2.Subtract(t8a, t10a), min, max); t11 = Clamp256(Avx2.Subtract(t9a, t11a), min, max);
        Vector256<int> r2 = Clamp256(Avx2.Add(t12, t14), min, max), r13 = Avx2.Subtract(z, Clamp256(Avx2.Add(t13, t15), min, max));
        t14a = Clamp256(Avx2.Subtract(t12, t14), min, max); t15a = Clamp256(Avx2.Subtract(t13, t15), min, max);

        inp[0] = r0; inp[1] = r1; inp[2] = r2; inp[3] = r3;
        inp[4] = Mul181(Avx2.Add(t6, t7));
        inp[5] = Avx2.Subtract(z, Mul181(Avx2.Add(t14a, t15a)));
        inp[6] = Mul181(Avx2.Add(t10, t11));
        inp[7] = Avx2.Subtract(z, Mul181(Avx2.Add(t2a, t3a)));
        inp[8] = Mul181(Avx2.Subtract(t2a, t3a));
        inp[9] = Avx2.Subtract(z, Mul181(Avx2.Subtract(t10, t11)));
        inp[10] = Mul181(Avx2.Subtract(t14a, t15a));
        inp[11] = Avx2.Subtract(z, Mul181(Avx2.Subtract(t6, t7)));
        inp[12] = r12; inp[13] = r13; inp[14] = r14; inp[15] = r15;
        for (int i = 0; i < 16; i++)
            c[o + ((flip ? 15 - i : i) * s)] = inp[i];
    }

    private static void InvIdentity8_256(Vector256<int>* c, int o, int s)
    {
        for (int i = 0; i < 8; i++) c[o + (i * s)] = Avx2.ShiftLeftLogical(c[o + (i * s)], 1);
    }

    private static void InvIdentity16_256(Vector256<int>* c, int o, int s)
    {
        Vector256<int> v1697 = Vector256.Create(1697), v1024 = Vector256.Create(1024);
        for (int i = 0; i < 16; i++)
        {
            Vector256<int> v = c[o + (i * s)];
            c[o + (i * s)] = Avx2.Add(Avx2.ShiftLeftLogical(v, 1), Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(v, v1697), v1024), 11));
        }
    }

    private static void InvIdentity32_256(Vector256<int>* c, int o, int s)
    {
        for (int i = 0; i < 32; i++) c[o + (i * s)] = Avx2.ShiftLeftLogical(c[o + (i * s)], 2);
    }
}
