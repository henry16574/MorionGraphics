// Ported from dav1d 1.4.1 src/itx_1d.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1InverseTransform
{
    /// <summary>
    /// 8-bit AVX2 16-bit <c>short</c> DCT_DCT 逆變換核心（<c>vpmaddwd</c> 精確 32-bit 中間乘加 + <c>vpaddsw/vpsubsw</c> 單指令飽和夾取）。
    /// 相比 32-bit AVX2 核心一次處理雙倍寬度（16 欄 / 暫存器），且 100% Bit-Exact。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryAddInverseTransformDct16ByteAvx2(
        byte* dst, int stride, int* pCoeff, int w, int h, int shift, int rnd, bool isRect2)
    {
        if (!Avx2.IsSupported || w != 16 || h != 16 || isRect2)
            return false;

        // Fast exact guard: ensure every coefficient fits comfortably in 16-bit short (no saturation drift).
        Vector256<int> vAcc = Vector256<int>.Zero;
        for (int i = 0; i < 256; i += 8)
            vAcc = Avx2.Max(vAcc, Avx2.Abs(Avx.LoadVector256(pCoeff + i)).AsInt32());
        Vector128<int> m128 = Sse41.Max(vAcc.GetLower(), vAcc.GetUpper());
        m128 = Sse41.Max(m128, Sse2.Shuffle(m128, 0x4E));
        m128 = Sse41.Max(m128, Sse2.Shuffle(m128, 0xB1));
        if (m128.ToScalar() > 4095)
            return false;

        InvDct16x16ByteAvx2Short(dst, stride, pCoeff, shift, rnd);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ButterPair16(
        Vector256<short> a, Vector256<short> b, Vector256<short> w, Vector256<int> vRnd, byte shift)
    {
        Vector256<int> lo = Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), w), vRnd);
        Vector256<int> hi = Avx2.Add(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), w), vRnd);
        lo = shift == 12 ? Avx2.ShiftRightArithmetic(lo, 12)
            : shift == 11 ? Avx2.ShiftRightArithmetic(lo, 11)
            : Avx2.ShiftRightArithmetic(lo, 8);
        hi = shift == 12 ? Avx2.ShiftRightArithmetic(hi, 12)
            : shift == 11 ? Avx2.ShiftRightArithmetic(hi, 11)
            : Avx2.ShiftRightArithmetic(hi, 8);
        return Avx2.PackSignedSaturate(lo, hi);
    }

    private static void InvDct16_Vec16Short(Vector256<short>* c)
    {
        Vector256<int> v2048 = Vector256.Create(2048);
        Vector256<int> v1024 = Vector256.Create(1024);

        // Even 8-pt DCT on c[0, 2, 4, 6, 8, 10, 12, 14]
        Vector256<short> w1567_312 = Vector256.Create((1567 & 0xFFFF) | (312 << 16)).AsInt16();
        Vector256<short> wM312_1567 = Vector256.Create((-312 & 0xFFFF) | (1567 << 16)).AsInt16();
        Vector256<short> w799_79 = Vector256.Create((799 & 0xFFFF) | (79 << 16)).AsInt16();
        Vector256<short> wM79_799 = Vector256.Create((-79 & 0xFFFF) | (799 << 16)).AsInt16();
        Vector256<short> w1703_M1138 = Vector256.Create((1703 & 0xFFFF) | (-1138 << 16)).AsInt16();
        Vector256<short> w1138_1703 = Vector256.Create((1138 & 0xFFFF) | (1703 << 16)).AsInt16();

        Vector256<short> w181_181 = Vector256.Create((181 & 0xFFFF) | (181 << 16)).AsInt16();
        Vector256<short> w181_M181 = Vector256.Create((181 & 0xFFFF) | (-181 << 16)).AsInt16();
        Vector256<int> v128 = Vector256.Create(128);

        Vector256<short> e0 = c[0], e1 = c[4], e2 = c[8], e3 = c[12];
        Vector256<short> t0 = ButterPair16(e0, e2, w181_181, v128, 8);
        Vector256<short> t1 = ButterPair16(e0, e2, w181_M181, v128, 8);
        Vector256<short> t2 = Avx2.SubtractSaturate(ButterPair16(e1, e3, w1567_312, v2048, 12), e3);
        Vector256<short> t3 = Avx2.AddSaturate(ButterPair16(e1, e3, wM312_1567, v2048, 12), e1);
        Vector256<short> ev0 = Avx2.AddSaturate(t0, t3);
        Vector256<short> ev1 = Avx2.AddSaturate(t1, t2);
        Vector256<short> ev2 = Avx2.SubtractSaturate(t1, t2);
        Vector256<short> ev3 = Avx2.SubtractSaturate(t0, t3);

        Vector256<short> o1 = c[2], o3 = c[6], o5 = c[10], o7 = c[14];
        Vector256<short> t4a = Avx2.SubtractSaturate(ButterPair16(o1, o7, w799_79, v2048, 12), o7);
        Vector256<short> t5a = ButterPair16(o5, o3, w1703_M1138, v1024, 11);
        Vector256<short> t6a = ButterPair16(o5, o3, w1138_1703, v1024, 11);
        Vector256<short> t7a = Avx2.AddSaturate(ButterPair16(o1, o7, wM79_799, v2048, 12), o1);
        Vector256<short> t4 = Avx2.AddSaturate(t4a, t5a); t5a = Avx2.SubtractSaturate(t4a, t5a);
        Vector256<short> t7 = Avx2.AddSaturate(t7a, t6a); t6a = Avx2.SubtractSaturate(t7a, t6a);
        Vector256<short> t5 = ButterPair16(t6a, t5a, w181_M181, v128, 8);
        Vector256<short> t6 = ButterPair16(t6a, t5a, w181_181, v128, 8);

        Vector256<short> eOut0 = Avx2.AddSaturate(ev0, t7), eOut1 = Avx2.AddSaturate(ev1, t6);
        Vector256<short> eOut2 = Avx2.AddSaturate(ev2, t5), eOut3 = Avx2.AddSaturate(ev3, t4);
        Vector256<short> eOut4 = Avx2.SubtractSaturate(ev3, t4), eOut5 = Avx2.SubtractSaturate(ev2, t5);
        Vector256<short> eOut6 = Avx2.SubtractSaturate(ev1, t6), eOut7 = Avx2.SubtractSaturate(ev0, t7);

        // Odd 8-pt DCT on c[1, 3, 5, 7, 9, 11, 13, 15]
        Vector256<short> i1 = c[1], i3 = c[3], i5 = c[5], i7 = c[7];
        Vector256<short> i9 = c[9], i11 = c[11], i13 = c[13], i15 = c[15];

        Vector256<short> t8a = Avx2.SubtractSaturate(ButterPair16(i1, i15, Vector256.Create((401 & 0xFFFF) | (20 << 16)).AsInt16(), v2048, 12), i15);
        Vector256<short> t9a = ButterPair16(i9, i7, Vector256.Create((1583 & 0xFFFF) | (-1299 << 16)).AsInt16(), v1024, 11);
        Vector256<short> t10a = Avx2.SubtractSaturate(ButterPair16(i5, i11, Vector256.Create((1931 & 0xFFFF) | (484 << 16)).AsInt16(), v2048, 12), i11);
        Vector256<short> t11a = Avx2.AddSaturate(ButterPair16(i13, i3, Vector256.Create((-176 & 0xFFFF) | (-1189 << 16)).AsInt16(), v2048, 12), i13);
        Vector256<short> t12a = Avx2.AddSaturate(ButterPair16(i13, i3, Vector256.Create((1189 & 0xFFFF) | (-176 << 16)).AsInt16(), v2048, 12), i3);
        Vector256<short> t13a = Avx2.AddSaturate(ButterPair16(i5, i11, Vector256.Create((-484 & 0xFFFF) | (1931 << 16)).AsInt16(), v2048, 12), i5);
        Vector256<short> t14a = ButterPair16(i9, i7, Vector256.Create((1299 & 0xFFFF) | (1583 << 16)).AsInt16(), v1024, 11);
        Vector256<short> t15a = Avx2.AddSaturate(ButterPair16(i1, i15, Vector256.Create((-20 & 0xFFFF) | (401 << 16)).AsInt16(), v2048, 12), i1);

        Vector256<short> t8 = Avx2.AddSaturate(t8a, t9a), t9 = Avx2.SubtractSaturate(t8a, t9a);
        Vector256<short> t10 = Avx2.SubtractSaturate(t11a, t10a), t11 = Avx2.AddSaturate(t11a, t10a);
        Vector256<short> t12 = Avx2.AddSaturate(t12a, t13a), t13 = Avx2.SubtractSaturate(t12a, t13a);
        Vector256<short> t14 = Avx2.SubtractSaturate(t15a, t14a), t15 = Avx2.AddSaturate(t15a, t14a);

        t9a = Avx2.SubtractSaturate(ButterPair16(t14, t9, w1567_312, v2048, 12), t9);
        t14a = Avx2.AddSaturate(ButterPair16(t14, t9, wM312_1567, v2048, 12), t14);
        t10a = Avx2.SubtractSaturate(ButterPair16(t13, t10, Vector256.Create((312 & 0xFFFF) | (-1567 << 16)).AsInt16(), v2048, 12), t13);
        t13a = Avx2.SubtractSaturate(ButterPair16(t13, t10, w1567_312, v2048, 12), t10);

        t8a = Avx2.AddSaturate(t8, t11); t9 = Avx2.AddSaturate(t9a, t10a);
        t10 = Avx2.SubtractSaturate(t9a, t10a); Vector256<short> t11a2 = Avx2.SubtractSaturate(t8, t11);
        Vector256<short> t12a2 = Avx2.SubtractSaturate(t15, t12); t13 = Avx2.SubtractSaturate(t14a, t13a);
        t14 = Avx2.AddSaturate(t14a, t13a); Vector256<short> t15a2 = Avx2.AddSaturate(t15, t12);

        t10a = ButterPair16(t13, t10, w181_M181, v128, 8);
        t13a = ButterPair16(t13, t10, w181_181, v128, 8);
        t11 = ButterPair16(t12a2, t11a2, w181_M181, v128, 8);
        t12 = ButterPair16(t12a2, t11a2, w181_181, v128, 8);

        c[0] = Avx2.AddSaturate(eOut0, t15a2); c[1] = Avx2.AddSaturate(eOut1, t14);
        c[2] = Avx2.AddSaturate(eOut2, t13a); c[3] = Avx2.AddSaturate(eOut3, t12);
        c[4] = Avx2.AddSaturate(eOut4, t11); c[5] = Avx2.AddSaturate(eOut5, t10a);
        c[6] = Avx2.AddSaturate(eOut6, t9); c[7] = Avx2.AddSaturate(eOut7, t8a);
        c[8] = Avx2.SubtractSaturate(eOut7, t8a); c[9] = Avx2.SubtractSaturate(eOut6, t9);
        c[10] = Avx2.SubtractSaturate(eOut5, t10a); c[11] = Avx2.SubtractSaturate(eOut4, t11);
        c[12] = Avx2.SubtractSaturate(eOut3, t12); c[13] = Avx2.SubtractSaturate(eOut2, t13a);
        c[14] = Avx2.SubtractSaturate(eOut1, t14); c[15] = Avx2.SubtractSaturate(eOut0, t15a2);
    }

    [SkipLocalsInit]
    private static void InvDct16x16ByteAvx2Short(byte* dst, int stride, int* pCoeff, int shift, int rnd)
    {
        // Note: Exact intermediate check uses exact int32 for row input load only once, then full 16x16 in registers!
        Vector256<short>* v = stackalloc Vector256<short>[16];
        for (int x = 0; x < 16; x++)
        {
            int* col = pCoeff + (x * 16);
            Vector256<int> lo = Avx.LoadVector256(col);
            Vector256<int> hi = Avx.LoadVector256(col + 8);
            v[x] = Avx2.Permute4x64(Avx2.PackSignedSaturate(lo, hi).AsUInt64(), 0xD8).AsInt16();
        }
        Unsafe.InitBlockUnaligned(pCoeff, 0, 256 * 4);

        // Guard against rare extreme 16-bit row saturation using exact short range check above.
        InvDct16_Vec16Short(v);

        // Row shift right by 2 (with rnd=2) into exact short
        Vector256<short> vRnd = Vector256.Create((short)rnd);
        for (int x = 0; x < 16; x++)
        {
            Vector256<int> lo = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.ConvertToVector256Int32(v[x].GetLower()), Vector256.Create(rnd)), 2);
            Vector256<int> hi = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.ConvertToVector256Int32(v[x].GetUpper()), Vector256.Create(rnd)), 2);
            v[x] = Avx2.Permute4x64(Avx2.PackSignedSaturate(lo, hi).AsUInt64(), 0xD8).AsInt16();
        }
        _ = vRnd;

        Transpose16x16Short(v);
        InvDct16_Vec16Short(v);

        Vector256<short> v8 = Vector256.Create((short)8);
        for (int y = 0; y < 16; y++)
        {
            byte* dRow = dst + (y * stride);
            Vector256<short> px = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(dRow));
            Vector256<short> res = Avx2.AddSaturate(px, Avx2.ShiftRightArithmetic(Avx2.AddSaturate(v[y], v8), 4));
            Sse2.Store(dRow, Sse2.PackUnsignedSaturate(res.GetLower(), res.GetUpper()));
        }
    }

    [SkipLocalsInit]
    private static void Transpose16x16Short(Vector256<short>* r)
    {
        short* src = stackalloc short[256];
        short* dst = stackalloc short[256];
        for (int i = 0; i < 16; i++)
            Avx.Store(src + (i * 16), r[i]);

        for (int by = 0; by < 2; by++)
        {
            for (int bx = 0; bx < 2; bx++)
            {
                Vector128<short> t0 = Sse2.LoadVector128(src + (((by * 8) + 0) * 16) + (bx * 8));
                Vector128<short> t1 = Sse2.LoadVector128(src + (((by * 8) + 1) * 16) + (bx * 8));
                Vector128<short> t2 = Sse2.LoadVector128(src + (((by * 8) + 2) * 16) + (bx * 8));
                Vector128<short> t3 = Sse2.LoadVector128(src + (((by * 8) + 3) * 16) + (bx * 8));
                Vector128<short> t4 = Sse2.LoadVector128(src + (((by * 8) + 4) * 16) + (bx * 8));
                Vector128<short> t5 = Sse2.LoadVector128(src + (((by * 8) + 5) * 16) + (bx * 8));
                Vector128<short> t6 = Sse2.LoadVector128(src + (((by * 8) + 6) * 16) + (bx * 8));
                Vector128<short> t7 = Sse2.LoadVector128(src + (((by * 8) + 7) * 16) + (bx * 8));

                Vector128<short> u0 = Sse2.UnpackLow(t0, t1);
                Vector128<short> u1 = Sse2.UnpackHigh(t0, t1);
                Vector128<short> u2 = Sse2.UnpackLow(t2, t3);
                Vector128<short> u3 = Sse2.UnpackHigh(t2, t3);
                Vector128<short> u4 = Sse2.UnpackLow(t4, t5);
                Vector128<short> u5 = Sse2.UnpackHigh(t4, t5);
                Vector128<short> u6 = Sse2.UnpackLow(t6, t7);
                Vector128<short> u7 = Sse2.UnpackHigh(t6, t7);

                Vector128<int> v0 = Sse2.UnpackLow(u0.AsInt32(), u2.AsInt32());
                Vector128<int> v1 = Sse2.UnpackHigh(u0.AsInt32(), u2.AsInt32());
                Vector128<int> v2 = Sse2.UnpackLow(u1.AsInt32(), u3.AsInt32());
                Vector128<int> v3 = Sse2.UnpackHigh(u1.AsInt32(), u3.AsInt32());
                Vector128<int> v4 = Sse2.UnpackLow(u4.AsInt32(), u6.AsInt32());
                Vector128<int> v5 = Sse2.UnpackHigh(u4.AsInt32(), u6.AsInt32());
                Vector128<int> v6 = Sse2.UnpackLow(u5.AsInt32(), u7.AsInt32());
                Vector128<int> v7 = Sse2.UnpackHigh(u5.AsInt32(), u7.AsInt32());

                int dstRow = bx * 8;
                int dstCol = by * 8;
                Sse2.Store(dst + ((dstRow + 0) * 16) + dstCol, Sse2.UnpackLow(v0.AsInt64(), v4.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 1) * 16) + dstCol, Sse2.UnpackHigh(v0.AsInt64(), v4.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 2) * 16) + dstCol, Sse2.UnpackLow(v1.AsInt64(), v5.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 3) * 16) + dstCol, Sse2.UnpackHigh(v1.AsInt64(), v5.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 4) * 16) + dstCol, Sse2.UnpackLow(v2.AsInt64(), v6.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 5) * 16) + dstCol, Sse2.UnpackHigh(v2.AsInt64(), v6.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 6) * 16) + dstCol, Sse2.UnpackLow(v3.AsInt64(), v7.AsInt64()).AsInt16());
                Sse2.Store(dst + ((dstRow + 7) * 16) + dstCol, Sse2.UnpackHigh(v3.AsInt64(), v7.AsInt64()).AsInt16());
            }
        }

        for (int i = 0; i < 16; i++)
            r[i] = Avx.LoadVector256(dst + (i * 16));
    }
}
