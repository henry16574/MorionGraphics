using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1MotionComp
{
    private static readonly short[] WarpFiltersInt16 = BuildWarpFiltersInt16();

    private static short[] BuildWarpFiltersInt16()
    {
        var lut = new short[Av1Tables.WarpFilters.Length];
        for (int i = 0; i < lut.Length; i++)
            lut[i] = Av1Tables.WarpFilters[i];
        return lut;
    }

    // Shuffle masks mapping r16 = [b0..b7, b7..b14] (byte 8 duplicates b7, byte 9 is b8)
    // to 8 adjacent-tap pairs for columns 0..7.
    private static Vector128<byte> HMask01 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 9); }
    private static Vector128<byte> HMask23 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 9, 9, 10, 10, 11); }
    private static Vector128<byte> HMask45 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)4, 5, 5, 6, 6, 7, 7, 9, 9, 10, 10, 11, 11, 12, 12, 13); }
    private static Vector128<byte> HMask67 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)6, 7, 7, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetWarpFilterRowOffset(int phase) =>
        Math.Clamp(64 + ((phase + 512) >> 10), 0, 192) << 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BroadcastFilterPairs(
        int* filterPairs, int phase,
        out Vector256<short> w01, out Vector256<short> w23,
        out Vector256<short> w45, out Vector256<short> w67)
    {
        int* f = filterPairs + GetWarpFilterRowOffset(phase);
        w01 = Vector256.Create(f[0]).AsInt16();
        w23 = Vector256.Create(f[1]).AsInt16();
        w45 = Vector256.Create(f[2]).AsInt16();
        w67 = Vector256.Create(f[3]).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadFilterPairs8(
        int* filterPairs, int basePhase, int step,
        out Vector256<short> w01, out Vector256<short> w23,
        out Vector256<short> w45, out Vector256<short> w67)
    {
        if (step == 0)
        {
            BroadcastFilterPairs(filterPairs, basePhase, out w01, out w23, out w45, out w67);
            return;
        }

        int p = basePhase;
        Vector128<int> f0 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f1 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f2 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f3 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f4 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f5 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f6 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p)); p += step;
        Vector128<int> f7 = Sse2.LoadVector128(filterPairs + GetWarpFilterRowOffset(p));

        Vector256<int> q0 = Vector256.Create(f0, f4);
        Vector256<int> q1 = Vector256.Create(f1, f5);
        Vector256<int> q2 = Vector256.Create(f2, f6);
        Vector256<int> q3 = Vector256.Create(f3, f7);

        Vector256<int> t0 = Avx2.UnpackLow(q0, q1);
        Vector256<int> t1 = Avx2.UnpackHigh(q0, q1);
        Vector256<int> t2 = Avx2.UnpackLow(q2, q3);
        Vector256<int> t3 = Avx2.UnpackHigh(q2, q3);

        w01 = Avx2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt16();
        w23 = Avx2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt16();
        w45 = Avx2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt16();
        w67 = Avx2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> PairMidRows(Vector128<short> a, Vector128<short> b) =>
        Vector256.Create(Sse2.UnpackLow(a, b), Sse2.UnpackHigh(a, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> EvalDot8x8(
        Vector256<short> p01, Vector256<short> p23, Vector256<short> p45, Vector256<short> p67,
        Vector256<short> w01, Vector256<short> w23, Vector256<short> w45, Vector256<short> w67) =>
        Avx2.Add(
            Avx2.Add(Avx2.MultiplyAddAdjacent(p01, w01), Avx2.MultiplyAddAdjacent(p23, w23)),
            Avx2.Add(Avx2.MultiplyAddAdjacent(p45, w45), Avx2.MultiplyAddAdjacent(p67, w67)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVertRow8(
        Vector256<short> p01, Vector256<short> p23, Vector256<short> p45, Vector256<short> p67,
        Vector256<short> w01, Vector256<short> w23, Vector256<short> w45, Vector256<short> w67,
        Vector256<int> vRnd1024, Vector256<int> vRnd64,
        byte* pDst, int dstStride, int dstRowY, int dstColX,
        short* pTmpBase, int tmpStride, int tmpRowY, int tmpColX)
    {
        Vector256<int> sum = EvalDot8x8(p01, p23, p45, p67, w01, w23, w45, w67);
        if (pDst is not null)
        {
            Vector256<int> shifted = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vRnd1024), 11);
            Vector128<short> s16 = Sse2.PackSignedSaturate(shifted.GetLower(), shifted.GetUpper());
            Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
            Unsafe.WriteUnaligned(pDst + (dstRowY * dstStride) + dstColX, u8.AsUInt64().ToScalar());
        }
        else
        {
            Vector256<int> shifted = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vRnd64), 7);
            Vector128<short> s16 = Sse2.PackSignedSaturate(shifted.GetLower(), shifted.GetUpper());
            Sse2.Store(pTmpBase + (tmpRowY * tmpStride) + tmpColX, s16);
        }
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowLittleEndianRequired() =>
        throw new PlatformNotSupportedException("AV1 AVX2 warp SIMD requires little-endian byte order.");

    /// <summary>
    /// 8-bit AVX2/SSE2 仿射扭曲 8×8 區塊雙階段濾波核心（H/V 雙階段全 8 欄 <c>vpmaddwd</c>，100% Bit-Exact）。
    /// </summary>
    [SkipLocalsInit]
    private static void ApplyWarpBlockByteSimd(
        Av1PlaneBuffer<byte>? dstPlane,
        short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<byte> refPlane,
        int refW, int refH,
        int bx4, int by4, int bw4, int bh4,
        int ssHor, int ssVer,
        in Av1WarpParams wm)
    {
        if (!BitConverter.IsLittleEndian)
            ThrowLittleEndianRequired();

        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int w = bw4 * hMul;
        int h = bh4 * vMul;
        int rw = (refW + ssHor) >> ssHor;
        int rh = (refH + ssVer) >> ssVer;
        const int hShift = 3; // 7 - 4

        byte* emu = stackalloc byte[15 * 15];
        short* mid = stackalloc short[15 * 8];

        Vector256<int> vHRnd = Vector256.Create(4);
        Vector256<int> vVRnd1024 = Vector256.Create(1024);
        Vector256<int> vVRnd64 = Vector256.Create(64);
        Vector128<byte> hm01 = HMask01;
        Vector128<byte> hm23 = HMask23;
        Vector128<byte> hm45 = HMask45;
        Vector128<byte> hm67 = HMask67;

        byte[] refArr = refPlane.RawArray;
        int refOrigin = refPlane.OriginOffset;
        int refStride = refPlane.Stride;

        bool hFixedRow = wm.Beta == 0;
        bool vFixedRow = wm.Delta == 0;
        int alpha = wm.Alpha;
        int beta = wm.Beta;
        int gamma = wm.Gamma;
        int delta = wm.Delta;

        fixed (short* filterLut = WarpFiltersInt16)
        fixed (byte* pRefBase = refArr)
        fixed (byte* pDstBase = dstPlane?.RawArray)
        fixed (short* pTmpBase = dstTmp)
        {
            int* filterPairs = (int*)filterLut;
            byte* pRef = pRefBase + refOrigin;
            byte* pDst = pDstBase is not null && dstPlane is not null ? pDstBase + dstPlane.OriginOffset : null;
            int dstStride = dstPlane?.Stride ?? 0;

            for (int y = 0; y < h; y += 8)
            {
                int srcY = (by4 * 4) + ((y + 4) << ssVer);
                long mat3Y = ((long)wm.M3 * srcY) + wm.M0;
                long mat5Y = ((long)wm.M5 * srcY) + wm.M1;
                for (int x = 0; x < w; x += 8)
                {
                    int srcX = (bx4 * 4) + ((x + 4) << ssHor);
                    long mvx = (((long)wm.M2 * srcX) + mat3Y) >> ssHor;
                    long mvy = (((long)wm.M4 * srcX) + mat5Y) >> ssVer;

                    int dx = (int)(mvx >> 16) - 4;
                    int mx = (((int)mvx & 0xFFFF) - (alpha * 4) - (beta * 7)) & ~0x3F;
                    int dy = (int)(mvy >> 16) - 4;
                    int my = (((int)mvy & 0xFFFF) - (gamma * 4) - (delta * 4)) & ~0x3F;

                    bool needEmu = dx < 3 || dx > rw - 12 || dy < 3 || dy > rh - 12;
                    if (needEmu)
                    {
                        long ly0 = (long)dy - 3;
                        if (dx >= 3 && dx <= rw - 12)
                        {
                            int x0 = dx - 3;
                            for (int ej = 0; ej < 15; ej++)
                            {
                                int cy = (int)Math.Clamp(ly0 + ej, 0L, rh - 1);
                                byte* srcRow = pRef + (cy * refStride) + x0;
                                byte* dstRow = emu + (ej * 15);
                                Unsafe.WriteUnaligned(dstRow, Unsafe.ReadUnaligned<ulong>(srcRow));
                                Unsafe.WriteUnaligned(dstRow + 7, Unsafe.ReadUnaligned<ulong>(srcRow + 7));
                            }
                        }
                        else
                        {
                            long lx0 = (long)dx - 3;
                            for (int ej = 0; ej < 15; ej++)
                            {
                                int cy = (int)Math.Clamp(ly0 + ej, 0L, rh - 1);
                                byte* srcRow = pRef + (cy * refStride);
                                byte* dstRow = emu + (ej * 15);
                                for (int ei = 0; ei < 15; ei++)
                                    dstRow[ei] = srcRow[(int)Math.Clamp(lx0 + ei, 0L, rw - 1)];
                            }
                        }
                    }

                    // H-pass: 15 rows x 8 cols in parallel using 256-bit pmaddwd (exact 15-byte read per row).
                    Vector256<short> hw01 = default, hw23 = default, hw45 = default, hw67 = default;
                    if (hFixedRow)
                        LoadFilterPairs8(filterPairs, mx, alpha, out hw01, out hw23, out hw45, out hw67);

                    int curMx = mx;
                    for (int j = 0; j < 15; j++, curMx += beta)
                    {
                        if (!hFixedRow)
                            LoadFilterPairs8(filterPairs, curMx, alpha, out hw01, out hw23, out hw45, out hw67);

                        byte* rowPtr = needEmu ? (emu + (j * 15)) : (pRef + ((dy + j - 3) * refStride) + dx - 3);
                        ulong u0 = Unsafe.ReadUnaligned<ulong>(rowPtr);
                        ulong u1 = Unsafe.ReadUnaligned<ulong>(rowPtr + 7);
                        Vector128<byte> r16 = Vector128.Create(u0, u1).AsByte();

                        Vector256<short> h01 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(r16, hm01));
                        Vector256<short> h23 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(r16, hm23));
                        Vector256<short> h45 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(r16, hm45));
                        Vector256<short> h67 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(r16, hm67));

                        Vector256<int> sum = EvalDot8x8(h01, h23, h45, h67, hw01, hw23, hw45, hw67);
                        Vector256<int> shifted = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vHRnd), hShift);
                        Sse2.Store(mid + (j * 8), Sse2.PackSignedSaturate(shifted.GetLower(), shifted.GetUpper()));
                    }

                    // V-pass: 8 rows x 8 cols in parallel with sliding row-pair reuse (even rows 0,2,4,6 then odd rows 1,3,5,7).
                    Vector256<short> vw01 = default, vw23 = default, vw45 = default, vw67 = default;
                    if (vFixedRow)
                        LoadFilterPairs8(filterPairs, my, gamma, out vw01, out vw23, out vw45, out vw67);

                    int dstColX = dstX + x;
                    int dstBaseY = dstY + y;

                    // Even rows: j = 0, 2, 4, 6
                    Vector256<short> p01 = PairMidRows(Sse2.LoadVector128(mid + 0), Sse2.LoadVector128(mid + 8));
                    Vector256<short> p23 = PairMidRows(Sse2.LoadVector128(mid + 16), Sse2.LoadVector128(mid + 24));
                    Vector256<short> p45 = PairMidRows(Sse2.LoadVector128(mid + 32), Sse2.LoadVector128(mid + 40));
                    Vector256<short> p67 = PairMidRows(Sse2.LoadVector128(mid + 48), Sse2.LoadVector128(mid + 56));
                    int delta2 = delta * 2;
                    int curMy = my;
                    for (int j = 0; j < 8; j += 2, curMy += delta2)
                    {
                        if (!vFixedRow)
                            LoadFilterPairs8(filterPairs, curMy, gamma, out vw01, out vw23, out vw45, out vw67);

                        StoreVertRow8(p01, p23, p45, p67, vw01, vw23, vw45, vw67,
                            vVRnd1024, vVRnd64, pDst, dstStride, dstBaseY + j, dstColX, pTmpBase, tmpStride, y + j, x);

                        if (j < 6)
                        {
                            p01 = p23;
                            p23 = p45;
                            p45 = p67;
                            int nextBase = (j + 8) * 8;
                            p67 = PairMidRows(Sse2.LoadVector128(mid + nextBase), Sse2.LoadVector128(mid + nextBase + 8));
                        }
                    }

                    // Odd rows: j = 1, 3, 5, 7
                    p01 = PairMidRows(Sse2.LoadVector128(mid + 8), Sse2.LoadVector128(mid + 16));
                    p23 = PairMidRows(Sse2.LoadVector128(mid + 24), Sse2.LoadVector128(mid + 32));
                    p45 = PairMidRows(Sse2.LoadVector128(mid + 40), Sse2.LoadVector128(mid + 48));
                    p67 = PairMidRows(Sse2.LoadVector128(mid + 56), Sse2.LoadVector128(mid + 64));
                    curMy = my + delta;
                    for (int j = 1; j < 8; j += 2, curMy += delta2)
                    {
                        if (!vFixedRow)
                            LoadFilterPairs8(filterPairs, curMy, gamma, out vw01, out vw23, out vw45, out vw67);

                        StoreVertRow8(p01, p23, p45, p67, vw01, vw23, vw45, vw67,
                            vVRnd1024, vVRnd64, pDst, dstStride, dstBaseY + j, dstColX, pTmpBase, tmpStride, y + j, x);

                        if (j < 7)
                        {
                            p01 = p23;
                            p23 = p45;
                            p45 = p67;
                            int nextBase = (j + 8) * 8;
                            p67 = PairMidRows(Sse2.LoadVector128(mid + nextBase), Sse2.LoadVector128(mid + nextBase + 8));
                        }
                    }
                }
            }
        }
    }
}
