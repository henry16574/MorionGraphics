using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcIntraPrediction
{
    /// <summary>AVX2 / SSE4.1 / 跨平台 Vector128 位元級一致 HEVC Planar 幀內預測。</summary>
    internal static void PredictPlanarSimd(
        ReadOnlySpan<int> pTop, ReadOnlySpan<int> pLeft, int nTbS, int log2S, ushort[] dst, int dstStride)
    {
        if (nTbS < 4)
        {
            PredictPlanarScalar(pTop, pLeft, nTbS, log2S, dst, dstStride);
            return;
        }

        int topRight = pTop[nTbS + 1];
        int botLeft = pLeft[nTbS + 1];
        int shift = log2S + 1;
        ref int topRef = ref MemoryMarshal.GetReference(pTop);
        ref int leftRef = ref MemoryMarshal.GetReference(pLeft);
        ref ushort dstRef = ref MemoryMarshal.GetArrayDataReference(dst);

        if (Avx2.IsSupported && nTbS >= 8)
        {
            Vector256<int> vIdx = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
            Vector256<int> vN = Vector256.Create(nTbS);
            Vector256<int> vNm1 = Vector256.Create(nTbS - 1);
            Vector256<int> vTr = Vector256.Create(topRight);
            Vector256<int> v8 = Vector256.Create(8);

            for (int y = 0; y < nTbS; y++)
            {
                int rowOff = y * dstStride;
                int left = Unsafe.Add(ref leftRef, y + 1);
                int y1 = y + 1;
                int yInv = nTbS - 1 - y;
                Vector256<int> vLeft = Vector256.Create(left);
                Vector256<int> vYInv = Vector256.Create(yInv);
                Vector256<int> vBotTerm = Vector256.Create((y1 * botLeft) + nTbS);

                Vector256<int> vx = vIdx;
                for (int x = 0; x < nTbS; x += 8, vx = Avx2.Add(vx, v8))
                {
                    Vector256<int> xInv = Avx2.Subtract(vNm1, vx);
                    Vector256<int> x1 = Avx2.Add(vx, Vector256.Create(1));
                    Vector256<int> topVec = Vector256.LoadUnsafe(ref Unsafe.Add(ref topRef, x + 1));
                    Vector256<int> sum = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(xInv, vLeft), Avx2.MultiplyLow(x1, vTr)),
                        Avx2.Add(Avx2.MultiplyLow(vYInv, topVec), vBotTerm));
                    Vector256<int> val = sum >> shift;
                    Vector128<ushort> u16 = Sse41.PackUnsignedSaturate(val.GetLower(), val.GetUpper());
                    u16.StoreUnsafe(ref Unsafe.Add(ref dstRef, rowOff + x));
                }
            }
            return;
        }

        if (Sse41.IsSupported && nTbS >= 4)
        {
            Vector128<int> vIdx = Vector128.Create(0, 1, 2, 3);
            Vector128<int> vN = Vector128.Create(nTbS);
            Vector128<int> vNm1 = Vector128.Create(nTbS - 1);
            Vector128<int> vTr = Vector128.Create(topRight);
            Vector128<int> v4 = Vector128.Create(4);

            for (int y = 0; y < nTbS; y++)
            {
                int rowOff = y * dstStride;
                int left = Unsafe.Add(ref leftRef, y + 1);
                int y1 = y + 1;
                int yInv = nTbS - 1 - y;
                Vector128<int> vLeft = Vector128.Create(left);
                Vector128<int> vYInv = Vector128.Create(yInv);
                Vector128<int> vBotTerm = Vector128.Create((y1 * botLeft) + nTbS);

                Vector128<int> vx = vIdx;
                for (int x = 0; x < nTbS; x += 4, vx = Sse2.Add(vx, v4))
                {
                    Vector128<int> xInv = Sse2.Subtract(vNm1, vx);
                    Vector128<int> x1 = Sse2.Add(vx, Vector128.Create(1));
                    Vector128<int> topVec = Vector128.LoadUnsafe(ref Unsafe.Add(ref topRef, x + 1));
                    Vector128<int> sum = Sse2.Add(
                        Sse2.Add(Sse41.MultiplyLow(xInv, vLeft), Sse41.MultiplyLow(x1, vTr)),
                        Sse2.Add(Sse41.MultiplyLow(vYInv, topVec), vBotTerm));
                    Vector128<int> val = sum >> shift;
                    Vector128<ushort> u16 = Sse41.PackUnsignedSaturate(val, val);
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dstRef, rowOff + x)), u16.AsUInt64().ToScalar());
                }
            }
            return;
        }

        if (!Avx2.IsSupported && !Sse41.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && nTbS >= 4)
        {
            PredictPlanarVector128(pTop, pLeft, nTbS, shift, topRight, botLeft, dst, dstStride);
            return;
        }

        PredictPlanarScalar(pTop, pLeft, nTbS, log2S, dst, dstStride);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PredictPlanarVector128(
        ReadOnlySpan<int> pTop, ReadOnlySpan<int> pLeft, int nTbS, int shift, int topRight, int botLeft, ushort[] dst, int dstStride)
    {
        ref int topRef = ref MemoryMarshal.GetReference(pTop);
        ref int leftRef = ref MemoryMarshal.GetReference(pLeft);
        ref ushort dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        Vector128<int> vIdx = Vector128.Create(0, 1, 2, 3);
        Vector128<int> vNm1 = Vector128.Create(nTbS - 1);
        Vector128<int> vTr = Vector128.Create(topRight);
        Vector128<int> v4 = Vector128.Create(4);
        Vector128<int> v1 = Vector128.Create(1);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMaxU16 = Vector128.Create(65535);

        for (int y = 0; y < nTbS; y++)
        {
            int rowOff = y * dstStride;
            int left = Unsafe.Add(ref leftRef, y + 1);
            int yInv = nTbS - 1 - y;
            Vector128<int> vLeft = Vector128.Create(left);
            Vector128<int> vYInv = Vector128.Create(yInv);
            Vector128<int> vBotTerm = Vector128.Create(((y + 1) * botLeft) + nTbS);
            Vector128<int> vx = vIdx;
            for (int x = 0; x < nTbS; x += 4, vx += v4)
            {
                Vector128<int> xInv = vNm1 - vx;
                Vector128<int> x1 = vx + v1;
                Vector128<int> topVec = Vector128.LoadUnsafe(ref Unsafe.Add(ref topRef, x + 1));
                Vector128<int> sum = (xInv * vLeft) + (x1 * vTr) + (vYInv * topVec) + vBotTerm;
                Vector128<uint> val = Vector128.Min(vMaxU16, Vector128.Max(vZero, Vector128.ShiftRightArithmetic(sum, shift))).AsUInt32();
                Vector128<ushort> u16 = Vector128.Narrow(val, val);
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dstRef, rowOff + x)), u16.AsUInt64().ToScalar());
            }
        }
    }

    /// <summary>AVX2 / 跨平台 Vector128 位元級一致 HEVC Angular（垂直 18..34 與水平 2..17）幀內預測。</summary>
    internal static void PredictAngularSimd(
        ReadOnlySpan<int> pTop,
        ReadOnlySpan<int> pLeft,
        int nTbS,
        int mode,
        bool isLuma,
        bool disableFilter,
        int maxVal,
        ushort[] dst,
        int dstStride)
    {
        if (nTbS < 8)
        {
            PredictAngularScalar(pTop, pLeft, nTbS, mode, isLuma, disableFilter, maxVal, dst, dstStride);
            return;
        }

        int angle = IntraPredAngle[mode - 2];
        bool isVertical = mode >= 18;
        int refLen = (nTbS * 2) + 1;
        Span<int> refMain = stackalloc int[refLen + nTbS + 2];
        int mainBase = nTbS + 1;
        ref int refMainPtr = ref MemoryMarshal.GetReference(refMain);
        ref ushort dstRef = ref MemoryMarshal.GetArrayDataReference(dst);

        if (isVertical)
        {
            pTop.Slice(0, refLen).CopyTo(refMain.Slice(mainBase, refLen));
            if (angle < 0)
            {
                int inv = InvAngle[mode - 11];
                int minIdx = (nTbS * angle) >> 5;
                for (int x = minIdx; x <= -1; x++)
                {
                    int srcIdx = ((x * inv) + 128) >> 8;
                    refMain[mainBase + x] = pLeft[Math.Clamp(srcIdx, 0, nTbS * 2)];
                }
            }

            if (Avx2.IsSupported)
            {
                Vector256<int> v16 = Vector256.Create(16);
                for (int y = 0; y < nTbS; y++)
                {
                    int prod = (y + 1) * angle;
                    int iIdx = prod >> 5;
                    int iFact = prod & 31;
                    int rowOff = y * dstStride;
                    int rBase = mainBase + iIdx + 1;

                    if (iFact != 0)
                    {
                        Vector256<int> w0 = Vector256.Create(32 - iFact);
                        Vector256<int> w1 = Vector256.Create(iFact);
                        for (int x = 0; x < nTbS; x += 8)
                        {
                            Vector256<int> a0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x));
                            Vector256<int> a1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x + 1));
                            Vector256<int> val = Avx2.Add(Avx2.Add(Avx2.MultiplyLow(w0, a0), Avx2.MultiplyLow(w1, a1)), v16) >> 5;
                            Sse41.PackUnsignedSaturate(val.GetLower(), val.GetUpper()).StoreUnsafe(ref Unsafe.Add(ref dstRef, rowOff + x));
                        }
                    }
                    else
                    {
                        for (int x = 0; x < nTbS; x += 8)
                        {
                            Vector256<int> a0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x));
                            Sse41.PackUnsignedSaturate(a0.GetLower(), a0.GetUpper()).StoreUnsafe(ref Unsafe.Add(ref dstRef, rowOff + x));
                        }
                    }
                }
            }
            else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                PredictAngularVerticalVector128(ref refMainPtr, mainBase, angle, nTbS, ref dstRef, dstStride);
            }
            else
            {
                PredictAngularScalar(pTop, pLeft, nTbS, mode, isLuma, disableFilter, maxVal, dst, dstStride);
                return;
            }

            if (mode == 26 && isLuma && nTbS < 32 && !disableFilter)
            {
                for (int y = 0; y < nTbS; y++)
                    dst[y * dstStride] = (ushort)Math.Clamp(pTop[1] + ((pLeft[y + 1] - pLeft[0]) >> 1), 0, maxVal);
            }
            return;
        }

        // Horizontal modes (2..17)
        if (mode == 10)
        {
            for (int y = 0; y < nTbS; y++)
                dst.AsSpan(y * dstStride, nTbS).Fill((ushort)pLeft[y + 1]);
            if (isLuma && nTbS < 32 && !disableFilter)
            {
                for (int x = 0; x < nTbS; x++)
                    dst[x] = (ushort)Math.Clamp(pLeft[1] + ((pTop[x + 1] - pTop[0]) >> 1), 0, maxVal);
            }
            return;
        }

        pLeft.Slice(0, refLen).CopyTo(refMain.Slice(mainBase, refLen));
        if (angle < 0)
        {
            int inv = InvAngle[mode - 11];
            int minIdx = (nTbS * angle) >> 5;
            for (int x = minIdx; x <= -1; x++)
            {
                int srcIdx = ((x * inv) + 128) >> 8;
                refMain[mainBase + x] = pTop[Math.Clamp(srcIdx, 0, nTbS * 2)];
            }
        }

        // Hoist per-column (iIdx, iFact) computation outside the y loop.
        Span<int> iIdxArr = stackalloc int[nTbS];
        Span<int> iFactArr = stackalloc int[nTbS];
        for (int x = 0; x < nTbS; x++)
        {
            int prod = (x + 1) * angle;
            iIdxArr[x] = mainBase + (prod >> 5) + 1;
            iFactArr[x] = prod & 31;
        }

        for (int y = 0; y < nTbS; y++)
        {
            int rowOff = y * dstStride;
            for (int x = 0; x < nTbS; x++)
            {
                int r = iIdxArr[x] + y;
                int f = iFactArr[x];
                int val = f != 0
                    ? ((((32 - f) * Unsafe.Add(ref refMainPtr, r)) + (f * Unsafe.Add(ref refMainPtr, r + 1)) + 16) >> 5)
                    : Unsafe.Add(ref refMainPtr, r);
                Unsafe.Add(ref dstRef, rowOff + x) = (ushort)val;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PredictAngularVerticalVector128(
        ref int refMainPtr, int mainBase, int angle, int nTbS, ref ushort dstRef, int dstStride)
    {
        Vector128<int> v16 = Vector128.Create(16);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMaxU16 = Vector128.Create(65535);
        for (int y = 0; y < nTbS; y++)
        {
            int prod = (y + 1) * angle;
            int iIdx = prod >> 5;
            int iFact = prod & 31;
            int rowOff = y * dstStride;
            int rBase = mainBase + iIdx + 1;
            if (iFact != 0)
            {
                Vector128<int> w0 = Vector128.Create(32 - iFact);
                Vector128<int> w1 = Vector128.Create(iFact);
                for (int x = 0; x < nTbS; x += 4)
                {
                    Vector128<int> a0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x));
                    Vector128<int> a1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x + 1));
                    Vector128<int> prodSum = Sse41.IsSupported
                        ? Sse2.Add(Sse2.Add(Sse41.MultiplyLow(w0, a0), Sse41.MultiplyLow(w1, a1)), v16)
                        : (w0 * a0) + (w1 * a1) + v16;
                    Vector128<int> val = Vector128.ShiftRightArithmetic(prodSum, 5);
                    Vector128<ushort> u16 = Sse41.IsSupported
                        ? Sse41.PackUnsignedSaturate(val, val)
                        : Vector128.Narrow(Vector128.Min(vMaxU16, Vector128.Max(vZero, val)).AsUInt32(), Vector128.Min(vMaxU16, Vector128.Max(vZero, val)).AsUInt32());
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dstRef, rowOff + x)), u16.AsUInt64().ToScalar());
                }
            }
            else
            {
                for (int x = 0; x < nTbS; x += 4)
                {
                    Vector128<int> a0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref refMainPtr, rBase + x));
                    Vector128<ushort> u16 = Sse41.IsSupported
                        ? Sse41.PackUnsignedSaturate(a0, a0)
                        : Vector128.Narrow(Vector128.Min(vMaxU16, Vector128.Max(vZero, a0)).AsUInt32(), Vector128.Min(vMaxU16, Vector128.Max(vZero, a0)).AsUInt32());
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dstRef, rowOff + x)), u16.AsUInt64().ToScalar());
                }
            }
        }
    }
}
