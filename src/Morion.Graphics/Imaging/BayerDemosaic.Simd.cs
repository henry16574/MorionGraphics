using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class BayerDemosaic
{
    private const int ParallelPixelThreshold = 32768;

    private static void DemosaicFloatMalvar5x5Core(
        ReadOnlySpan<float> srcCfa, int w, int h,
        byte p00, byte p01, byte p10, byte p11,
        Span<float> dstRgb, bool enableParallel)
    {
        bool canVectorize = (Avx2.IsSupported && Fma.IsSupported) ? (w >= 20 && h >= 5) : (w >= 12 && h >= 5);
        int rawLen = checked(w * h);
        int rgbLen = checked(rawLen * 3);

        // 當來源與目標為託管陣列且可安全平行時直接平行分列；Span 呼叫則於單執行緒內零配置執行
        bool canParallel = enableParallel
            && MorionExecutionOptions.EnableIntraImageMultiThreading
            && !Thread.CurrentThread.IsThreadPoolThread
            && (long)w * h >= ParallelPixelThreshold
            && h >= 16
            && Environment.ProcessorCount > 1;

        if (!canParallel)
        {
            for (int y = 0; y < h; y++)
                DemosaicMalvar5x5Row(srcCfa, w, h, y, p00, p01, p10, p11, canVectorize, dstRgb);
            return;
        }

        // Parallel.For 需要可捕獲之陣列副本（隔離於獨立方法以防 Roslyn 入口提升 DisplayClass）
        DemosaicFloatMalvar5x5Parallel(srcCfa, w, h, p00, p01, p10, p11, canVectorize, rawLen, rgbLen, dstRgb);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DemosaicFloatMalvar5x5Parallel(
        ReadOnlySpan<float> srcCfa, int w, int h, byte p00, byte p01, byte p10, byte p11,
        bool canVectorize, int rawLen, int rgbLen, Span<float> dstRgb)
    {
        float[] rawArr = ArrayPool<float>.Shared.Rent(rawLen);
        float[] rgbArr = ArrayPool<float>.Shared.Rent(rgbLen);
        try
        {
            srcCfa.Slice(0, rawLen).CopyTo(rawArr);
            int strips = Math.Min(Environment.ProcessorCount, h / 8);
            int rowsPerStrip = (h + strips - 1) / strips;
            Parallel.For(0, strips, s =>
            {
                int y0 = s * rowsPerStrip;
                int y1 = Math.Min(h, y0 + rowsPerStrip);
                for (int y = y0; y < y1; y++)
                    DemosaicMalvar5x5Row(rawArr.AsSpan(0, rawLen), w, h, y, p00, p01, p10, p11, canVectorize, rgbArr.AsSpan(0, rgbLen));
            });
            rgbArr.AsSpan(0, rgbLen).CopyTo(dstRgb);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rawArr, clearArray: false);
            ArrayPool<float>.Shared.Return(rgbArr, clearArray: false);
        }
    }

    /// <summary>供兄弟組件在已知來源與目標皆為陣列時零複製平行呼叫。</summary>
    internal static void DemosaicFloatArraysCore(
        float[] raw, int w, int h, byte p00, byte p01, byte p10, byte p11, float[] rgb)
    {
        bool canVectorize = (Avx2.IsSupported && Fma.IsSupported) ? (w >= 20 && h >= 5) : (w >= 12 && h >= 5);
        if (MorionExecutionOptions.EnableIntraImageMultiThreading
            && !Thread.CurrentThread.IsThreadPoolThread
            && (long)w * h >= ParallelPixelThreshold
            && h >= 16
            && Environment.ProcessorCount > 1)
        {
            DemosaicFloatArraysParallel(raw, w, h, p00, p01, p10, p11, canVectorize, rgb);
        }
        else
        {
            for (int y = 0; y < h; y++)
                DemosaicMalvar5x5Row(raw, w, h, y, p00, p01, p10, p11, canVectorize, rgb);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DemosaicFloatArraysParallel(
        float[] raw, int w, int h, byte p00, byte p01, byte p10, byte p11, bool canVectorize, float[] rgb)
    {
        int strips = Math.Min(Environment.ProcessorCount, h / 8);
        int rowsPerStrip = (h + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(h, y0 + rowsPerStrip);
            for (int y = y0; y < y1; y++)
                DemosaicMalvar5x5Row(raw, w, h, y, p00, p01, p10, p11, canVectorize, rgb);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DemosaicMalvar5x5Row(
        ReadOnlySpan<float> raw, int w, int h, int y, byte p00, byte p01, byte p10, byte p11,
        bool canVectorize, Span<float> rgb)
    {
        bool interiorY = canVectorize && y >= 2 && y < h - 2;
        if (!interiorY)
        {
            DemosaicRowBorder(raw, w, h, y, p00, p01, p10, p11, rgb);
            return;
        }

        byte cEven = (y & 1) == 0 ? p00 : p10;
        byte cOdd = (y & 1) == 0 ? p01 : p11;

        DemosaicPixelClamped(raw, w, h, 0, y, cEven, cOdd, rgb);
        DemosaicPixelClamped(raw, w, h, 1, y, cOdd, cEven, rgb);

        int x = 2;
        if (Avx2.IsSupported && Fma.IsSupported && w - 2 - x >= 16)
        {
            ref float rRef = ref MemoryMarshal.GetReference(raw);
            ref float dRef = ref MemoryMarshal.GetReference(rgb);
            int rowC = y * w;
            int rowU1 = rowC - w, rowD1 = rowC + w;
            int rowU2 = rowC - (2 * w), rowD2 = rowC + (2 * w);
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vOne = Vector256<float>.One;
            Vector256<float> vHalf = Vector256.Create(0.5f);
            Vector256<float> vEighth = Vector256.Create(0.125f);
            Vector256<float> v1p5 = Vector256.Create(1.5f);
            Vector256<float> v2 = Vector256.Create(2f);
            Vector256<float> v4 = Vector256.Create(4f);
            Vector256<float> v5 = Vector256.Create(5f);
            Vector256<float> v6 = Vector256.Create(6f);

            int vecEnd = w - 18;
            for (; x <= vecEnd; x += 16)
            {
                LoadDeinterleaved16(ref rRef, rowC + x, out Vector256<float> cE, out Vector256<float> cO);
                LoadDeinterleaved16(ref rRef, rowC + x - 1, out Vector256<float> l1E, out Vector256<float> l1O);
                LoadDeinterleaved16(ref rRef, rowC + x + 1, out Vector256<float> r1E, out Vector256<float> r1O);
                LoadDeinterleaved16(ref rRef, rowC + x - 2, out Vector256<float> l2E, out Vector256<float> l2O);
                LoadDeinterleaved16(ref rRef, rowC + x + 2, out Vector256<float> r2E, out Vector256<float> r2O);
                LoadDeinterleaved16(ref rRef, rowU1 + x, out Vector256<float> u1E, out Vector256<float> u1O);
                LoadDeinterleaved16(ref rRef, rowD1 + x, out Vector256<float> d1E, out Vector256<float> d1O);
                LoadDeinterleaved16(ref rRef, rowU2 + x, out Vector256<float> u2E, out Vector256<float> u2O);
                LoadDeinterleaved16(ref rRef, rowD2 + x, out Vector256<float> d2E, out Vector256<float> d2O);
                LoadDeinterleaved16(ref rRef, rowU1 + x - 1, out Vector256<float> ulE, out Vector256<float> ulO);
                LoadDeinterleaved16(ref rRef, rowU1 + x + 1, out Vector256<float> urE, out Vector256<float> urO);
                LoadDeinterleaved16(ref rRef, rowD1 + x - 1, out Vector256<float> dlE, out Vector256<float> dlO);
                LoadDeinterleaved16(ref rRef, rowD1 + x + 1, out Vector256<float> drE, out Vector256<float> drO);

                ComputeMalvar8(cE, l1E, r1E, l2E, r2E, u1E, d1E, u2E, d2E, ulE, urE, dlE, drE,
                    cEven, cOdd == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                    out Vector256<float> rE, out Vector256<float> gE, out Vector256<float> bE);

                ComputeMalvar8(cO, l1O, r1O, l2O, r2O, u1O, d1O, u2O, d2O, ulO, urO, dlO, drO,
                    cOdd, cEven == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                    out Vector256<float> rO, out Vector256<float> gO, out Vector256<float> bO);

                Vector256<float> r0 = Avx.UnpackLow(rE, rO);
                Vector256<float> r1 = Avx.UnpackHigh(rE, rO);
                Vector256<float> g0 = Avx.UnpackLow(gE, gO);
                Vector256<float> g1 = Avx.UnpackHigh(gE, gO);
                Vector256<float> b0 = Avx.UnpackLow(bE, bO);
                Vector256<float> b1 = Avx.UnpackHigh(bE, bO);

                int dBase = (rowC + x) * 3;
                StoreInterleavedPair4(ref dRef, dBase, r0.GetLower(), g0.GetLower(), b0.GetLower());
                StoreInterleavedPair4(ref dRef, dBase + 12, r1.GetLower(), g1.GetLower(), b1.GetLower());
                StoreInterleavedPair4(ref dRef, dBase + 24, r0.GetUpper(), g0.GetUpper(), b0.GetUpper());
                StoreInterleavedPair4(ref dRef, dBase + 36, r1.GetUpper(), g1.GetUpper(), b1.GetUpper());
            }
        }
        else if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && w - 2 - x >= 8)
        {
            x = DemosaicMalvar5x5RowVector128(raw, w, y, x, cEven, cOdd, rgb);
        }

        int innerEnd = w - 2;
        int rowBase = y * w;
        for (; x < innerEnd; x++)
        {
            bool evenX = (x & 1) == 0;
            byte cfa = evenX ? cEven : cOdd;
            byte hNb = evenX ? cOdd : cEven;
            int p = rowBase + x;
            float c = raw[p];
            float l1 = raw[p - 1], r1 = raw[p + 1], l2 = raw[p - 2], r2 = raw[p + 2];
            float u1 = raw[p - w], d1 = raw[p + w], u2 = raw[p - (2 * w)], d2 = raw[p + (2 * w)];
            float ul = raw[p - w - 1], ur = raw[p - w + 1], dl = raw[p + w - 1], dr = raw[p + w + 1];
            float r, g, b;
            if (cfa == 1)
            {
                float diag = ul + ur + dl + dr;
                float cross = ((5f * c) + (4f * (l1 + r1)) - (l2 + r2 + diag) + (0.5f * (u2 + d2))) * 0.125f;
                float vert = ((5f * c) + (4f * (u1 + d1)) - (u2 + d2 + diag) + (0.5f * (l2 + r2))) * 0.125f;
                g = c;
                if (hNb == 0) { r = cross; b = vert; } else { b = cross; r = vert; }
            }
            else
            {
                float axial2 = l2 + r2 + u2 + d2;
                g = ((4f * c) + (2f * (l1 + r1 + u1 + d1)) - axial2) * 0.125f;
                float opp = ((6f * c) + (2f * (ul + ur + dl + dr)) - (1.5f * axial2)) * 0.125f;
                if (cfa == 0) { r = c; b = opp; } else { b = c; r = opp; }
            }
            int di = p * 3;
            rgb[di] = Math.Clamp(r, 0f, 1f);
            rgb[di + 1] = Math.Clamp(g, 0f, 1f);
            rgb[di + 2] = Math.Clamp(b, 0f, 1f);
        }

        for (; x < w; x++)
        {
            bool evenX = (x & 1) == 0;
            DemosaicPixelClamped(raw, w, h, x, y, evenX ? cEven : cOdd, evenX ? cOdd : cEven, rgb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadDeinterleaved16(ref float rRef, int offset, out Vector256<float> even, out Vector256<float> odd)
    {
        Vector256<float> a = Vector256.LoadUnsafe(ref rRef, (nuint)offset);
        Vector256<float> b = Vector256.LoadUnsafe(ref rRef, (nuint)(offset + 8));
        Vector256<float> eLo = Avx.Shuffle(a, b, 0x88);
        Vector256<float> oLo = Avx.Shuffle(a, b, 0xDD);
        even = Avx2.PermuteVar8x32(eLo, Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7));
        odd = Avx2.PermuteVar8x32(oLo, Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeMalvar8(
        Vector256<float> c,
        Vector256<float> l1, Vector256<float> r1, Vector256<float> l2, Vector256<float> r2,
        Vector256<float> u1, Vector256<float> d1, Vector256<float> u2, Vector256<float> d2,
        Vector256<float> ul, Vector256<float> ur, Vector256<float> dl, Vector256<float> dr,
        byte cfa, bool redHorizontal,
        Vector256<float> vZero, Vector256<float> vOne, Vector256<float> vHalf, Vector256<float> vEighth,
        Vector256<float> v1p5, Vector256<float> v2, Vector256<float> v4, Vector256<float> v5, Vector256<float> v6,
        out Vector256<float> r, out Vector256<float> g, out Vector256<float> b)
    {
        Vector256<float> diag = (ul + ur) + (dl + dr);
        if (cfa == 1)
        {
            Vector256<float> h1 = l1 + r1, h2 = l2 + r2, v1 = u1 + d1, v2s = u2 + d2;
            Vector256<float> cross = Fma.MultiplyAdd(v2s, vHalf, Fma.MultiplyAdd(h1, v4, Fma.MultiplyAdd(c, v5, -(h2 + diag)))) * vEighth;
            Vector256<float> vert = Fma.MultiplyAdd(h2, vHalf, Fma.MultiplyAdd(v1, v4, Fma.MultiplyAdd(c, v5, -(v2s + diag)))) * vEighth;
            g = Avx.Min(Avx.Max(c, vZero), vOne);
            if (redHorizontal) { r = Avx.Min(Avx.Max(cross, vZero), vOne); b = Avx.Min(Avx.Max(vert, vZero), vOne); }
            else { b = Avx.Min(Avx.Max(cross, vZero), vOne); r = Avx.Min(Avx.Max(vert, vZero), vOne); }
        }
        else
        {
            Vector256<float> axial2 = (l2 + r2) + (u2 + d2);
            Vector256<float> axial1 = (l1 + r1) + (u1 + d1);
            Vector256<float> gVal = Fma.MultiplyAdd(axial1, v2, Fma.MultiplyAdd(c, v4, -axial2)) * vEighth;
            Vector256<float> oppVal = Fma.MultiplyAdd(diag, v2, Fma.MultiplyAdd(c, v6, -(axial2 * v1p5))) * vEighth;
            g = Avx.Min(Avx.Max(gVal, vZero), vOne);
            Vector256<float> cClamped = Avx.Min(Avx.Max(c, vZero), vOne);
            Vector256<float> oClamped = Avx.Min(Avx.Max(oppVal, vZero), vOne);
            if (cfa == 0) { r = cClamped; b = oClamped; }
            else { b = cClamped; r = oClamped; }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int DemosaicMalvar5x5RowVector128(ReadOnlySpan<float> raw, int w, int y, int x, byte cEven, byte cOdd, Span<float> rgb)
    {
        ref float rRef = ref MemoryMarshal.GetReference(raw);
        ref float dRef = ref MemoryMarshal.GetReference(rgb);
        int rowC = y * w, rowU1 = rowC - w, rowD1 = rowC + w, rowU2 = rowC - (2 * w), rowD2 = rowC + (2 * w);
        Vector128<float> vZero = Vector128<float>.Zero, vOne = Vector128<float>.One;
        Vector128<float> vHalf = Vector128.Create(0.5f), vEighth = Vector128.Create(0.125f);
        Vector128<float> v1p5 = Vector128.Create(1.5f), v2 = Vector128.Create(2f), v4 = Vector128.Create(4f), v5 = Vector128.Create(5f), v6 = Vector128.Create(6f);

        int vecEnd = w - 10;
        for (; x <= vecEnd; x += 8)
        {
            LoadDeinterleaved8(ref rRef, rowC + x, out Vector128<float> cE, out Vector128<float> cO);
            LoadDeinterleaved8(ref rRef, rowC + x - 1, out Vector128<float> l1E, out Vector128<float> l1O);
            LoadDeinterleaved8(ref rRef, rowC + x + 1, out Vector128<float> r1E, out Vector128<float> r1O);
            LoadDeinterleaved8(ref rRef, rowC + x - 2, out Vector128<float> l2E, out Vector128<float> l2O);
            LoadDeinterleaved8(ref rRef, rowC + x + 2, out Vector128<float> r2E, out Vector128<float> r2O);
            LoadDeinterleaved8(ref rRef, rowU1 + x, out Vector128<float> u1E, out Vector128<float> u1O);
            LoadDeinterleaved8(ref rRef, rowD1 + x, out Vector128<float> d1E, out Vector128<float> d1O);
            LoadDeinterleaved8(ref rRef, rowU2 + x, out Vector128<float> u2E, out Vector128<float> u2O);
            LoadDeinterleaved8(ref rRef, rowD2 + x, out Vector128<float> d2E, out Vector128<float> d2O);
            LoadDeinterleaved8(ref rRef, rowU1 + x - 1, out Vector128<float> ulE, out Vector128<float> ulO);
            LoadDeinterleaved8(ref rRef, rowU1 + x + 1, out Vector128<float> urE, out Vector128<float> urO);
            LoadDeinterleaved8(ref rRef, rowD1 + x - 1, out Vector128<float> dlE, out Vector128<float> dlO);
            LoadDeinterleaved8(ref rRef, rowD1 + x + 1, out Vector128<float> drE, out Vector128<float> drO);

            ComputeMalvar4(cE, l1E, r1E, l2E, r2E, u1E, d1E, u2E, d2E, ulE, urE, dlE, drE,
                cEven, cOdd == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                out Vector128<float> rE, out Vector128<float> gE, out Vector128<float> bE);

            ComputeMalvar4(cO, l1O, r1O, l2O, r2O, u1O, d1O, u2O, d2O, ulO, urO, dlO, drO,
                cOdd, cEven == 0, vZero, vOne, vHalf, vEighth, v1p5, v2, v4, v5, v6,
                out Vector128<float> rO, out Vector128<float> gO, out Vector128<float> bO);

            int dBase = (rowC + x) * 3;
            if (Sse.IsSupported)
            {
                StoreInterleavedPair4(ref dRef, dBase, Sse.UnpackLow(rE, rO), Sse.UnpackLow(gE, gO), Sse.UnpackLow(bE, bO));
                StoreInterleavedPair4(ref dRef, dBase + 12, Sse.UnpackHigh(rE, rO), Sse.UnpackHigh(gE, gO), Sse.UnpackHigh(bE, bO));
            }
            else
            {
                StoreInterleavedPair4(ref dRef, dBase,
                    Vector128.Create(rE.GetElement(0), rO.GetElement(0), rE.GetElement(1), rO.GetElement(1)),
                    Vector128.Create(gE.GetElement(0), gO.GetElement(0), gE.GetElement(1), gO.GetElement(1)),
                    Vector128.Create(bE.GetElement(0), bO.GetElement(0), bE.GetElement(1), bO.GetElement(1)));
                StoreInterleavedPair4(ref dRef, dBase + 12,
                    Vector128.Create(rE.GetElement(2), rO.GetElement(2), rE.GetElement(3), rO.GetElement(3)),
                    Vector128.Create(gE.GetElement(2), gO.GetElement(2), gE.GetElement(3), gO.GetElement(3)),
                    Vector128.Create(bE.GetElement(2), bO.GetElement(2), bE.GetElement(3), bO.GetElement(3)));
            }
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadDeinterleaved8(ref float rRef, int offset, out Vector128<float> even, out Vector128<float> odd)
    {
        Vector128<float> a = Vector128.LoadUnsafe(ref rRef, (nuint)offset);
        Vector128<float> b = Vector128.LoadUnsafe(ref rRef, (nuint)(offset + 4));
        if (Sse.IsSupported) { even = Sse.Shuffle(a, b, 0x88); odd = Sse.Shuffle(a, b, 0xDD); }
        else
        {
            even = Vector128.Create(a.GetElement(0), a.GetElement(2), b.GetElement(0), b.GetElement(2));
            odd = Vector128.Create(a.GetElement(1), a.GetElement(3), b.GetElement(1), b.GetElement(3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeMalvar4(
        Vector128<float> c,
        Vector128<float> l1, Vector128<float> r1, Vector128<float> l2, Vector128<float> r2,
        Vector128<float> u1, Vector128<float> d1, Vector128<float> u2, Vector128<float> d2,
        Vector128<float> ul, Vector128<float> ur, Vector128<float> dl, Vector128<float> dr,
        byte cfa, bool redHorizontal,
        Vector128<float> vZero, Vector128<float> vOne, Vector128<float> vHalf, Vector128<float> vEighth,
        Vector128<float> v1p5, Vector128<float> v2, Vector128<float> v4, Vector128<float> v5, Vector128<float> v6,
        out Vector128<float> r, out Vector128<float> g, out Vector128<float> b)
    {
        Vector128<float> diag = (ul + ur) + (dl + dr);
        if (cfa == 1)
        {
            Vector128<float> h1 = l1 + r1, h2 = l2 + r2, v1 = u1 + d1, v2s = u2 + d2;
            Vector128<float> cross = (((c * v5) + (h1 * v4) - (h2 + diag)) + (v2s * vHalf)) * vEighth;
            Vector128<float> vert = (((c * v5) + (v1 * v4) - (v2s + diag)) + (h2 * vHalf)) * vEighth;
            g = Vector128.MinNative(Vector128.MaxNative(c, vZero), vOne);
            if (redHorizontal) { r = Vector128.MinNative(Vector128.MaxNative(cross, vZero), vOne); b = Vector128.MinNative(Vector128.MaxNative(vert, vZero), vOne); }
            else { b = Vector128.MinNative(Vector128.MaxNative(cross, vZero), vOne); r = Vector128.MinNative(Vector128.MaxNative(vert, vZero), vOne); }
        }
        else
        {
            Vector128<float> axial2 = (l2 + r2) + (u2 + d2);
            Vector128<float> axial1 = (l1 + r1) + (u1 + d1);
            Vector128<float> gVal = (((c * v4) + (axial1 * v2)) - axial2) * vEighth;
            Vector128<float> oppVal = (((c * v6) + (diag * v2)) - (axial2 * v1p5)) * vEighth;
            g = Vector128.MinNative(Vector128.MaxNative(gVal, vZero), vOne);
            Vector128<float> cClamped = Vector128.MinNative(Vector128.MaxNative(c, vZero), vOne);
            Vector128<float> oClamped = Vector128.MinNative(Vector128.MaxNative(oppVal, vZero), vOne);
            if (cfa == 0) { r = cClamped; b = oClamped; }
            else { b = cClamped; r = oClamped; }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInterleavedPair4(ref float dRef, int dBase, Vector128<float> r4, Vector128<float> g4, Vector128<float> b4)
    {
        float r0 = r4.GetElement(0), g0 = g4.GetElement(0), b0 = b4.GetElement(0);
        float r1 = r4.GetElement(1), g1 = g4.GetElement(1), b1 = b4.GetElement(1);
        float r2 = r4.GetElement(2), g2 = g4.GetElement(2), b2 = b4.GetElement(2);
        float r3 = r4.GetElement(3), g3 = g4.GetElement(3), b3 = b4.GetElement(3);
        Vector128.Create(r0, g0, b0, r1).StoreUnsafe(ref dRef, (nuint)dBase);
        Vector128.Create(g1, b1, r2, g2).StoreUnsafe(ref dRef, (nuint)(dBase + 4));
        Vector128.Create(b2, r3, g3, b3).StoreUnsafe(ref dRef, (nuint)(dBase + 8));
    }

    private static void DemosaicRowBorder(ReadOnlySpan<float> raw, int w, int h, int y, byte p00, byte p01, byte p10, byte p11, Span<float> rgb)
    {
        byte cEven = (y & 1) == 0 ? p00 : p10;
        byte cOdd = (y & 1) == 0 ? p01 : p11;
        for (int x = 0; x < w; x++)
        {
            bool evenX = (x & 1) == 0;
            DemosaicPixelClamped(raw, w, h, x, y, evenX ? cEven : cOdd, evenX ? cOdd : cEven, rgb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DemosaicPixelClamped(ReadOnlySpan<float> raw, int w, int h, int x, int y, byte cfa, byte hNeighbor, Span<float> rgb)
    {
        static float S(ReadOnlySpan<float> buf, int w, int h, int px, int py) =>
            buf[(Math.Clamp(py, 0, h - 1) * w) + Math.Clamp(px, 0, w - 1)];

        float c = S(raw, w, h, x, y);
        float r, g, b;
        if (cfa == 1)
        {
            float diag = S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                       + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1);
            float cross = (5f * c) + (4f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)))
                        - (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y) + diag)
                        + (0.5f * (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2)));
            float vert = (5f * c) + (4f * (S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1)))
                       - (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2) + diag)
                       + (0.5f * (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)));
            g = c;
            if (hNeighbor == 0) { r = cross * 0.125f; b = vert * 0.125f; }
            else { b = cross * 0.125f; r = vert * 0.125f; }
        }
        else
        {
            float axial2 = S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)
                         + S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2);
            float gVal = (4f * c) + (2f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)
                       + S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1))) - axial2;
            float oppVal = (6f * c) + (2f * (S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                         + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1))) - (1.5f * axial2);
            g = gVal * 0.125f;
            if (cfa == 0) { r = c; b = oppVal * 0.125f; }
            else { b = c; r = oppVal * 0.125f; }
        }
        int di = ((y * w) + x) * 3;
        rgb[di] = Math.Clamp(r, 0f, 1f);
        rgb[di + 1] = Math.Clamp(g, 0f, 1f);
        rgb[di + 2] = Math.Clamp(b, 0f, 1f);
    }
}
