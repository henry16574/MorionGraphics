using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 8-bit 跨平台 <see cref="Vector128{T}"/> 運動補償與仿射扭曲核心（支援 <c>x86-64-v2</c> SSSE3、
/// <c>x86-64-v1</c> 純 SSE2 與可攜式 ARM64/WASM 回退，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1MotionComp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyByteToTmpVector128(byte* sr, short* dr, int w)
    {
        int x = 0;
        if (Sse2.IsSupported)
        {
            Vector128<byte> z = Vector128<byte>.Zero;
            for (; x + 8 <= w; x += 8)
            {
                Vector128<byte> b = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(sr + x)).AsByte();
                Sse2.Store(dr + x, Sse2.ShiftLeftLogical(Sse2.UnpackLow(b, z).AsInt16(), 4));
            }
        }
        else
        {
            for (; x + 8 <= w; x += 8)
            {
                Vector128<byte> b = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(sr + x)).AsByte();
                Vector128<short> s = Vector128.WidenLower(b).AsInt16() << 4;
                s.StoreUnsafe(ref *dr, (nuint)x);
            }
        }
        for (; x < w; x++)
            dr[x] = (short)(sr[x] << 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadU8ToI16Vec128(byte* p)
    {
        Vector128<byte> b = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(p)).AsByte();
        return Sse2.IsSupported
            ? Sse2.UnpackLow(b, Vector128<byte>.Zero).AsInt16()
            : Vector128.WidenLower(b).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadU8x4ToI16Vec128(byte* p)
    {
        Vector128<byte> b = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(p)).AsByte();
        return Sse2.IsSupported
            ? Sse2.UnpackLow(b, Vector128<byte>.Zero).AsInt16()
            : Vector128.WidenLower(b).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EvalDot8Sse2FromI16(
        Vector128<short> s0, Vector128<short> s1, Vector128<short> s2, Vector128<short> s3,
        Vector128<short> s4, Vector128<short> s5, Vector128<short> s6, Vector128<short> s7,
        Vector128<short> v01, Vector128<short> v23, Vector128<short> v45, Vector128<short> v67,
        bool is4Tap)
    {
        Vector128<int> lo = Sse2.Add(
            Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s2, s3), v23),
            Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s4, s5), v45));
        Vector128<int> hi = Sse2.Add(
            Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s2, s3), v23),
            Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s4, s5), v45));
        if (!is4Tap)
        {
            lo = Sse2.Add(lo, Sse2.Add(
                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), v01),
                Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s6, s7), v67)));
            hi = Sse2.Add(hi, Sse2.Add(
                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s0, s1), v01),
                Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s6, s7), v67)));
        }
        return Sse2.PackSignedSaturate(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EvalHorz8Tap8Vector128(
        byte* r, ReadOnlySpan<sbyte> f,
        Vector128<sbyte> bw01, Vector128<sbyte> bw23, Vector128<sbyte> bw45, Vector128<sbyte> bw67,
        Vector128<short> sw01, Vector128<short> sw23, Vector128<short> sw45, Vector128<short> sw67,
        bool is4Tap)
    {
        if (Ssse3.IsSupported)
        {
            return EvalHorz8Tap8(r, bw01, bw23, bw45, bw67, is4Tap);
        }
        if (Sse2.IsSupported)
        {
            Vector128<short> s2 = LoadU8ToI16Vec128(r - 1);
            Vector128<short> s3 = LoadU8ToI16Vec128(r);
            Vector128<short> s4 = LoadU8ToI16Vec128(r + 1);
            Vector128<short> s5 = LoadU8ToI16Vec128(r + 2);
            Vector128<short> s0 = default, s1 = default, s6 = default, s7 = default;
            if (!is4Tap)
            {
                s0 = LoadU8ToI16Vec128(r - 3);
                s1 = LoadU8ToI16Vec128(r - 2);
                s6 = LoadU8ToI16Vec128(r + 3);
                s7 = LoadU8ToI16Vec128(r + 4);
            }
            return EvalDot8Sse2FromI16(s0, s1, s2, s3, s4, s5, s6, s7, sw01, sw23, sw45, sw67, is4Tap);
        }
        return EvalHorz8Tap8Portable(r, f, is4Tap);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<short> EvalHorz8Tap8Portable(byte* r, ReadOnlySpan<sbyte> f, bool is4Tap)
    {
        Vector128<short> sum =
            (LoadU8ToI16Vec128(r - 1) * Vector128.Create((short)f[2])) +
            (LoadU8ToI16Vec128(r) * Vector128.Create((short)f[3])) +
            (LoadU8ToI16Vec128(r + 1) * Vector128.Create((short)f[4])) +
            (LoadU8ToI16Vec128(r + 2) * Vector128.Create((short)f[5]));
        if (!is4Tap)
        {
            sum +=
                (LoadU8ToI16Vec128(r - 3) * Vector128.Create((short)f[0])) +
                (LoadU8ToI16Vec128(r - 2) * Vector128.Create((short)f[1])) +
                (LoadU8ToI16Vec128(r + 3) * Vector128.Create((short)f[6])) +
                (LoadU8ToI16Vec128(r + 4) * Vector128.Create((short)f[7]));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EvalVert8Tap8Vector128(
        byte* r, int s1, ReadOnlySpan<sbyte> g,
        Vector128<sbyte> bw01, Vector128<sbyte> bw23, Vector128<sbyte> bw45, Vector128<sbyte> bw67,
        Vector128<short> sw01, Vector128<short> sw23, Vector128<short> sw45, Vector128<short> sw67,
        bool is4Tap)
    {
        if (Ssse3.IsSupported)
        {
            return EvalVert8Tap8(r, s1, bw01, bw23, bw45, bw67, is4Tap);
        }
        if (Sse2.IsSupported)
        {
            int s2 = s1 * 2, s3 = s1 * 3;
            Vector128<short> r2 = LoadU8ToI16Vec128(r - s1);
            Vector128<short> r3 = LoadU8ToI16Vec128(r);
            Vector128<short> r4 = LoadU8ToI16Vec128(r + s1);
            Vector128<short> r5 = LoadU8ToI16Vec128(r + s2);
            Vector128<short> r0 = default, r1 = default, r6 = default, r7 = default;
            if (!is4Tap)
            {
                r0 = LoadU8ToI16Vec128(r - s3);
                r1 = LoadU8ToI16Vec128(r - s2);
                r6 = LoadU8ToI16Vec128(r + s3);
                r7 = LoadU8ToI16Vec128(r + s2 + s2);
            }
            return EvalDot8Sse2FromI16(r0, r1, r2, r3, r4, r5, r6, r7, sw01, sw23, sw45, sw67, is4Tap);
        }
        return EvalVert8Tap8Portable(r, s1, g, is4Tap);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<short> EvalVert8Tap8Portable(byte* r, int s1, ReadOnlySpan<sbyte> g, bool is4Tap)
    {
        int s2 = s1 * 2, s3 = s1 * 3;
        Vector128<short> sum =
            (LoadU8ToI16Vec128(r - s1) * Vector128.Create((short)g[2])) +
            (LoadU8ToI16Vec128(r) * Vector128.Create((short)g[3])) +
            (LoadU8ToI16Vec128(r + s1) * Vector128.Create((short)g[4])) +
            (LoadU8ToI16Vec128(r + s2) * Vector128.Create((short)g[5]));
        if (!is4Tap)
        {
            sum +=
                (LoadU8ToI16Vec128(r - s3) * Vector128.Create((short)g[0])) +
                (LoadU8ToI16Vec128(r - s2) * Vector128.Create((short)g[1])) +
                (LoadU8ToI16Vec128(r + s3) * Vector128.Create((short)g[6])) +
                (LoadU8ToI16Vec128(r + s2 + s2) * Vector128.Create((short)g[7]));
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackBytes8Vector128(Vector128<short> v)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar();
        }
        Vector128<short> clamped = Vector128.Max(Vector128<short>.Zero, Vector128.Min(Vector128.Create((short)255), v));
        return Vector128.Narrow(clamped.AsUInt16(), clamped.AsUInt16()).AsUInt64().ToScalar();
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Run8TapByteVector128(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        byte[] refArr, int refOrigin, int refStride, int dx, int dy,
        int w, int h, int mx, int my, int hDir, int vDir, short[]? mcMid)
    {
        fixed (byte* pRef = refArr)
        fixed (byte* pDst = dstPlane is not null ? dstPlane.RawArray : null)
        fixed (short* pTmp = dstTmp)
        {
            byte* rBase = pRef + refOrigin + ((long)dy * refStride) + dx;
            byte* dBase = pDst is not null ? pDst + dstPlane!.OriginOffset + ((long)dstY * dstPlane.Stride) + dstX : null;
            int dStride = dstPlane is not null ? dstPlane.Stride : 0;

            if (mx != 0 && my != 0)
            {
                ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                int midLen = (h + 7) * w;
                if (midLen <= 1024)
                {
                    short* pMid = stackalloc short[midLen];
                    Run2dVector128(dBase, dStride, pTmp, rBase, refStride, pMid, w, h, fh, fv);
                }
                else
                {
                    short[]? midArr = (mcMid is not null && mcMid.Length >= midLen) ? mcMid : null;
                    short[]? rented = midArr is null ? ArrayPool<short>.Shared.Rent(midLen) : null;
                    short[] useMid = midArr ?? rented!;
                    try
                    {
                        fixed (short* pMid = useMid)
                            Run2dVector128(dBase, dStride, pTmp, rBase, refStride, pMid, w, h, fh, fv);
                    }
                    finally
                    {
                        if (rented is not null) ArrayPool<short>.Shared.Return(rented);
                    }
                }
            }
            else if (mx != 0)
            {
                ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, mx);
                Run1dHVector128(dBase, dStride, pTmp, rBase, refStride, w, h, fh);
            }
            else
            {
                ReadOnlySpan<sbyte> fv = GetFilter(vDir, h, my);
                Run1dVVector128(dBase, dStride, pTmp, rBase, refStride, w, h, fv);
            }
        }
    }

    private static void InitFilterVectors128(
        ReadOnlySpan<sbyte> f,
        out bool is4Tap,
        out Vector128<sbyte> bw01, out Vector128<sbyte> bw23, out Vector128<sbyte> bw45, out Vector128<sbyte> bw67,
        out Vector128<short> sw01, out Vector128<short> sw23, out Vector128<short> sw45, out Vector128<short> sw67)
    {
        sbyte f0 = f[0], f1 = f[1], f2 = f[2], f3 = f[3], f4 = f[4], f5 = f[5], f6 = f[6], f7 = f[7];
        is4Tap = ((byte)f0 | (byte)f1 | (byte)f6 | (byte)f7) == 0;
        bw01 = Vector128.Create((short)(((byte)f1 << 8) | (byte)f0)).AsSByte();
        bw23 = Vector128.Create((short)(((byte)f3 << 8) | (byte)f2)).AsSByte();
        bw45 = Vector128.Create((short)(((byte)f5 << 8) | (byte)f4)).AsSByte();
        bw67 = Vector128.Create((short)(((byte)f7 << 8) | (byte)f6)).AsSByte();
        sw01 = Vector128.Create((f0 & 0xFFFF) | (f1 << 16)).AsInt16();
        sw23 = Vector128.Create((f2 & 0xFFFF) | (f3 << 16)).AsInt16();
        sw45 = Vector128.Create((f4 & 0xFFFF) | (f5 << 16)).AsInt16();
        sw67 = Vector128.Create((f6 & 0xFFFF) | (f7 << 16)).AsInt16();
    }

    private static void Run1dHVector128(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fh)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        InitFilterVectors128(fh, out bool is4Tap, out var bw01, out var bw23, out var bw45, out var bw67, out var sw01, out var sw23, out var sw45, out var sw67);
        bool toPlane = dBase is not null;
        Vector128<short> vBias = Vector128.Create((short)(toPlane ? 34 : 2));

        for (int y = 0; y < h; y++)
        {
            byte* rRow = rBase + ((long)y * refStride);
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                Vector128<short> s = EvalHorz8Tap8Vector128(rRow + x, fh, bw01, bw23, bw45, bw67, sw01, sw23, sw45, sw67, is4Tap);
                Vector128<short> added = s + vBias;
                if (toPlane)
                    Unsafe.WriteUnaligned(dBase + ((long)y * dStride) + x, PackBytes8Vector128(added >> 6));
                else
                    (added >> 2).StoreUnsafe(ref *(pTmp + ((long)y * w)), (nuint)x);
            }
            for (; x < w; x++)
            {
                byte* r = rRow + x;
                int s = (f0 * r[-3]) + (f1 * r[-2]) + (f2 * r[-1]) + (f3 * r[0]) + (f4 * r[1]) + (f5 * r[2]) + (f6 * r[3]) + (f7 * r[4]);
                if (toPlane)
                    dBase[((long)y * dStride) + x] = (byte)Math.Clamp((s + 34) >> 6, 0, 255);
                else
                    pTmp[((long)y * w) + x] = (short)((s + 2) >> 2);
            }
        }
    }

    private static void Run1dVVector128(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, int w, int h, ReadOnlySpan<sbyte> fv)
    {
        sbyte g0 = fv[0], g1 = fv[1], g2 = fv[2], g3 = fv[3], g4 = fv[4], g5 = fv[5], g6 = fv[6], g7 = fv[7];
        InitFilterVectors128(fv, out bool is4Tap, out var bw01, out var bw23, out var bw45, out var bw67, out var sw01, out var sw23, out var sw45, out var sw67);
        int s1 = refStride, s2 = s1 * 2, s3 = s1 * 3, s4 = s1 * 4;
        bool toPlane = dBase is not null;
        Vector128<short> vBias = Vector128.Create((short)(toPlane ? 32 : 2));

        for (int y = 0; y < h; y++)
        {
            byte* rRow = rBase + ((long)y * s1);
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                Vector128<short> s = EvalVert8Tap8Vector128(rRow + x, s1, fv, bw01, bw23, bw45, bw67, sw01, sw23, sw45, sw67, is4Tap);
                Vector128<short> added = s + vBias;
                if (toPlane)
                    Unsafe.WriteUnaligned(dBase + ((long)y * dStride) + x, PackBytes8Vector128(added >> 6));
                else
                    (added >> 2).StoreUnsafe(ref *(pTmp + ((long)y * w)), (nuint)x);
            }
            for (; x < w; x++)
            {
                byte* r = rRow + x;
                int s = (g0 * r[-s3]) + (g1 * r[-s2]) + (g2 * r[-s1]) + (g3 * r[0]) + (g4 * r[s1]) + (g5 * r[s2]) + (g6 * r[s3]) + (g7 * r[s4]);
                if (toPlane)
                    dBase[((long)y * dStride) + x] = (byte)Math.Clamp((s + 32) >> 6, 0, 255);
                else
                    pTmp[((long)y * w) + x] = (short)((s + 2) >> 2);
            }
        }
    }

    private static void Run2dVector128(
        byte* dBase, int dStride, short* pTmp, byte* rBase, int refStride, short* pMid,
        int w, int h, ReadOnlySpan<sbyte> fh, ReadOnlySpan<sbyte> fv)
    {
        sbyte f0 = fh[0], f1 = fh[1], f2 = fh[2], f3 = fh[3], f4 = fh[4], f5 = fh[5], f6 = fh[6], f7 = fh[7];
        InitFilterVectors128(fh, out bool h4Tap, out var hbw01, out var hbw23, out var hbw45, out var hbw67, out var hsw01, out var hsw23, out var hsw45, out var hsw67);
        Vector128<short> v2 = Vector128.Create((short)2);

        for (int y = 0; y < h + 7; y++)
        {
            byte* rRow = rBase + ((long)(y - 3) * refStride);
            short* mRow = pMid + ((long)y * w);
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                Vector128<short> s = EvalHorz8Tap8Vector128(rRow + x, fh, hbw01, hbw23, hbw45, hbw67, hsw01, hsw23, hsw45, hsw67, h4Tap);
                ((s + v2) >> 2).StoreUnsafe(ref *mRow, (nuint)x);
            }
            for (; x < w; x++)
            {
                byte* r = rRow + x;
                int s = (f0 * r[-3]) + (f1 * r[-2]) + (f2 * r[-1]) + (f3 * r[0]) + (f4 * r[1]) + (f5 * r[2]) + (f6 * r[3]) + (f7 * r[4]);
                mRow[x] = (short)((s + 2) >> 2);
            }
        }

        int g0 = fv[0], g1 = fv[1], g2 = fv[2], g3 = fv[3], g4 = fv[4], g5 = fv[5], g6 = fv[6], g7 = fv[7];
        bool v4Tap = (g0 | g1 | g6 | g7) == 0;
        Vector128<short> vw01 = Vector128.Create((g0 & 0xFFFF) | (g1 << 16)).AsInt16();
        Vector128<short> vw23 = Vector128.Create((g2 & 0xFFFF) | (g3 << 16)).AsInt16();
        Vector128<short> vw45 = Vector128.Create((g4 & 0xFFFF) | (g5 << 16)).AsInt16();
        Vector128<short> vw67 = Vector128.Create((g6 & 0xFFFF) | (g7 << 16)).AsInt16();
        int w2 = w * 2, w3 = w * 3, w4 = w * 4;
        bool toPlane = dBase is not null;
        int shift = toPlane ? 10 : 6;
        Vector128<int> vRnd = Vector128.Create(toPlane ? 512 : 32);

        for (int y = 0; y < h; y++)
        {
            short* mRow = pMid + ((long)(y + 3) * w);
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                short* m = mRow + x;
                Vector128<short> packed;
                if (Sse2.IsSupported)
                {
                    Vector128<short> r2 = Vector128.LoadUnsafe(ref *(m - w));
                    Vector128<short> r3 = Vector128.LoadUnsafe(ref *m);
                    Vector128<short> r4 = Vector128.LoadUnsafe(ref *(m + w));
                    Vector128<short> r5 = Vector128.LoadUnsafe(ref *(m + w2));
                    Vector128<int> lo = Sse2.Add(
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), vw23),
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), vw45));
                    Vector128<int> hi = Sse2.Add(
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r2, r3), vw23),
                        Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r4, r5), vw45));
                    if (!v4Tap)
                    {
                        Vector128<short> r0 = Vector128.LoadUnsafe(ref *(m - w3));
                        Vector128<short> r1 = Vector128.LoadUnsafe(ref *(m - w2));
                        Vector128<short> r6 = Vector128.LoadUnsafe(ref *(m + w3));
                        Vector128<short> r7 = Vector128.LoadUnsafe(ref *(m + w4));
                        lo = Sse2.Add(lo, Sse2.Add(
                            Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), vw01),
                            Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), vw67)));
                        hi = Sse2.Add(hi, Sse2.Add(
                            Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r0, r1), vw01),
                            Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(r6, r7), vw67)));
                    }
                    packed = toPlane
                        ? Sse2.PackSignedSaturate(Sse2.ShiftRightArithmetic(Sse2.Add(lo, vRnd), 10), Sse2.ShiftRightArithmetic(Sse2.Add(hi, vRnd), 10))
                        : Sse2.PackSignedSaturate(Sse2.ShiftRightArithmetic(Sse2.Add(lo, vRnd), 6), Sse2.ShiftRightArithmetic(Sse2.Add(hi, vRnd), 6));
                }
                else
                {
                    packed = EvalVertMid8Portable(m, w, fv, v4Tap, vRnd, shift);
                }

                if (toPlane)
                    Unsafe.WriteUnaligned(dBase + ((long)y * dStride) + x, PackBytes8Vector128(packed));
                else
                    packed.StoreUnsafe(ref *(pTmp + ((long)y * w)), (nuint)x);
            }
            for (; x < w; x++)
            {
                short* m = mRow + x;
                int s = (g0 * m[-w3]) + (g1 * m[-w2]) + (g2 * m[-w]) + (g3 * m[0]) +
                        (g4 * m[w]) + (g5 * m[w2]) + (g6 * m[w3]) + (g7 * m[w4]);
                if (toPlane)
                    dBase[((long)y * dStride) + x] = (byte)Math.Clamp((s + 512) >> 10, 0, 255);
                else
                    pTmp[((long)y * w) + x] = (short)((s + 32) >> 6);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<short> EvalVertMid8Portable(short* m, int w, ReadOnlySpan<sbyte> fv, bool v4Tap, Vector128<int> vRnd, int shift)
    {
        int w2 = w * 2, w3 = w * 3, w4 = w * 4;
        Vector128<short> r2 = Vector128.LoadUnsafe(ref *(m - w));
        Vector128<short> r3 = Vector128.LoadUnsafe(ref *m);
        Vector128<short> r4 = Vector128.LoadUnsafe(ref *(m + w));
        Vector128<short> r5 = Vector128.LoadUnsafe(ref *(m + w2));
        Vector128<int> g2 = Vector128.Create((int)fv[2]), g3 = Vector128.Create((int)fv[3]);
        Vector128<int> g4 = Vector128.Create((int)fv[4]), g5 = Vector128.Create((int)fv[5]);
        Vector128<int> lo = (Vector128.WidenLower(r2) * g2) + (Vector128.WidenLower(r3) * g3) + (Vector128.WidenLower(r4) * g4) + (Vector128.WidenLower(r5) * g5);
        Vector128<int> hi = (Vector128.WidenUpper(r2) * g2) + (Vector128.WidenUpper(r3) * g3) + (Vector128.WidenUpper(r4) * g4) + (Vector128.WidenUpper(r5) * g5);
        if (!v4Tap)
        {
            Vector128<short> r0 = Vector128.LoadUnsafe(ref *(m - w3));
            Vector128<short> r1 = Vector128.LoadUnsafe(ref *(m - w2));
            Vector128<short> r6 = Vector128.LoadUnsafe(ref *(m + w3));
            Vector128<short> r7 = Vector128.LoadUnsafe(ref *(m + w4));
            Vector128<int> g0 = Vector128.Create((int)fv[0]), g1 = Vector128.Create((int)fv[1]);
            Vector128<int> g6 = Vector128.Create((int)fv[6]), g7 = Vector128.Create((int)fv[7]);
            lo += (Vector128.WidenLower(r0) * g0) + (Vector128.WidenLower(r1) * g1) + (Vector128.WidenLower(r6) * g6) + (Vector128.WidenLower(r7) * g7);
            hi += (Vector128.WidenUpper(r0) * g0) + (Vector128.WidenUpper(r1) * g1) + (Vector128.WidenUpper(r6) * g6) + (Vector128.WidenUpper(r7) * g7);
        }
        lo = (lo + vRnd) >> shift;
        hi = (hi + vRnd) >> shift;
        Vector128<int> mn = Vector128.Create((int)short.MinValue), mx = Vector128.Create((int)short.MaxValue);
        return Vector128.Narrow(Vector128.Max(mn, Vector128.Min(mx, lo)), Vector128.Max(mn, Vector128.Min(mx, hi)));
    }

    // ──────────────────────── Warped Motion 8x8 Vector128<T> ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadFilterPairs4x2(
        int* filterPairs, int basePhase, int step,
        out Vector128<short> lo01, out Vector128<short> hi01,
        out Vector128<short> lo23, out Vector128<short> hi23,
        out Vector128<short> lo45, out Vector128<short> hi45,
        out Vector128<short> lo67, out Vector128<short> hi67)
    {
        if (step == 0)
        {
            int* f = filterPairs + GetWarpFilterRowOffset(basePhase);
            lo01 = hi01 = Vector128.Create(f[0]).AsInt16();
            lo23 = hi23 = Vector128.Create(f[1]).AsInt16();
            lo45 = hi45 = Vector128.Create(f[2]).AsInt16();
            lo67 = hi67 = Vector128.Create(f[3]).AsInt16();
            return;
        }
        int p = basePhase;
        Vector128<int> f0 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f1 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f2 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f3 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f4 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f5 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f6 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p))); p += step;
        Vector128<int> f7 = Vector128.LoadUnsafe(ref *(filterPairs + GetWarpFilterRowOffset(p)));
        Transpose4x4I32Vec128(f0, f1, f2, f3, out lo01, out lo23, out lo45, out lo67);
        Transpose4x4I32Vec128(f4, f5, f6, f7, out hi01, out hi23, out hi45, out hi67);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4I32Vec128(
        Vector128<int> f0, Vector128<int> f1, Vector128<int> f2, Vector128<int> f3,
        out Vector128<short> w01, out Vector128<short> w23, out Vector128<short> w45, out Vector128<short> w67)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> t0 = Sse2.UnpackLow(f0, f1);
            Vector128<int> t1 = Sse2.UnpackHigh(f0, f1);
            Vector128<int> t2 = Sse2.UnpackLow(f2, f3);
            Vector128<int> t3 = Sse2.UnpackHigh(f2, f3);
            w01 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt16();
            w23 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt16();
            w45 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt16();
            w67 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt16();
            return;
        }
        w01 = Vector128.Create(f0.GetElement(0), f1.GetElement(0), f2.GetElement(0), f3.GetElement(0)).AsInt16();
        w23 = Vector128.Create(f0.GetElement(1), f1.GetElement(1), f2.GetElement(1), f3.GetElement(1)).AsInt16();
        w45 = Vector128.Create(f0.GetElement(2), f1.GetElement(2), f2.GetElement(2), f3.GetElement(2)).AsInt16();
        w67 = Vector128.Create(f0.GetElement(3), f1.GetElement(3), f2.GetElement(3), f3.GetElement(3)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> WarpDot8x8Vector128(
        Vector128<short> p01Lo, Vector128<short> p01Hi, Vector128<short> p23Lo, Vector128<short> p23Hi,
        Vector128<short> p45Lo, Vector128<short> p45Hi, Vector128<short> p67Lo, Vector128<short> p67Hi,
        Vector128<short> w01Lo, Vector128<short> w01Hi, Vector128<short> w23Lo, Vector128<short> w23Hi,
        Vector128<short> w45Lo, Vector128<short> w45Hi, Vector128<short> w67Lo, Vector128<short> w67Hi,
        Vector128<int> vRnd, int shift)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> lo = Sse2.Add(
                Sse2.Add(Sse2.MultiplyAddAdjacent(p01Lo, w01Lo), Sse2.MultiplyAddAdjacent(p23Lo, w23Lo)),
                Sse2.Add(Sse2.MultiplyAddAdjacent(p45Lo, w45Lo), Sse2.MultiplyAddAdjacent(p67Lo, w67Lo)));
            Vector128<int> hi = Sse2.Add(
                Sse2.Add(Sse2.MultiplyAddAdjacent(p01Hi, w01Hi), Sse2.MultiplyAddAdjacent(p23Hi, w23Hi)),
                Sse2.Add(Sse2.MultiplyAddAdjacent(p45Hi, w45Hi), Sse2.MultiplyAddAdjacent(p67Hi, w67Hi)));
            return Sse2.PackSignedSaturate(Sse2.Add(lo, vRnd) >> shift, Sse2.Add(hi, vRnd) >> shift);
        }
        return WarpDot8x8Portable(p01Lo, p01Hi, p23Lo, p23Hi, p45Lo, p45Hi, p67Lo, p67Hi, w01Lo, w01Hi, w23Lo, w23Hi, w45Lo, w45Hi, w67Lo, w67Hi, vRnd, shift);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<short> WarpDot8x8Portable(
        Vector128<short> p01Lo, Vector128<short> p01Hi, Vector128<short> p23Lo, Vector128<short> p23Hi,
        Vector128<short> p45Lo, Vector128<short> p45Hi, Vector128<short> p67Lo, Vector128<short> p67Hi,
        Vector128<short> w01Lo, Vector128<short> w01Hi, Vector128<short> w23Lo, Vector128<short> w23Hi,
        Vector128<short> w45Lo, Vector128<short> w45Hi, Vector128<short> w67Lo, Vector128<short> w67Hi,
        Vector128<int> vRnd, int shift)
    {
        static int PairSum(Vector128<short> a, Vector128<short> b, int idx) =>
            (a.GetElement(idx * 2) * b.GetElement(idx * 2)) + (a.GetElement((idx * 2) + 1) * b.GetElement((idx * 2) + 1));

        int r0 = (PairSum(p01Lo, w01Lo, 0) + PairSum(p23Lo, w23Lo, 0) + PairSum(p45Lo, w45Lo, 0) + PairSum(p67Lo, w67Lo, 0) + vRnd.GetElement(0)) >> shift;
        int r1 = (PairSum(p01Lo, w01Lo, 1) + PairSum(p23Lo, w23Lo, 1) + PairSum(p45Lo, w45Lo, 1) + PairSum(p67Lo, w67Lo, 1) + vRnd.GetElement(0)) >> shift;
        int r2 = (PairSum(p01Lo, w01Lo, 2) + PairSum(p23Lo, w23Lo, 2) + PairSum(p45Lo, w45Lo, 2) + PairSum(p67Lo, w67Lo, 2) + vRnd.GetElement(0)) >> shift;
        int r3 = (PairSum(p01Lo, w01Lo, 3) + PairSum(p23Lo, w23Lo, 3) + PairSum(p45Lo, w45Lo, 3) + PairSum(p67Lo, w67Lo, 3) + vRnd.GetElement(0)) >> shift;
        int r4 = (PairSum(p01Hi, w01Hi, 0) + PairSum(p23Hi, w23Hi, 0) + PairSum(p45Hi, w45Hi, 0) + PairSum(p67Hi, w67Hi, 0) + vRnd.GetElement(0)) >> shift;
        int r5 = (PairSum(p01Hi, w01Hi, 1) + PairSum(p23Hi, w23Hi, 1) + PairSum(p45Hi, w45Hi, 1) + PairSum(p67Hi, w67Hi, 1) + vRnd.GetElement(0)) >> shift;
        int r6 = (PairSum(p01Hi, w01Hi, 2) + PairSum(p23Hi, w23Hi, 2) + PairSum(p45Hi, w45Hi, 2) + PairSum(p67Hi, w67Hi, 2) + vRnd.GetElement(0)) >> shift;
        int r7 = (PairSum(p01Hi, w01Hi, 3) + PairSum(p23Hi, w23Hi, 3) + PairSum(p45Hi, w45Hi, 3) + PairSum(p67Hi, w67Hi, 3) + vRnd.GetElement(0)) >> shift;
        return Vector128.Create(
            (short)Math.Clamp(r0, short.MinValue, short.MaxValue), (short)Math.Clamp(r1, short.MinValue, short.MaxValue),
            (short)Math.Clamp(r2, short.MinValue, short.MaxValue), (short)Math.Clamp(r3, short.MinValue, short.MaxValue),
            (short)Math.Clamp(r4, short.MinValue, short.MaxValue), (short)Math.Clamp(r5, short.MinValue, short.MaxValue),
            (short)Math.Clamp(r6, short.MinValue, short.MaxValue), (short)Math.Clamp(r7, short.MinValue, short.MaxValue));
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ApplyWarpBlockByteVector128(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<byte> refPlane, int refW, int refH,
        int bx4, int by4, int bw4, int bh4, int ssHor, int ssVer, in Av1WarpParams wm)
    {
        if (!BitConverter.IsLittleEndian) ThrowLittleEndianRequired();
        int hMul = 4 >> ssHor, vMul = 4 >> ssVer, w = bw4 * hMul, h = bh4 * vMul;
        int rw = (refW + ssHor) >> ssHor, rh = (refH + ssVer) >> ssVer;
        byte* emu = stackalloc byte[15 * 15];
        short* mid = stackalloc short[15 * 8];
        Vector128<int> vHRnd = Vector128.Create(4), vVRnd1024 = Vector128.Create(1024), vVRnd64 = Vector128.Create(64);
        Vector128<byte> hm01 = HMask01, hm23 = HMask23, hm45 = HMask45, hm67 = HMask67;
        bool hFixedRow = wm.Beta == 0, vFixedRow = wm.Delta == 0;
        int alpha = wm.Alpha, beta = wm.Beta, gamma = wm.Gamma, delta = wm.Delta;

        fixed (short* filterLut = WarpFiltersInt16)
        fixed (byte* pRefBase = refPlane.RawArray)
        fixed (byte* pDstBase = dstPlane?.RawArray)
        fixed (short* pTmpBase = dstTmp)
        {
            int* filterPairs = (int*)filterLut;
            byte* pRef = pRefBase + refPlane.OriginOffset;
            byte* pDst = pDstBase is not null && dstPlane is not null ? pDstBase + dstPlane.OriginOffset : null;
            int refStride = refPlane.Stride, dstStride = dstPlane?.Stride ?? 0;

            for (int y = 0; y < h; y += 8)
            {
                int srcY = (by4 * 4) + ((y + 4) << ssVer);
                long mat3Y = ((long)wm.M3 * srcY) + wm.M0, mat5Y = ((long)wm.M5 * srcY) + wm.M1;
                for (int x = 0; x < w; x += 8)
                {
                    int srcX = (bx4 * 4) + ((x + 4) << ssHor);
                    long mvx = (((long)wm.M2 * srcX) + mat3Y) >> ssHor;
                    long mvy = (((long)wm.M4 * srcX) + mat5Y) >> ssVer;
                    int dx = (int)(mvx >> 16) - 4, dy = (int)(mvy >> 16) - 4;
                    int mx = (((int)mvx & 0xFFFF) - (alpha * 4) - (beta * 7)) & ~0x3F;
                    int my = (((int)mvy & 0xFFFF) - (gamma * 4) - (delta * 4)) & ~0x3F;

                    bool needEmu = dx < 3 || dx > rw - 12 || dy < 3 || dy > rh - 12;
                    if (needEmu)
                    {
                        long ly0 = (long)dy - 3, lx0 = (long)dx - 3;
                        for (int ej = 0; ej < 15; ej++)
                        {
                            byte* srcRow = pRef + ((long)(int)Math.Clamp(ly0 + ej, 0L, rh - 1) * refStride);
                            byte* dstRow = emu + (ej * 15);
                            if (dx >= 3 && dx <= rw - 12)
                            {
                                Unsafe.WriteUnaligned(dstRow, Unsafe.ReadUnaligned<ulong>(srcRow + dx - 3));
                                Unsafe.WriteUnaligned(dstRow + 7, Unsafe.ReadUnaligned<ulong>(srcRow + dx + 4));
                            }
                            else
                            {
                                for (int ei = 0; ei < 15; ei++) dstRow[ei] = srcRow[(int)Math.Clamp(lx0 + ei, 0L, rw - 1)];
                            }
                        }
                    }

                    Vector128<short> hw01L = default, hw01H = default, hw23L = default, hw23H = default, hw45L = default, hw45H = default, hw67L = default, hw67H = default;
                    if (hFixedRow) LoadFilterPairs4x2(filterPairs, mx, alpha, out hw01L, out hw01H, out hw23L, out hw23H, out hw45L, out hw45H, out hw67L, out hw67H);
                    int curMx = mx;
                    for (int j = 0; j < 15; j++, curMx += beta)
                    {
                        if (!hFixedRow) LoadFilterPairs4x2(filterPairs, curMx, alpha, out hw01L, out hw01H, out hw23L, out hw23H, out hw45L, out hw45H, out hw67L, out hw67H);
                        byte* rowPtr = needEmu ? (emu + (j * 15)) : (pRef + ((long)(dy + j - 3) * refStride) + dx - 3);
                        Vector128<short> h01L, h01H, h23L, h23H, h45L, h45H, h67L, h67H;
                        if (Ssse3.IsSupported)
                        {
                            Vector128<byte> r16 = Vector128.Create(Unsafe.ReadUnaligned<ulong>(rowPtr), Unsafe.ReadUnaligned<ulong>(rowPtr + 7)).AsByte();
                            Vector128<byte> z = Vector128<byte>.Zero;
                            Vector128<byte> p01 = Ssse3.Shuffle(r16, hm01), p23 = Ssse3.Shuffle(r16, hm23);
                            Vector128<byte> p45 = Ssse3.Shuffle(r16, hm45), p67 = Ssse3.Shuffle(r16, hm67);
                            h01L = Sse2.UnpackLow(p01, z).AsInt16(); h01H = Sse2.UnpackHigh(p01, z).AsInt16();
                            h23L = Sse2.UnpackLow(p23, z).AsInt16(); h23H = Sse2.UnpackHigh(p23, z).AsInt16();
                            h45L = Sse2.UnpackLow(p45, z).AsInt16(); h45H = Sse2.UnpackHigh(p45, z).AsInt16();
                            h67L = Sse2.UnpackLow(p67, z).AsInt16(); h67H = Sse2.UnpackHigh(p67, z).AsInt16();
                        }
                        else
                        {
                            // Zero-ShuffleNative path for x86-64-v1 (SSE2) & ARM64/WASM portable fallback.
                            Vector128<short> t0 = LoadU8ToI16Vec128(rowPtr + 0), t1 = LoadU8ToI16Vec128(rowPtr + 1);
                            Vector128<short> t2 = LoadU8ToI16Vec128(rowPtr + 2), t3 = LoadU8ToI16Vec128(rowPtr + 3);
                            Vector128<short> t4 = LoadU8ToI16Vec128(rowPtr + 4), t5 = LoadU8ToI16Vec128(rowPtr + 5);
                            Vector128<short> t6 = LoadU8ToI16Vec128(rowPtr + 6), t7 = LoadU8ToI16Vec128(rowPtr + 7);
                            if (Sse2.IsSupported)
                            {
                                h01L = Sse2.UnpackLow(t0, t1); h01H = Sse2.UnpackHigh(t0, t1);
                                h23L = Sse2.UnpackLow(t2, t3); h23H = Sse2.UnpackHigh(t2, t3);
                                h45L = Sse2.UnpackLow(t4, t5); h45H = Sse2.UnpackHigh(t4, t5);
                                h67L = Sse2.UnpackLow(t6, t7); h67H = Sse2.UnpackHigh(t6, t7);
                            }
                            else
                            {
                                h01L = Vector128.Create(t0.GetElement(0), t1.GetElement(0), t0.GetElement(1), t1.GetElement(1), t0.GetElement(2), t1.GetElement(2), t0.GetElement(3), t1.GetElement(3));
                                h01H = Vector128.Create(t0.GetElement(4), t1.GetElement(4), t0.GetElement(5), t1.GetElement(5), t0.GetElement(6), t1.GetElement(6), t0.GetElement(7), t1.GetElement(7));
                                h23L = Vector128.Create(t2.GetElement(0), t3.GetElement(0), t2.GetElement(1), t3.GetElement(1), t2.GetElement(2), t3.GetElement(2), t2.GetElement(3), t3.GetElement(3));
                                h23H = Vector128.Create(t2.GetElement(4), t3.GetElement(4), t2.GetElement(5), t3.GetElement(5), t2.GetElement(6), t3.GetElement(6), t2.GetElement(7), t3.GetElement(7));
                                h45L = Vector128.Create(t4.GetElement(0), t5.GetElement(0), t4.GetElement(1), t5.GetElement(1), t4.GetElement(2), t5.GetElement(2), t4.GetElement(3), t5.GetElement(3));
                                h45H = Vector128.Create(t4.GetElement(4), t5.GetElement(4), t4.GetElement(5), t5.GetElement(5), t4.GetElement(6), t5.GetElement(6), t4.GetElement(7), t5.GetElement(7));
                                h67L = Vector128.Create(t6.GetElement(0), t7.GetElement(0), t6.GetElement(1), t7.GetElement(1), t6.GetElement(2), t7.GetElement(2), t6.GetElement(3), t7.GetElement(3));
                                h67H = Vector128.Create(t6.GetElement(4), t7.GetElement(4), t6.GetElement(5), t7.GetElement(5), t6.GetElement(6), t7.GetElement(6), t6.GetElement(7), t7.GetElement(7));
                            }
                        }
                        WarpDot8x8Vector128(h01L, h01H, h23L, h23H, h45L, h45H, h67L, h67H, hw01L, hw01H, hw23L, hw23H, hw45L, hw45H, hw67L, hw67H, vHRnd, 3).StoreUnsafe(ref *(mid + (j * 8)));
                    }

                    Vector128<short> vw01L = default, vw01H = default, vw23L = default, vw23H = default, vw45L = default, vw45H = default, vw67L = default, vw67H = default;
                    if (vFixedRow) LoadFilterPairs4x2(filterPairs, my, gamma, out vw01L, out vw01H, out vw23L, out vw23H, out vw45L, out vw45H, out vw67L, out vw67H);
                    int dstColX = dstX + x, dstBaseY = dstY + y, curMy = my;
                    for (int j = 0; j < 8; j++, curMy += delta)
                    {
                        if (!vFixedRow) LoadFilterPairs4x2(filterPairs, curMy, gamma, out vw01L, out vw01H, out vw23L, out vw23H, out vw45L, out vw45H, out vw67L, out vw67H);
                        short* mb = mid + (j * 8);
                        Vector128<short> m0 = Vector128.LoadUnsafe(ref mb[0]), m1 = Vector128.LoadUnsafe(ref mb[8]);
                        Vector128<short> m2 = Vector128.LoadUnsafe(ref mb[16]), m3 = Vector128.LoadUnsafe(ref mb[24]);
                        Vector128<short> m4 = Vector128.LoadUnsafe(ref mb[32]), m5 = Vector128.LoadUnsafe(ref mb[40]);
                        Vector128<short> m6 = Vector128.LoadUnsafe(ref mb[48]), m7 = Vector128.LoadUnsafe(ref mb[56]);
                        Vector128<short> p01L, p01H, p23L, p23H, p45L, p45H, p67L, p67H;
                        if (Sse2.IsSupported)
                        {
                            p01L = Sse2.UnpackLow(m0, m1); p01H = Sse2.UnpackHigh(m0, m1);
                            p23L = Sse2.UnpackLow(m2, m3); p23H = Sse2.UnpackHigh(m2, m3);
                            p45L = Sse2.UnpackLow(m4, m5); p45H = Sse2.UnpackHigh(m4, m5);
                            p67L = Sse2.UnpackLow(m6, m7); p67H = Sse2.UnpackHigh(m6, m7);
                        }
                        else
                        {
                            p01L = Vector128.Create(m0.GetElement(0), m1.GetElement(0), m0.GetElement(1), m1.GetElement(1), m0.GetElement(2), m1.GetElement(2), m0.GetElement(3), m1.GetElement(3));
                            p01H = Vector128.Create(m0.GetElement(4), m1.GetElement(4), m0.GetElement(5), m1.GetElement(5), m0.GetElement(6), m1.GetElement(6), m0.GetElement(7), m1.GetElement(7));
                            p23L = Vector128.Create(m2.GetElement(0), m3.GetElement(0), m2.GetElement(1), m3.GetElement(1), m2.GetElement(2), m3.GetElement(2), m2.GetElement(3), m3.GetElement(3));
                            p23H = Vector128.Create(m2.GetElement(4), m3.GetElement(4), m2.GetElement(5), m3.GetElement(5), m2.GetElement(6), m3.GetElement(6), m2.GetElement(7), m3.GetElement(7));
                            p45L = Vector128.Create(m4.GetElement(0), m5.GetElement(0), m4.GetElement(1), m5.GetElement(1), m4.GetElement(2), m5.GetElement(2), m4.GetElement(3), m5.GetElement(3));
                            p45H = Vector128.Create(m4.GetElement(4), m5.GetElement(4), m4.GetElement(5), m5.GetElement(5), m4.GetElement(6), m5.GetElement(6), m4.GetElement(7), m5.GetElement(7));
                            p67L = Vector128.Create(m6.GetElement(0), m7.GetElement(0), m6.GetElement(1), m7.GetElement(1), m6.GetElement(2), m7.GetElement(2), m6.GetElement(3), m7.GetElement(3));
                            p67H = Vector128.Create(m6.GetElement(4), m7.GetElement(4), m6.GetElement(5), m7.GetElement(5), m6.GetElement(6), m7.GetElement(6), m6.GetElement(7), m7.GetElement(7));
                        }
                        Vector128<short> s16 = WarpDot8x8Vector128(
                            p01L, p01H, p23L, p23H, p45L, p45H, p67L, p67H,
                            vw01L, vw01H, vw23L, vw23H, vw45L, vw45H, vw67L, vw67H,
                            pDst is not null ? vVRnd1024 : vVRnd64, pDst is not null ? 11 : 7);
                        if (pDst is not null)
                            Unsafe.WriteUnaligned(pDst + ((long)(dstBaseY + j) * dstStride) + dstColX, PackBytes8Vector128(s16));
                        else
                            s16.StoreUnsafe(ref *(pTmpBase + ((long)(y + j) * tmpStride) + x));
                    }
                }
            }
        }
    }
}
