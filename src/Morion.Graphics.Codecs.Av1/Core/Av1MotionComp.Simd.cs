using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 8-bit 運動補償 AVX2 / SSSE3 / AVX-512BW 向量化核心（<c>vpmaddubsw</c> + <c>vpmaddwd</c>，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1MotionComp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackBytes16(Vector256<short> v)
    {
        Vector256<byte> packed = Avx2.PackUnsignedSaturate(v, v);
        return Avx2.Permute4x64(packed.AsUInt64(), 0xD8).AsByte().GetLower();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> EvalHorz8Tap16(
        byte* r, Vector256<sbyte> w01, Vector256<sbyte> w23, Vector256<sbyte> w45, Vector256<sbyte> w67, bool is4Tap)
    {
        Vector128<byte> s2 = Sse2.LoadVector128(r - 1);
        Vector128<byte> s3 = Sse2.LoadVector128(r);
        Vector128<byte> s4 = Sse2.LoadVector128(r + 1);
        Vector128<byte> s5 = Sse2.LoadVector128(r + 2);
        Vector256<byte> p23 = Vector256.Create(Sse2.UnpackLow(s2, s3), Sse2.UnpackHigh(s2, s3));
        Vector256<byte> p45 = Vector256.Create(Sse2.UnpackLow(s4, s5), Sse2.UnpackHigh(s4, s5));
        Vector256<short> sum = Avx2.Add(
            Avx2.MultiplyAddAdjacent(p23, w23),
            Avx2.MultiplyAddAdjacent(p45, w45));
        if (!is4Tap)
        {
            Vector128<byte> s0 = Sse2.LoadVector128(r - 3);
            Vector128<byte> s1 = Sse2.LoadVector128(r - 2);
            Vector128<byte> s6 = Sse2.LoadVector128(r + 3);
            Vector128<byte> s7 = Sse2.LoadVector128(r + 4);
            Vector256<byte> p01 = Vector256.Create(Sse2.UnpackLow(s0, s1), Sse2.UnpackHigh(s0, s1));
            Vector256<byte> p67 = Vector256.Create(Sse2.UnpackLow(s6, s7), Sse2.UnpackHigh(s6, s7));
            sum = Avx2.Add(sum, Avx2.Add(
                Avx2.MultiplyAddAdjacent(p01, w01),
                Avx2.MultiplyAddAdjacent(p67, w67)));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EvalHorz8Tap8(
        byte* r, Vector128<sbyte> w01, Vector128<sbyte> w23, Vector128<sbyte> w45, Vector128<sbyte> w67, bool is4Tap)
    {
        Vector128<byte> s2 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - 1), 0UL).AsByte();
        Vector128<byte> s3 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r), 0UL).AsByte();
        Vector128<byte> s4 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + 1), 0UL).AsByte();
        Vector128<byte> s5 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + 2), 0UL).AsByte();
        Vector128<short> sum = Sse2.Add(
            Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(s2, s3), w23),
            Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(s4, s5), w45));
        if (!is4Tap)
        {
            Vector128<byte> s0 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - 3), 0UL).AsByte();
            Vector128<byte> s1 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - 2), 0UL).AsByte();
            Vector128<byte> s6 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + 3), 0UL).AsByte();
            Vector128<byte> s7 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + 4), 0UL).AsByte();
            sum = Sse2.Add(sum, Sse2.Add(
                Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), w01),
                Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(s6, s7), w67)));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> EvalVert8Tap16(
        byte* r, int s1, Vector256<sbyte> w01, Vector256<sbyte> w23, Vector256<sbyte> w45, Vector256<sbyte> w67, bool is4Tap)
    {
        int s2 = s1 * 2, s3 = s1 * 3;
        Vector128<byte> r2 = Sse2.LoadVector128(r - s1);
        Vector128<byte> r3 = Sse2.LoadVector128(r);
        Vector128<byte> r4 = Sse2.LoadVector128(r + s1);
        Vector128<byte> r5 = Sse2.LoadVector128(r + s2);
        Vector256<byte> p23 = Vector256.Create(Sse2.UnpackLow(r2, r3), Sse2.UnpackHigh(r2, r3));
        Vector256<byte> p45 = Vector256.Create(Sse2.UnpackLow(r4, r5), Sse2.UnpackHigh(r4, r5));
        Vector256<short> sum = Avx2.Add(
            Avx2.MultiplyAddAdjacent(p23, w23),
            Avx2.MultiplyAddAdjacent(p45, w45));
        if (!is4Tap)
        {
            Vector128<byte> r0 = Sse2.LoadVector128(r - s3);
            Vector128<byte> r1 = Sse2.LoadVector128(r - s2);
            Vector128<byte> r6 = Sse2.LoadVector128(r + s3);
            Vector128<byte> r7 = Sse2.LoadVector128(r + s2 + s2);
            Vector256<byte> p01 = Vector256.Create(Sse2.UnpackLow(r0, r1), Sse2.UnpackHigh(r0, r1));
            Vector256<byte> p67 = Vector256.Create(Sse2.UnpackLow(r6, r7), Sse2.UnpackHigh(r6, r7));
            sum = Avx2.Add(sum, Avx2.Add(
                Avx2.MultiplyAddAdjacent(p01, w01),
                Avx2.MultiplyAddAdjacent(p67, w67)));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EvalVert8Tap8(
        byte* r, int s1, Vector128<sbyte> w01, Vector128<sbyte> w23, Vector128<sbyte> w45, Vector128<sbyte> w67, bool is4Tap)
    {
        int s2 = s1 * 2, s3 = s1 * 3;
        Vector128<byte> r2 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - s1), 0UL).AsByte();
        Vector128<byte> r3 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r), 0UL).AsByte();
        Vector128<byte> r4 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + s1), 0UL).AsByte();
        Vector128<byte> r5 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + s2), 0UL).AsByte();
        Vector128<short> sum = Sse2.Add(
            Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), w23),
            Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), w45));
        if (!is4Tap)
        {
            Vector128<byte> r0 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - s3), 0UL).AsByte();
            Vector128<byte> r1 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r - s2), 0UL).AsByte();
            Vector128<byte> r6 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + s3), 0UL).AsByte();
            Vector128<byte> r7 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + s2 + s2), 0UL).AsByte();
            sum = Sse2.Add(sum, Sse2.Add(
                Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), w01),
                Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), w67)));
        }
        return sum;
    }

    private static void Run8TapByteFast(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        byte[] refArr, int refOrigin, int refStride, int dx, int dy,
        int w, int h, int mx, int my, int hDir, int vDir, short[]? mcMid)
    {
        if (Avx2.IsSupported && Ssse3.IsSupported)
        {
            fixed (byte* pRef = refArr)
            fixed (byte* pDst = dstPlane is not null ? dstPlane.RawArray : null)
            fixed (short* pTmp = dstTmp)
            {
                byte* rBase = pRef + refOrigin + (dy * refStride) + dx;
                byte* dBase = pDst is not null ? pDst + dstPlane!.OriginOffset + (dstY * dstPlane.Stride) + dstX : null;
                int dStride = dstPlane is not null ? dstPlane.Stride : 0;

                if (w == 4 && h <= 128)
                {
                    if (mx != 0 && my != 0)
                    {
                        ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                        ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                        short* pMid4 = stackalloc short[(h + 7) * 4];
                        Run2dW4Ssse3(dBase, dStride, pTmp, rBase, refStride, pMid4, h, fh, fv);
                    }
                    else if (mx != 0)
                    {
                        ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                        Run1dHW4Ssse3(dBase, dStride, pTmp, rBase, refStride, h, fh);
                    }
                    else
                    {
                        ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                        Run1dVW4Ssse3(dBase, dStride, pTmp, rBase, refStride, h, fv);
                    }
                }
                else if (mx != 0 && my != 0)
                {
                    ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                    ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                    int midLen = (h + 7) * w;
                    short[]? midArr = (mcMid is not null && mcMid.Length >= midLen) ? mcMid : null;
                    short[]? rented = midArr is null ? ArrayPool<short>.Shared.Rent(midLen) : null;
                    short[] useMid = midArr ?? rented!;
                    try
                    {
                        fixed (short* pMid = useMid)
                        {
                            if (Avx512BW.IsSupported && w >= 32)
                                Run2dAvx512(dBase, dStride, pTmp, rBase, refStride, pMid, w, h, fh, fv);
                            else
                                Run2dAvx2(dBase, dStride, pTmp, rBase, refStride, pMid, w, h, fh, fv);
                        }
                    }
                    finally
                    {
                        if (rented is not null) ArrayPool<short>.Shared.Return(rented);
                    }
                }
                else if (mx != 0)
                {
                    ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                    if (Avx512BW.IsSupported && w >= 32)
                        Run1dHAvx512(dBase, dStride, pTmp, rBase, refStride, w, h, fh);
                    else
                        Run1dHAvx2(dBase, dStride, pTmp, rBase, refStride, w, h, fh);
                }
                else
                {
                    ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                    if (Avx512BW.IsSupported && w >= 32)
                        Run1dVAvx512(dBase, dStride, pTmp, rBase, refStride, w, h, fv);
                    else
                        Run1dVAvx2(dBase, dStride, pTmp, rBase, refStride, w, h, fv);
                }
            }
            return;
        }

        if (Vector128.IsHardwareAccelerated)
        {
            Run8TapByteVector128(dstPlane, dstTmp, dstX, dstY, refArr, refOrigin, refStride, dx, dy, w, h, mx, my, hDir, vDir, mcMid);
            return;
        }

        Run8TapByteScalarFallback(dstPlane, dstTmp, dstX, dstY, refArr, refOrigin, refStride, dx, dy, w, h, mx, my, hDir, vDir);
    }

    private static void Run1dHAvx2(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fh)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        bool is4Tap = ((byte)f0 | (byte)f1 | (byte)f6 | (byte)f7) == 0;
        Vector256<sbyte> w01 = Vector256.Create((short)(((byte)f1 << 8) | (byte)f0)).AsSByte();
        Vector256<sbyte> w23 = Vector256.Create((short)(((byte)f3 << 8) | (byte)f2)).AsSByte();
        Vector256<sbyte> w45 = Vector256.Create((short)(((byte)f5 << 8) | (byte)f4)).AsSByte();
        Vector256<sbyte> w67 = Vector256.Create((short)(((byte)f7 << 8) | (byte)f6)).AsSByte();

        if (dBase is not null)
        {
            Vector256<short> v34 = Vector256.Create((short)34);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * refStride);
                byte* dRow = dBase + (y * dStride);
                int x = 0;
                for (; x + 16 <= w; x += 16)
                {
                    Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(EvalHorz8Tap16(rRow + x, w01, w23, w45, w67, is4Tap), v34), 6);
                    Sse2.Store(dRow + x, PackBytes16(s));
                }
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(EvalHorz8Tap8(rRow + x, w01.GetLower(), w23.GetLower(), w45.GetLower(), w67.GetLower(), is4Tap), v34.GetLower()), 6);
                    Unsafe.WriteUnaligned(dRow + x, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                {
                    byte* r = rRow + x;
                    int s = (f0 * r[-3]) + (f1 * r[-2]) + (f2 * r[-1]) + (f3 * r[0]) + (f4 * r[1]) + (f5 * r[2]) + (f6 * r[3]) + (f7 * r[4]);
                    dRow[x] = (byte)Math.Clamp((s + 34) >> 6, 0, 255);
                }
            }
        }
        else
        {
            Vector256<short> v2 = Vector256.Create((short)2);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * refStride);
                short* tRow = pTmp + (y * w);
                int x = 0;
                for (; x + 16 <= w; x += 16)
                {
                    Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(EvalHorz8Tap16(rRow + x, w01, w23, w45, w67, is4Tap), v2), 2);
                    Avx.Store(tRow + x, s);
                }
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(EvalHorz8Tap8(rRow + x, w01.GetLower(), w23.GetLower(), w45.GetLower(), w67.GetLower(), is4Tap), v2.GetLower()), 2);
                    Sse2.Store(tRow + x, s);
                }
                for (; x < w; x++)
                {
                    byte* r = rRow + x;
                    int s = (f0 * r[-3]) + (f1 * r[-2]) + (f2 * r[-1]) + (f3 * r[0]) + (f4 * r[1]) + (f5 * r[2]) + (f6 * r[3]) + (f7 * r[4]);
                    tRow[x] = (short)((s + 2) >> 2);
                }
            }
        }
    }

    private static void Run1dVAvx2(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fv)
    {
        sbyte g0 = fv[0], g1 = fv[1], g2 = fv[2], g3 = fv[3], g4 = fv[4], g5 = fv[5], g6 = fv[6], g7 = fv[7];
        bool is4Tap = ((byte)g0 | (byte)g1 | (byte)g6 | (byte)g7) == 0;
        Vector256<sbyte> w01 = Vector256.Create((short)(((byte)g1 << 8) | (byte)g0)).AsSByte();
        Vector256<sbyte> w23 = Vector256.Create((short)(((byte)g3 << 8) | (byte)g2)).AsSByte();
        Vector256<sbyte> w45 = Vector256.Create((short)(((byte)g5 << 8) | (byte)g4)).AsSByte();
        Vector256<sbyte> w67 = Vector256.Create((short)(((byte)g7 << 8) | (byte)g6)).AsSByte();
        int s1 = refStride, s2 = s1 * 2, s3 = s1 * 3, s4 = s1 * 4;

        if (dBase is not null)
        {
            Vector256<short> v32 = Vector256.Create((short)32);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * s1);
                byte* dRow = dBase + (y * dStride);
                int x = 0;
                for (; x + 16 <= w; x += 16)
                {
                    Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(EvalVert8Tap16(rRow + x, s1, w01, w23, w45, w67, is4Tap), v32), 6);
                    Sse2.Store(dRow + x, PackBytes16(s));
                }
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(EvalVert8Tap8(rRow + x, s1, w01.GetLower(), w23.GetLower(), w45.GetLower(), w67.GetLower(), is4Tap), v32.GetLower()), 6);
                    Unsafe.WriteUnaligned(dRow + x, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
                }
                for (; x < w; x++)
                {
                    byte* r = rRow + x;
                    int s = (g0 * r[-s3]) + (g1 * r[-s2]) + (g2 * r[-s1]) + (g3 * r[0]) + (g4 * r[s1]) + (g5 * r[s2]) + (g6 * r[s3]) + (g7 * r[s4]);
                    dRow[x] = (byte)Math.Clamp((s + 32) >> 6, 0, 255);
                }
            }
        }
        else
        {
            Vector256<short> v2 = Vector256.Create((short)2);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * s1);
                short* tRow = pTmp + (y * w);
                int x = 0;
                for (; x + 16 <= w; x += 16)
                {
                    Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(EvalVert8Tap16(rRow + x, s1, w01, w23, w45, w67, is4Tap), v2), 2);
                    Avx.Store(tRow + x, s);
                }
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(EvalVert8Tap8(rRow + x, s1, w01.GetLower(), w23.GetLower(), w45.GetLower(), w67.GetLower(), is4Tap), v2.GetLower()), 2);
                    Sse2.Store(tRow + x, s);
                }
                for (; x < w; x++)
                {
                    byte* r = rRow + x;
                    int s = (g0 * r[-s3]) + (g1 * r[-s2]) + (g2 * r[-s1]) + (g3 * r[0]) + (g4 * r[s1]) + (g5 * r[s2]) + (g6 * r[s3]) + (g7 * r[s4]);
                    tRow[x] = (short)((s + 2) >> 2);
                }
            }
        }
    }

    private static void Run2dAvx2(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, short* pMid, int w, int h, ReadOnlySpan<sbyte> fh, ReadOnlySpan<sbyte> fv)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        bool hIs4Tap = ((byte)f0 | (byte)f1 | (byte)f6 | (byte)f7) == 0;
        Vector256<sbyte> hw01 = Vector256.Create((short)(((byte)f1 << 8) | (byte)f0)).AsSByte();
        Vector256<sbyte> hw23 = Vector256.Create((short)(((byte)f3 << 8) | (byte)f2)).AsSByte();
        Vector256<sbyte> hw45 = Vector256.Create((short)(((byte)f5 << 8) | (byte)f4)).AsSByte();
        Vector256<sbyte> hw67 = Vector256.Create((short)(((byte)f7 << 8) | (byte)f6)).AsSByte();
        Vector256<short> v2 = Vector256.Create((short)2);

        for (int y = 0; y < h + 7; y++)
        {
            byte* rRow = rBase + ((y - 3) * refStride);
            short* mRow = pMid + (y * w);
            int x = 0;
            for (; x + 16 <= w; x += 16)
            {
                Vector256<short> s = Avx2.ShiftRightArithmetic(Avx2.Add(EvalHorz8Tap16(rRow + x, hw01, hw23, hw45, hw67, hIs4Tap), v2), 2);
                Avx.Store(mRow + x, s);
            }
            for (; x + 8 <= w; x += 8)
            {
                Vector128<short> s = Sse2.ShiftRightArithmetic(Sse2.Add(EvalHorz8Tap8(rRow + x, hw01.GetLower(), hw23.GetLower(), hw45.GetLower(), hw67.GetLower(), hIs4Tap), v2.GetLower()), 2);
                Sse2.Store(mRow + x, s);
            }
            for (; x < w; x++)
            {
                byte* r = rRow + x;
                int s = (f0 * r[-3]) + (f1 * r[-2]) + (f2 * r[-1]) + (f3 * r[0]) + (f4 * r[1]) + (f5 * r[2]) + (f6 * r[3]) + (f7 * r[4]);
                mRow[x] = (short)((s + 2) >> 2);
            }
        }

        int g0 = fv[0], g1 = fv[1], g2 = fv[2], g3 = fv[3], g4 = fv[4], g5 = fv[5], g6 = fv[6], g7 = fv[7];
        bool vIs4Tap = (g0 | g1 | g6 | g7) == 0;
        Vector256<short> vw01 = Vector256.Create((g0 & 0xFFFF) | (g1 << 16)).AsInt16();
        Vector256<short> vw23 = Vector256.Create((g2 & 0xFFFF) | (g3 << 16)).AsInt16();
        Vector256<short> vw45 = Vector256.Create((g4 & 0xFFFF) | (g5 << 16)).AsInt16();
        Vector256<short> vw67 = Vector256.Create((g6 & 0xFFFF) | (g7 << 16)).AsInt16();
        int w2 = w * 2, w3 = w * 3, w4 = w * 4;

        bool toPlane = dBase is not null;
        int shift = toPlane ? 10 : 6;
        Vector256<int> vRnd = Vector256.Create(toPlane ? 512 : 32);

        for (int y = 0; y < h; y++)
        {
            short* mRow = pMid + ((y + 3) * w);
            int x = 0;
            for (; x + 16 <= w; x += 16)
            {
                short* m = mRow + x;
                Vector256<short> r2 = Avx.LoadVector256(m - w);
                Vector256<short> r3 = Avx.LoadVector256(m);
                Vector256<short> r4 = Avx.LoadVector256(m + w);
                Vector256<short> r5 = Avx.LoadVector256(m + w2);
                Vector256<int> lo = Avx2.Add(
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), vw23),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), vw45));
                Vector256<int> hi = Avx2.Add(
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), vw23),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), vw45));
                if (!vIs4Tap)
                {
                    Vector256<short> r0 = Avx.LoadVector256(m - w3);
                    Vector256<short> r1 = Avx.LoadVector256(m - w2);
                    Vector256<short> r6 = Avx.LoadVector256(m + w3);
                    Vector256<short> r7 = Avx.LoadVector256(m + w4);
                    lo = Avx2.Add(lo, Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), vw01),
                        Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), vw67)));
                    hi = Avx2.Add(hi, Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), vw01),
                        Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), vw67)));
                }
                Vector256<short> packed = toPlane
                    ? Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(Avx2.Add(lo, vRnd), 10), Avx2.ShiftRightArithmetic(Avx2.Add(hi, vRnd), 10))
                    : Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(Avx2.Add(lo, vRnd), 6), Avx2.ShiftRightArithmetic(Avx2.Add(hi, vRnd), 6));
                if (toPlane)
                    Sse2.Store(dBase + (y * dStride) + x, PackBytes16(packed));
                else
                    Avx.Store(pTmp + (y * w) + x, packed);
            }
            for (; x + 8 <= w; x += 8)
            {
                short* m = mRow + x;
                Vector128<short> r2 = Sse2.LoadVector128(m - w);
                Vector128<short> r3 = Sse2.LoadVector128(m);
                Vector128<short> r4 = Sse2.LoadVector128(m + w);
                Vector128<short> r5 = Sse2.LoadVector128(m + w2);
                Vector128<int> lo = Sse2.Add(
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), vw23.GetLower()),
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), vw45.GetLower()));
                Vector128<int> hi = Sse2.Add(
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r2, r3), vw23.GetLower()),
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r4, r5), vw45.GetLower()));
                if (!vIs4Tap)
                {
                    Vector128<short> r0 = Sse2.LoadVector128(m - w3);
                    Vector128<short> r1 = Sse2.LoadVector128(m - w2);
                    Vector128<short> r6 = Sse2.LoadVector128(m + w3);
                    Vector128<short> r7 = Sse2.LoadVector128(m + w4);
                    lo = Sse2.Add(lo, Sse2.Add(
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), vw01.GetLower()),
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), vw67.GetLower())));
                    hi = Sse2.Add(hi, Sse2.Add(
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r0, r1), vw01.GetLower()),
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r6, r7), vw67.GetLower())));
                }
                Vector128<short> packed = toPlane
                    ? Sse2.PackSignedSaturate(Sse2.ShiftRightArithmetic(Sse2.Add(lo, vRnd.GetLower()), 10), Sse2.ShiftRightArithmetic(Sse2.Add(hi, vRnd.GetLower()), 10))
                    : Sse2.PackSignedSaturate(Sse2.ShiftRightArithmetic(Sse2.Add(lo, vRnd.GetLower()), 6), Sse2.ShiftRightArithmetic(Sse2.Add(hi, vRnd.GetLower()), 6));
                if (toPlane)
                    Unsafe.WriteUnaligned(dBase + (y * dStride) + x, Sse2.PackUnsignedSaturate(packed, packed).AsUInt64().ToScalar());
                else
                    Sse2.Store(pTmp + (y * w) + x, packed);
            }
            for (; x < w; x++)
            {
                short* m = mRow + x;
                int s = (g0 * m[-w3]) + (g1 * m[-w2]) + (g2 * m[-w]) + (g3 * m[0]) +
                        (g4 * m[w]) + (g5 * m[w2]) + (g6 * m[w3]) + (g7 * m[w4]);
                if (toPlane)
                    dBase[(y * dStride) + x] = (byte)Math.Clamp((s + 512) >> shift, 0, 255);
                else
                    pTmp[(y * w) + x] = (short)((s + 32) >> shift);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1dHW4Ssse3(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int h, ReadOnlySpan<sbyte> fh)
    {
        Vector128<sbyte> w01 = Vector128.Create((sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w23 = Vector128.Create((sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w45 = Vector128.Create((sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w67 = Vector128.Create((sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], 0, 0, 0, 0, 0, 0, 0, 0);
        bool is4Tap = ((byte)fh[0] | (byte)fh[1] | (byte)fh[6] | (byte)fh[7]) == 0;
        bool toPlane = dBase != null;
        Vector128<short> vBias = Vector128.Create((short)(toPlane ? 34 : 2));

        for (int y = 0; y < h; y++)
        {
            Vector128<short> s = EvalHorz8Tap8(rBase + (y * refStride), w01, w23, w45, w67, is4Tap);
            if (toPlane)
            {
                Vector128<short> v = Sse2.ShiftRightArithmetic(Sse2.Add(s, vBias), 6);
                Unsafe.WriteUnaligned(dBase + (y * dStride), Sse2.PackUnsignedSaturate(v, v).AsUInt32().ToScalar());
            }
            else
            {
                Unsafe.WriteUnaligned(pTmp + (y * 4), Sse2.ShiftRightArithmetic(Sse2.Add(s, vBias), 2).AsUInt64().ToScalar());
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1dVW4Ssse3(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int h, ReadOnlySpan<sbyte> fv)
    {
        Vector128<sbyte> w01 = Vector128.Create((sbyte)fv[0], (sbyte)fv[1], (sbyte)fv[0], (sbyte)fv[1], (sbyte)fv[0], (sbyte)fv[1], (sbyte)fv[0], (sbyte)fv[1], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w23 = Vector128.Create((sbyte)fv[2], (sbyte)fv[3], (sbyte)fv[2], (sbyte)fv[3], (sbyte)fv[2], (sbyte)fv[3], (sbyte)fv[2], (sbyte)fv[3], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w45 = Vector128.Create((sbyte)fv[4], (sbyte)fv[5], (sbyte)fv[4], (sbyte)fv[5], (sbyte)fv[4], (sbyte)fv[5], (sbyte)fv[4], (sbyte)fv[5], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> w67 = Vector128.Create((sbyte)fv[6], (sbyte)fv[7], (sbyte)fv[6], (sbyte)fv[7], (sbyte)fv[6], (sbyte)fv[7], (sbyte)fv[6], (sbyte)fv[7], 0, 0, 0, 0, 0, 0, 0, 0);
        bool is4Tap = ((byte)fv[0] | (byte)fv[1] | (byte)fv[6] | (byte)fv[7]) == 0;
        bool toPlane = dBase != null;
        Vector128<short> vBias = Vector128.Create((short)(toPlane ? 32 : 2));

        for (int y = 0; y < h; y++)
        {
            Vector128<short> s = EvalVert8Tap8(rBase + (y * refStride), refStride, w01, w23, w45, w67, is4Tap);
            if (toPlane)
            {
                Vector128<short> v = Sse2.ShiftRightArithmetic(Sse2.Add(s, vBias), 6);
                Unsafe.WriteUnaligned(dBase + (y * dStride), Sse2.PackUnsignedSaturate(v, v).AsUInt32().ToScalar());
            }
            else
            {
                Unsafe.WriteUnaligned(pTmp + (y * 4), Sse2.ShiftRightArithmetic(Sse2.Add(s, vBias), 2).AsUInt64().ToScalar());
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run2dW4Ssse3(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, short* pMid, int h,
        ReadOnlySpan<sbyte> fh, ReadOnlySpan<sbyte> fv)
    {
        Vector128<sbyte> hw01 = Vector128.Create((sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], (sbyte)fh[0], (sbyte)fh[1], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> hw23 = Vector128.Create((sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], (sbyte)fh[2], (sbyte)fh[3], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> hw45 = Vector128.Create((sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], (sbyte)fh[4], (sbyte)fh[5], 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<sbyte> hw67 = Vector128.Create((sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], (sbyte)fh[6], (sbyte)fh[7], 0, 0, 0, 0, 0, 0, 0, 0);
        bool h4Tap = ((byte)fh[0] | (byte)fh[1] | (byte)fh[6] | (byte)fh[7]) == 0;
        Vector128<short> vBiasH = Vector128.Create((short)2);

        for (int y = 0; y < h + 7; y++)
        {
            Vector128<short> s = EvalHorz8Tap8(rBase + ((y - 3) * refStride), hw01, hw23, hw45, hw67, h4Tap);
            Unsafe.WriteUnaligned(pMid + (y * 4), Sse2.ShiftRightArithmetic(Sse2.Add(s, vBiasH), 2).AsUInt64().ToScalar());
        }

        Vector128<short> vw01 = Vector128.Create((fv[0] & 0xFFFF) | (fv[1] << 16)).AsInt16();
        Vector128<short> vw23 = Vector128.Create((fv[2] & 0xFFFF) | (fv[3] << 16)).AsInt16();
        Vector128<short> vw45 = Vector128.Create((fv[4] & 0xFFFF) | (fv[5] << 16)).AsInt16();
        Vector128<short> vw67 = Vector128.Create((fv[6] & 0xFFFF) | (fv[7] << 16)).AsInt16();
        bool v4Tap = ((byte)fv[0] | (byte)fv[1] | (byte)fv[6] | (byte)fv[7]) == 0;
        bool toPlane = dBase != null;
        Vector128<int> vBiasV = Vector128.Create(toPlane ? 512 : 32);

        for (int y = 0; y < h; y++)
        {
            short* m = pMid + ((y + 3) * 4);
            Vector128<short> r2 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m - 4), 0UL).AsInt16();
            Vector128<short> r3 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m), 0UL).AsInt16();
            Vector128<short> r4 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m + 4), 0UL).AsInt16();
            Vector128<short> r5 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m + 8), 0UL).AsInt16();
            Vector128<int> s = Sse2.Add(
                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), vw23),
                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), vw45));
            if (!v4Tap)
            {
                Vector128<short> r0 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m - 12), 0UL).AsInt16();
                Vector128<short> r1 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m - 8), 0UL).AsInt16();
                Vector128<short> r6 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m + 12), 0UL).AsInt16();
                Vector128<short> r7 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(m + 16), 0UL).AsInt16();
                s = Sse2.Add(s, Sse2.Add(
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), vw01),
                    Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), vw67)));
            }
            Vector128<int> added = Sse2.Add(s, vBiasV);
            Vector128<int> res = toPlane ? Sse2.ShiftRightArithmetic(added, 10) : Sse2.ShiftRightArithmetic(added, 6);
            Vector128<short> p16 = Sse2.PackSignedSaturate(res, res);
            if (toPlane)
                Unsafe.WriteUnaligned(dBase + (y * dStride), Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar());
            else
                Unsafe.WriteUnaligned(pTmp + (y * 4), p16.AsUInt64().ToScalar());
        }
    }

    private static void Run8TapByteScalarFallback(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        byte[] refArr, int refOrigin, int refStride, int dx, int dy,
        int w, int h, int mx, int my, int hDir, int vDir)
    {
        ReadOnlySpan<sbyte> fh = mx != 0 ? GetFilter(hDir, w, mx) : default;
        ReadOnlySpan<sbyte> fv = my != 0 ? GetFilter(vDir, h, my) : default;
        fixed (byte* pRef = refArr)
        {
            byte* rBase = pRef + refOrigin + (dy * refStride) + dx;
            if (mx != 0 && my != 0)
            {
                int[]? rented = ArrayPool<int>.Shared.Rent((h + 7) * w);
                try
                {
                    for (int y = 0; y < h + 7; y++)
                    {
                        byte* rr = rBase + ((y - 3) * refStride);
                        for (int x = 0; x < w; x++)
                        {
                            byte* r = rr + x;
                            int s = (fh[0] * r[-3]) + (fh[1] * r[-2]) + (fh[2] * r[-1]) + (fh[3] * r[0]) +
                                    (fh[4] * r[1]) + (fh[5] * r[2]) + (fh[6] * r[3]) + (fh[7] * r[4]);
                            rented[(y * w) + x] = (s + 2) >> 2;
                        }
                    }
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int o = ((y + 3) * w) + x;
                            int s = (fv[0] * rented[o - (3 * w)]) + (fv[1] * rented[o - (2 * w)]) + (fv[2] * rented[o - w]) + (fv[3] * rented[o]) +
                                    (fv[4] * rented[o + w]) + (fv[5] * rented[o + (2 * w)]) + (fv[6] * rented[o + (3 * w)]) + (fv[7] * rented[o + (4 * w)]);
                            if (dstPlane is not null)
                                dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 512) >> 10, 0, 255);
                            else
                                dstTmp![(y * w) + x] = (short)((s + 32) >> 6);
                        }
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(rented);
                }
            }
            else if (mx != 0)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* rr = rBase + (y * refStride);
                    for (int x = 0; x < w; x++)
                    {
                        byte* r = rr + x;
                        int s = (fh[0] * r[-3]) + (fh[1] * r[-2]) + (fh[2] * r[-1]) + (fh[3] * r[0]) +
                                (fh[4] * r[1]) + (fh[5] * r[2]) + (fh[6] * r[3]) + (fh[7] * r[4]);
                        if (dstPlane is not null)
                            dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 34) >> 6, 0, 255);
                        else
                            dstTmp![(y * w) + x] = (short)((s + 2) >> 2);
                    }
                }
            }
            else
            {
                int s1 = refStride, s2 = s1 * 2, s3 = s1 * 3, s4 = s1 * 4;
                for (int y = 0; y < h; y++)
                {
                    byte* rr = rBase + (y * s1);
                    for (int x = 0; x < w; x++)
                    {
                        byte* r = rr + x;
                        int s = (fv[0] * r[-s3]) + (fv[1] * r[-s2]) + (fv[2] * r[-s1]) + (fv[3] * r[0]) +
                                (fv[4] * r[s1]) + (fv[5] * r[s2]) + (fv[6] * r[s3]) + (fv[7] * r[s4]);
                        if (dstPlane is not null)
                            dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 32) >> 6, 0, 255);
                        else
                            dstTmp![(y * w) + x] = (short)((s + 2) >> 2);
                    }
                }
            }
        }
    }
}
