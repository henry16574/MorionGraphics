using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 8-bit 運動補償 AVX-512BW 32 像素寬向量化核心（<c>vpmaddubsw</c> + <c>vpmaddwd</c>，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1MotionComp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> EvalHorz8Tap32(
        byte* r, Vector512<sbyte> w01, Vector512<sbyte> w23, Vector512<sbyte> w45, Vector512<sbyte> w67, bool is4Tap)
    {
        Vector256<byte> s2 = Avx.LoadVector256(r - 1);
        Vector256<byte> s3 = Avx.LoadVector256(r);
        Vector256<byte> s4 = Avx.LoadVector256(r + 1);
        Vector256<byte> s5 = Avx.LoadVector256(r + 2);
        // Per-128-bit-lane unpack followed by direct 512-bit pmaddubsw preserves exact order when paired with Pack32Bytes.
        Vector512<byte> p23 = Vector512.Create(Avx2.UnpackLow(s2, s3), Avx2.UnpackHigh(s2, s3));
        Vector512<byte> p45 = Vector512.Create(Avx2.UnpackLow(s4, s5), Avx2.UnpackHigh(s4, s5));
        Vector512<short> sum = Avx512BW.Add(
            Avx512BW.MultiplyAddAdjacent(p23, w23),
            Avx512BW.MultiplyAddAdjacent(p45, w45));
        if (!is4Tap)
        {
            Vector256<byte> s0 = Avx.LoadVector256(r - 3);
            Vector256<byte> s1 = Avx.LoadVector256(r - 2);
            Vector256<byte> s6 = Avx.LoadVector256(r + 3);
            Vector256<byte> s7 = Avx.LoadVector256(r + 4);
            Vector512<byte> p01 = Vector512.Create(Avx2.UnpackLow(s0, s1), Avx2.UnpackHigh(s0, s1));
            Vector512<byte> p67 = Vector512.Create(Avx2.UnpackLow(s6, s7), Avx2.UnpackHigh(s6, s7));
            sum = Avx512BW.Add(sum, Avx512BW.Add(
                Avx512BW.MultiplyAddAdjacent(p01, w01),
                Avx512BW.MultiplyAddAdjacent(p67, w67)));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> EvalVert8Tap32(
        byte* r, int s1, Vector512<sbyte> w01, Vector512<sbyte> w23, Vector512<sbyte> w45, Vector512<sbyte> w67, bool is4Tap)
    {
        int s2 = s1 * 2, s3 = s1 * 3;
        Vector256<byte> r2 = Avx.LoadVector256(r - s1);
        Vector256<byte> r3 = Avx.LoadVector256(r);
        Vector256<byte> r4 = Avx.LoadVector256(r + s1);
        Vector256<byte> r5 = Avx.LoadVector256(r + s2);
        Vector512<byte> p23 = Vector512.Create(Avx2.UnpackLow(r2, r3), Avx2.UnpackHigh(r2, r3));
        Vector512<byte> p45 = Vector512.Create(Avx2.UnpackLow(r4, r5), Avx2.UnpackHigh(r4, r5));
        Vector512<short> sum = Avx512BW.Add(
            Avx512BW.MultiplyAddAdjacent(p23, w23),
            Avx512BW.MultiplyAddAdjacent(p45, w45));
        if (!is4Tap)
        {
            Vector256<byte> r0 = Avx.LoadVector256(r - s3);
            Vector256<byte> r1 = Avx.LoadVector256(r - s2);
            Vector256<byte> r6 = Avx.LoadVector256(r + s3);
            Vector256<byte> r7 = Avx.LoadVector256(r + s2 + s2);
            Vector512<byte> p01 = Vector512.Create(Avx2.UnpackLow(r0, r1), Avx2.UnpackHigh(r0, r1));
            Vector512<byte> p67 = Vector512.Create(Avx2.UnpackLow(r6, r7), Avx2.UnpackHigh(r6, r7));
            sum = Avx512BW.Add(sum, Avx512BW.Add(
                Avx512BW.MultiplyAddAdjacent(p01, w01),
                Avx512BW.MultiplyAddAdjacent(p67, w67)));
        }
        return sum;
    }

    private static Vector512<long> Perm01452367 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(0L, 1L, 4L, 5L, 2L, 3L, 6L, 7L); }

    // Input v has 4x 128-bit lanes containing pixels [0..7, 16..23, 8..15, 24..31].
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreUnpacked32Shorts(short* dst, Vector512<short> v)
    {
        Avx512F.Store((long*)dst, Avx512F.PermuteVar8x64(v.AsInt64(), Perm01452367));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreUnpacked32Bytes(byte* dst, Vector512<short> v)
    {
        // v.GetLower() = [0..7 | 16..23], v.GetUpper() = [8..15 | 24..31]; PackUnsignedSaturate produces [0..15 | 16..31].
        Avx.Store(dst, Avx2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()));
    }

    private static void Run1dHAvx512(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fh)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        bool is4Tap = ((byte)f0 | (byte)f1 | (byte)f6 | (byte)f7) == 0;
        Vector512<sbyte> w01 = Vector512.Create((short)(((byte)f1 << 8) | (byte)f0)).AsSByte();
        Vector512<sbyte> w23 = Vector512.Create((short)(((byte)f3 << 8) | (byte)f2)).AsSByte();
        Vector512<sbyte> w45 = Vector512.Create((short)(((byte)f5 << 8) | (byte)f4)).AsSByte();
        Vector512<sbyte> w67 = Vector512.Create((short)(((byte)f7 << 8) | (byte)f6)).AsSByte();

        if (dBase is not null)
        {
            Vector512<short> v34 = Vector512.Create((short)34);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * refStride);
                byte* dRow = dBase + (y * dStride);
                int x = 0;
                for (; x + 32 <= w; x += 32)
                {
                    Vector512<short> s = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(EvalHorz8Tap32(rRow + x, w01, w23, w45, w67, is4Tap), v34), 6);
                    StoreUnpacked32Bytes(dRow + x, s);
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
            Vector512<short> v2 = Vector512.Create((short)2);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * refStride);
                short* tRow = pTmp + (y * w);
                int x = 0;
                for (; x + 32 <= w; x += 32)
                {
                    Vector512<short> s = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(EvalHorz8Tap32(rRow + x, w01, w23, w45, w67, is4Tap), v2), 2);
                    StoreUnpacked32Shorts(tRow + x, s);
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

    private static void Run1dVAvx512(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fv)
    {
        sbyte g0 = fv[0], g1 = fv[1], g2 = fv[2], g3 = fv[3], g4 = fv[4], g5 = fv[5], g6 = fv[6], g7 = fv[7];
        bool is4Tap = ((byte)g0 | (byte)g1 | (byte)g6 | (byte)g7) == 0;
        Vector512<sbyte> w01 = Vector512.Create((short)(((byte)g1 << 8) | (byte)g0)).AsSByte();
        Vector512<sbyte> w23 = Vector512.Create((short)(((byte)g3 << 8) | (byte)g2)).AsSByte();
        Vector512<sbyte> w45 = Vector512.Create((short)(((byte)g5 << 8) | (byte)g4)).AsSByte();
        Vector512<sbyte> w67 = Vector512.Create((short)(((byte)g7 << 8) | (byte)g6)).AsSByte();
        int s1 = refStride, s2 = s1 * 2, s3 = s1 * 3, s4 = s1 * 4;

        if (dBase is not null)
        {
            Vector512<short> v32 = Vector512.Create((short)32);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * s1);
                byte* dRow = dBase + (y * dStride);
                int x = 0;
                for (; x + 32 <= w; x += 32)
                {
                    Vector512<short> s = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(EvalVert8Tap32(rRow + x, s1, w01, w23, w45, w67, is4Tap), v32), 6);
                    StoreUnpacked32Bytes(dRow + x, s);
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
            Vector512<short> v2 = Vector512.Create((short)2);
            for (int y = 0; y < h; y++)
            {
                byte* rRow = rBase + (y * s1);
                short* tRow = pTmp + (y * w);
                int x = 0;
                for (; x + 32 <= w; x += 32)
                {
                    Vector512<short> s = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(EvalVert8Tap32(rRow + x, s1, w01, w23, w45, w67, is4Tap), v2), 2);
                    StoreUnpacked32Shorts(tRow + x, s);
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

    private static void Run2dAvx512(byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, short* pMid, int w, int h, ReadOnlySpan<sbyte> fh, ReadOnlySpan<sbyte> fv)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        bool hIs4Tap = ((byte)f0 | (byte)f1 | (byte)f6 | (byte)f7) == 0;
        Vector512<sbyte> hw01 = Vector512.Create((short)(((byte)f1 << 8) | (byte)f0)).AsSByte();
        Vector512<sbyte> hw23 = Vector512.Create((short)(((byte)f3 << 8) | (byte)f2)).AsSByte();
        Vector512<sbyte> hw45 = Vector512.Create((short)(((byte)f5 << 8) | (byte)f4)).AsSByte();
        Vector512<sbyte> hw67 = Vector512.Create((short)(((byte)f7 << 8) | (byte)f6)).AsSByte();
        Vector512<short> v2 = Vector512.Create((short)2);

        for (int y = 0; y < h + 7; y++)
        {
            byte* rRow = rBase + ((y - 3) * refStride);
            short* mRow = pMid + (y * w);
            int x = 0;
            for (; x + 32 <= w; x += 32)
            {
                Vector512<short> s = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(EvalHorz8Tap32(rRow + x, hw01, hw23, hw45, hw67, hIs4Tap), v2), 2);
                StoreUnpacked32Shorts(mRow + x, s);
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
        Vector512<short> vw01 = Vector512.Create((g0 & 0xFFFF) | (g1 << 16)).AsInt16();
        Vector512<short> vw23 = Vector512.Create((g2 & 0xFFFF) | (g3 << 16)).AsInt16();
        Vector512<short> vw45 = Vector512.Create((g4 & 0xFFFF) | (g5 << 16)).AsInt16();
        Vector512<short> vw67 = Vector512.Create((g6 & 0xFFFF) | (g7 << 16)).AsInt16();
        int w2 = w * 2, w3 = w * 3, w4 = w * 4;
        bool toPlane = dBase is not null;
        Vector512<int> vRnd = Vector512.Create(toPlane ? 512 : 32);

        for (int y = 0; y < h; y++)
        {
            short* mRow = pMid + ((y + 3) * w);
            int x = 0;
            for (; x + 32 <= w; x += 32)
            {
                short* m = mRow + x;
                Vector512<short> r2 = Avx512F.LoadVector512(m - w);
                Vector512<short> r3 = Avx512F.LoadVector512(m);
                Vector512<short> r4 = Avx512F.LoadVector512(m + w);
                Vector512<short> r5 = Avx512F.LoadVector512(m + w2);
                Vector512<int> lo = Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r2, r3), vw23),
                                                Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r4, r5), vw45));
                Vector512<int> hi = Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r2, r3), vw23),
                                                Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r4, r5), vw45));
                if (!vIs4Tap)
                {
                    Vector512<short> r0 = Avx512F.LoadVector512(m - w3);
                    Vector512<short> r1 = Avx512F.LoadVector512(m - w2);
                    Vector512<short> r6 = Avx512F.LoadVector512(m + w3);
                    Vector512<short> r7 = Avx512F.LoadVector512(m + w4);
                    lo = Avx512F.Add(lo, Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r0, r1), vw01),
                                                     Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r6, r7), vw67)));
                    hi = Avx512F.Add(hi, Avx512F.Add(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r0, r1), vw01),
                                                     Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r6, r7), vw67)));
                }
                Vector512<int> loAdd = Avx512F.Add(lo, vRnd);
                Vector512<int> hiAdd = Avx512F.Add(hi, vRnd);
                if (toPlane)
                {
                    lo = Avx512F.Max(Avx512F.ShiftRightArithmetic(loAdd, 10), Vector512<int>.Zero);
                    hi = Avx512F.Max(Avx512F.ShiftRightArithmetic(hiAdd, 10), Vector512<int>.Zero);
                    Vector128<uint> lU = Avx512F.ConvertToVector128ByteWithSaturation(lo.AsUInt32()).AsUInt32();
                    Vector128<uint> hU = Avx512F.ConvertToVector128ByteWithSaturation(hi.AsUInt32()).AsUInt32();
                    Sse2.Store(dBase + (y * dStride) + x, Sse2.UnpackLow(lU, hU).AsByte());
                    Sse2.Store(dBase + (y * dStride) + x + 16, Sse2.UnpackHigh(lU, hU).AsByte());
                }
                else
                {
                    lo = Avx512F.ShiftRightArithmetic(loAdd, 6);
                    hi = Avx512F.ShiftRightArithmetic(hiAdd, 6);
                    Vector256<long> l16 = Avx512F.ConvertToVector256Int16WithSaturation(lo).AsInt64();
                    Vector256<long> h16 = Avx512F.ConvertToVector256Int16WithSaturation(hi).AsInt64();
                    Vector256<long> uLo = Avx2.UnpackLow(l16, h16);  // [0..7 | 16..23]
                    Vector256<long> uHi = Avx2.UnpackHigh(l16, h16); // [8..15 | 24..31]
                    Avx512F.Store((long*)(pTmp + (y * w) + x), Avx512F.PermuteVar8x64(Vector512.Create(uLo, uHi), Perm01452367));
                }
            }
            for (; x < w; x++)
            {
                short* m = mRow + x;
                int s = (g0 * m[-w3]) + (g1 * m[-w2]) + (g2 * m[-w]) + (g3 * m[0]) + (g4 * m[w]) + (g5 * m[w2]) + (g6 * m[w3]) + (g7 * m[w4]);
                if (toPlane) dBase[(y * dStride) + x] = (byte)Math.Clamp((s + 512) >> 10, 0, 255);
                else pTmp[(y * w) + x] = (short)((s + 32) >> 6);
            }
        }
    }
}
