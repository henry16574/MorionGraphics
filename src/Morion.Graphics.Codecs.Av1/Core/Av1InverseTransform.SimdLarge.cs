// Ported from dav1d 1.4.1 src/itx_1d.c & src/itx_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1dVec128(Vector128<int>* c, Transform1d kind, Vector128<int> min, Vector128<int> max)
    {
        switch (kind)
        {
            case Transform1d.Dct:
                InvDct4_128(c, 0, 1, min, max);
                break;
            case Transform1d.Adst:
                InvAdst4_128(c, 0, 1);
                break;
            case Transform1d.FlipAdst:
                InvAdst4_128(c, 0, 1);
                (c[0], c[3]) = (c[3], c[0]);
                (c[1], c[2]) = (c[2], c[1]);
                break;
            case Transform1d.Identity:
                InvIdentity4_128(c, 0, 1);
                break;
        }
    }

    /// <summary>8-bit AVX2/SSE4.1 1:4 矩形逆變換（<c>4×16</c> 與 <c>16×4</c>，支援全部 16 種 <c>TxType</c>）。</summary>
    [SkipLocalsInit]
    private static bool TryAddInverseTransformRect4x16ByteAvx2(
        byte* dst, int stride, int* pCoeff, int w, int h, int shift, int rnd, Transform1d hKind, Transform1d vKind)
    {
        if (!Avx2.IsSupported || !((w == 4 && h == 16) || (w == 16 && h == 4)))
            return false;

        Vector128<int> vMin128 = Vector128.Create((int)short.MinValue);
        Vector128<int> vMax128 = Vector128.Create((int)short.MaxValue);
        Vector128<int> vRnd128 = Vector128.Create(rnd);
        Vector256<int> vMin256 = Vector256.Create((int)short.MinValue);
        Vector256<int> vMax256 = Vector256.Create((int)short.MaxValue);

        if (w == 4 && h == 16)
        {
            Vector128<int>* hVec = stackalloc Vector128<int>[4];
            Vector256<int>* vVec = stackalloc Vector256<int>[16];
            int* tmp = stackalloc int[64];

            for (int y = 0; y < 16; y += 4)
            {
                for (int x = 0; x < 4; x++)
                    hVec[x] = Sse2.LoadVector128(pCoeff + (x * 16) + y);

                Run1dVec128(hVec, hKind, vMin128, vMax128);
                Transpose4x4(ref hVec[0], ref hVec[1], ref hVec[2], ref hVec[3]);
                for (int r = 0; r < 4; r++)
                    Sse2.Store(tmp + ((y + r) * 4), Clamp128(ShiftRightVar128(Sse2.Add(hVec[r], vRnd128), shift), vMin128, vMax128));
            }
            Unsafe.InitBlockUnaligned(pCoeff, 0, 64 * 4);

            for (int y = 0; y < 16; y++)
                vVec[y] = Vector256.Create(Sse2.LoadVector128(tmp + (y * 4)), Vector128<int>.Zero);

            Run1dVec256(vVec, 0, 1, 16, vKind, vMin256, vMax256);
            for (int y = 0; y < 16; y++)
                Add4Bytes(dst + (y * stride), vVec[y].GetLower());
            return true;
        }
        else // w == 16, h == 4
        {
            Vector256<int>* hVec = stackalloc Vector256<int>[16];
            Vector128<int>* vVec = stackalloc Vector128<int>[4];
            int* tmp = stackalloc int[64];

            for (int x = 0; x < 16; x++)
                hVec[x] = Vector256.Create(Sse2.LoadVector128(pCoeff + (x * 4)), Vector128<int>.Zero);
            Unsafe.InitBlockUnaligned(pCoeff, 0, 64 * 4);

            Run1dVec256(hVec, 0, 1, 16, hKind, vMin256, vMax256);
            for (int x = 0; x < 16; x += 4)
            {
                Vector128<int> r0 = Clamp128(ShiftRightVar128(Sse2.Add(hVec[x + 0].GetLower(), vRnd128), shift), vMin128, vMax128);
                Vector128<int> r1 = Clamp128(ShiftRightVar128(Sse2.Add(hVec[x + 1].GetLower(), vRnd128), shift), vMin128, vMax128);
                Vector128<int> r2 = Clamp128(ShiftRightVar128(Sse2.Add(hVec[x + 2].GetLower(), vRnd128), shift), vMin128, vMax128);
                Vector128<int> r3 = Clamp128(ShiftRightVar128(Sse2.Add(hVec[x + 3].GetLower(), vRnd128), shift), vMin128, vMax128);
                Transpose4x4(ref r0, ref r1, ref r2, ref r3);
                Sse2.Store(tmp + (0 * 16) + x, r0);
                Sse2.Store(tmp + (1 * 16) + x, r1);
                Sse2.Store(tmp + (2 * 16) + x, r2);
                Sse2.Store(tmp + (3 * 16) + x, r3);
            }

            for (int x = 0; x < 16; x += 4)
            {
                for (int y = 0; y < 4; y++)
                    vVec[y] = Sse2.LoadVector128(tmp + (y * 16) + x);
                Run1dVec128(vVec, vKind, vMin128, vMax128);
                for (int y = 0; y < 4; y++)
                    Add4Bytes(dst + (y * stride) + x, vVec[y]);
            }
            return true;
        }
    }

    /// <summary>
    /// 8-wide AVX2 64-pt 逆離散餘弦變換（完整移植 <c>InvDct64_1d</c>，僅讀取前 32 個非零輸入係數，零純量回退）。
    /// </summary>
    [SkipLocalsInit]
    private static void InvDct64_256(Vector256<int>* c, Vector256<int> min, Vector256<int> max)
    {
        // InvDct32_256(s=2) calls InvDct16_256(s=4), which reads c[32,36,...,60] (guaranteed 0 in AV1 64-pt DCT).
        Vector256<int> vZero = Vector256<int>.Zero;
        c[32] = vZero; c[36] = vZero; c[40] = vZero; c[44] = vZero;
        c[48] = vZero; c[52] = vZero; c[56] = vZero; c[60] = vZero;

        InvDct32_256(c, 0, 2, min, max, tx64: true);

        Vector256<int>* inp = stackalloc Vector256<int>[16];
        for (int i = 0; i < 16; i++)
            inp[i] = c[(2 * i) + 1];

        Vector256<int> t32a = Mul12_256(inp[0], 101), t33a = Mul12_256(inp[15], -2824);
        Vector256<int> t34a = Mul12_256(inp[8], 1660), t35a = Mul12_256(inp[7], -1474);
        Vector256<int> t36a = Mul12_256(inp[4], 897), t37a = Mul12_256(inp[11], -2191);
        Vector256<int> t38a = Mul12_256(inp[12], 2359), t39a = Mul12_256(inp[3], -700);
        Vector256<int> t40a = Mul12_256(inp[2], 501), t41a = Mul12_256(inp[13], -2520);
        Vector256<int> t42a = Mul12_256(inp[10], 2019), t43a = Mul12_256(inp[5], -1092);
        Vector256<int> t44a = Mul12_256(inp[6], 1285), t45a = Mul12_256(inp[9], -1842);
        Vector256<int> t46a = Mul12_256(inp[14], 2675), t47a = Mul12_256(inp[1], -301);
        Vector256<int> t48a = Mul12_256(inp[1], 4085), t49a = Mul12_256(inp[14], 3102);
        Vector256<int> t50a = Mul12_256(inp[9], 3659), t51a = Mul12_256(inp[6], 3889);
        Vector256<int> t52a = Mul12_256(inp[5], 3948), t53a = Mul12_256(inp[10], 3564);
        Vector256<int> t54a = Mul12_256(inp[13], 3229), t55a = Mul12_256(inp[2], 4065);
        Vector256<int> t56a = Mul12_256(inp[3], 4036), t57a = Mul12_256(inp[12], 3349);
        Vector256<int> t58a = Mul12_256(inp[11], 3461), t59a = Mul12_256(inp[4], 3996);
        Vector256<int> t60a = Mul12_256(inp[7], 3822), t61a = Mul12_256(inp[8], 3745);
        Vector256<int> t62a = Mul12_256(inp[15], 2967), t63a = Mul12_256(inp[0], 4095);

        Vector256<int> t32 = Clamp256(Avx2.Add(t32a, t33a), min, max), t33 = Clamp256(Avx2.Subtract(t32a, t33a), min, max);
        Vector256<int> t34 = Clamp256(Avx2.Subtract(t35a, t34a), min, max), t35 = Clamp256(Avx2.Add(t35a, t34a), min, max);
        Vector256<int> t36 = Clamp256(Avx2.Add(t36a, t37a), min, max), t37 = Clamp256(Avx2.Subtract(t36a, t37a), min, max);
        Vector256<int> t38 = Clamp256(Avx2.Subtract(t39a, t38a), min, max), t39 = Clamp256(Avx2.Add(t39a, t38a), min, max);
        Vector256<int> t40 = Clamp256(Avx2.Add(t40a, t41a), min, max), t41 = Clamp256(Avx2.Subtract(t40a, t41a), min, max);
        Vector256<int> t42 = Clamp256(Avx2.Subtract(t43a, t42a), min, max), t43 = Clamp256(Avx2.Add(t43a, t42a), min, max);
        Vector256<int> t44 = Clamp256(Avx2.Add(t44a, t45a), min, max), t45 = Clamp256(Avx2.Subtract(t44a, t45a), min, max);
        Vector256<int> t46 = Clamp256(Avx2.Subtract(t47a, t46a), min, max), t47 = Clamp256(Avx2.Add(t47a, t46a), min, max);
        Vector256<int> t48 = Clamp256(Avx2.Add(t48a, t49a), min, max), t49 = Clamp256(Avx2.Subtract(t48a, t49a), min, max);
        Vector256<int> t50 = Clamp256(Avx2.Subtract(t51a, t50a), min, max), t51 = Clamp256(Avx2.Add(t51a, t50a), min, max);
        Vector256<int> t52 = Clamp256(Avx2.Add(t52a, t53a), min, max), t53 = Clamp256(Avx2.Subtract(t52a, t53a), min, max);
        Vector256<int> t54 = Clamp256(Avx2.Subtract(t55a, t54a), min, max), t55 = Clamp256(Avx2.Add(t55a, t54a), min, max);
        Vector256<int> t56 = Clamp256(Avx2.Add(t56a, t57a), min, max), t57 = Clamp256(Avx2.Subtract(t56a, t57a), min, max);
        Vector256<int> t58 = Clamp256(Avx2.Subtract(t59a, t58a), min, max), t59 = Clamp256(Avx2.Add(t59a, t58a), min, max);
        Vector256<int> t60 = Clamp256(Avx2.Add(t60a, t61a), min, max), t61 = Clamp256(Avx2.Subtract(t60a, t61a), min, max);
        Vector256<int> t62 = Clamp256(Avx2.Subtract(t63a, t62a), min, max), t63 = Clamp256(Avx2.Add(t63a, t62a), min, max);

        t33a = Avx2.Subtract(MulAdd12(t33, 20, t62, 401), t33);
        t34a = Avx2.Subtract(MulAdd12(t34, -401, t61, 20), t61);
        t37a = MulAdd11(t37, -1299, t58, 1583);
        t38a = MulAdd11(t38, -1583, t57, -1299);
        t41a = Avx2.Subtract(MulAdd12(t41, 484, t54, 1931), t41);
        t42a = Avx2.Subtract(MulAdd12(t42, -1931, t53, 484), t53);
        t45a = Avx2.Add(MulAdd12(t45, -1189, t50, -176), t50);
        t46a = Avx2.Subtract(MulAdd12(t46, 176, t49, -1189), t46);
        t49a = Avx2.Add(MulAdd12(t46, -1189, t49, -176), t49);
        t50a = Avx2.Add(MulAdd12(t45, -176, t50, 1189), t45);
        t53a = Avx2.Subtract(MulAdd12(t42, 484, t53, 1931), t42);
        t54a = Avx2.Add(MulAdd12(t41, 1931, t54, -484), t54);
        t57a = MulAdd11(t38, -1299, t57, 1583);
        t58a = MulAdd11(t37, 1583, t58, 1299);
        t61a = Avx2.Subtract(MulAdd12(t34, 20, t61, 401), t34);
        t62a = Avx2.Add(MulAdd12(t33, 401, t62, -20), t62);

        t32a = Clamp256(Avx2.Add(t32, t35), min, max); t33 = Clamp256(Avx2.Add(t33a, t34a), min, max); t34 = Clamp256(Avx2.Subtract(t33a, t34a), min, max); t35a = Clamp256(Avx2.Subtract(t32, t35), min, max);
        t36a = Clamp256(Avx2.Subtract(t39, t36), min, max); t37 = Clamp256(Avx2.Subtract(t38a, t37a), min, max); t38 = Clamp256(Avx2.Add(t38a, t37a), min, max); t39a = Clamp256(Avx2.Add(t39, t36), min, max);
        t40a = Clamp256(Avx2.Add(t40, t43), min, max); t41 = Clamp256(Avx2.Add(t41a, t42a), min, max); t42 = Clamp256(Avx2.Subtract(t41a, t42a), min, max); t43a = Clamp256(Avx2.Subtract(t40, t43), min, max);
        t44a = Clamp256(Avx2.Subtract(t47, t44), min, max); t45 = Clamp256(Avx2.Subtract(t46a, t45a), min, max); t46 = Clamp256(Avx2.Add(t46a, t45a), min, max); t47a = Clamp256(Avx2.Add(t47, t44), min, max);
        t48a = Clamp256(Avx2.Add(t48, t51), min, max); t49 = Clamp256(Avx2.Add(t49a, t50a), min, max); t50 = Clamp256(Avx2.Subtract(t49a, t50a), min, max); t51a = Clamp256(Avx2.Subtract(t48, t51), min, max);
        t52a = Clamp256(Avx2.Subtract(t55, t52), min, max); t53 = Clamp256(Avx2.Subtract(t54a, t53a), min, max); t54 = Clamp256(Avx2.Add(t54a, t53a), min, max); t55a = Clamp256(Avx2.Add(t55, t52), min, max);
        t56a = Clamp256(Avx2.Add(t56, t59), min, max); t57 = Clamp256(Avx2.Add(t57a, t58a), min, max); t58 = Clamp256(Avx2.Subtract(t57a, t58a), min, max); t59a = Clamp256(Avx2.Subtract(t56, t59), min, max);
        t60a = Clamp256(Avx2.Subtract(t63, t60), min, max); t61 = Clamp256(Avx2.Subtract(t62a, t61a), min, max); t62 = Clamp256(Avx2.Add(t62a, t61a), min, max); t63a = Clamp256(Avx2.Add(t63, t60), min, max);

        t34a = Avx2.Subtract(MulAdd12(t34, 79, t61, 799), t34);
        t35 = Avx2.Subtract(MulAdd12(t35a, 79, t60a, 799), t35a);
        t36 = Avx2.Subtract(MulAdd12(t36a, -799, t59a, 79), t59a);
        t37a = Avx2.Subtract(MulAdd12(t37, -799, t58, 79), t58);
        t42a = MulAdd11(t42, -1138, t53, 1703);
        t43 = MulAdd11(t43a, -1138, t52a, 1703);
        t44 = MulAdd11(t44a, -1703, t51a, -1138);
        t45a = MulAdd11(t45, -1703, t50, -1138);
        t50a = MulAdd11(t45, -1138, t50, 1703);
        t51 = MulAdd11(t44a, -1138, t51a, 1703);
        t52 = MulAdd11(t43a, 1703, t52a, 1138);
        t53a = MulAdd11(t42, 1703, t53, 1138);
        t58a = Avx2.Subtract(MulAdd12(t37, 79, t58, 799), t37);
        t59 = Avx2.Subtract(MulAdd12(t36a, 79, t59a, 799), t36a);
        t60 = Avx2.Add(MulAdd12(t35a, 799, t60a, -79), t60a);
        t61a = Avx2.Add(MulAdd12(t34, 799, t61, -79), t61);

        t32 = Clamp256(Avx2.Add(t32a, t39a), min, max); t33a = Clamp256(Avx2.Add(t33, t38), min, max); t34 = Clamp256(Avx2.Add(t34a, t37a), min, max); t35a = Clamp256(Avx2.Add(t35, t36), min, max);
        t36a = Clamp256(Avx2.Subtract(t35, t36), min, max); t37 = Clamp256(Avx2.Subtract(t34a, t37a), min, max); t38a = Clamp256(Avx2.Subtract(t33, t38), min, max); t39 = Clamp256(Avx2.Subtract(t32a, t39a), min, max);
        t40 = Clamp256(Avx2.Subtract(t47a, t40a), min, max); t41a = Clamp256(Avx2.Subtract(t46, t41), min, max); t42 = Clamp256(Avx2.Subtract(t45a, t42a), min, max); t43a = Clamp256(Avx2.Subtract(t44, t43), min, max);
        t44a = Clamp256(Avx2.Add(t44, t43), min, max); t45 = Clamp256(Avx2.Add(t45a, t42a), min, max); t46a = Clamp256(Avx2.Add(t46, t41), min, max); t47 = Clamp256(Avx2.Add(t47a, t40a), min, max);
        t48 = Clamp256(Avx2.Add(t48a, t55a), min, max); t49a = Clamp256(Avx2.Add(t49, t54), min, max); t50 = Clamp256(Avx2.Add(t50a, t53a), min, max); t51a = Clamp256(Avx2.Add(t51, t52), min, max);
        t52a = Clamp256(Avx2.Subtract(t51, t52), min, max); t53 = Clamp256(Avx2.Subtract(t50a, t53a), min, max); t54a = Clamp256(Avx2.Subtract(t49, t54), min, max); t55 = Clamp256(Avx2.Subtract(t48a, t55a), min, max);
        t56 = Clamp256(Avx2.Subtract(t63a, t56a), min, max); t57a = Clamp256(Avx2.Subtract(t62, t57), min, max); t58 = Clamp256(Avx2.Subtract(t61a, t58a), min, max); t59a = Clamp256(Avx2.Subtract(t60, t59), min, max);
        t60a = Clamp256(Avx2.Add(t60, t59), min, max); t61 = Clamp256(Avx2.Add(t61a, t58a), min, max); t62a = Clamp256(Avx2.Add(t62, t57), min, max); t63 = Clamp256(Avx2.Add(t63a, t56a), min, max);

        t36 = Avx2.Subtract(MulAdd12(t36a, 312, t59a, 1567), t36a);
        t37a = Avx2.Subtract(MulAdd12(t37, 312, t58, 1567), t37);
        t38 = Avx2.Subtract(MulAdd12(t38a, 312, t57a, 1567), t38a);
        t39a = Avx2.Subtract(MulAdd12(t39, 312, t56, 1567), t39);
        t40a = Avx2.Subtract(MulAdd12(t40, -1567, t55, 312), t55);
        t41 = Avx2.Subtract(MulAdd12(t41a, -1567, t54a, 312), t54a);
        t42a = Avx2.Subtract(MulAdd12(t42, -1567, t53, 312), t53);
        t43 = Avx2.Subtract(MulAdd12(t43a, -1567, t52a, 312), t52a);
        t52 = Avx2.Subtract(MulAdd12(t43a, 312, t52a, 1567), t43a);
        t53a = Avx2.Subtract(MulAdd12(t42, 312, t53, 1567), t42);
        t54 = Avx2.Subtract(MulAdd12(t41a, 312, t54a, 1567), t41a);
        t55a = Avx2.Subtract(MulAdd12(t40, 312, t55, 1567), t40);
        t56a = Avx2.Add(MulAdd12(t39, 1567, t56, -312), t56);
        t57 = Avx2.Add(MulAdd12(t38a, 1567, t57a, -312), t57a);
        t58a = Avx2.Add(MulAdd12(t37, 1567, t58, -312), t58);
        t59 = Avx2.Add(MulAdd12(t36a, 1567, t59a, -312), t59a);

        t32a = Clamp256(Avx2.Add(t32, t47), min, max); t33 = Clamp256(Avx2.Add(t33a, t46a), min, max); t34a = Clamp256(Avx2.Add(t34, t45), min, max); t35 = Clamp256(Avx2.Add(t35a, t44a), min, max);
        t36a = Clamp256(Avx2.Add(t36, t43), min, max); t37 = Clamp256(Avx2.Add(t37a, t42a), min, max); t38a = Clamp256(Avx2.Add(t38, t41), min, max); t39 = Clamp256(Avx2.Add(t39a, t40a), min, max);
        t40 = Clamp256(Avx2.Subtract(t39a, t40a), min, max); t41a = Clamp256(Avx2.Subtract(t38, t41), min, max); t42 = Clamp256(Avx2.Subtract(t37a, t42a), min, max); t43a = Clamp256(Avx2.Subtract(t36, t43), min, max);
        t44 = Clamp256(Avx2.Subtract(t35a, t44a), min, max); t45a = Clamp256(Avx2.Subtract(t34, t45), min, max); t46 = Clamp256(Avx2.Subtract(t33a, t46a), min, max); t47a = Clamp256(Avx2.Subtract(t32, t47), min, max);
        t48a = Clamp256(Avx2.Subtract(t63, t48), min, max); t49 = Clamp256(Avx2.Subtract(t62a, t49a), min, max); t50a = Clamp256(Avx2.Subtract(t61, t50), min, max); t51 = Clamp256(Avx2.Subtract(t60a, t51a), min, max);
        t52a = Clamp256(Avx2.Subtract(t59, t52), min, max); t53 = Clamp256(Avx2.Subtract(t58a, t53a), min, max); t54a = Clamp256(Avx2.Subtract(t57, t54), min, max); t55 = Clamp256(Avx2.Subtract(t56a, t55a), min, max);
        t56 = Clamp256(Avx2.Add(t56a, t55a), min, max); t57a = Clamp256(Avx2.Add(t57, t54), min, max); t58 = Clamp256(Avx2.Add(t58a, t53a), min, max); t59a = Clamp256(Avx2.Add(t59, t52), min, max);
        t60 = Clamp256(Avx2.Add(t60a, t51a), min, max); t61a = Clamp256(Avx2.Add(t61, t50), min, max); t62 = Clamp256(Avx2.Add(t62a, t49a), min, max); t63a = Clamp256(Avx2.Add(t63, t48), min, max);

        t40a = Mul181(Avx2.Subtract(t55, t40)); t41 = Mul181(Avx2.Subtract(t54a, t41a));
        t42a = Mul181(Avx2.Subtract(t53, t42)); t43 = Mul181(Avx2.Subtract(t52a, t43a));
        t44a = Mul181(Avx2.Subtract(t51, t44)); t45 = Mul181(Avx2.Subtract(t50a, t45a));
        t46a = Mul181(Avx2.Subtract(t49, t46)); t47 = Mul181(Avx2.Subtract(t48a, t47a));
        t48 = Mul181(Avx2.Add(t47a, t48a)); t49a = Mul181(Avx2.Add(t46, t49));
        t50 = Mul181(Avx2.Add(t45a, t50a)); t51a = Mul181(Avx2.Add(t44, t51));
        t52 = Mul181(Avx2.Add(t43a, t52a)); t53a = Mul181(Avx2.Add(t42, t53));
        t54 = Mul181(Avx2.Add(t41a, t54a)); t55a = Mul181(Avx2.Add(t40, t55));

        Vector256<int>* odd = stackalloc Vector256<int>[32];
        odd[0] = t63a; odd[1] = t62; odd[2] = t61a; odd[3] = t60;
        odd[4] = t59a; odd[5] = t58; odd[6] = t57a; odd[7] = t56;
        odd[8] = t55a; odd[9] = t54; odd[10] = t53a; odd[11] = t52;
        odd[12] = t51a; odd[13] = t50; odd[14] = t49a; odd[15] = t48;
        odd[16] = t47; odd[17] = t46a; odd[18] = t45; odd[19] = t44a;
        odd[20] = t43; odd[21] = t42a; odd[22] = t41; odd[23] = t40a;
        odd[24] = t39; odd[25] = t38a; odd[26] = t37; odd[27] = t36a;
        odd[28] = t35; odd[29] = t34a; odd[30] = t33; odd[31] = t32a;

        Vector256<int>* ev = stackalloc Vector256<int>[32];
        for (int i = 0; i < 32; i++)
            ev[i] = c[i * 2];
        for (int i = 0; i < 32; i++)
        {
            Vector256<int> od = odd[i];
            c[i] = Clamp256(Avx2.Add(ev[i], od), min, max);
            c[63 - i] = Clamp256(Avx2.Subtract(ev[i], od), min, max);
        }
    }

    /// <summary>
    /// 8-bit AVX2 大型 <c>DCT_DCT</c>（<c>64×64</c> / <c>32×64</c> / <c>64×32</c>）全向量快速路徑：
    /// 利用 AV1 僅保留左上 <c>32×32</c> 非零係數之特性，加上 1-cycle 全零條帶跳過與全 8-wide AVX2 <see cref="InvDct64_256"/>。
    /// </summary>
    [SkipLocalsInit]
    private static bool TryAddInverseTransformLargeDctByteAvx2(
        byte* dst, int stride, int* pCoeff, int w, int h, int shift, int rnd, bool isRect2, int* pTmp)
    {
        if (!Avx2.IsSupported || (w <= 32 && h <= 32) || (w != 32 && w != 64) || (h != 32 && h != 64))
            return false;

        int sw = Math.Min(w, 32);
        int sh = Math.Min(h, 32);
        Vector256<int> vMin = Vector256.Create((int)short.MinValue);
        Vector256<int> vMax = Vector256.Create((int)short.MaxValue);
        Vector256<int> vRnd = Vector256.Create(rnd);
        Vector256<int> v181 = Vector256.Create(181);
        Vector256<int> v128 = Vector256.Create(128);
        Vector256<int> vZero = Vector256<int>.Zero;

        // Only top sh rows of pTmp are populated and read during V-pass.
        Unsafe.InitBlockUnaligned(pTmp, 0, (uint)(w * sh * 4));

        Vector256<int>* hVec = stackalloc Vector256<int>[64];
        for (int y = 0; y < sh; y += 8)
        {
            Vector256<int> anyNz = vZero;
            if (isRect2)
            {
                for (int x = 0; x < sw; x++)
                {
                    Vector256<int> v = Avx.LoadVector256(pCoeff + (x * sh) + y);
                    anyNz = Avx2.Or(anyNz, v);
                    hVec[x] = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(v, v181), v128), 8);
                }
            }
            else
            {
                for (int x = 0; x < sw; x++)
                {
                    Vector256<int> v = Avx.LoadVector256(pCoeff + (x * sh) + y);
                    anyNz = Avx2.Or(anyNz, v);
                    hVec[x] = v;
                }
            }
            if (Vector256.EqualsAll(anyNz, vZero))
                continue;

            if (w == 64)
                InvDct64_256(hVec, vMin, vMax);
            else
                InvDct32_256(hVec, 0, 1, vMin, vMax);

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
                Avx.Store(tDst + (0 * w), r0); Avx.Store(tDst + (1 * w), r1);
                Avx.Store(tDst + (2 * w), r2); Avx.Store(tDst + (3 * w), r3);
                Avx.Store(tDst + (4 * w), r4); Avx.Store(tDst + (5 * w), r5);
                Avx.Store(tDst + (6 * w), r6); Avx.Store(tDst + (7 * w), r7);
            }
        }
        Unsafe.InitBlockUnaligned(pCoeff, 0, (uint)(sw * sh * 4));

        // V-pass: full 8-wide AVX2 for both 32-row and 64-row transforms
        for (int x = 0; x < w; x += 8)
        {
            Vector256<int> anyNz = vZero;
            for (int y = 0; y < sh; y++)
            {
                Vector256<int> v = Avx.LoadVector256(pTmp + (y * w) + x);
                anyNz = Avx2.Or(anyNz, v);
                hVec[y] = v;
            }
            if (Vector256.EqualsAll(anyNz, vZero)) continue;

            if (h == 64)
            {
                InvDct64_256(hVec, vMin, vMax);
                for (int y = 0; y < 64; y++)
                    Add8Bytes(dst + (y * stride) + x, hVec[y]);
            }
            else
            {
                InvDct32_256(hVec, 0, 1, vMin, vMax);
                for (int y = 0; y < 32; y++)
                    Add8Bytes(dst + (y * stride) + x, hVec[y]);
            }
        }

        return true;
    }
}
