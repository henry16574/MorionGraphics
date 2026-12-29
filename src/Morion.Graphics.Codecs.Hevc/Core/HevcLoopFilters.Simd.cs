using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcLoopFilters
{
    /// <summary>檢查 CTU 對應之 4×4 網格內是否完全無 PCM 旁路與 TransquantBypass 區塊。</summary>
    private static bool CtuHasNoPcmOrBypass(HevcFrameBuffer fb, int x0, int y0, int bw, int bh, int subW, int subH)
    {
        bool bypassPcm = fb.Sps.PcmLoopFilterDisabled;
        int lx0 = (x0 * subW) >> 2;
        int ly0 = (y0 * subH) >> 2;
        int lx1 = Math.Min(fb.GridW4, (((x0 + bw - 1) * subW) >> 2) + 1);
        int ly1 = Math.Min(fb.GridH4, (((y0 + bh - 1) * subH) >> 2) + 1);
        ref byte pcmRef = ref MemoryMarshal.GetArrayDataReference(fb.PcmFlag);
        ref byte tqbRef = ref MemoryMarshal.GetArrayDataReference(fb.TransquantBypass);
        int gw = fb.GridW4;

        for (int gy = ly0; gy < ly1; gy++)
        {
            int row = gy * gw;
            for (int gx = lx0; gx < lx1; gx++)
            {
                int idx = row + gx;
                if ((bypassPcm && Unsafe.Add(ref pcmRef, idx) != 0) || Unsafe.Add(ref tqbRef, idx) != 0)
                    return false;
            }
        }
        return true;
    }

    /// <summary>AVX2 16-pixel SAO Band Offset (BO) 向量核心（8/10/12-bit 位元級一致）。</summary>
    internal static void ApplySaoBoAvx2(
        ushort[] src, ushort[] dst, int w, int x0, int y0, int bw, int bh,
        int bd, int bandPos, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        int bandShift = bd - 5;
        ref ushort srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref ushort dstBase = ref MemoryMarshal.GetArrayDataReference(dst);

        Vector256<short> vB0 = Vector256.Create((short)(bandPos & 31));
        Vector256<short> vB1 = Vector256.Create((short)((bandPos + 1) & 31));
        Vector256<short> vB2 = Vector256.Create((short)((bandPos + 2) & 31));
        Vector256<short> vB3 = Vector256.Create((short)((bandPos + 3) & 31));
        Vector256<short> vO0 = Vector256.Create((short)o0);
        Vector256<short> vO1 = Vector256.Create((short)o1);
        Vector256<short> vO2 = Vector256.Create((short)o2);
        Vector256<short> vO3 = Vector256.Create((short)o3);
        Vector256<short> vZero = Vector256<short>.Zero;
        Vector256<short> vMax = Vector256.Create((short)maxVal);

        int xEnd = x0 + bw;
        for (int y = y0; y < y0 + bh; y++)
        {
            int row = y * w;
            int x = x0;
            for (; x + 16 <= xEnd; x += 16)
            {
                nuint off = (nuint)(row + x);
                Vector256<short> s = Vector256.LoadUnsafe(ref Unsafe.As<ushort, short>(ref srcBase), off);
                Vector256<short> band = (bandShift switch
                {
                    3 => Avx2.ShiftRightLogical(s.AsUInt16(), 3),
                    5 => Avx2.ShiftRightLogical(s.AsUInt16(), 5),
                    7 => Avx2.ShiftRightLogical(s.AsUInt16(), 7),
                    _ => Avx2.ShiftRightLogical(s.AsUInt16(), Vector128.CreateScalar((ulong)bandShift).AsUInt16())
                }).AsInt16();
                Vector256<short> offVec = Avx2.And(Avx2.CompareEqual(band, vB0), vO0);
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(band, vB1), vO1));
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(band, vB2), vO2));
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(band, vB3), vO3));
                Vector256<short> res = Avx2.Max(vZero, Avx2.Min(vMax, Avx2.Add(s, offVec)));
                res.StoreUnsafe(ref Unsafe.As<ushort, short>(ref dstBase), off);
            }
            for (; x < xEnd; x++)
            {
                int s = Unsafe.Add(ref srcBase, row + x);
                int b = s >> bandShift;
                int d = b == (bandPos & 31) ? o0
                    : b == ((bandPos + 1) & 31) ? o1
                    : b == ((bandPos + 2) & 31) ? o2
                    : b == ((bandPos + 3) & 31) ? o3 : 0;
                int v = s + d;
                Unsafe.Add(ref dstBase, row + x) = (ushort)(v < 0 ? 0 : (v > maxVal ? maxVal : v));
            }
        }
    }

    /// <summary>AVX2 16-pixel SAO Edge Offset (EO0..EO3) 向量核心（8/10/12-bit 位元級一致）。</summary>
    internal static void ApplySaoEoAvx2(
        ushort[] src, ushort[] dst, int w, int h, int x0, int y0, int bw, int bh,
        int bd, int dx, int dy, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        ref ushort srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref ushort dstBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref short sRef = ref Unsafe.As<ushort, short>(ref srcBase);
        ref short dRef = ref Unsafe.As<ushort, short>(ref dstBase);

        Vector256<short> vTwo = Vector256.Create((short)2);
        Vector256<short> vIdx0 = Vector256<short>.Zero;
        Vector256<short> vIdx1 = Vector256.Create((short)1);
        Vector256<short> vIdx3 = Vector256.Create((short)3);
        Vector256<short> vIdx4 = Vector256.Create((short)4);
        Vector256<short> vO0 = Vector256.Create((short)o0);
        Vector256<short> vO1 = Vector256.Create((short)o1);
        Vector256<short> vO2 = Vector256.Create((short)o2);
        Vector256<short> vO3 = Vector256.Create((short)o3);
        Vector256<short> vZero = Vector256<short>.Zero;
        Vector256<short> vMax = Vector256.Create((short)maxVal);

        int yStart = Math.Max(y0, Math.Max(dy, -dy));
        int yStop = Math.Min(y0 + bh, Math.Min(h - dy, h + dy));
        int xMin = Math.Max(x0, Math.Max(dx, -dx));
        int xMax = Math.Min(x0 + bw, Math.Min(w - dx, w + dx));
        int nOff1 = (-dy * w) - dx;
        int nOff2 = (dy * w) + dx;

        for (int y = yStart; y < yStop; y++)
        {
            int row = y * w;
            int x = xMin;
            for (; x + 16 <= xMax; x += 16)
            {
                int idx = row + x;
                Vector256<short> s = Vector256.LoadUnsafe(ref sRef, (nuint)idx);
                Vector256<short> n1 = Vector256.LoadUnsafe(ref sRef, (nuint)(idx + nOff1));
                Vector256<short> n2 = Vector256.LoadUnsafe(ref sRef, (nuint)(idx + nOff2));
                // Math.Sign(s - n) in {-1, 0, +1}: (n > s) is -1, (s > n) is -1 -> (n > s) - (s > n)
                Vector256<short> sign1 = Avx2.Subtract(Avx2.CompareGreaterThan(n1, s), Avx2.CompareGreaterThan(s, n1));
                Vector256<short> sign2 = Avx2.Subtract(Avx2.CompareGreaterThan(n2, s), Avx2.CompareGreaterThan(s, n2));
                Vector256<short> edgeIdx = Avx2.Add(vTwo, Avx2.Add(sign1, sign2));

                Vector256<short> offVec = Avx2.And(Avx2.CompareEqual(edgeIdx, vIdx0), vO0);
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(edgeIdx, vIdx1), vO1));
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(edgeIdx, vIdx3), vO2));
                offVec = Avx2.Add(offVec, Avx2.And(Avx2.CompareEqual(edgeIdx, vIdx4), vO3));

                Vector256<short> res = Avx2.Max(vZero, Avx2.Min(vMax, Avx2.Add(s, offVec)));
                res.StoreUnsafe(ref dRef, (nuint)idx);
            }
            for (; x < xMax; x++)
            {
                int idx = row + x;
                int s = Unsafe.Add(ref srcBase, idx);
                int n1 = Unsafe.Add(ref srcBase, idx + nOff1);
                int n2 = Unsafe.Add(ref srcBase, idx + nOff2);
                int edgeIdx = 2 + Math.Sign(s - n1) + Math.Sign(s - n2);
                int d = edgeIdx switch { 0 => o0, 1 => o1, 3 => o2, 4 => o3, _ => 0 };
                int v = s + d;
                Unsafe.Add(ref dstBase, idx) = (ushort)(v < 0 ? 0 : (v > maxVal ? maxVal : v));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Int(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
        Vector128<int> t1 = Sse2.UnpackHigh(r0, r1);
        Vector128<int> t2 = Sse2.UnpackLow(r2, r3);
        Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32();
    }

    /// <summary>SSE4.1 4-line 亮度去區塊濾波核心（水平與垂直邊界，強／弱濾波 100% 位元級一致）。</summary>
    internal static void FilterLumaEdge4Simd(
        ushort[] yPlane, int w, int bd, int x, int y, bool vertical,
        int beta, int tc, bool strong, bool ndP, bool ndQ, bool skipP, bool skipQ)
    {
        int maxVal = (1 << bd) - 1;
        ref ushort pBase = ref MemoryMarshal.GetArrayDataReference(yPlane);
        ref short sBase = ref Unsafe.As<ushort, short>(ref pBase);
        int base0 = (y * w) + x;

        Vector128<int> p3, p2, p1, p0, q0, q1, q2, q3;
        if (!vertical)
        {
            p3 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 - (4 * w))));
            p2 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 - (3 * w))));
            p1 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 - (2 * w))));
            p0 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 - w)));
            q0 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)base0));
            q1 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + w)));
            q2 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + (2 * w))));
            q3 = Sse41.ConvertToVector128Int32(Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + (3 * w))));
        }
        else
        {
            Vector128<short> r0 = Vector128.LoadUnsafe(ref sBase, (nuint)(base0 - 4));
            Vector128<short> r1 = Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + w - 4));
            Vector128<short> r2 = Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + (2 * w) - 4));
            Vector128<short> r3 = Vector128.LoadUnsafe(ref sBase, (nuint)(base0 + (3 * w) - 4));
            p3 = Sse41.ConvertToVector128Int32(r0);
            p2 = Sse41.ConvertToVector128Int32(r1);
            p1 = Sse41.ConvertToVector128Int32(r2);
            p0 = Sse41.ConvertToVector128Int32(r3);
            Transpose4x4Int(ref p3, ref p2, ref p1, ref p0);
            q0 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(r0, 8));
            q1 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(r1, 8));
            q2 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(r2, 8));
            q3 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(r3, 8));
            Transpose4x4Int(ref q0, ref q1, ref q2, ref q3);
        }

        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMax = Vector128.Create(maxVal);

        if (strong)
        {
            int tc2 = tc << 1;
            Vector128<int> vNegTc2 = Vector128.Create(-tc2);
            Vector128<int> vTc2 = Vector128.Create(tc2);
            Vector128<int> v2 = Vector128.Create(2);
            Vector128<int> v4 = Vector128.Create(4);

            Vector128<int> p0Out = p0, p1Out = p1, p2Out = p2;
            Vector128<int> q0Out = q0, q1Out = q1, q2Out = q2;
            if (!skipP)
            {
                Vector128<int> p0New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(p2, Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(p1, p0), q0), 1)), q1), v4), 3);
                Vector128<int> p1New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(p2, p1), Sse2.Add(p0, q0)), v2), 2);
                Vector128<int> p2New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(Sse2.ShiftLeftLogical(p3, 1), Sse2.Add(p2, Sse2.ShiftLeftLogical(p2, 1))), Sse2.Add(Sse2.Add(p1, p0), q0)), v4), 3);
                p0Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(p0, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(p0New, p0))))));
                p1Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(p1, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(p1New, p1))))));
                p2Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(p2, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(p2New, p2))))));
            }
            if (!skipQ)
            {
                Vector128<int> q0New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(p1, Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(p0, q0), q1), 1)), q2), v4), 3);
                Vector128<int> q1New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(p0, q0), Sse2.Add(q1, q2)), v2), 2);
                Vector128<int> q2New = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.Add(Sse2.Add(p0, q0), q1), Sse2.Add(Sse2.Add(q2, Sse2.ShiftLeftLogical(q2, 1)), Sse2.ShiftLeftLogical(q3, 1))), v4), 3);
                q0Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(q0, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(q0New, q0))))));
                q1Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(q1, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(q1New, q1))))));
                q2Out = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(q2, Sse41.Max(vNegTc2, Sse41.Min(vTc2, Sse2.Subtract(q2New, q2))))));
            }
            p0 = p0Out; p1 = p1Out; p2 = p2Out;
            q0 = q0Out; q1 = q1Out; q2 = q2Out;
        }
        else
        {
            Vector128<int> diff0 = Sse2.Subtract(q0, p0);
            Vector128<int> diff1 = Sse2.Subtract(q1, p1);
            Vector128<int> num = Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(diff0, Vector128.Create(9)), Sse41.MultiplyLow(diff1, Vector128.Create(3))), Vector128.Create(8));
            Vector128<int> delta = Sse2.ShiftRightArithmetic(num, 4);
            Vector128<int> dSign = Sse2.ShiftRightArithmetic(delta, 31);
            Vector128<int> absDelta = Sse2.Subtract(Sse2.Xor(delta, dSign), dSign);
            Vector128<int> active = Sse2.CompareLessThan(absDelta, Vector128.Create(tc * 10));
            Vector128<int> clamped = Sse41.Max(Vector128.Create(-tc), Sse41.Min(Vector128.Create(tc), delta));
            Vector128<int> dActive = Sse2.And(clamped, active);

            int tcHalf = tc >> 1;
            Vector128<int> vNegTcH = Vector128.Create(-tcHalf);
            Vector128<int> vTcH = Vector128.Create(tcHalf);
            Vector128<int> vOne = Vector128.Create(1);

            if (!skipP)
            {
                if (ndP)
                {
                    Vector128<int> dp1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(p2, p0), vOne), 1), p1), clamped), 1);
                    dp1 = Sse2.And(Sse41.Max(vNegTcH, Sse41.Min(vTcH, dp1)), active);
                    p1 = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(p1, dp1)));
                }
                p0 = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(p0, dActive)));
            }
            if (!skipQ)
            {
                if (ndQ)
                {
                    Vector128<int> dq1 = Sse2.ShiftRightArithmetic(Sse2.Subtract(Sse2.Subtract(Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(q2, q0), vOne), 1), q1), clamped), 1);
                    dq1 = Sse2.And(Sse41.Max(vNegTcH, Sse41.Min(vTcH, dq1)), active);
                    q1 = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Add(q1, dq1)));
                }
                q0 = Sse41.Max(vZero, Sse41.Min(vMax, Sse2.Subtract(q0, dActive)));
            }
        }

        if (!vertical)
        {
            if (!skipP)
            {
                if (strong) Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 - (3 * w))), Sse2.PackSignedSaturate(p2, p2).AsUInt64().ToScalar());
                if (strong || ndP) Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 - (2 * w))), Sse2.PackSignedSaturate(p1, p1).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 - w)), Sse2.PackSignedSaturate(p0, p0).AsUInt64().ToScalar());
            }
            if (!skipQ)
            {
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0)), Sse2.PackSignedSaturate(q0, q0).AsUInt64().ToScalar());
                if (strong || ndQ) Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + w)), Sse2.PackSignedSaturate(q1, q1).AsUInt64().ToScalar());
                if (strong) Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + (2 * w))), Sse2.PackSignedSaturate(q2, q2).AsUInt64().ToScalar());
            }
        }
        else
        {
            Transpose4x4Int(ref p3, ref p2, ref p1, ref p0);
            Transpose4x4Int(ref q0, ref q1, ref q2, ref q3);
            if (!skipP)
            {
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 - 4)), Sse2.PackSignedSaturate(p3, p3).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + w - 4)), Sse2.PackSignedSaturate(p2, p2).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + (2 * w) - 4)), Sse2.PackSignedSaturate(p1, p1).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + (3 * w) - 4)), Sse2.PackSignedSaturate(p0, p0).AsUInt64().ToScalar());
            }
            if (!skipQ)
            {
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0)), Sse2.PackSignedSaturate(q0, q0).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + w)), Sse2.PackSignedSaturate(q1, q1).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + (2 * w))), Sse2.PackSignedSaturate(q2, q2).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref sBase, base0 + (3 * w))), Sse2.PackSignedSaturate(q3, q3).AsUInt64().ToScalar());
            }
        }
        _ = beta;
    }

    /// <summary>跨平台 Vector128 8-pixel SAO Band Offset (BO) 向量核心（8/10/12-bit 位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ApplySaoBoVector128(
        ushort[] src, ushort[] dst, int w, int x0, int y0, int bw, int bh,
        int bd, int bandPos, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        int bandShift = bd - 5;
        ref ushort srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref ushort dstBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref short sRef = ref Unsafe.As<ushort, short>(ref srcBase);
        ref short dRef = ref Unsafe.As<ushort, short>(ref dstBase);

        Vector128<short> vB0 = Vector128.Create((short)(bandPos & 31));
        Vector128<short> vB1 = Vector128.Create((short)((bandPos + 1) & 31));
        Vector128<short> vB2 = Vector128.Create((short)((bandPos + 2) & 31));
        Vector128<short> vB3 = Vector128.Create((short)((bandPos + 3) & 31));
        Vector128<short> vO0 = Vector128.Create((short)o0);
        Vector128<short> vO1 = Vector128.Create((short)o1);
        Vector128<short> vO2 = Vector128.Create((short)o2);
        Vector128<short> vO3 = Vector128.Create((short)o3);
        Vector128<short> vZero = Vector128<short>.Zero;
        Vector128<short> vMax = Vector128.Create((short)maxVal);

        int xEnd = x0 + bw;
        for (int y = y0; y < y0 + bh; y++)
        {
            int row = y * w;
            int x = x0;
            for (; x + 8 <= xEnd; x += 8)
            {
                nuint off = (nuint)(row + x);
                Vector128<short> s = Vector128.LoadUnsafe(ref sRef, off);
                Vector128<short> band = (bandShift switch
                {
                    3 => s.AsUInt16() >>> 3,
                    5 => s.AsUInt16() >>> 5,
                    7 => s.AsUInt16() >>> 7,
                    _ => s.AsUInt16() >>> bandShift
                }).AsInt16();
                Vector128<short> offVec = Vector128.Equals(band, vB0) & vO0;
                offVec += Vector128.Equals(band, vB1) & vO1;
                offVec += Vector128.Equals(band, vB2) & vO2;
                offVec += Vector128.Equals(band, vB3) & vO3;
                Vector128<short> res = Vector128.Max(vZero, Vector128.Min(vMax, s + offVec));
                res.StoreUnsafe(ref dRef, off);
            }
            for (; x < xEnd; x++)
            {
                int s = Unsafe.Add(ref srcBase, row + x);
                int b = s >> bandShift;
                int d = b == (bandPos & 31) ? o0
                    : b == ((bandPos + 1) & 31) ? o1
                    : b == ((bandPos + 2) & 31) ? o2
                    : b == ((bandPos + 3) & 31) ? o3 : 0;
                int v = s + d;
                Unsafe.Add(ref dstBase, row + x) = (ushort)(v < 0 ? 0 : (v > maxVal ? maxVal : v));
            }
        }
    }

    /// <summary>跨平台 Vector128 8-pixel SAO Edge Offset (EO0..EO3) 向量核心（8/10/12-bit 位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ApplySaoEoVector128(
        ushort[] src, ushort[] dst, int w, int h, int x0, int y0, int bw, int bh,
        int bd, int dx, int dy, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        ref ushort srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref ushort dstBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref short sRef = ref Unsafe.As<ushort, short>(ref srcBase);
        ref short dRef = ref Unsafe.As<ushort, short>(ref dstBase);

        Vector128<short> vTwo = Vector128.Create((short)2);
        Vector128<short> vIdx0 = Vector128<short>.Zero;
        Vector128<short> vIdx1 = Vector128.Create((short)1);
        Vector128<short> vIdx3 = Vector128.Create((short)3);
        Vector128<short> vIdx4 = Vector128.Create((short)4);
        Vector128<short> vO0 = Vector128.Create((short)o0);
        Vector128<short> vO1 = Vector128.Create((short)o1);
        Vector128<short> vO2 = Vector128.Create((short)o2);
        Vector128<short> vO3 = Vector128.Create((short)o3);
        Vector128<short> vZero = Vector128<short>.Zero;
        Vector128<short> vMax = Vector128.Create((short)maxVal);

        int yStart = Math.Max(y0, Math.Max(dy, -dy));
        int yStop = Math.Min(y0 + bh, Math.Min(h - dy, h + dy));
        int xMin = Math.Max(x0, Math.Max(dx, -dx));
        int xMax = Math.Min(x0 + bw, Math.Min(w - dx, w + dx));
        int nOff1 = (-dy * w) - dx;
        int nOff2 = (dy * w) + dx;

        for (int y = yStart; y < yStop; y++)
        {
            int row = y * w;
            int x = xMin;
            for (; x + 8 <= xMax; x += 8)
            {
                int idx = row + x;
                Vector128<short> s = Vector128.LoadUnsafe(ref sRef, (nuint)idx);
                Vector128<short> n1 = Vector128.LoadUnsafe(ref sRef, (nuint)(idx + nOff1));
                Vector128<short> n2 = Vector128.LoadUnsafe(ref sRef, (nuint)(idx + nOff2));
                Vector128<short> sign1 = Vector128.GreaterThan(n1, s) - Vector128.GreaterThan(s, n1);
                Vector128<short> sign2 = Vector128.GreaterThan(n2, s) - Vector128.GreaterThan(s, n2);
                Vector128<short> edgeIdx = vTwo + sign1 + sign2;

                Vector128<short> offVec = Vector128.Equals(edgeIdx, vIdx0) & vO0;
                offVec += Vector128.Equals(edgeIdx, vIdx1) & vO1;
                offVec += Vector128.Equals(edgeIdx, vIdx3) & vO2;
                offVec += Vector128.Equals(edgeIdx, vIdx4) & vO3;

                Vector128<short> res = Vector128.Max(vZero, Vector128.Min(vMax, s + offVec));
                res.StoreUnsafe(ref dRef, (nuint)idx);
            }
            for (; x < xMax; x++)
            {
                int idx = row + x;
                int s = Unsafe.Add(ref srcBase, idx);
                int n1 = Unsafe.Add(ref srcBase, idx + nOff1);
                int n2 = Unsafe.Add(ref srcBase, idx + nOff2);
                int edgeIdx = 2 + Math.Sign(s - n1) + Math.Sign(s - n2);
                int d = edgeIdx switch { 0 => o0, 1 => o1, 3 => o2, 4 => o3, _ => 0 };
                int v = s + d;
                Unsafe.Add(ref dstBase, idx) = (ushort)(v < 0 ? 0 : (v > maxVal ? maxVal : v));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4IntPortable(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        if (Sse2.IsSupported)
        {
            Transpose4x4Int(ref r0, ref r1, ref r2, ref r3);
            return;
        }
        Vector128<int> c0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        Vector128<int> c1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        Vector128<int> c2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        Vector128<int> c3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = c0; r1 = c1; r2 = c2; r3 = c3;
    }

    /// <summary>跨平台 Vector128 4-line 亮度去區塊濾波核心（水平與垂直邊界，強／弱濾波 100% 位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void FilterLumaEdge4Vector128(
        ushort[] yPlane, int w, int bd, int x, int y, bool vertical,
        int tc, bool strong, bool ndP, bool ndQ, bool skipP, bool skipQ)
    {
        int maxVal = (1 << bd) - 1;
        ref ushort pBase = ref MemoryMarshal.GetArrayDataReference(yPlane);
        ref byte bBase = ref Unsafe.As<ushort, byte>(ref pBase);
        int base0 = (y * w) + x;

        Vector128<int> p3, p2, p1, p0, q0, q1, q2, q3;
        if (!vertical)
        {
            p3 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 - (4 * w)) << 1))).AsUInt16()).AsInt32();
            p2 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 - (3 * w)) << 1))).AsUInt16()).AsInt32();
            p1 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 - (2 * w)) << 1))).AsUInt16()).AsInt32();
            p0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 - w) << 1))).AsUInt16()).AsInt32();
            q0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, base0 << 1))).AsUInt16()).AsInt32();
            q1 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + w) << 1))).AsUInt16()).AsInt32();
            q2 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (2 * w)) << 1))).AsUInt16()).AsInt32();
            q3 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (3 * w)) << 1))).AsUInt16()).AsInt32();
        }
        else
        {
            p3 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 - 4) << 1))).AsUInt16()).AsInt32();
            p2 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + w - 4) << 1))).AsUInt16()).AsInt32();
            p1 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (2 * w) - 4) << 1))).AsUInt16()).AsInt32();
            p0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (3 * w) - 4) << 1))).AsUInt16()).AsInt32();
            Transpose4x4IntPortable(ref p3, ref p2, ref p1, ref p0);
            q0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, base0 << 1))).AsUInt16()).AsInt32();
            q1 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + w) << 1))).AsUInt16()).AsInt32();
            q2 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (2 * w)) << 1))).AsUInt16()).AsInt32();
            q3 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bBase, (base0 + (3 * w)) << 1))).AsUInt16()).AsInt32();
            Transpose4x4IntPortable(ref q0, ref q1, ref q2, ref q3);
        }

        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMax = Vector128.Create(maxVal);

        if (strong)
        {
            int tc2 = tc << 1;
            Vector128<int> vNegTc2 = Vector128.Create(-tc2);
            Vector128<int> vTc2 = Vector128.Create(tc2);
            Vector128<int> v2 = Vector128.Create(2);
            Vector128<int> v4 = Vector128.Create(4);

            Vector128<int> p0Out = p0, p1Out = p1, p2Out = p2;
            Vector128<int> q0Out = q0, q1Out = q1, q2Out = q2;
            if (!skipP)
            {
                Vector128<int> p0New = Vector128.ShiftRightArithmetic(p2 + ((p1 + p0 + q0) << 1) + q1 + v4, 3);
                Vector128<int> p1New = Vector128.ShiftRightArithmetic(p2 + p1 + p0 + q0 + v2, 2);
                Vector128<int> p2New = Vector128.ShiftRightArithmetic((p3 << 1) + p2 + (p2 << 1) + p1 + p0 + q0 + v4, 3);
                p0Out = Vector128.Max(vZero, Vector128.Min(vMax, p0 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, p0New - p0))));
                p1Out = Vector128.Max(vZero, Vector128.Min(vMax, p1 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, p1New - p1))));
                p2Out = Vector128.Max(vZero, Vector128.Min(vMax, p2 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, p2New - p2))));
            }
            if (!skipQ)
            {
                Vector128<int> q0New = Vector128.ShiftRightArithmetic(p1 + ((p0 + q0 + q1) << 1) + q2 + v4, 3);
                Vector128<int> q1New = Vector128.ShiftRightArithmetic(p0 + q0 + q1 + q2 + v2, 2);
                Vector128<int> q2New = Vector128.ShiftRightArithmetic(p0 + q0 + q1 + q2 + (q2 << 1) + (q3 << 1) + v4, 3);
                q0Out = Vector128.Max(vZero, Vector128.Min(vMax, q0 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, q0New - q0))));
                q1Out = Vector128.Max(vZero, Vector128.Min(vMax, q1 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, q1New - q1))));
                q2Out = Vector128.Max(vZero, Vector128.Min(vMax, q2 + Vector128.Max(vNegTc2, Vector128.Min(vTc2, q2New - q2))));
            }
            p0 = p0Out; p1 = p1Out; p2 = p2Out;
            q0 = q0Out; q1 = q1Out; q2 = q2Out;
        }
        else
        {
            Vector128<int> num = ((q0 - p0) * Vector128.Create(9)) - ((q1 - p1) * Vector128.Create(3)) + Vector128.Create(8);
            Vector128<int> delta = Vector128.ShiftRightArithmetic(num, 4);
            Vector128<int> dSign = Vector128.ShiftRightArithmetic(delta, 31);
            Vector128<int> absDelta = (delta ^ dSign) - dSign;
            Vector128<int> active = Vector128.LessThan(absDelta, Vector128.Create(tc * 10));
            Vector128<int> clamped = Vector128.Max(Vector128.Create(-tc), Vector128.Min(Vector128.Create(tc), delta));
            Vector128<int> dActive = clamped & active;

            int tcHalf = tc >> 1;
            Vector128<int> vNegTcH = Vector128.Create(-tcHalf);
            Vector128<int> vTcH = Vector128.Create(tcHalf);
            Vector128<int> vOne = Vector128.Create(1);

            if (!skipP)
            {
                if (ndP)
                {
                    Vector128<int> dp1 = Vector128.ShiftRightArithmetic(Vector128.ShiftRightArithmetic(p2 + p0 + vOne, 1) - p1 + clamped, 1);
                    dp1 = Vector128.Max(vNegTcH, Vector128.Min(vTcH, dp1)) & active;
                    p1 = Vector128.Max(vZero, Vector128.Min(vMax, p1 + dp1));
                }
                p0 = Vector128.Max(vZero, Vector128.Min(vMax, p0 + dActive));
            }
            if (!skipQ)
            {
                if (ndQ)
                {
                    Vector128<int> dq1 = Vector128.ShiftRightArithmetic(Vector128.ShiftRightArithmetic(q2 + q0 + vOne, 1) - q1 - clamped, 1);
                    dq1 = Vector128.Max(vNegTcH, Vector128.Min(vTcH, dq1)) & active;
                    q1 = Vector128.Max(vZero, Vector128.Min(vMax, q1 + dq1));
                }
                q0 = Vector128.Max(vZero, Vector128.Min(vMax, q0 - dActive));
            }
        }

        if (!vertical)
        {
            if (!skipP)
            {
                if (strong) Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 - (3 * w)) << 1), PackU16Vec128(p2));
                if (strong || ndP) Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 - (2 * w)) << 1), PackU16Vec128(p1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 - w) << 1), PackU16Vec128(p0));
            }
            if (!skipQ)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, base0 << 1), PackU16Vec128(q0));
                if (strong || ndQ) Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + w) << 1), PackU16Vec128(q1));
                if (strong) Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + (2 * w)) << 1), PackU16Vec128(q2));
            }
        }
        else
        {
            Transpose4x4IntPortable(ref p3, ref p2, ref p1, ref p0);
            Transpose4x4IntPortable(ref q0, ref q1, ref q2, ref q3);
            if (!skipP)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 - 4) << 1), PackU16Vec128(p3));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + w - 4) << 1), PackU16Vec128(p2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + (2 * w) - 4) << 1), PackU16Vec128(p1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + (3 * w) - 4) << 1), PackU16Vec128(p0));
            }
            if (!skipQ)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, base0 << 1), PackU16Vec128(q0));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + w) << 1), PackU16Vec128(q1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + (2 * w)) << 1), PackU16Vec128(q2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, (base0 + (3 * w)) << 1), PackU16Vec128(q3));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackU16Vec128(Vector128<int> v) =>
        Sse2.IsSupported
            ? Sse2.PackSignedSaturate(v, v).AsUInt64().ToScalar()
            : Vector128.Narrow(v.AsUInt32(), v.AsUInt32()).AsUInt64().ToScalar();
}
