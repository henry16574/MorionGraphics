// Ported from dav1d 1.4.1 src/itx_1d.c & src/itx_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryAddInverseTransformLargeDctByteVector128(
        Span<byte> dst, int dstOffset, int stride, Span<int> coeff, int w, int h, int shift, int rnd,
        bool isRect2, int[]? scratchTmp)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || (w <= 32 && h <= 32) ||
            (w != 32 && w != 64) || (h != 32 && h != 64))
            return false;

        int sw = Math.Min(w, 32);
        int sh = Math.Min(h, 32);
        int need = w * sh;
        int[]? rented = (scratchTmp is not null && scratchTmp.Length >= need) ? null : ArrayPool<int>.Shared.Rent(need);
        Span<int> tmp = rented is null ? scratchTmp.AsSpan(0, need) : rented.AsSpan(0, need);
        try
        {
            tmp.Clear();
            Vector128<int> vMin = Vector128.Create((int)short.MinValue);
            Vector128<int> vMax = Vector128.Create((int)short.MaxValue);
            Vector128<int> vRnd = Vector128.Create(rnd);
            Vector128<int> v181 = Vector128.Create(181);
            Vector128<int> v128 = Vector128.Create(128);
            Vector128<int> vZero = Vector128<int>.Zero;
            ref byte dBase = ref MemoryMarshal.GetReference(dst);
            ref int cRef = ref MemoryMarshal.GetReference(coeff);
            ref int tRef = ref MemoryMarshal.GetReference(tmp);

            Span<Vector128<int>> hVec = stackalloc Vector128<int>[64];
            for (int y = 0; y < sh; y += 4)
            {
                Vector128<int> anyNz = vZero;
                if (isRect2)
                {
                    for (int x = 0; x < sw; x++)
                    {
                        Vector128<int> v = Vector128.LoadUnsafe(ref cRef, (nuint)((x * sh) + y));
                        anyNz |= v;
                        hVec[x] = Vector128.ShiftRightArithmetic(MulInt4_V128(v, v181) + v128, 8);
                    }
                }
                else
                {
                    for (int x = 0; x < sw; x++)
                    {
                        Vector128<int> v = Vector128.LoadUnsafe(ref cRef, (nuint)((x * sh) + y));
                        anyNz |= v;
                        hVec[x] = v;
                    }
                }
                if (Vector128.EqualsAll(anyNz, vZero)) continue;

                if (w == 64) InvDct64_V128(hVec, vMin, vMax);
                else InvDct32_V128(hVec, 0, 1, vMin, vMax);

                for (int x = 0; x < w; x += 4)
                {
                    Vector128<int> r0 = Clamp_V128(ShiftRightVar_V128(hVec[x + 0] + vRnd, shift), vMin, vMax);
                    Vector128<int> r1 = Clamp_V128(ShiftRightVar_V128(hVec[x + 1] + vRnd, shift), vMin, vMax);
                    Vector128<int> r2 = Clamp_V128(ShiftRightVar_V128(hVec[x + 2] + vRnd, shift), vMin, vMax);
                    Vector128<int> r3 = Clamp_V128(ShiftRightVar_V128(hVec[x + 3] + vRnd, shift), vMin, vMax);
                    Transpose4x4_V128(ref r0, ref r1, ref r2, ref r3);
                    r0.StoreUnsafe(ref tRef, (nuint)(((y + 0) * w) + x));
                    r1.StoreUnsafe(ref tRef, (nuint)(((y + 1) * w) + x));
                    r2.StoreUnsafe(ref tRef, (nuint)(((y + 2) * w) + x));
                    r3.StoreUnsafe(ref tRef, (nuint)(((y + 3) * w) + x));
                }
            }
            coeff.Slice(0, sw * sh).Clear();

            for (int x = 0; x < w; x += 4)
            {
                Vector128<int> anyNz = vZero;
                for (int y = 0; y < sh; y++)
                {
                    Vector128<int> v = Vector128.LoadUnsafe(ref tRef, (nuint)((y * w) + x));
                    anyNz |= v;
                    hVec[y] = v;
                }
                if (Vector128.EqualsAll(anyNz, vZero)) continue;

                if (h == 64)
                {
                    InvDct64_V128(hVec, vMin, vMax);
                    for (int y = 0; y < 64; y++)
                        Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride) + x)), hVec[y]);
                }
                else
                {
                    InvDct32_V128(hVec, 0, 1, vMin, vMax);
                    for (int y = 0; y < 32; y++)
                        Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride) + x)), hVec[y]);
                }
            }
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }



    private static void InvDct32_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max, bool tx64 = false)
    {
        InvDct16_V128(c, o, s << 1, min, max);
        Vector128<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector128<int> in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];

        Vector128<int> t16a, t17a, t18a, t19a, t20a, t21a, t22a, t23a;
        Vector128<int> t24a, t25a, t26a, t27a, t28a, t29a, t30a, t31a;
        if (tx64)
        {
            t16a = Mul12_V128(in1, 201); t17a = Mul12_V128(in15, -2751);
            t18a = Mul12_V128(in9, 1751); t19a = Mul12_V128(in7, -1380);
            t20a = Mul12_V128(in5, 995); t21a = Mul12_V128(in11, -2106);
            t22a = Mul12_V128(in13, 2440); t23a = Mul12_V128(in3, -601);
            t24a = Mul12_V128(in3, 4052); t25a = Mul12_V128(in13, 3290);
            t26a = Mul12_V128(in11, 3513); t27a = Mul12_V128(in5, 3973);
            t28a = Mul12_V128(in7, 3857); t29a = Mul12_V128(in9, 3703);
            t30a = Mul12_V128(in15, 3035); t31a = Mul12_V128(in1, 4091);
        }
        else
        {
            Vector128<int> in17 = c[o + (17 * s)], in19 = c[o + (19 * s)], in21 = c[o + (21 * s)], in23 = c[o + (23 * s)];
            Vector128<int> in25 = c[o + (25 * s)], in27 = c[o + (27 * s)], in29 = c[o + (29 * s)], in31 = c[o + (31 * s)];

            t16a = MulAdd12_V128(in1, 201, in31, 5) - in31;
            t17a = MulAdd12_V128(in17, -1061, in15, -2751) + in17;
            t18a = MulAdd12_V128(in9, 1751, in23, 393) - in23;
            t19a = MulAdd12_V128(in25, -239, in7, -1380) + in25;
            t20a = MulAdd12_V128(in5, 995, in27, 123) - in27;
            t21a = MulAdd12_V128(in21, -583, in11, -2106) + in21;
            t22a = MulAdd11_V128(in13, 1220, in19, -1645);
            t23a = MulAdd12_V128(in29, -44, in3, -601) + in29;
            t24a = MulAdd12_V128(in29, 601, in3, -44) + in3;
            t25a = MulAdd11_V128(in13, 1645, in19, 1220);
            t26a = MulAdd12_V128(in21, 2106, in11, -583) + in11;
            t27a = MulAdd12_V128(in5, -123, in27, 995) + in5;
            t28a = MulAdd12_V128(in25, 1380, in7, -239) + in7;
            t29a = MulAdd12_V128(in9, -393, in23, 1751) + in9;
            t30a = MulAdd12_V128(in17, 2751, in15, -1061) + in15;
            t31a = MulAdd12_V128(in1, -5, in31, 201) + in1;
        }

        Vector128<int> t16 = Clamp_V128(t16a + t17a, min, max), t17 = Clamp_V128(t16a - t17a, min, max);
        Vector128<int> t18 = Clamp_V128(t19a - t18a, min, max), t19 = Clamp_V128(t19a + t18a, min, max);
        Vector128<int> t20 = Clamp_V128(t20a + t21a, min, max), t21 = Clamp_V128(t20a - t21a, min, max);
        Vector128<int> t22 = Clamp_V128(t23a - t22a, min, max), t23 = Clamp_V128(t23a + t22a, min, max);
        Vector128<int> t24 = Clamp_V128(t24a + t25a, min, max), t25 = Clamp_V128(t24a - t25a, min, max);
        Vector128<int> t26 = Clamp_V128(t27a - t26a, min, max), t27 = Clamp_V128(t27a + t26a, min, max);
        Vector128<int> t28 = Clamp_V128(t28a + t29a, min, max), t29 = Clamp_V128(t28a - t29a, min, max);
        Vector128<int> t30 = Clamp_V128(t31a - t30a, min, max), t31 = Clamp_V128(t31a + t30a, min, max);

        t17a = MulAdd12_V128(t30, 799, t17, 79) - t17;
        t30a = MulAdd12_V128(t30, -79, t17, 799) + t30;
        t18a = MulAdd12_V128(t29, 79, t18, -799) - t29;
        t29a = MulAdd12_V128(t29, 799, t18, 79) - t18;
        t21a = MulAdd11_V128(t26, 1703, t21, -1138);
        t26a = MulAdd11_V128(t26, 1138, t21, 1703);
        t22a = MulAdd11_V128(t25, -1138, t22, -1703);
        t25a = MulAdd11_V128(t25, 1703, t22, -1138);

        t16a = Clamp_V128(t16 + t19, min, max); t17 = Clamp_V128(t17a + t18a, min, max);
        t18 = Clamp_V128(t17a - t18a, min, max); t19a = Clamp_V128(t16 - t19, min, max);
        t20a = Clamp_V128(t23 - t20, min, max); t21 = Clamp_V128(t22a - t21a, min, max);
        t22 = Clamp_V128(t22a + t21a, min, max); t23a = Clamp_V128(t23 + t20, min, max);
        t24a = Clamp_V128(t24 + t27, min, max); t25 = Clamp_V128(t25a + t26a, min, max);
        t26 = Clamp_V128(t25a - t26a, min, max); t27a = Clamp_V128(t24 - t27, min, max);
        t28a = Clamp_V128(t31 - t28, min, max); t29 = Clamp_V128(t30a - t29a, min, max);
        t30 = Clamp_V128(t30a + t29a, min, max); t31a = Clamp_V128(t31 + t28, min, max);

        t18a = MulAdd12_V128(t29, 1567, t18, 312) - t18;
        t29a = MulAdd12_V128(t29, -312, t18, 1567) + t29;
        t19 = MulAdd12_V128(t28a, 1567, t19a, 312) - t19a;
        t28 = MulAdd12_V128(t28a, -312, t19a, 1567) + t28a;
        t20 = MulAdd12_V128(t27a, 312, t20a, -1567) - t27a;
        t27 = MulAdd12_V128(t27a, 1567, t20a, 312) - t20a;
        t21a = MulAdd12_V128(t26, 312, t21, -1567) - t26;
        t26a = MulAdd12_V128(t26, 1567, t21, 312) - t21;

        t16 = Clamp_V128(t16a + t23a, min, max); t17a = Clamp_V128(t17 + t22, min, max);
        t18 = Clamp_V128(t18a + t21a, min, max); t19a = Clamp_V128(t19 + t20, min, max);
        t20a = Clamp_V128(t19 - t20, min, max); t21 = Clamp_V128(t18a - t21a, min, max);
        t22a = Clamp_V128(t17 - t22, min, max); t23 = Clamp_V128(t16a - t23a, min, max);
        t24 = Clamp_V128(t31a - t24a, min, max); t25a = Clamp_V128(t30 - t25, min, max);
        t26 = Clamp_V128(t29a - t26a, min, max); t27a = Clamp_V128(t28 - t27, min, max);
        t28a = Clamp_V128(t28 + t27, min, max); t29 = Clamp_V128(t29a + t26a, min, max);
        t30a = Clamp_V128(t30 + t25, min, max); t31 = Clamp_V128(t31a + t24a, min, max);

        t20 = Mul181_V128(t27a - t20a); t27 = Mul181_V128(t27a + t20a);
        t21a = Mul181_V128(t26 - t21); t26a = Mul181_V128(t26 + t21);
        t22 = Mul181_V128(t25a - t22a); t25 = Mul181_V128(t25a + t22a);
        t23a = Mul181_V128(t24 - t23); t24a = Mul181_V128(t24 + t23);

        Span<Vector128<int>> odd = stackalloc Vector128<int>[16];
        odd[0] = t31; odd[1] = t30a; odd[2] = t29; odd[3] = t28a;
        odd[4] = t27; odd[5] = t26a; odd[6] = t25; odd[7] = t24a;
        odd[8] = t23a; odd[9] = t22; odd[10] = t21a; odd[11] = t20;
        odd[12] = t19a; odd[13] = t18; odd[14] = t17a; odd[15] = t16;

        Span<Vector128<int>> ev = stackalloc Vector128<int>[16];
        for (int i = 0; i < 16; i++) ev[i] = c[o + (i * 2 * s)];
        for (int i = 0; i < 16; i++)
        {
            Vector128<int> od = odd[i];
            c[o + (i * s)] = Clamp_V128(ev[i] + od, min, max);
            c[o + ((31 - i) * s)] = Clamp_V128(ev[i] - od, min, max);
        }
    }

    private static void InvDct64_V128(Span<Vector128<int>> c, Vector128<int> min, Vector128<int> max)
    {
        Vector128<int> vZero = Vector128<int>.Zero;
        c[32] = vZero; c[36] = vZero; c[40] = vZero; c[44] = vZero;
        c[48] = vZero; c[52] = vZero; c[56] = vZero; c[60] = vZero;

        InvDct32_V128(c, 0, 2, min, max, tx64: true);

        Span<Vector128<int>> inp = stackalloc Vector128<int>[16];
        for (int i = 0; i < 16; i++) inp[i] = c[(2 * i) + 1];

        Vector128<int> t32a = Mul12_V128(inp[0], 101), t33a = Mul12_V128(inp[15], -2824);
        Vector128<int> t34a = Mul12_V128(inp[8], 1660), t35a = Mul12_V128(inp[7], -1474);
        Vector128<int> t36a = Mul12_V128(inp[4], 897), t37a = Mul12_V128(inp[11], -2191);
        Vector128<int> t38a = Mul12_V128(inp[12], 2359), t39a = Mul12_V128(inp[3], -700);
        Vector128<int> t40a = Mul12_V128(inp[2], 501), t41a = Mul12_V128(inp[13], -2520);
        Vector128<int> t42a = Mul12_V128(inp[10], 2019), t43a = Mul12_V128(inp[5], -1092);
        Vector128<int> t44a = Mul12_V128(inp[6], 1285), t45a = Mul12_V128(inp[9], -1842);
        Vector128<int> t46a = Mul12_V128(inp[14], 2675), t47a = Mul12_V128(inp[1], -301);
        Vector128<int> t48a = Mul12_V128(inp[1], 4085), t49a = Mul12_V128(inp[14], 3102);
        Vector128<int> t50a = Mul12_V128(inp[9], 3659), t51a = Mul12_V128(inp[6], 3889);
        Vector128<int> t52a = Mul12_V128(inp[5], 3948), t53a = Mul12_V128(inp[10], 3564);
        Vector128<int> t54a = Mul12_V128(inp[13], 3229), t55a = Mul12_V128(inp[2], 4065);
        Vector128<int> t56a = Mul12_V128(inp[3], 4036), t57a = Mul12_V128(inp[12], 3349);
        Vector128<int> t58a = Mul12_V128(inp[11], 3461), t59a = Mul12_V128(inp[4], 3996);
        Vector128<int> t60a = Mul12_V128(inp[7], 3822), t61a = Mul12_V128(inp[8], 3745);
        Vector128<int> t62a = Mul12_V128(inp[15], 2967), t63a = Mul12_V128(inp[0], 4095);

        Vector128<int> t32 = Clamp_V128(t32a + t33a, min, max), t33 = Clamp_V128(t32a - t33a, min, max);
        Vector128<int> t34 = Clamp_V128(t35a - t34a, min, max), t35 = Clamp_V128(t35a + t34a, min, max);
        Vector128<int> t36 = Clamp_V128(t36a + t37a, min, max), t37 = Clamp_V128(t36a - t37a, min, max);
        Vector128<int> t38 = Clamp_V128(t39a - t38a, min, max), t39 = Clamp_V128(t39a + t38a, min, max);
        Vector128<int> t40 = Clamp_V128(t40a + t41a, min, max), t41 = Clamp_V128(t40a - t41a, min, max);
        Vector128<int> t42 = Clamp_V128(t43a - t42a, min, max), t43 = Clamp_V128(t43a + t42a, min, max);
        Vector128<int> t44 = Clamp_V128(t44a + t45a, min, max), t45 = Clamp_V128(t44a - t45a, min, max);
        Vector128<int> t46 = Clamp_V128(t47a - t46a, min, max), t47 = Clamp_V128(t47a + t46a, min, max);
        Vector128<int> t48 = Clamp_V128(t48a + t49a, min, max), t49 = Clamp_V128(t48a - t49a, min, max);
        Vector128<int> t50 = Clamp_V128(t51a - t50a, min, max), t51 = Clamp_V128(t51a + t50a, min, max);
        Vector128<int> t52 = Clamp_V128(t52a + t53a, min, max), t53 = Clamp_V128(t52a - t53a, min, max);
        Vector128<int> t54 = Clamp_V128(t55a - t54a, min, max), t55 = Clamp_V128(t55a + t54a, min, max);
        Vector128<int> t56 = Clamp_V128(t56a + t57a, min, max), t57 = Clamp_V128(t56a - t57a, min, max);
        Vector128<int> t58 = Clamp_V128(t59a - t58a, min, max), t59 = Clamp_V128(t59a + t58a, min, max);
        Vector128<int> t60 = Clamp_V128(t60a + t61a, min, max), t61 = Clamp_V128(t60a - t61a, min, max);
        Vector128<int> t62 = Clamp_V128(t63a - t62a, min, max), t63 = Clamp_V128(t63a + t62a, min, max);

        t33a = MulAdd12_V128(t33, 20, t62, 401) - t33;
        t34a = MulAdd12_V128(t34, -401, t61, 20) - t61;
        t37a = MulAdd11_V128(t37, -1299, t58, 1583);
        t38a = MulAdd11_V128(t38, -1583, t57, -1299);
        t41a = MulAdd12_V128(t41, 484, t54, 1931) - t41;
        t42a = MulAdd12_V128(t42, -1931, t53, 484) - t53;
        t45a = MulAdd12_V128(t45, -1189, t50, -176) + t50;
        t46a = MulAdd12_V128(t46, 176, t49, -1189) - t46;
        t49a = MulAdd12_V128(t46, -1189, t49, -176) + t49;
        t50a = MulAdd12_V128(t45, -176, t50, 1189) + t45;
        t53a = MulAdd12_V128(t42, 484, t53, 1931) - t42;
        t54a = MulAdd12_V128(t41, 1931, t54, -484) + t54;
        t57a = MulAdd11_V128(t38, -1299, t57, 1583);
        t58a = MulAdd11_V128(t37, 1583, t58, 1299);
        t61a = MulAdd12_V128(t34, 20, t61, 401) - t34;
        t62a = MulAdd12_V128(t33, 401, t62, -20) + t62;

        t32a = Clamp_V128(t32 + t35, min, max); t33 = Clamp_V128(t33a + t34a, min, max); t34 = Clamp_V128(t33a - t34a, min, max); t35a = Clamp_V128(t32 - t35, min, max);
        t36a = Clamp_V128(t39 - t36, min, max); t37 = Clamp_V128(t38a - t37a, min, max); t38 = Clamp_V128(t38a + t37a, min, max); t39a = Clamp_V128(t39 + t36, min, max);
        t40a = Clamp_V128(t40 + t43, min, max); t41 = Clamp_V128(t41a + t42a, min, max); t42 = Clamp_V128(t41a - t42a, min, max); t43a = Clamp_V128(t40 - t43, min, max);
        t44a = Clamp_V128(t47 - t44, min, max); t45 = Clamp_V128(t46a - t45a, min, max); t46 = Clamp_V128(t46a + t45a, min, max); t47a = Clamp_V128(t47 + t44, min, max);
        t48a = Clamp_V128(t48 + t51, min, max); t49 = Clamp_V128(t49a + t50a, min, max); t50 = Clamp_V128(t49a - t50a, min, max); t51a = Clamp_V128(t48 - t51, min, max);
        t52a = Clamp_V128(t55 - t52, min, max); t53 = Clamp_V128(t54a - t53a, min, max); t54 = Clamp_V128(t54a + t53a, min, max); t55a = Clamp_V128(t55 + t52, min, max);
        t56a = Clamp_V128(t56 + t59, min, max); t57 = Clamp_V128(t57a + t58a, min, max); t58 = Clamp_V128(t57a - t58a, min, max); t59a = Clamp_V128(t56 - t59, min, max);
        t60a = Clamp_V128(t63 - t60, min, max); t61 = Clamp_V128(t62a - t61a, min, max); t62 = Clamp_V128(t62a + t61a, min, max); t63a = Clamp_V128(t63 + t60, min, max);

        t34a = MulAdd12_V128(t34, 79, t61, 799) - t34;
        t35 = MulAdd12_V128(t35a, 79, t60a, 799) - t35a;
        t36 = MulAdd12_V128(t36a, -799, t59a, 79) - t59a;
        t37a = MulAdd12_V128(t37, -799, t58, 79) - t58;
        t42a = MulAdd11_V128(t42, -1138, t53, 1703);
        t43 = MulAdd11_V128(t43a, -1138, t52a, 1703);
        t44 = MulAdd11_V128(t44a, -1703, t51a, -1138);
        t45a = MulAdd11_V128(t45, -1703, t50, -1138);
        t50a = MulAdd11_V128(t45, -1138, t50, 1703);
        t51 = MulAdd11_V128(t44a, -1138, t51a, 1703);
        t52 = MulAdd11_V128(t43a, 1703, t52a, 1138);
        t53a = MulAdd11_V128(t42, 1703, t53, 1138);
        t58a = MulAdd12_V128(t37, 79, t58, 799) - t37;
        t59 = MulAdd12_V128(t36a, 79, t59a, 799) - t36a;
        t60 = MulAdd12_V128(t35a, 799, t60a, -79) + t60a;
        t61a = MulAdd12_V128(t34, 799, t61, -79) + t61;

        t32 = Clamp_V128(t32a + t39a, min, max); t33a = Clamp_V128(t33 + t38, min, max); t34 = Clamp_V128(t34a + t37a, min, max); t35a = Clamp_V128(t35 + t36, min, max);
        t36a = Clamp_V128(t35 - t36, min, max); t37 = Clamp_V128(t34a - t37a, min, max); t38a = Clamp_V128(t33 - t38, min, max); t39 = Clamp_V128(t32a - t39a, min, max);
        t40 = Clamp_V128(t47a - t40a, min, max); t41a = Clamp_V128(t46 - t41, min, max); t42 = Clamp_V128(t45a - t42a, min, max); t43a = Clamp_V128(t44 - t43, min, max);
        t44a = Clamp_V128(t44 + t43, min, max); t45 = Clamp_V128(t45a + t42a, min, max); t46a = Clamp_V128(t46 + t41, min, max); t47 = Clamp_V128(t47a + t40a, min, max);
        t48 = Clamp_V128(t48a + t55a, min, max); t49a = Clamp_V128(t49 + t54, min, max); t50 = Clamp_V128(t50a + t53a, min, max); t51a = Clamp_V128(t51 + t52, min, max);
        t52a = Clamp_V128(t51 - t52, min, max); t53 = Clamp_V128(t50a - t53a, min, max); t54a = Clamp_V128(t49 - t54, min, max); t55 = Clamp_V128(t48a - t55a, min, max);
        t56 = Clamp_V128(t63a - t56a, min, max); t57a = Clamp_V128(t62 - t57, min, max); t58 = Clamp_V128(t61a - t58a, min, max); t59a = Clamp_V128(t60 - t59, min, max);
        t60a = Clamp_V128(t60 + t59, min, max); t61 = Clamp_V128(t61a + t58a, min, max); t62a = Clamp_V128(t62 + t57, min, max); t63 = Clamp_V128(t63a + t56a, min, max);

        t36 = MulAdd12_V128(t36a, 312, t59a, 1567) - t36a;
        t37a = MulAdd12_V128(t37, 312, t58, 1567) - t37;
        t38 = MulAdd12_V128(t38a, 312, t57a, 1567) - t38a;
        t39a = MulAdd12_V128(t39, 312, t56, 1567) - t39;
        t40a = MulAdd12_V128(t40, -1567, t55, 312) - t55;
        t41 = MulAdd12_V128(t41a, -1567, t54a, 312) - t54a;
        t42a = MulAdd12_V128(t42, -1567, t53, 312) - t53;
        t43 = MulAdd12_V128(t43a, -1567, t52a, 312) - t52a;
        t52 = MulAdd12_V128(t43a, 312, t52a, 1567) - t43a;
        t53a = MulAdd12_V128(t42, 312, t53, 1567) - t42;
        t54 = MulAdd12_V128(t41a, 312, t54a, 1567) - t41a;
        t55a = MulAdd12_V128(t40, 312, t55, 1567) - t40;
        t56a = MulAdd12_V128(t39, 1567, t56, -312) + t56;
        t57 = MulAdd12_V128(t38a, 1567, t57a, -312) + t57a;
        t58a = MulAdd12_V128(t37, 1567, t58, -312) + t58;
        t59 = MulAdd12_V128(t36a, 1567, t59a, -312) + t59a;

        t32a = Clamp_V128(t32 + t47, min, max); t33 = Clamp_V128(t33a + t46a, min, max); t34a = Clamp_V128(t34 + t45, min, max); t35 = Clamp_V128(t35a + t44a, min, max);
        t36a = Clamp_V128(t36 + t43, min, max); t37 = Clamp_V128(t37a + t42a, min, max); t38a = Clamp_V128(t38 + t41, min, max); t39 = Clamp_V128(t39a + t40a, min, max);
        t40 = Clamp_V128(t39a - t40a, min, max); t41a = Clamp_V128(t38 - t41, min, max); t42 = Clamp_V128(t37a - t42a, min, max); t43a = Clamp_V128(t36 - t43, min, max);
        t44 = Clamp_V128(t35a - t44a, min, max); t45a = Clamp_V128(t34 - t45, min, max); t46 = Clamp_V128(t33a - t46a, min, max); t47a = Clamp_V128(t32 - t47, min, max);
        t48a = Clamp_V128(t63 - t48, min, max); t49 = Clamp_V128(t62a - t49a, min, max); t50a = Clamp_V128(t61 - t50, min, max); t51 = Clamp_V128(t60a - t51a, min, max);
        t52a = Clamp_V128(t59 - t52, min, max); t53 = Clamp_V128(t58a - t53a, min, max); t54a = Clamp_V128(t57 - t54, min, max); t55 = Clamp_V128(t56a - t55a, min, max);
        t56 = Clamp_V128(t56a + t55a, min, max); t57a = Clamp_V128(t57 + t54, min, max); t58 = Clamp_V128(t58a + t53a, min, max); t59a = Clamp_V128(t59 + t52, min, max);
        t60 = Clamp_V128(t60a + t51a, min, max); t61a = Clamp_V128(t61 + t50, min, max); t62 = Clamp_V128(t62a + t49a, min, max); t63a = Clamp_V128(t63 + t48, min, max);

        t40a = Mul181_V128(t55 - t40); t41 = Mul181_V128(t54a - t41a);
        t42a = Mul181_V128(t53 - t42); t43 = Mul181_V128(t52a - t43a);
        t44a = Mul181_V128(t51 - t44); t45 = Mul181_V128(t50a - t45a);
        t46a = Mul181_V128(t49 - t46); t47 = Mul181_V128(t48a - t47a);
        t48 = Mul181_V128(t47a + t48a); t49a = Mul181_V128(t46 + t49);
        t50 = Mul181_V128(t45a + t50a); t51a = Mul181_V128(t44 + t51);
        t52 = Mul181_V128(t43a + t52a); t53a = Mul181_V128(t42 + t53);
        t54 = Mul181_V128(t41a + t54a); t55a = Mul181_V128(t40 + t55);

        Span<Vector128<int>> odd = stackalloc Vector128<int>[32];
        odd[0] = t63a; odd[1] = t62; odd[2] = t61a; odd[3] = t60;
        odd[4] = t59a; odd[5] = t58; odd[6] = t57a; odd[7] = t56;
        odd[8] = t55a; odd[9] = t54; odd[10] = t53a; odd[11] = t52;
        odd[12] = t51a; odd[13] = t50; odd[14] = t49a; odd[15] = t48;
        odd[16] = t47; odd[17] = t46a; odd[18] = t45; odd[19] = t44a;
        odd[20] = t43; odd[21] = t42a; odd[22] = t41; odd[23] = t40a;
        odd[24] = t39; odd[25] = t38a; odd[26] = t37; odd[27] = t36a;
        odd[28] = t35; odd[29] = t34a; odd[30] = t33; odd[31] = t32a;

        Span<Vector128<int>> ev = stackalloc Vector128<int>[32];
        for (int i = 0; i < 32; i++) ev[i] = c[i * 2];
        for (int i = 0; i < 32; i++)
        {
            Vector128<int> od = odd[i];
            c[i] = Clamp_V128(ev[i] + od, min, max);
            c[63 - i] = Clamp_V128(ev[i] - od, min, max);
        }
    }
}
