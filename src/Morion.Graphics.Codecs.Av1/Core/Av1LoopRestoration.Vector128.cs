using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1LoopRestoration
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ApplyWienerStripeByteVector128(
        Span<byte> dst, int origin, int stride, ReadOnlySpan<int> tmp,
        int x0, int y0, int w, int h, Av1RestorationUnit lr, short[]? reusableHor = null)
    {
        int fh0 = lr.FilterH0, fh1 = lr.FilterH1, fh2 = lr.FilterH2;
        int fh3 = 128 - ((fh0 + fh1 + fh2) * 2);
        int fv0 = lr.FilterV0, fv1 = lr.FilterV1, fv2 = lr.FilterV2;
        int fv3 = 128 - ((fv0 + fv1 + fv2) * 2);

        const int roundOffH = 4;
        const int clipLim = 8191;
        const int roundOffV = 1024;
        const int roundOffset = 262144;

        int horNeed = (h + 6) * w;
        short[]? rented = (reusableHor is not null && reusableHor.Length >= horNeed) ? null : ArrayPool<short>.Shared.Rent(horNeed);
        short[] horBuf = rented ?? reusableHor!;
        try
        {
            fixed (int* pTmp = &MemoryMarshal.GetReference(tmp))
            fixed (short* pHor = horBuf)
            fixed (byte* pDst = &MemoryMarshal.GetReference(dst))
            {
                Vector128<int> vBiasH = Vector128.Create((1 << 14) + roundOffH);
                Vector128<int> vZero = Vector128<int>.Zero;
                Vector128<int> vClipLim = Vector128.Create(clipLim);
                Vector128<int> vfh0 = Vector128.Create(fh0);
                Vector128<int> vfh1 = Vector128.Create(fh1);
                Vector128<int> vfh2 = Vector128.Create(fh2);
                Vector128<int> vfh3 = Vector128.Create(fh3);
                Vector128<short> vfh01 = Vector128.Create((fh0 & 0xFFFF) | (fh1 << 16)).AsInt16();
                Vector128<short> vfh23 = Vector128.Create((fh2 & 0xFFFF) | (fh3 << 16)).AsInt16();

                for (int j = 0; j < h + 6; j++)
                {
                    int* tRow = pTmp + (j * RestUnitStride);
                    short* hRow = pHor + (j * w);
                    int i = 0;
                    if (Sse2.IsSupported)
                    {
                        for (; i + 8 <= w; i += 8)
                        {
                            Vector128<short> t0 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i), Vector128.Load(tRow + i + 4));
                            Vector128<short> t6 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 6), Vector128.Load(tRow + i + 10));
                            Vector128<short> t1 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 1), Vector128.Load(tRow + i + 5));
                            Vector128<short> t5 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 5), Vector128.Load(tRow + i + 9));
                            Vector128<short> t2 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 2), Vector128.Load(tRow + i + 6));
                            Vector128<short> t4 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 4), Vector128.Load(tRow + i + 8));
                            Vector128<short> t3 = Sse2.PackSignedSaturate(Vector128.Load(tRow + i + 3), Vector128.Load(tRow + i + 7));

                            Vector128<short> s0 = Sse2.Add(t0, t6);
                            Vector128<short> s1 = Sse2.Add(t1, t5);
                            Vector128<short> s2 = Sse2.Add(t2, t4);

                            Vector128<int> lo = Sse2.Add(vBiasH, Sse2.Add(
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), vfh01),
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s2, t3), vfh23)));
                            Vector128<int> hi = Sse2.Add(vBiasH, Sse2.Add(
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s0, s1), vfh01),
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s2, t3), vfh23)));
                            lo = Vector128.Min(Vector128.Max(Sse2.ShiftRightArithmetic(lo, 3), vZero), vClipLim);
                            hi = Vector128.Min(Vector128.Max(Sse2.ShiftRightArithmetic(hi, 3), vZero), vClipLim);
                            Sse2.PackSignedSaturate(lo, hi).Store(hRow + i);
                        }
                    }
                    else
                    {
                        for (; i + 4 <= w; i += 4)
                        {
                            Vector128<int> s0 = Vector128.Load(tRow + i) + Vector128.Load(tRow + i + 6);
                            Vector128<int> s1 = Vector128.Load(tRow + i + 1) + Vector128.Load(tRow + i + 5);
                            Vector128<int> s2 = Vector128.Load(tRow + i + 2) + Vector128.Load(tRow + i + 4);
                            Vector128<int> s3 = Vector128.Load(tRow + i + 3);
                            Vector128<int> sum = vBiasH + (s0 * vfh0) + (s1 * vfh1) + (s2 * vfh2) + (s3 * vfh3);
                            sum = Vector128.Min(Vector128.Max(sum >> 3, vZero), vClipLim);
                            Vector128<short> p16 = Vector128.Narrow(sum, sum);
                            Unsafe.WriteUnaligned(hRow + i, p16.AsUInt64().ToScalar());
                        }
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

                Vector128<int> vBiasV = Vector128.Create(-roundOffset + roundOffV);
                Vector128<int> v255 = Vector128.Create(255);
                Vector128<int> vfv0 = Vector128.Create(fv0);
                Vector128<int> vfv1 = Vector128.Create(fv1);
                Vector128<int> vfv2 = Vector128.Create(fv2);
                Vector128<int> vfv3 = Vector128.Create(fv3);
                Vector128<short> vfv01 = Vector128.Create((fv0 & 0xFFFF) | (fv1 << 16)).AsInt16();
                Vector128<short> vfv23 = Vector128.Create((fv2 & 0xFFFF) | (fv3 << 16)).AsInt16();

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
                    if (Sse2.IsSupported)
                    {
                        for (; i + 8 <= w; i += 8)
                        {
                            Vector128<short> s0 = Sse2.Add(Vector128.Load(h0 + i), Vector128.Load(h6 + i));
                            Vector128<short> s1 = Sse2.Add(Vector128.Load(h1 + i), Vector128.Load(h5 + i));
                            Vector128<short> s2 = Sse2.Add(Vector128.Load(h2 + i), Vector128.Load(h4 + i));
                            Vector128<short> s3 = Vector128.Load(h3 + i);

                            Vector128<int> lo = Sse2.Add(vBiasV, Sse2.Add(
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), vfv01),
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s2, s3), vfv23)));
                            Vector128<int> hi = Sse2.Add(vBiasV, Sse2.Add(
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s0, s1), vfv01),
                                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s2, s3), vfv23)));
                            lo = Vector128.Min(Vector128.Max(Sse2.ShiftRightArithmetic(lo, 11), vZero), v255);
                            hi = Vector128.Min(Vector128.Max(Sse2.ShiftRightArithmetic(hi, 11), vZero), v255);
                            Vector128<short> p16 = Sse2.PackSignedSaturate(lo, hi);
                            Unsafe.WriteUnaligned(dRow + i, Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar());
                        }
                    }
                    else
                    {
                        for (; i + 4 <= w; i += 4)
                        {
                            Vector128<int> s0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h0 + i)).AsInt16()) +
                                                Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h6 + i)).AsInt16());
                            Vector128<int> s1 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h1 + i)).AsInt16()) +
                                                Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h5 + i)).AsInt16());
                            Vector128<int> s2 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h2 + i)).AsInt16()) +
                                                Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h4 + i)).AsInt16());
                            Vector128<int> s3 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(h3 + i)).AsInt16());
                            Vector128<int> sum = vBiasV + (s0 * vfv0) + (s1 * vfv1) + (s2 * vfv2) + (s3 * vfv3);
                            sum = Vector128.Min(Vector128.Max(sum >> 11, vZero), v255);
                            Vector128<short> p16 = Vector128.Narrow(sum, sum);
                            Unsafe.WriteUnaligned(dRow + i, Vector128.Narrow(p16.AsUInt16(), p16.AsUInt16()).AsUInt32().ToScalar());
                        }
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

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void BoxSum3Vector128(int* sq, int* sum, int* src, int w, int h)
    {
        int x = 1;
        int xEnd = w - 1;
        for (; x + 4 <= xEnd; x += 4)
        {
            Vector128<int> a = Vector128.Load(src + RestUnitStride + x);
            Vector128<int> a2 = a * a;
            Vector128<int> b = Vector128.Load(src + (2 * RestUnitStride) + x);
            Vector128<int> b2 = b * b;
            for (int y = 2; y < h - 2; y++)
            {
                Vector128<int> c = Vector128.Load(src + ((y + 1) * RestUnitStride) + x);
                Vector128<int> c2 = c * c;
                int idx = (y * RestUnitStride) + x;
                (a + b + c).Store(sum + idx);
                (a2 + b2 + c2).Store(sq + idx);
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
            for (; ix + 4 <= w - 2; ix += 4)
            {
                (Vector128.Load(rSum + ix - 1) + Vector128.Load(rSum + ix) + Vector128.Load(rSum + ix + 1)).Store(rowSum + ix);
                (Vector128.Load(rSq + ix - 1) + Vector128.Load(rSq + ix) + Vector128.Load(rSq + ix + 1)).Store(rowSq + ix);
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

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void BoxSum5Vector128(int* sq, int* sum, int* src, int w, int h)
    {
        int x = 0;
        for (; x + 4 <= w; x += 4)
        {
            Vector128<int> a = Vector128.Load(src + x);
            Vector128<int> a2 = a * a;
            Vector128<int> b = Vector128.Load(src + RestUnitStride + x);
            Vector128<int> b2 = b * b;
            Vector128<int> c = Vector128.Load(src + (2 * RestUnitStride) + x);
            Vector128<int> c2 = c * c;
            Vector128<int> d = Vector128.Load(src + (3 * RestUnitStride) + x);
            Vector128<int> d2 = d * d;
            for (int y = 2; y < h - 2; y++)
            {
                Vector128<int> e = Vector128.Load(src + ((y + 2) * RestUnitStride) + x);
                Vector128<int> e2 = e * e;
                int idx = (y * RestUnitStride) + x;
                (((a + b) + (c + d)) + e).Store(sum + idx);
                (((a2 + b2) + (c2 + d2)) + e2).Store(sq + idx);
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
            for (; ix + 4 <= w - 2; ix += 4)
            {
                (((Vector128.Load(rSum + ix - 2) + Vector128.Load(rSum + ix - 1)) +
                  (Vector128.Load(rSum + ix) + Vector128.Load(rSum + ix + 1))) +
                 Vector128.Load(rSum + ix + 2)).Store(rowSum + ix);
                (((Vector128.Load(rSq + ix - 2) + Vector128.Load(rSq + ix - 1)) +
                  (Vector128.Load(rSq + ix) + Vector128.Load(rSq + ix + 1))) +
                 Vector128.Load(rSq + ix + 2)).Store(rowSq + ix);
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

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void BlendSgrByteVector128(
        byte* dst, int origin, int stride, int x0, int y0, int w, int h,
        int* d0, int* d1, int w0, int w1)
    {
        Vector128<int> vw0 = Vector128.Create(w0);
        Vector128<int> vw1 = Vector128.Create(w1);
        Vector128<int> vBias = Vector128.Create(1024);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);

        for (int j = 0; j < h; j++)
        {
            byte* dRow = dst + origin + ((y0 + j) * stride) + x0;
            int fRow = j * w;
            int i = 0;
            for (; i + 4 <= w; i += 4)
            {
                Vector128<int> v = Vector128<int>.Zero;
                if (d0 is not null) v += vw0 * Vector128.Load(d0 + fRow + i);
                if (d1 is not null) v += vw1 * Vector128.Load(d1 + fRow + i);
                Vector128<int> delta = (v + vBias) >> 11;
                Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(dRow + i)).AsByte();
                Vector128<int> cur = Sse2.IsSupported
                    ? Sse2.UnpackLow(Sse2.UnpackLow(b4, Vector128<byte>.Zero).AsUInt16(), Vector128<ushort>.Zero).AsInt32()
                    : Vector128.WidenLower(Vector128.WidenLower(b4)).AsInt32();
                Vector128<int> res = Vector128.Min(Vector128.Max(cur + delta, vZero), v255);
                if (Sse2.IsSupported)
                {
                    Vector128<short> p16 = Sse2.PackSignedSaturate(res, res);
                    Unsafe.WriteUnaligned(dRow + i, Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar());
                }
                else
                {
                    Vector128<ushort> p16 = Vector128.Narrow(res.AsUInt32(), res.AsUInt32());
                    Unsafe.WriteUnaligned(dRow + i, Vector128.Narrow(p16, p16).AsUInt32().ToScalar());
                }
            }
            for (; i < w; i++)
            {
                int v = (d0 is not null ? w0 * d0[fRow + i] : 0) + (d1 is not null ? w1 * d1[fRow + i] : 0);
                dRow[i] = (byte)Math.Clamp(dRow[i] + ((v + 1024) >> 11), 0, 255);
            }
        }
    }

    // Internal test / benchmark entry points.
    internal static void ApplyWienerStripeVector128ForTest(
        Span<byte> dst, int origin, int stride, ReadOnlySpan<int> tmp,
        int x0, int y0, int w, int h, Av1RestorationUnit lr, short[]? reusableHor = null) =>
        ApplyWienerStripeByteVector128(dst, origin, stride, tmp, x0, y0, w, h, lr, reusableHor);

    internal static void BoxSumVector128ForTest(int[] sq, int[] sum, int[] src, int w, int h, bool is5x5)
    {
        fixed (int* pSq = sq)
        fixed (int* pSum = sum)
        fixed (int* pSrc = src)
        {
            if (is5x5) BoxSum5Vector128(pSq, pSum, pSrc, w, h);
            else BoxSum3Vector128(pSq, pSum, pSrc, w, h);
        }
    }

    internal static void BlendSgrByteVector128ForTest(
        byte[] dst, int origin, int stride, int x0, int y0, int w, int h, int[]? d0, int[]? d1, int w0, int w1)
    {
        fixed (byte* pDst = dst)
        fixed (int* pD0 = d0)
        fixed (int* pD1 = d1)
            BlendSgrByteVector128(pDst, origin, stride, x0, y0, w, h, d0 is not null ? pD0 : null, d1 is not null ? pD1 : null, w0, w1);
    }
}
