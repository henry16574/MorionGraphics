// Ported from dav1d 1.4.1 src/looprestoration_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1LoopRestoration
{
    /// <summary>
    /// 8-bit AVX-512BW / AVX2 對稱 7-tap Wiener 濾波（16-bit <c>short</c> 中間緩衝 + <c>vpmaddwd</c> 32-bit 零溢位累加）。
    /// </summary>
    private static void ApplyWienerStripeByteAvx2(
        Span<byte> dst, int origin, int stride, ReadOnlySpan<int> tmp,
        int x0, int y0, int w, int h, Av1RestorationUnit lr, short[]? reusableHor = null)
    {
        int fh0 = lr.FilterH0, fh1 = lr.FilterH1, fh2 = lr.FilterH2;
        int fh3 = 128 - ((fh0 + fh1 + fh2) * 2);
        int fv0 = lr.FilterV0, fv1 = lr.FilterV1, fv2 = lr.FilterV2;
        int fv3 = 128 - ((fv0 + fv1 + fv2) * 2);

        const int roundOffH = 4; // 1 << (3 - 1)
        const int clipLim = 8191; // (1 << 13) - 1
        const int roundOffV = 1024; // 1 << (11 - 1)
        const int roundOffset = 262144; // 1 << (8 + 11 - 1)

        int horNeed = (h + 6) * w;
        short[]? rented = (reusableHor is not null && reusableHor.Length >= horNeed) ? null : ArrayPool<short>.Shared.Rent(horNeed);
        short[] horBuf = rented ?? reusableHor!;
        try
        {
            fixed (int* pTmp = &MemoryMarshal.GetReference(tmp))
            fixed (short* pHor = horBuf)
            fixed (byte* pDst = &MemoryMarshal.GetReference(dst))
            {
                if (Avx512BW.IsSupported && w >= 16)
                {
                    ApplyWienerHorzVertAvx512(pDst + origin + (y0 * stride) + x0, stride, pTmp, pHor, w, h, fh0, fh1, fh2, fh3, fv0, fv1, fv2, fv3);
                    return;
                }

                Vector256<short> vfh01 = Vector256.Create((fh0 & 0xFFFF) | (fh1 << 16)).AsInt16();
                Vector256<short> vfh23 = Vector256.Create((fh2 & 0xFFFF) | (fh3 << 16)).AsInt16();
                Vector256<int> vBiasH = Vector256.Create((1 << 14) + roundOffH);
                Vector256<int> vZero = Vector256<int>.Zero;
                Vector256<int> vClipLim = Vector256.Create(clipLim);

                // Horizontal 7-tap symmetric pass (16 pixels/iter -> packed short[])
                for (int j = 0; j < h + 6; j++)
                {
                    int* tRow = pTmp + (j * RestUnitStride);
                    short* hRow = pHor + (j * w);
                    int i = 0;
                    for (; i + 16 <= w; i += 16)
                    {
                        Vector256<short> t0 = Sse2PackInt32To16(tRow + i);
                        Vector256<short> t6 = Sse2PackInt32To16(tRow + i + 6);
                        Vector256<short> t1 = Sse2PackInt32To16(tRow + i + 1);
                        Vector256<short> t5 = Sse2PackInt32To16(tRow + i + 5);
                        Vector256<short> t2 = Sse2PackInt32To16(tRow + i + 2);
                        Vector256<short> t4 = Sse2PackInt32To16(tRow + i + 4);
                        Vector256<short> t3 = Sse2PackInt32To16(tRow + i + 3);

                        Vector256<short> s0 = Avx2.Add(t0, t6);
                        Vector256<short> s1 = Avx2.Add(t1, t5);
                        Vector256<short> s2 = Avx2.Add(t2, t4);

                        Vector256<int> lo = Avx2.Add(vBiasH, Avx2.Add(
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s0, s1), vfh01),
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s2, t3), vfh23)));
                        Vector256<int> hi = Avx2.Add(vBiasH, Avx2.Add(
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s0, s1), vfh01),
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s2, t3), vfh23)));
                        lo = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(lo, 3), vZero), vClipLim);
                        hi = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(hi, 3), vZero), vClipLim);
                        Avx.Store(hRow + i, Avx2.PackSignedSaturate(lo, hi));
                    }
                    for (; i < w; i++)
                    {
                        int sum = (1 << 14) + roundOffH +
                                  (tRow[i] + tRow[i + 6]) * fh0 +
                                  (tRow[i + 1] + tRow[i + 5]) * fh1 +
                                  (tRow[i + 2] + tRow[i + 4]) * fh2 +
                                  tRow[i + 3] * fh3;
                        hRow[i] = (short)Math.Clamp(sum >> 3, 0, clipLim);
                    }
                }

                Vector256<short> vfv01 = Vector256.Create((fv0 & 0xFFFF) | (fv1 << 16)).AsInt16();
                Vector256<short> vfv23 = Vector256.Create((fv2 & 0xFFFF) | (fv3 << 16)).AsInt16();
                Vector256<int> vBiasV = Vector256.Create(-roundOffset + roundOffV);
                Vector256<int> v255 = Vector256.Create(255);

                // Vertical 7-tap symmetric pass (16 pixels/iter from short[])
                for (int j = 0; j < h; j++)
                {
                    byte* dRow = pDst + origin + ((y0 + j) * stride) + x0;
                    short* h0 = pHor + (j * w);
                    short* h1 = h0 + w;
                    short* h2 = h1 + w;
                    short* h3 = h2 + w;
                    short* h4 = h3 + w;
                    short* h5 = h4 + w;
                    short* h6 = h5 + w;
                    int i = 0;
                    for (; i + 16 <= w; i += 16)
                    {
                        Vector256<short> s0 = Avx2.Add(Avx.LoadVector256(h0 + i), Avx.LoadVector256(h6 + i));
                        Vector256<short> s1 = Avx2.Add(Avx.LoadVector256(h1 + i), Avx.LoadVector256(h5 + i));
                        Vector256<short> s2 = Avx2.Add(Avx.LoadVector256(h2 + i), Avx.LoadVector256(h4 + i));
                        Vector256<short> s3 = Avx.LoadVector256(h3 + i);

                        Vector256<int> lo = Avx2.Add(vBiasV, Avx2.Add(
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s0, s1), vfv01),
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s2, s3), vfv23)));
                        Vector256<int> hi = Avx2.Add(vBiasV, Avx2.Add(
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s0, s1), vfv01),
                            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s2, s3), vfv23)));
                        lo = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(lo, 11), vZero), v255);
                        hi = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(hi, 11), vZero), v255);
                        Vector256<short> p16 = Avx2.PackSignedSaturate(lo, hi);
                        Vector256<byte> p8 = Avx2.PackUnsignedSaturate(p16, p16);
                        Sse2.Store(dRow + i, Avx2.Permute4x64(p8.AsUInt64(), 0xD8).AsByte().GetLower());
                    }
                    for (; i < w; i++)
                    {
                        int sum = -roundOffset + roundOffV +
                                  (h0[i] + h6[i]) * fv0 +
                                  (h1[i] + h5[i]) * fv1 +
                                  (h2[i] + h4[i]) * fv2 +
                                  h3[i] * fv3;
                        dRow[i] = (byte)Math.Clamp(sum >> 11, 0, 255);
                    }
                }
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<short>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sse2PackInt32To16(int* p) =>
        Avx2.Permute4x64(Avx2.PackSignedSaturate(Avx.LoadVector256(p), Avx.LoadVector256(p + 8)).AsUInt64(), 0xD8).AsInt16();

    private static void ApplyWienerHorzVertAvx512(
        byte* dBase, int stride, int* pTmp, short* pHor, int w, int h,
        int fh0, int fh1, int fh2, int fh3, int fv0, int fv1, int fv2, int fv3)
    {
        const int roundOffH = 4;
        const int clipLim = 8191;
        const int roundOffV = 1024;
        const int roundOffset = 262144;

        Vector512<short> vfh01 = Vector512.Create((fh0 & 0xFFFF) | (fh1 << 16)).AsInt16();
        Vector512<short> vfh23 = Vector512.Create((fh2 & 0xFFFF) | (fh3 << 16)).AsInt16();
        Vector512<int> vBiasH = Vector512.Create((1 << 14) + roundOffH);
        Vector512<int> vZero = Vector512<int>.Zero;
        Vector512<int> vClipLim = Vector512.Create(clipLim);

        for (int j = 0; j < h + 6; j++)
        {
            int* tRow = pTmp + (j * RestUnitStride);
            short* hRow = pHor + (j * w);
            int i = 0;
            for (; i + 16 <= w; i += 16)
            {
                Vector512<int> t0 = Avx512F.LoadVector512(tRow + i);
                Vector512<int> t6 = Avx512F.LoadVector512(tRow + i + 6);
                Vector512<int> t1 = Avx512F.LoadVector512(tRow + i + 1);
                Vector512<int> t5 = Avx512F.LoadVector512(tRow + i + 5);
                Vector512<int> t2 = Avx512F.LoadVector512(tRow + i + 2);
                Vector512<int> t4 = Avx512F.LoadVector512(tRow + i + 4);
                Vector512<int> t3 = Avx512F.LoadVector512(tRow + i + 3);

                Vector512<int> sum = Avx512F.Add(vBiasH, Avx512F.Add(
                    Avx512F.Add(Avx512F.MultiplyLow(Avx512F.Add(t0, t6), Vector512.Create(fh0)),
                                Avx512F.MultiplyLow(Avx512F.Add(t1, t5), Vector512.Create(fh1))),
                    Avx512F.Add(Avx512F.MultiplyLow(Avx512F.Add(t2, t4), Vector512.Create(fh2)),
                                Avx512F.MultiplyLow(t3, Vector512.Create(fh3)))));
                Vector512<int> res = Avx512F.Min(Avx512F.Max(Avx512F.ShiftRightArithmetic(sum, 3), vZero), vClipLim);
                Avx512F.ConvertToVector256Int16WithSaturation(res).Store(hRow + i);
            }
            for (; i < w; i++)
            {
                int sum = (1 << 14) + roundOffH +
                          (tRow[i] + tRow[i + 6]) * fh0 +
                          (tRow[i + 1] + tRow[i + 5]) * fh1 +
                          (tRow[i + 2] + tRow[i + 4]) * fh2 +
                          tRow[i + 3] * fh3;
                hRow[i] = (short)Math.Clamp(sum >> 3, 0, clipLim);
            }
        }

        Vector512<short> vfv01 = Vector512.Create((fv0 & 0xFFFF) | (fv1 << 16)).AsInt16();
        Vector512<short> vfv23 = Vector512.Create((fv2 & 0xFFFF) | (fv3 << 16)).AsInt16();
        Vector512<int> vBiasV = Vector512.Create(-roundOffset + roundOffV);
        Vector512<int> v255 = Vector512.Create(255);

        for (int j = 0; j < h; j++)
        {
            byte* dRow = dBase + (j * stride);
            short* h0 = pHor + (j * w);
            short* h1 = h0 + w;
            short* h2 = h1 + w;
            short* h3 = h2 + w;
            short* h4 = h3 + w;
            short* h5 = h4 + w;
            short* h6 = h5 + w;
            int i = 0;
            for (; i + 32 <= w; i += 32)
            {
                Vector512<short> s0 = Avx512BW.Add(Avx512F.LoadVector512(h0 + i), Avx512F.LoadVector512(h6 + i));
                Vector512<short> s1 = Avx512BW.Add(Avx512F.LoadVector512(h1 + i), Avx512F.LoadVector512(h5 + i));
                Vector512<short> s2 = Avx512BW.Add(Avx512F.LoadVector512(h2 + i), Avx512F.LoadVector512(h4 + i));
                Vector512<short> s3 = Avx512F.LoadVector512(h3 + i);

                Vector512<int> lo = Avx512F.Add(vBiasV, Avx512F.Add(
                    Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s0, s1), vfv01),
                    Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s2, s3), vfv23)));
                Vector512<int> hi = Avx512F.Add(vBiasV, Avx512F.Add(
                    Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s0, s1), vfv01),
                    Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s2, s3), vfv23)));
                lo = Avx512F.Min(Avx512F.Max(Avx512F.ShiftRightArithmetic(lo, 11), vZero), v255);
                hi = Avx512F.Min(Avx512F.Max(Avx512F.ShiftRightArithmetic(hi, 11), vZero), v255);
                // UnpackLow/High per 128-bit lane interleaves every 4 ints: restore sequential 32-byte order.
                Vector128<uint> lU = Avx512F.ConvertToVector128ByteWithSaturation(lo.AsUInt32()).AsUInt32();
                Vector128<uint> hU = Avx512F.ConvertToVector128ByteWithSaturation(hi.AsUInt32()).AsUInt32();
                Sse2.Store(dRow + i, Sse2.UnpackLow(lU, hU).AsByte());
                Sse2.Store(dRow + i + 16, Sse2.UnpackHigh(lU, hU).AsByte());
            }
            for (; i + 16 <= w; i += 16)
            {
                Vector256<short> s0 = Avx2.Add(Avx.LoadVector256(h0 + i), Avx.LoadVector256(h6 + i));
                Vector256<short> s1 = Avx2.Add(Avx.LoadVector256(h1 + i), Avx.LoadVector256(h5 + i));
                Vector256<short> s2 = Avx2.Add(Avx.LoadVector256(h2 + i), Avx.LoadVector256(h4 + i));
                Vector256<short> s3 = Avx.LoadVector256(h3 + i);
                Vector256<int> lo = Avx2.Add(vBiasV.GetLower(), Avx2.Add(
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s0, s1), vfv01.GetLower()),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s2, s3), vfv23.GetLower())));
                Vector256<int> hi = Avx2.Add(vBiasV.GetLower(), Avx2.Add(
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s0, s1), vfv01.GetLower()),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s2, s3), vfv23.GetLower())));
                lo = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(lo, 11), vZero.GetLower()), v255.GetLower());
                hi = Avx2.Min(Avx2.Max(Avx2.ShiftRightArithmetic(hi, 11), vZero.GetLower()), v255.GetLower());
                Vector256<short> p16 = Avx2.PackSignedSaturate(lo, hi);
                Vector256<byte> p8 = Avx2.PackUnsignedSaturate(p16, p16);
                Sse2.Store(dRow + i, Avx2.Permute4x64(p8.AsUInt64(), 0xD8).AsByte().GetLower());
            }
            for (; i < w; i++)
            {
                int sum = -roundOffset + roundOffV +
                          (h0[i] + h6[i]) * fv0 +
                          (h1[i] + h5[i]) * fv1 +
                          (h2[i] + h4[i]) * fv2 +
                          h3[i] * fv3;
                dRow[i] = (byte)Math.Clamp(sum >> 11, 0, 255);
            }
        }
    }

    /// <summary>AVX2 3×3 盒狀總和與平方總和（垂直方向 8 欄並行 + 水平指標滑動視窗）。</summary>
    private static void BoxSum3Avx2(int* sq, int* sum, int* src, int w, int h)
    {
        int x = 1;
        int xEnd = w - 1;
        for (; x + 8 <= xEnd; x += 8)
        {
            Vector256<int> a = Avx.LoadVector256(src + RestUnitStride + x);
            Vector256<int> a2 = Avx2.MultiplyLow(a, a);
            Vector256<int> b = Avx.LoadVector256(src + (2 * RestUnitStride) + x);
            Vector256<int> b2 = Avx2.MultiplyLow(b, b);
            for (int y = 2; y < h - 2; y++)
            {
                Vector256<int> c = Avx.LoadVector256(src + ((y + 1) * RestUnitStride) + x);
                Vector256<int> c2 = Avx2.MultiplyLow(c, c);
                int idx = (y * RestUnitStride) + x;
                Avx.Store(sum + idx, Avx2.Add(Avx2.Add(a, b), c));
                Avx.Store(sq + idx, Avx2.Add(Avx2.Add(a2, b2), c2));
                a = b; a2 = b2; b = c; b2 = c2;
            }
        }
        for (; x < xEnd; x++)
        {
            int a = src[RestUnitStride + x], a2 = a * a;
            int b = src[(2 * RestUnitStride) + x], b2 = b * b;
            for (int y = 2; y < h - 2; y++)
            {
                int c = src[((y + 1) * RestUnitStride) + x], c2 = c * c;
                int idx = (y * RestUnitStride) + x;
                sum[idx] = a + b + c; sq[idx] = a2 + b2 + c2;
                a = b; a2 = b2; b = c; b2 = c2;
            }
        }
        int* rowSum = stackalloc int[RestUnitStride];
        int* rowSq = stackalloc int[RestUnitStride];
        for (int y = 2; y < h - 2; y++)
        {
            int* rSum = sum + (y * RestUnitStride);
            int* rSq = sq + (y * RestUnitStride);
            int ix = 2;
            for (; ix + 8 <= w - 2; ix += 8)
            {
                Avx.Store(rowSum + ix, Avx2.Add(Avx2.Add(Avx.LoadVector256(rSum + ix - 1), Avx.LoadVector256(rSum + ix)), Avx.LoadVector256(rSum + ix + 1)));
                Avx.Store(rowSq + ix, Avx2.Add(Avx2.Add(Avx.LoadVector256(rSq + ix - 1), Avx.LoadVector256(rSq + ix)), Avx.LoadVector256(rSq + ix + 1)));
            }
            for (; ix < w - 2; ix++)
            {
                rowSum[ix] = rSum[ix - 1] + rSum[ix] + rSum[ix + 1];
                rowSq[ix] = rSq[ix - 1] + rSq[ix] + rSq[ix + 1];
            }
            if (w > 4)
            {
                Unsafe.CopyBlockUnaligned(rSum + 2, rowSum + 2, (uint)((w - 4) * sizeof(int)));
                Unsafe.CopyBlockUnaligned(rSq + 2, rowSq + 2, (uint)((w - 4) * sizeof(int)));
            }
        }
    }

    /// <summary>AVX2 5×5 盒狀總和與平方總和（垂直 + 水平皆 8 欄並行）。</summary>
    private static void BoxSum5Avx2(int* sq, int* sum, int* src, int w, int h)
    {
        int x = 0;
        for (; x + 8 <= w; x += 8)
        {
            Vector256<int> a = Avx.LoadVector256(src + x);
            Vector256<int> a2 = Avx2.MultiplyLow(a, a);
            Vector256<int> b = Avx.LoadVector256(src + RestUnitStride + x);
            Vector256<int> b2 = Avx2.MultiplyLow(b, b);
            Vector256<int> c = Avx.LoadVector256(src + (2 * RestUnitStride) + x);
            Vector256<int> c2 = Avx2.MultiplyLow(c, c);
            Vector256<int> d = Avx.LoadVector256(src + (3 * RestUnitStride) + x);
            Vector256<int> d2 = Avx2.MultiplyLow(d, d);
            for (int y = 2; y < h - 2; y++)
            {
                Vector256<int> e = Avx.LoadVector256(src + ((y + 2) * RestUnitStride) + x);
                Vector256<int> e2 = Avx2.MultiplyLow(e, e);
                int idx = (y * RestUnitStride) + x;
                Avx.Store(sum + idx, Avx2.Add(Avx2.Add(Avx2.Add(a, b), Avx2.Add(c, d)), e));
                Avx.Store(sq + idx, Avx2.Add(Avx2.Add(Avx2.Add(a2, b2), Avx2.Add(c2, d2)), e2));
                a = b; a2 = b2; b = c; b2 = c2; c = d; c2 = d2; d = e; d2 = e2;
            }
        }
        for (; x < w; x++)
        {
            int a = src[x], a2 = a * a;
            int b = src[RestUnitStride + x], b2 = b * b;
            int c = src[(2 * RestUnitStride) + x], c2 = c * c;
            int d = src[(3 * RestUnitStride) + x], d2 = d * d;
            for (int y = 2; y < h - 2; y++)
            {
                int e = src[((y + 2) * RestUnitStride) + x], e2 = e * e;
                int idx = (y * RestUnitStride) + x;
                sum[idx] = a + b + c + d + e; sq[idx] = a2 + b2 + c2 + d2 + e2;
                a = b; a2 = b2; b = c; b2 = c2; c = d; c2 = d2; d = e; d2 = e2;
            }
        }
        int* rowSum = stackalloc int[RestUnitStride];
        int* rowSq = stackalloc int[RestUnitStride];
        for (int y = 2; y < h - 2; y++)
        {
            int* rSum = sum + (y * RestUnitStride);
            int* rSq = sq + (y * RestUnitStride);
            int ix = 2;
            for (; ix + 8 <= w - 2; ix += 8)
            {
                Vector256<int> s = Avx2.Add(Avx2.Add(Avx2.Add(Avx.LoadVector256(rSum + ix - 2), Avx.LoadVector256(rSum + ix - 1)),
                                                     Avx2.Add(Avx.LoadVector256(rSum + ix), Avx.LoadVector256(rSum + ix + 1))),
                                            Avx.LoadVector256(rSum + ix + 2));
                Vector256<int> q = Avx2.Add(Avx2.Add(Avx2.Add(Avx.LoadVector256(rSq + ix - 2), Avx.LoadVector256(rSq + ix - 1)),
                                                     Avx2.Add(Avx.LoadVector256(rSq + ix), Avx.LoadVector256(rSq + ix + 1))),
                                            Avx.LoadVector256(rSq + ix + 2));
                Avx.Store(rowSum + ix, s);
                Avx.Store(rowSq + ix, q);
            }
            for (; ix < w - 2; ix++)
            {
                rowSum[ix] = rSum[ix - 2] + rSum[ix - 1] + rSum[ix] + rSum[ix + 1] + rSum[ix + 2];
                rowSq[ix] = rSq[ix - 2] + rSq[ix - 1] + rSq[ix] + rSq[ix + 1] + rSq[ix + 2];
            }
            if (w > 4)
            {
                Unsafe.CopyBlockUnaligned(rSum + 2, rowSum + 2, (uint)((w - 4) * sizeof(int)));
                Unsafe.CopyBlockUnaligned(rSq + 2, rowSq + 2, (uint)((w - 4) * sizeof(int)));
            }
        }
    }

    /// <summary>8-bit SGR 融合輸出（AVX2 8 像素/迴圈）。</summary>
    private static void BlendSgrByteAvx2(
        byte* dst, int origin, int stride, int x0, int y0, int w, int h,
        int* d0, int* d1, int w0, int w1)
    {
        Vector256<int> vw0 = Vector256.Create(w0);
        Vector256<int> vw1 = Vector256.Create(w1);
        Vector256<int> vBias = Vector256.Create(1024);
        Vector256<int> vZero = Vector256<int>.Zero;
        Vector256<int> v255 = Vector256.Create(255);

        for (int j = 0; j < h; j++)
        {
            byte* dRow = dst + origin + ((y0 + j) * stride) + x0;
            int fRow = j * w;
            int i = 0;
            for (; i + 8 <= w; i += 8)
            {
                Vector256<int> v = Vector256<int>.Zero;
                if (d0 is not null) v = Avx2.Add(v, Avx2.MultiplyLow(vw0, Avx.LoadVector256(d0 + fRow + i)));
                if (d1 is not null) v = Avx2.Add(v, Avx2.MultiplyLow(vw1, Avx.LoadVector256(d1 + fRow + i)));
                Vector256<int> delta = Avx2.ShiftRightArithmetic(Avx2.Add(v, vBias), 11);
                Vector256<int> cur = Avx2.ConvertToVector256Int32(Sse2.LoadScalarVector128((ulong*)(dRow + i)).AsByte());
                Vector256<int> res = Avx2.Min(Avx2.Max(Avx2.Add(cur, delta), vZero), v255);
                Vector128<short> p16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                Vector128<byte> p8 = Sse2.PackUnsignedSaturate(p16, p16);
                *(ulong*)(dRow + i) = p8.AsUInt64().GetElement(0);
            }
            for (; i < w; i++)
            {
                int v = (d0 is not null ? w0 * d0[fRow + i] : 0) + (d1 is not null ? w1 * d1[fRow + i] : 0);
                dRow[i] = (byte)Math.Clamp(dRow[i] + ((v + 1024) >> 11), 0, 255);
            }
        }
    }
}
