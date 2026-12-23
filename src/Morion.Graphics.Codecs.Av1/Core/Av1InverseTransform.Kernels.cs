// Ported from dav1d 1.4.1 src/itx_1d.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip(int a, int min, int max) => a < min ? min : (a > max ? max : a);

    public static void InvWht4_1d(Span<int> c, int offset, int stride)
    {
        int in0 = c[offset], in1 = c[offset + stride], in2 = c[offset + (2 * stride)], in3 = c[offset + (3 * stride)];
        int t0 = in0 + in1;
        int t2 = in2 - in3;
        int t4 = (t0 - t2) >> 1;
        int t3 = t4 - in3;
        int t1 = t4 - in1;
        c[offset] = t0 - t3;
        c[offset + stride] = t3;
        c[offset + (2 * stride)] = t1;
        c[offset + (3 * stride)] = t2 + t1;
    }

    public static void InvDct4_1d(Span<int> c, int offset, int stride, int min, int max, bool tx64 = false)
    {
        int in0 = c[offset], in1 = c[offset + stride];
        int t0, t1, t2, t3;
        if (tx64)
        {
            t0 = t1 = ((in0 * 181) + 128) >> 8;
            t2 = ((in1 * 1567) + 2048) >> 12;
            t3 = ((in1 * 3784) + 2048) >> 12;
        }
        else
        {
            int in2 = c[offset + (2 * stride)], in3 = c[offset + (3 * stride)];
            t0 = (((in0 + in2) * 181) + 128) >> 8;
            t1 = (((in0 - in2) * 181) + 128) >> 8;
            t2 = (((in1 * 1567) - (in3 * (3784 - 4096)) + 2048) >> 12) - in3;
            t3 = (((in1 * (3784 - 4096)) + (in3 * 1567) + 2048) >> 12) + in1;
        }
        c[offset] = Clip(t0 + t3, min, max);
        c[offset + stride] = Clip(t1 + t2, min, max);
        c[offset + (2 * stride)] = Clip(t1 - t2, min, max);
        c[offset + (3 * stride)] = Clip(t0 - t3, min, max);
    }

    public static void InvDct8_1d(Span<int> c, int o, int s, int min, int max, bool tx64 = false)
    {
        InvDct4_1d(c, o, s << 1, min, max, tx64);
        int in1 = c[o + s], in3 = c[o + (3 * s)];
        int t4a, t5a, t6a, t7a;
        if (tx64)
        {
            t4a = ((in1 * 799) + 2048) >> 12;
            t5a = ((in3 * -2276) + 2048) >> 12;
            t6a = ((in3 * 3406) + 2048) >> 12;
            t7a = ((in1 * 4017) + 2048) >> 12;
        }
        else
        {
            int in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
            t4a = (((in1 * 799) - (in7 * (4017 - 4096)) + 2048) >> 12) - in7;
            t5a = ((in5 * 1703) - (in3 * 1138) + 1024) >> 11;
            t6a = ((in5 * 1138) + (in3 * 1703) + 1024) >> 11;
            t7a = (((in1 * (4017 - 4096)) + (in7 * 799) + 2048) >> 12) + in1;
        }
        int t4 = Clip(t4a + t5a, min, max); t5a = Clip(t4a - t5a, min, max);
        int t7 = Clip(t7a + t6a, min, max); t6a = Clip(t7a - t6a, min, max);
        int t5 = (((t6a - t5a) * 181) + 128) >> 8;
        int t6 = (((t6a + t5a) * 181) + 128) >> 8;
        int t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        c[o] = Clip(t0 + t7, min, max); c[o + s] = Clip(t1 + t6, min, max);
        c[o + (2 * s)] = Clip(t2 + t5, min, max); c[o + (3 * s)] = Clip(t3 + t4, min, max);
        c[o + (4 * s)] = Clip(t3 - t4, min, max); c[o + (5 * s)] = Clip(t2 - t5, min, max);
        c[o + (6 * s)] = Clip(t1 - t6, min, max); c[o + (7 * s)] = Clip(t0 - t7, min, max);
    }

    public static void InvDct16_1d(Span<int> c, int o, int s, int min, int max, bool tx64 = false)
    {
        InvDct8_1d(c, o, s << 1, min, max, tx64);
        int in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        int t8a, t9a, t10a, t11a, t12a, t13a, t14a, t15a;
        if (tx64)
        {
            t8a = ((in1 * 401) + 2048) >> 12; t9a = ((in7 * -2598) + 2048) >> 12;
            t10a = ((in5 * 1931) + 2048) >> 12; t11a = ((in3 * -1189) + 2048) >> 12;
            t12a = ((in3 * 3920) + 2048) >> 12; t13a = ((in5 * 3612) + 2048) >> 12;
            t14a = ((in7 * 3166) + 2048) >> 12; t15a = ((in1 * 4076) + 2048) >> 12;
        }
        else
        {
            int in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];
            t8a = (((in1 * 401) - (in15 * (4076 - 4096)) + 2048) >> 12) - in15;
            t9a = ((in9 * 1583) - (in7 * 1299) + 1024) >> 11;
            t10a = (((in5 * 1931) - (in11 * (3612 - 4096)) + 2048) >> 12) - in11;
            t11a = (((in13 * (3920 - 4096)) - (in3 * 1189) + 2048) >> 12) + in13;
            t12a = (((in13 * 1189) + (in3 * (3920 - 4096)) + 2048) >> 12) + in3;
            t13a = (((in5 * (3612 - 4096)) + (in11 * 1931) + 2048) >> 12) + in5;
            t14a = ((in9 * 1299) + (in7 * 1583) + 1024) >> 11;
            t15a = (((in1 * (4076 - 4096)) + (in15 * 401) + 2048) >> 12) + in1;
        }
        int t8 = Clip(t8a + t9a, min, max), t9 = Clip(t8a - t9a, min, max);
        int t10 = Clip(t11a - t10a, min, max), t11 = Clip(t11a + t10a, min, max);
        int t12 = Clip(t12a + t13a, min, max), t13 = Clip(t12a - t13a, min, max);
        int t14 = Clip(t15a - t14a, min, max), t15 = Clip(t15a + t14a, min, max);

        t9a = (((t14 * 1567) - (t9 * (3784 - 4096)) + 2048) >> 12) - t9;
        t14a = (((t14 * (3784 - 4096)) + (t9 * 1567) + 2048) >> 12) + t14;
        t10a = ((-(t13 * (3784 - 4096) + t10 * 1567) + 2048) >> 12) - t13;
        t13a = (((t13 * 1567) - (t10 * (3784 - 4096)) + 2048) >> 12) - t10;

        t8a = Clip(t8 + t11, min, max); t9 = Clip(t9a + t10a, min, max);
        t10 = Clip(t9a - t10a, min, max); t11a = Clip(t8 - t11, min, max);
        t12a = Clip(t15 - t12, min, max); t13 = Clip(t14a - t13a, min, max);
        t14 = Clip(t14a + t13a, min, max); t15a = Clip(t15 + t12, min, max);

        t10a = (((t13 - t10) * 181) + 128) >> 8; t13a = (((t13 + t10) * 181) + 128) >> 8;
        t11 = (((t12a - t11a) * 181) + 128) >> 8; t12 = (((t12a + t11a) * 181) + 128) >> 8;

        int t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        int t4 = c[o + (8 * s)], t5 = c[o + (10 * s)], t6 = c[o + (12 * s)], t7 = c[o + (14 * s)];
        c[o] = Clip(t0 + t15a, min, max); c[o + s] = Clip(t1 + t14, min, max);
        c[o + (2 * s)] = Clip(t2 + t13a, min, max); c[o + (3 * s)] = Clip(t3 + t12, min, max);
        c[o + (4 * s)] = Clip(t4 + t11, min, max); c[o + (5 * s)] = Clip(t5 + t10a, min, max);
        c[o + (6 * s)] = Clip(t6 + t9, min, max); c[o + (7 * s)] = Clip(t7 + t8a, min, max);
        c[o + (8 * s)] = Clip(t7 - t8a, min, max); c[o + (9 * s)] = Clip(t6 - t9, min, max);
        c[o + (10 * s)] = Clip(t5 - t10a, min, max); c[o + (11 * s)] = Clip(t4 - t11, min, max);
        c[o + (12 * s)] = Clip(t3 - t12, min, max); c[o + (13 * s)] = Clip(t2 - t13a, min, max);
        c[o + (14 * s)] = Clip(t1 - t14, min, max); c[o + (15 * s)] = Clip(t0 - t15a, min, max);
    }

    public static void InvDct32_1d(Span<int> c, int o, int s, int min, int max, bool tx64 = false)
    {
        InvDct16_1d(c, o, s << 1, min, max, tx64);
        int in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        int in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];
        int t16a, t17a, t18a, t19a, t20a, t21a, t22a, t23a, t24a, t25a, t26a, t27a, t28a, t29a, t30a, t31a;
        if (tx64)
        {
            t16a = ((in1 * 201) + 2048) >> 12; t17a = ((in15 * -2751) + 2048) >> 12;
            t18a = ((in9 * 1751) + 2048) >> 12; t19a = ((in7 * -1380) + 2048) >> 12;
            t20a = ((in5 * 995) + 2048) >> 12; t21a = ((in11 * -2106) + 2048) >> 12;
            t22a = ((in13 * 2440) + 2048) >> 12; t23a = ((in3 * -601) + 2048) >> 12;
            t24a = ((in3 * 4052) + 2048) >> 12; t25a = ((in13 * 3290) + 2048) >> 12;
            t26a = ((in11 * 3513) + 2048) >> 12; t27a = ((in5 * 3973) + 2048) >> 12;
            t28a = ((in7 * 3857) + 2048) >> 12; t29a = ((in9 * 3703) + 2048) >> 12;
            t30a = ((in15 * 3035) + 2048) >> 12; t31a = ((in1 * 4091) + 2048) >> 12;
        }
        else
        {
            int in17 = c[o + (17 * s)], in19 = c[o + (19 * s)], in21 = c[o + (21 * s)], in23 = c[o + (23 * s)];
            int in25 = c[o + (25 * s)], in27 = c[o + (27 * s)], in29 = c[o + (29 * s)], in31 = c[o + (31 * s)];
            t16a = (((in1 * 201) - (in31 * (4091 - 4096)) + 2048) >> 12) - in31;
            t17a = (((in17 * (3035 - 4096)) - (in15 * 2751) + 2048) >> 12) + in17;
            t18a = (((in9 * 1751) - (in23 * (3703 - 4096)) + 2048) >> 12) - in23;
            t19a = (((in25 * (3857 - 4096)) - (in7 * 1380) + 2048) >> 12) + in25;
            t20a = (((in5 * 995) - (in27 * (3973 - 4096)) + 2048) >> 12) - in27;
            t21a = (((in21 * (3513 - 4096)) - (in11 * 2106) + 2048) >> 12) + in21;
            t22a = ((in13 * 1220) - (in19 * 1645) + 1024) >> 11;
            t23a = (((in29 * (4052 - 4096)) - (in3 * 601) + 2048) >> 12) + in29;
            t24a = (((in29 * 601) + (in3 * (4052 - 4096)) + 2048) >> 12) + in3;
            t25a = ((in13 * 1645) + (in19 * 1220) + 1024) >> 11;
            t26a = (((in21 * 2106) + (in11 * (3513 - 4096)) + 2048) >> 12) + in11;
            t27a = (((in5 * (3973 - 4096)) + (in27 * 995) + 2048) >> 12) + in5;
            t28a = (((in25 * 1380) + (in7 * (3857 - 4096)) + 2048) >> 12) + in7;
            t29a = (((in9 * (3703 - 4096)) + (in23 * 1751) + 2048) >> 12) + in9;
            t30a = (((in17 * 2751) + (in15 * (3035 - 4096)) + 2048) >> 12) + in15;
            t31a = (((in1 * (4091 - 4096)) + (in31 * 201) + 2048) >> 12) + in1;
        }
        int t16 = Clip(t16a + t17a, min, max), t17 = Clip(t16a - t17a, min, max);
        int t18 = Clip(t19a - t18a, min, max), t19 = Clip(t19a + t18a, min, max);
        int t20 = Clip(t20a + t21a, min, max), t21 = Clip(t20a - t21a, min, max);
        int t22 = Clip(t23a - t22a, min, max), t23 = Clip(t23a + t22a, min, max);
        int t24 = Clip(t24a + t25a, min, max), t25 = Clip(t24a - t25a, min, max);
        int t26 = Clip(t27a - t26a, min, max), t27 = Clip(t27a + t26a, min, max);
        int t28 = Clip(t28a + t29a, min, max), t29 = Clip(t28a - t29a, min, max);
        int t30 = Clip(t31a - t30a, min, max), t31 = Clip(t31a + t30a, min, max);

        t17a = (((t30 * 799) - (t17 * (4017 - 4096)) + 2048) >> 12) - t17;
        t30a = (((t30 * (4017 - 4096)) + (t17 * 799) + 2048) >> 12) + t30;
        t18a = ((-(t29 * (4017 - 4096) + t18 * 799) + 2048) >> 12) - t29;
        t29a = (((t29 * 799) - (t18 * (4017 - 4096)) + 2048) >> 12) - t18;
        t21a = ((t26 * 1703) - (t21 * 1138) + 1024) >> 11;
        t26a = ((t26 * 1138) + (t21 * 1703) + 1024) >> 11;
        t22a = (-(t25 * 1138 + t22 * 1703) + 1024) >> 11;
        t25a = ((t25 * 1703) - (t22 * 1138) + 1024) >> 11;

        t16a = Clip(t16 + t19, min, max); t17 = Clip(t17a + t18a, min, max);
        t18 = Clip(t17a - t18a, min, max); t19a = Clip(t16 - t19, min, max);
        t20a = Clip(t23 - t20, min, max); t21 = Clip(t22a - t21a, min, max);
        t22 = Clip(t22a + t21a, min, max); t23a = Clip(t23 + t20, min, max);
        t24a = Clip(t24 + t27, min, max); t25 = Clip(t25a + t26a, min, max);
        t26 = Clip(t25a - t26a, min, max); t27a = Clip(t24 - t27, min, max);
        t28a = Clip(t31 - t28, min, max); t29 = Clip(t30a - t29a, min, max);
        t30 = Clip(t30a + t29a, min, max); t31a = Clip(t31 + t28, min, max);

        t18a = (((t29 * 1567) - (t18 * (3784 - 4096)) + 2048) >> 12) - t18;
        t29a = (((t29 * (3784 - 4096)) + (t18 * 1567) + 2048) >> 12) + t29;
        t19 = (((t28a * 1567) - (t19a * (3784 - 4096)) + 2048) >> 12) - t19a;
        t28 = (((t28a * (3784 - 4096)) + (t19a * 1567) + 2048) >> 12) + t28a;
        t20 = ((-(t27a * (3784 - 4096) + t20a * 1567) + 2048) >> 12) - t27a;
        t27 = (((t27a * 1567) - (t20a * (3784 - 4096)) + 2048) >> 12) - t20a;
        t21a = ((-(t26 * (3784 - 4096) + t21 * 1567) + 2048) >> 12) - t26;
        t26a = (((t26 * 1567) - (t21 * (3784 - 4096)) + 2048) >> 12) - t21;

        t16 = Clip(t16a + t23a, min, max); t17a = Clip(t17 + t22, min, max);
        t18 = Clip(t18a + t21a, min, max); t19a = Clip(t19 + t20, min, max);
        t20a = Clip(t19 - t20, min, max); t21 = Clip(t18a - t21a, min, max);
        t22a = Clip(t17 - t22, min, max); t23 = Clip(t16a - t23a, min, max);
        t24 = Clip(t31a - t24a, min, max); t25a = Clip(t30 - t25, min, max);
        t26 = Clip(t29a - t26a, min, max); t27a = Clip(t28 - t27, min, max);
        t28a = Clip(t28 + t27, min, max); t29 = Clip(t29a + t26a, min, max);
        t30a = Clip(t30 + t25, min, max); t31 = Clip(t31a + t24a, min, max);

        t20 = (((t27a - t20a) * 181) + 128) >> 8; t27 = (((t27a + t20a) * 181) + 128) >> 8;
        t21a = (((t26 - t21) * 181) + 128) >> 8; t26a = (((t26 + t21) * 181) + 128) >> 8;
        t22 = (((t25a - t22a) * 181) + 128) >> 8; t25 = (((t25a + t22a) * 181) + 128) >> 8;
        t23a = (((t24 - t23) * 181) + 128) >> 8; t24a = (((t24 + t23) * 181) + 128) >> 8;

        Span<int> pair = [t31, t30a, t29, t28a, t27, t26a, t25, t24a, t23a, t22, t21a, t20, t19a, t18, t17a, t16];
        Span<int> ev = stackalloc int[16];
        for (int i = 0; i < 16; i++) ev[i] = c[o + (i * 2 * s)];
        for (int i = 0; i < 16; i++)
        {
            c[o + (i * s)] = Clip(ev[i] + pair[i], min, max);
            c[o + ((31 - i) * s)] = Clip(ev[i] - pair[i], min, max);
        }
    }

    public static void InvDct64_1d(Span<int> c, int o, int s, int min, int max)
    {
        InvDct32_1d(c, o, s << 1, min, max, tx64: true);
        Span<int> inp = stackalloc int[16];
        for (int i = 0; i < 16; i++) inp[i] = c[o + (((2 * i) + 1) * s)];

        int t32a = ((inp[0] * 101) + 2048) >> 12, t33a = ((inp[15] * -2824) + 2048) >> 12;
        int t34a = ((inp[8] * 1660) + 2048) >> 12, t35a = ((inp[7] * -1474) + 2048) >> 12;
        int t36a = ((inp[4] * 897) + 2048) >> 12, t37a = ((inp[11] * -2191) + 2048) >> 12;
        int t38a = ((inp[12] * 2359) + 2048) >> 12, t39a = ((inp[3] * -700) + 2048) >> 12;
        int t40a = ((inp[2] * 501) + 2048) >> 12, t41a = ((inp[13] * -2520) + 2048) >> 12;
        int t42a = ((inp[10] * 2019) + 2048) >> 12, t43a = ((inp[5] * -1092) + 2048) >> 12;
        int t44a = ((inp[6] * 1285) + 2048) >> 12, t45a = ((inp[9] * -1842) + 2048) >> 12;
        int t46a = ((inp[14] * 2675) + 2048) >> 12, t47a = ((inp[1] * -301) + 2048) >> 12;
        int t48a = ((inp[1] * 4085) + 2048) >> 12, t49a = ((inp[14] * 3102) + 2048) >> 12;
        int t50a = ((inp[9] * 3659) + 2048) >> 12, t51a = ((inp[6] * 3889) + 2048) >> 12;
        int t52a = ((inp[5] * 3948) + 2048) >> 12, t53a = ((inp[10] * 3564) + 2048) >> 12;
        int t54a = ((inp[13] * 3229) + 2048) >> 12, t55a = ((inp[2] * 4065) + 2048) >> 12;
        int t56a = ((inp[3] * 4036) + 2048) >> 12, t57a = ((inp[12] * 3349) + 2048) >> 12;
        int t58a = ((inp[11] * 3461) + 2048) >> 12, t59a = ((inp[4] * 3996) + 2048) >> 12;
        int t60a = ((inp[7] * 3822) + 2048) >> 12, t61a = ((inp[8] * 3745) + 2048) >> 12;
        int t62a = ((inp[15] * 2967) + 2048) >> 12, t63a = ((inp[0] * 4095) + 2048) >> 12;

        int t32 = Clip(t32a + t33a, min, max), t33 = Clip(t32a - t33a, min, max);
        int t34 = Clip(t35a - t34a, min, max), t35 = Clip(t35a + t34a, min, max);
        int t36 = Clip(t36a + t37a, min, max), t37 = Clip(t36a - t37a, min, max);
        int t38 = Clip(t39a - t38a, min, max), t39 = Clip(t39a + t38a, min, max);
        int t40 = Clip(t40a + t41a, min, max), t41 = Clip(t40a - t41a, min, max);
        int t42 = Clip(t43a - t42a, min, max), t43 = Clip(t43a + t42a, min, max);
        int t44 = Clip(t44a + t45a, min, max), t45 = Clip(t44a - t45a, min, max);
        int t46 = Clip(t47a - t46a, min, max), t47 = Clip(t47a + t46a, min, max);
        int t48 = Clip(t48a + t49a, min, max), t49 = Clip(t48a - t49a, min, max);
        int t50 = Clip(t51a - t50a, min, max), t51 = Clip(t51a + t50a, min, max);
        int t52 = Clip(t52a + t53a, min, max), t53 = Clip(t52a - t53a, min, max);
        int t54 = Clip(t55a - t54a, min, max), t55 = Clip(t55a + t54a, min, max);
        int t56 = Clip(t56a + t57a, min, max), t57 = Clip(t56a - t57a, min, max);
        int t58 = Clip(t59a - t58a, min, max), t59 = Clip(t59a + t58a, min, max);
        int t60 = Clip(t60a + t61a, min, max), t61 = Clip(t60a - t61a, min, max);
        int t62 = Clip(t63a - t62a, min, max), t63 = Clip(t63a + t62a, min, max);

        t33a = (((t33 * 20) + (t62 * 401) + 2048) >> 12) - t33;
        t34a = (((t34 * -401) + (t61 * 20) + 2048) >> 12) - t61;
        t37a = ((t37 * -1299) + (t58 * 1583) + 1024) >> 11;
        t38a = ((t38 * -1583) + (t57 * -1299) + 1024) >> 11;
        t41a = (((t41 * 484) + (t54 * 1931) + 2048) >> 12) - t41;
        t42a = (((t42 * -1931) + (t53 * 484) + 2048) >> 12) - t53;
        t45a = (((t45 * -1189) + (t50 * -176) + 2048) >> 12) + t50;
        t46a = (((t46 * 176) + (t49 * -1189) + 2048) >> 12) - t46;
        t49a = (((t46 * -1189) + (t49 * -176) + 2048) >> 12) + t49;
        t50a = (((t45 * -176) + (t50 * 1189) + 2048) >> 12) + t45;
        t53a = (((t42 * 484) + (t53 * 1931) + 2048) >> 12) - t42;
        t54a = (((t41 * 1931) + (t54 * -484) + 2048) >> 12) + t54;
        t57a = ((t38 * -1299) + (t57 * 1583) + 1024) >> 11;
        t58a = ((t37 * 1583) + (t58 * 1299) + 1024) >> 11;
        t61a = (((t34 * 20) + (t61 * 401) + 2048) >> 12) - t34;
        t62a = (((t33 * 401) + (t62 * -20) + 2048) >> 12) + t62;

        t32a = Clip(t32 + t35, min, max); t33 = Clip(t33a + t34a, min, max); t34 = Clip(t33a - t34a, min, max); t35a = Clip(t32 - t35, min, max);
        t36a = Clip(t39 - t36, min, max); t37 = Clip(t38a - t37a, min, max); t38 = Clip(t38a + t37a, min, max); t39a = Clip(t39 + t36, min, max);
        t40a = Clip(t40 + t43, min, max); t41 = Clip(t41a + t42a, min, max); t42 = Clip(t41a - t42a, min, max); t43a = Clip(t40 - t43, min, max);
        t44a = Clip(t47 - t44, min, max); t45 = Clip(t46a - t45a, min, max); t46 = Clip(t46a + t45a, min, max); t47a = Clip(t47 + t44, min, max);
        t48a = Clip(t48 + t51, min, max); t49 = Clip(t49a + t50a, min, max); t50 = Clip(t49a - t50a, min, max); t51a = Clip(t48 - t51, min, max);
        t52a = Clip(t55 - t52, min, max); t53 = Clip(t54a - t53a, min, max); t54 = Clip(t54a + t53a, min, max); t55a = Clip(t55 + t52, min, max);
        t56a = Clip(t56 + t59, min, max); t57 = Clip(t57a + t58a, min, max); t58 = Clip(t57a - t58a, min, max); t59a = Clip(t56 - t59, min, max);
        t60a = Clip(t63 - t60, min, max); t61 = Clip(t62a - t61a, min, max); t62 = Clip(t62a + t61a, min, max); t63a = Clip(t63 + t60, min, max);

        t34a = (((t34 * 79) + (t61 * 799) + 2048) >> 12) - t34;
        t35 = (((t35a * 79) + (t60a * 799) + 2048) >> 12) - t35a;
        t36 = (((t36a * -799) + (t59a * 79) + 2048) >> 12) - t59a;
        t37a = (((t37 * -799) + (t58 * 79) + 2048) >> 12) - t58;
        t42a = ((t42 * -1138) + (t53 * 1703) + 1024) >> 11;
        t43 = ((t43a * -1138) + (t52a * 1703) + 1024) >> 11;
        t44 = ((t44a * -1703) + (t51a * -1138) + 1024) >> 11;
        t45a = ((t45 * -1703) + (t50 * -1138) + 1024) >> 11;
        t50a = ((t45 * -1138) + (t50 * 1703) + 1024) >> 11;
        t51 = ((t44a * -1138) + (t51a * 1703) + 1024) >> 11;
        t52 = ((t43a * 1703) + (t52a * 1138) + 1024) >> 11;
        t53a = ((t42 * 1703) + (t53 * 1138) + 1024) >> 11;
        t58a = (((t37 * 79) + (t58 * 799) + 2048) >> 12) - t37;
        t59 = (((t36a * 79) + (t59a * 799) + 2048) >> 12) - t36a;
        t60 = (((t35a * 799) + (t60a * -79) + 2048) >> 12) + t60a;
        t61a = (((t34 * 799) + (t61 * -79) + 2048) >> 12) + t61;

        t32 = Clip(t32a + t39a, min, max); t33a = Clip(t33 + t38, min, max); t34 = Clip(t34a + t37a, min, max); t35a = Clip(t35 + t36, min, max);
        t36a = Clip(t35 - t36, min, max); t37 = Clip(t34a - t37a, min, max); t38a = Clip(t33 - t38, min, max); t39 = Clip(t32a - t39a, min, max);
        t40 = Clip(t47a - t40a, min, max); t41a = Clip(t46 - t41, min, max); t42 = Clip(t45a - t42a, min, max); t43a = Clip(t44 - t43, min, max);
        t44a = Clip(t44 + t43, min, max); t45 = Clip(t45a + t42a, min, max); t46a = Clip(t46 + t41, min, max); t47 = Clip(t47a + t40a, min, max);
        t48 = Clip(t48a + t55a, min, max); t49a = Clip(t49 + t54, min, max); t50 = Clip(t50a + t53a, min, max); t51a = Clip(t51 + t52, min, max);
        t52a = Clip(t51 - t52, min, max); t53 = Clip(t50a - t53a, min, max); t54a = Clip(t49 - t54, min, max); t55 = Clip(t48a - t55a, min, max);
        t56 = Clip(t63a - t56a, min, max); t57a = Clip(t62 - t57, min, max); t58 = Clip(t61a - t58a, min, max); t59a = Clip(t60 - t59, min, max);
        t60a = Clip(t60 + t59, min, max); t61 = Clip(t61a + t58a, min, max); t62a = Clip(t62 + t57, min, max); t63 = Clip(t63a + t56a, min, max);

        t36 = (((t36a * 312) + (t59a * 1567) + 2048) >> 12) - t36a;
        t37a = (((t37 * 312) + (t58 * 1567) + 2048) >> 12) - t37;
        t38 = (((t38a * 312) + (t57a * 1567) + 2048) >> 12) - t38a;
        t39a = (((t39 * 312) + (t56 * 1567) + 2048) >> 12) - t39;
        t40a = (((t40 * -1567) + (t55 * 312) + 2048) >> 12) - t55;
        t41 = (((t41a * -1567) + (t54a * 312) + 2048) >> 12) - t54a;
        t42a = (((t42 * -1567) + (t53 * 312) + 2048) >> 12) - t53;
        t43 = (((t43a * -1567) + (t52a * 312) + 2048) >> 12) - t52a;
        t52 = (((t43a * 312) + (t52a * 1567) + 2048) >> 12) - t43a;
        t53a = (((t42 * 312) + (t53 * 1567) + 2048) >> 12) - t42;
        t54 = (((t41a * 312) + (t54a * 1567) + 2048) >> 12) - t41a;
        t55a = (((t40 * 312) + (t55 * 1567) + 2048) >> 12) - t40;
        t56a = (((t39 * 1567) + (t56 * -312) + 2048) >> 12) + t56;
        t57 = (((t38a * 1567) + (t57a * -312) + 2048) >> 12) + t57a;
        t58a = (((t37 * 1567) + (t58 * -312) + 2048) >> 12) + t58;
        t59 = (((t36a * 1567) + (t59a * -312) + 2048) >> 12) + t59a;

        t32a = Clip(t32 + t47, min, max); t33 = Clip(t33a + t46a, min, max); t34a = Clip(t34 + t45, min, max); t35 = Clip(t35a + t44a, min, max);
        t36a = Clip(t36 + t43, min, max); t37 = Clip(t37a + t42a, min, max); t38a = Clip(t38 + t41, min, max); t39 = Clip(t39a + t40a, min, max);
        t40 = Clip(t39a - t40a, min, max); t41a = Clip(t38 - t41, min, max); t42 = Clip(t37a - t42a, min, max); t43a = Clip(t36 - t43, min, max);
        t44 = Clip(t35a - t44a, min, max); t45a = Clip(t34 - t45, min, max); t46 = Clip(t33a - t46a, min, max); t47a = Clip(t32 - t47, min, max);
        t48a = Clip(t63 - t48, min, max); t49 = Clip(t62a - t49a, min, max); t50a = Clip(t61 - t50, min, max); t51 = Clip(t60a - t51a, min, max);
        t52a = Clip(t59 - t52, min, max); t53 = Clip(t58a - t53a, min, max); t54a = Clip(t57 - t54, min, max); t55 = Clip(t56a - t55a, min, max);
        t56 = Clip(t56a + t55a, min, max); t57a = Clip(t57 + t54, min, max); t58 = Clip(t58a + t53a, min, max); t59a = Clip(t59 + t52, min, max);
        t60 = Clip(t60a + t51a, min, max); t61a = Clip(t61 + t50, min, max); t62 = Clip(t62a + t49a, min, max); t63a = Clip(t63 + t48, min, max);

        t40a = (((t55 - t40) * 181) + 128) >> 8; t41 = (((t54a - t41a) * 181) + 128) >> 8;
        t42a = (((t53 - t42) * 181) + 128) >> 8; t43 = (((t52a - t43a) * 181) + 128) >> 8;
        t44a = (((t51 - t44) * 181) + 128) >> 8; t45 = (((t50a - t45a) * 181) + 128) >> 8;
        t46a = (((t49 - t46) * 181) + 128) >> 8; t47 = (((t48a - t47a) * 181) + 128) >> 8;
        t48 = (((t47a + t48a) * 181) + 128) >> 8; t49a = (((t46 + t49) * 181) + 128) >> 8;
        t50 = (((t45a + t50a) * 181) + 128) >> 8; t51a = (((t44 + t51) * 181) + 128) >> 8;
        t52 = (((t43a + t52a) * 181) + 128) >> 8; t53a = (((t42 + t53) * 181) + 128) >> 8;
        t54 = (((t41a + t54a) * 181) + 128) >> 8; t55a = (((t40 + t55) * 181) + 128) >> 8;

        Span<int> odd = [t63a, t62, t61a, t60, t59a, t58, t57a, t56, t55a, t54, t53a, t52, t51a, t50, t49a, t48,
                         t47, t46a, t45, t44a, t43, t42a, t41, t40a, t39, t38a, t37, t36a, t35, t34a, t33, t32a];
        Span<int> ev = stackalloc int[32];
        for (int i = 0; i < 32; i++) ev[i] = c[o + (i * 2 * s)];
        for (int i = 0; i < 32; i++)
        {
            c[o + (i * s)] = Clip(ev[i] + odd[i], min, max);
            c[o + ((63 - i) * s)] = Clip(ev[i] - odd[i], min, max);
        }
    }

    public static void InvAdst4_1d(Span<int> c, int o, int s, int min, int max, bool flip)
    {
        int in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        _ = min; _ = max;
        int r0 = (((1321 * in0) + ((3803 - 4096) * in2) + ((2482 - 4096) * in3) + ((3344 - 4096) * in1) + 2048) >> 12) + in2 + in3 + in1;
        int r1 = ((((2482 - 4096) * in0) - (1321 * in2) - ((3803 - 4096) * in3) + ((3344 - 4096) * in1) + 2048) >> 12) + in0 - in3 + in1;
        int r2 = ((209 * (in0 - in2 + in3)) + 128) >> 8;
        int r3 = ((((3803 - 4096) * in0) + ((2482 - 4096) * in2) - (1321 * in3) - ((3344 - 4096) * in1) + 2048) >> 12) + in0 + in2 - in1;
        if (flip) { c[o] = r3; c[o + s] = r2; c[o + (2 * s)] = r1; c[o + (3 * s)] = r0; }
        else { c[o] = r0; c[o + s] = r1; c[o + (2 * s)] = r2; c[o + (3 * s)] = r3; }
    }

    public static void InvAdst8_1d(Span<int> c, int o, int s, int min, int max, bool flip)
    {
        int in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        int in4 = c[o + (4 * s)], in5 = c[o + (5 * s)], in6 = c[o + (6 * s)], in7 = c[o + (7 * s)];
        int t0a = ((((4076 - 4096) * in7) + (401 * in0) + 2048) >> 12) + in7;
        int t1a = (((401 * in7) - ((4076 - 4096) * in0) + 2048) >> 12) - in0;
        int t2a = ((((3612 - 4096) * in5) + (1931 * in2) + 2048) >> 12) + in5;
        int t3a = (((1931 * in5) - ((3612 - 4096) * in2) + 2048) >> 12) - in2;
        int t4a = ((1299 * in3) + (1583 * in4) + 1024) >> 11;
        int t5a = ((1583 * in3) - (1299 * in4) + 1024) >> 11;
        int t6a = (((1189 * in1) + ((3920 - 4096) * in6) + 2048) >> 12) + in6;
        int t7a = ((((3920 - 4096) * in1) - (1189 * in6) + 2048) >> 12) + in1;

        int t0 = Clip(t0a + t4a, min, max), t1 = Clip(t1a + t5a, min, max);
        int t2 = Clip(t2a + t6a, min, max), t3 = Clip(t3a + t7a, min, max);
        int t4 = Clip(t0a - t4a, min, max), t5 = Clip(t1a - t5a, min, max);
        int t6 = Clip(t2a - t6a, min, max), t7 = Clip(t3a - t7a, min, max);

        t4a = ((((3784 - 4096) * t4) + (1567 * t5) + 2048) >> 12) + t4;
        t5a = (((1567 * t4) - ((3784 - 4096) * t5) + 2048) >> 12) - t5;
        t6a = ((((3784 - 4096) * t7) - (1567 * t6) + 2048) >> 12) + t7;
        t7a = (((1567 * t7) + ((3784 - 4096) * t6) + 2048) >> 12) + t6;

        int r0 = Clip(t0 + t2, min, max), r7 = -Clip(t1 + t3, min, max);
        t2 = Clip(t0 - t2, min, max); t3 = Clip(t1 - t3, min, max);
        int r1 = -Clip(t4a + t6a, min, max), r6 = Clip(t5a + t7a, min, max);
        t6 = Clip(t4a - t6a, min, max); t7 = Clip(t5a - t7a, min, max);
        int r3 = -(((t2 + t3) * 181 + 128) >> 8), r4 = ((t2 - t3) * 181 + 128) >> 8;
        int r2 = ((t6 + t7) * 181 + 128) >> 8, r5 = -(((t6 - t7) * 181 + 128) >> 8);
        Span<int> r = [r0, r1, r2, r3, r4, r5, r6, r7];
        for (int i = 0; i < 8; i++) c[o + ((flip ? 7 - i : i) * s)] = r[i];
    }

    public static void InvAdst16_1d(Span<int> c, int o, int s, int min, int max, bool flip)
    {
        Span<int> inp = stackalloc int[16];
        for (int i = 0; i < 16; i++) inp[i] = c[o + (i * s)];

        int t0 = (((inp[15] * -5) + (inp[0] * 201) + 2048) >> 12) + inp[15];
        int t1 = (((inp[15] * 201) - (inp[0] * -5) + 2048) >> 12) - inp[0];
        int t2 = (((inp[13] * -123) + (inp[2] * 995) + 2048) >> 12) + inp[13];
        int t3 = (((inp[13] * 995) - (inp[2] * -123) + 2048) >> 12) - inp[2];
        int t4 = (((inp[11] * -393) + (inp[4] * 1751) + 2048) >> 12) + inp[11];
        int t5 = (((inp[11] * 1751) - (inp[4] * -393) + 2048) >> 12) - inp[4];
        int t6 = ((inp[9] * 1645) + (inp[6] * 1220) + 1024) >> 11;
        int t7 = ((inp[9] * 1220) - (inp[6] * 1645) + 1024) >> 11;
        int t8 = (((inp[7] * 2751) + (inp[8] * -1061) + 2048) >> 12) + inp[8];
        int t9 = (((inp[7] * -1061) - (inp[8] * 2751) + 2048) >> 12) + inp[7];
        int t10 = (((inp[5] * 2106) + (inp[10] * -583) + 2048) >> 12) + inp[10];
        int t11 = (((inp[5] * -583) - (inp[10] * 2106) + 2048) >> 12) + inp[5];
        int t12 = (((inp[3] * 1380) + (inp[12] * -239) + 2048) >> 12) + inp[12];
        int t13 = (((inp[3] * -239) - (inp[12] * 1380) + 2048) >> 12) + inp[3];
        int t14 = (((inp[1] * 601) + (inp[14] * -44) + 2048) >> 12) + inp[14];
        int t15 = (((inp[1] * -44) - (inp[14] * 601) + 2048) >> 12) + inp[1];

        int t0a = Clip(t0 + t8, min, max), t1a = Clip(t1 + t9, min, max), t2a = Clip(t2 + t10, min, max), t3a = Clip(t3 + t11, min, max);
        int t4a = Clip(t4 + t12, min, max), t5a = Clip(t5 + t13, min, max), t6a = Clip(t6 + t14, min, max), t7a = Clip(t7 + t15, min, max);
        int t8a = Clip(t0 - t8, min, max), t9a = Clip(t1 - t9, min, max), t10a = Clip(t2 - t10, min, max), t11a = Clip(t3 - t11, min, max);
        int t12a = Clip(t4 - t12, min, max), t13a = Clip(t5 - t13, min, max), t14a = Clip(t6 - t14, min, max), t15a = Clip(t7 - t15, min, max);

        t8 = (((t8a * -79) + (t9a * 799) + 2048) >> 12) + t8a;
        t9 = (((t8a * 799) - (t9a * -79) + 2048) >> 12) - t9a;
        t10 = (((t10a * 2276) + (t11a * -690) + 2048) >> 12) + t11a;
        t11 = (((t10a * -690) - (t11a * 2276) + 2048) >> 12) + t10a;
        t12 = (((t13a * -79) - (t12a * 799) + 2048) >> 12) + t13a;
        t13 = (((t13a * 799) + (t12a * -79) + 2048) >> 12) + t12a;
        t14 = (((t15a * 2276) - (t14a * -690) + 2048) >> 12) - t14a;
        t15 = (((t15a * -690) + (t14a * 2276) + 2048) >> 12) + t15a;

        t0 = Clip(t0a + t4a, min, max); t1 = Clip(t1a + t5a, min, max); t2 = Clip(t2a + t6a, min, max); t3 = Clip(t3a + t7a, min, max);
        t4 = Clip(t0a - t4a, min, max); t5 = Clip(t1a - t5a, min, max); t6 = Clip(t2a - t6a, min, max); t7 = Clip(t3a - t7a, min, max);
        t8a = Clip(t8 + t12, min, max); t9a = Clip(t9 + t13, min, max); t10a = Clip(t10 + t14, min, max); t11a = Clip(t11 + t15, min, max);
        t12a = Clip(t8 - t12, min, max); t13a = Clip(t9 - t13, min, max); t14a = Clip(t10 - t14, min, max); t15a = Clip(t11 - t15, min, max);

        t4a = (((t4 * -312) + (t5 * 1567) + 2048) >> 12) + t4;
        t5a = (((t4 * 1567) - (t5 * -312) + 2048) >> 12) - t5;
        t6a = (((t7 * -312) - (t6 * 1567) + 2048) >> 12) + t7;
        t7a = (((t7 * 1567) + (t6 * -312) + 2048) >> 12) + t6;
        t12 = (((t12a * -312) + (t13a * 1567) + 2048) >> 12) + t12a;
        t13 = (((t12a * 1567) - (t13a * -312) + 2048) >> 12) - t13a;
        t14 = (((t15a * -312) - (t14a * 1567) + 2048) >> 12) + t15a;
        t15 = (((t15a * 1567) + (t14a * -312) + 2048) >> 12) + t14a;

        int r0 = Clip(t0 + t2, min, max), r15 = -Clip(t1 + t3, min, max);
        t2a = Clip(t0 - t2, min, max); t3a = Clip(t1 - t3, min, max);
        int r3 = -Clip(t4a + t6a, min, max), r12 = Clip(t5a + t7a, min, max);
        t6 = Clip(t4a - t6a, min, max); t7 = Clip(t5a - t7a, min, max);
        int r1 = -Clip(t8a + t10a, min, max), r14 = Clip(t9a + t11a, min, max);
        t10 = Clip(t8a - t10a, min, max); t11 = Clip(t9a - t11a, min, max);
        int r2 = Clip(t12 + t14, min, max), r13 = -Clip(t13 + t15, min, max);
        t14a = Clip(t12 - t14, min, max); t15a = Clip(t13 - t15, min, max);

        Span<int> r =
        [
            r0, r1, r2, r3,
            ((t6 + t7) * 181 + 128) >> 8,
            -(((t14a + t15a) * 181 + 128) >> 8),
            ((t10 + t11) * 181 + 128) >> 8,
            -(((t2a + t3a) * 181 + 128) >> 8),
            ((t2a - t3a) * 181 + 128) >> 8,
            -(((t10 - t11) * 181 + 128) >> 8),
            ((t14a - t15a) * 181 + 128) >> 8,
            -(((t6 - t7) * 181 + 128) >> 8),
            r12, r13, r14, r15
        ];
        for (int i = 0; i < 16; i++) c[o + ((flip ? 15 - i : i) * s)] = r[i];
    }

    public static void InvIdentity4_1d(Span<int> c, int o, int s)
    {
        for (int i = 0; i < 4; i++) { int v = c[o + (i * s)]; c[o + (i * s)] = v + (((v * 1697) + 2048) >> 12); }
    }

    public static void InvIdentity8_1d(Span<int> c, int o, int s)
    {
        for (int i = 0; i < 8; i++) c[o + (i * s)] <<= 1;
    }

    public static void InvIdentity16_1d(Span<int> c, int o, int s)
    {
        for (int i = 0; i < 16; i++) { int v = c[o + (i * s)]; c[o + (i * s)] = (v << 1) + (((v * 1697) + 1024) >> 11); }
    }

    public static void InvIdentity32_1d(Span<int> c, int o, int s)
    {
        for (int i = 0; i < 32; i++) c[o + (i * s)] <<= 2;
    }
}
