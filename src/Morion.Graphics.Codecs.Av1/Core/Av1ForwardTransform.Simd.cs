using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1ForwardTransform
{
    private static readonly float[] Cos4F = BuildCosTableFlat(4);
    private static readonly float[] Cos8F = BuildCosTableFlat(8);
    private static readonly float[] Cos16F = BuildCosTableFlat(16);

    private static float[] BuildCosTableFlat(int n)
    {
        var t = new float[n * n];
        double norm0 = Math.Sqrt(1.0 / n);
        double normK = Math.Sqrt(2.0 / n);
        for (int u = 0; u < n; u++)
        {
            double alpha = u == 0 ? norm0 : normK;
            for (int x = 0; x < n; x++)
                t[(u * n) + x] = (float)(alpha * Math.Cos((Math.PI * ((2 * x) + 1) * u) / (2.0 * n)));
        }
        return t;
    }

    private static float[] GetCosTableFlat(int n) => n switch
    {
        4 => Cos4F,
        8 => Cos8F,
        16 => Cos16F,
        _ => throw new ArgumentOutOfRangeException(nameof(n), $"Unsupported DCT size: {n}")
    };

    /// <summary>SSE2 4×4 可逆正向 Walsh-Hadamard 變換（100% 位元級一致於 <see cref="ForwardWht4x4Scalar"/>）。</summary>
    internal static void ForwardWht4x4Simd(ReadOnlySpan<int> residualRowMajor, Span<int> qcoeffColMajor)
    {
        if (Sse2.IsSupported)
        {
            ref int sRef = ref MemoryMarshal.GetReference(residualRowMajor);
            ref int dRef = ref MemoryMarshal.GetReference(qcoeffColMajor);

            Vector128<int> a = Vector128.LoadUnsafe(ref sRef, 0);
            Vector128<int> b = Vector128.LoadUnsafe(ref sRef, 4);
            Vector128<int> d = Vector128.LoadUnsafe(ref sRef, 8);
            Vector128<int> e = Vector128.LoadUnsafe(ref sRef, 12);

            // Column pass across all 4 columns in parallel
            Wht4StepSse2(ref a, ref b, ref d, ref e);
            // Transpose 4x4 so rows become columns
            Transpose4x4Sse2(ref a, ref b, ref d, ref e);
            // Row pass across all 4 rows in parallel; result rows are already column-major output!
            Wht4StepSse2(ref a, ref b, ref d, ref e);

            a.StoreUnsafe(ref dRef, 0);
            b.StoreUnsafe(ref dRef, 4);
            d.StoreUnsafe(ref dRef, 8);
            e.StoreUnsafe(ref dRef, 12);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            ForwardWht4x4Vector128(residualRowMajor, qcoeffColMajor);
            return;
        }

        ForwardWht4x4Scalar(residualRowMajor, qcoeffColMajor);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ForwardWht4x4Vector128(ReadOnlySpan<int> residualRowMajor, Span<int> qcoeffColMajor)
    {
        ref int sRef = ref MemoryMarshal.GetReference(residualRowMajor);
        ref int dRef = ref MemoryMarshal.GetReference(qcoeffColMajor);

        Vector128<int> a = Vector128.LoadUnsafe(ref sRef, 0);
        Vector128<int> b = Vector128.LoadUnsafe(ref sRef, 4);
        Vector128<int> d = Vector128.LoadUnsafe(ref sRef, 8);
        Vector128<int> e = Vector128.LoadUnsafe(ref sRef, 12);

        Wht4StepV128(ref a, ref b, ref d, ref e);
        Vector128<int> c0 = Vector128.Create(a.GetElement(0), b.GetElement(0), d.GetElement(0), e.GetElement(0));
        Vector128<int> c1 = Vector128.Create(a.GetElement(1), b.GetElement(1), d.GetElement(1), e.GetElement(1));
        Vector128<int> c2 = Vector128.Create(a.GetElement(2), b.GetElement(2), d.GetElement(2), e.GetElement(2));
        Vector128<int> c3 = Vector128.Create(a.GetElement(3), b.GetElement(3), d.GetElement(3), e.GetElement(3));
        Wht4StepV128(ref c0, ref c1, ref c2, ref c3);

        c0.StoreUnsafe(ref dRef, 0);
        c1.StoreUnsafe(ref dRef, 4);
        c2.StoreUnsafe(ref dRef, 8);
        c3.StoreUnsafe(ref dRef, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Wht4StepV128(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> d, ref Vector128<int> e)
    {
        a += b;
        e -= d;
        Vector128<int> f = Vector128.ShiftRightArithmetic(a - e, 1);
        d = f - d;
        b = f - b;
        a -= d;
        e += b;
        Vector128<int> origB = b;
        b = d;
        d = e;
        e = origB;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Wht4StepSse2(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> d, ref Vector128<int> e)
    {
        a = Sse2.Add(a, b);
        e = Sse2.Subtract(e, d);
        Vector128<int> f = Sse2.ShiftRightArithmetic(Sse2.Subtract(a, e), 1);
        d = Sse2.Subtract(f, d);
        b = Sse2.Subtract(f, b);
        a = Sse2.Subtract(a, d);
        e = Sse2.Add(e, b);
        // Output order: [a, d, e, b]
        Vector128<int> origB = b;
        b = d;
        d = e;
        e = origB;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Sse2(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
        Vector128<int> t1 = Sse2.UnpackLow(r2, r3);
        Vector128<int> t2 = Sse2.UnpackHigh(r0, r1);
        Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t2.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t2.AsInt64(), t3.AsInt64()).AsInt32();
    }

    /// <summary>AVX2+FMA / SSE2 可分離 Float32 正向 2D DCT-II（支援 4/8/16 方形與矩形，與標量差異 ≤ 1 LSB）。</summary>
    internal static void ForwardDctSimd(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor)
    {
        if (Avx2.IsSupported && Fma.IsSupported && w >= 8)
        {
            ForwardDctAvx2Fma(residualRowMajor, w, h, coeffColMajor);
            return;
        }
        if (Sse2.IsSupported && w >= 4 && h >= 4)
        {
            ForwardDctSse2(residualRowMajor, w, h, coeffColMajor);
            return;
        }
        if (!Avx2.IsSupported && !Sse2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && w >= 4 && h >= 4)
        {
            ForwardDctVector128(residualRowMajor, w, h, coeffColMajor);
            return;
        }
        ForwardDctScalar(residualRowMajor, w, h, coeffColMajor);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ForwardDctVector128(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor)
    {
        float[] cosW = GetCosTableFlat(w);
        float[] cosH = GetCosTableFlat(h);
        ref int rBase = ref MemoryMarshal.GetReference(residualRowMajor);
        ref float cwBase = ref MemoryMarshal.GetArrayDataReference(cosW);
        ref float chBase = ref MemoryMarshal.GetArrayDataReference(cosH);
        ref int dBase = ref MemoryMarshal.GetReference(coeffColMajor);

        Span<float> srcF = stackalloc float[w * h];
        Span<float> tmp = stackalloc float[w * h];
        ref float sfBase = ref MemoryMarshal.GetReference(srcF);
        ref float tmpBase = ref MemoryMarshal.GetReference(tmp);

        int count = w * h;
        for (int i = 0; i < count; i += 4)
            Vector128.ConvertToSingle(Vector128.LoadUnsafe(ref rBase, (nuint)i)).StoreUnsafe(ref sfBase, (nuint)i);

        for (int y = 0; y < h; y++)
        {
            int rOff = y * w;
            for (int u = 0; u < w; u++)
            {
                int cOff = u * w;
                Vector128<float> acc = Vector128<float>.Zero;
                for (int x = 0; x < w; x += 4)
                    acc += Vector128.LoadUnsafe(ref sfBase, (nuint)(rOff + x)) * Vector128.LoadUnsafe(ref cwBase, (nuint)(cOff + x));
                Unsafe.Add(ref tmpBase, rOff + u) = Vector128.Sum(acc);
            }
        }

        bool isRect2 = (w * 2 == h) || (h * 2 == w);
        Vector128<float> vScale = Vector128.Create(isRect2 ? (float)(8.0 * (256.0 / 181.0)) : 8.0f);
        for (int u = 0; u < w; u += 4)
        {
            for (int v = 0; v < h; v++)
            {
                Vector128<float> acc = Vector128<float>.Zero;
                int chRow = v * h;
                for (int y = 0; y < h; y++)
                {
                    Vector128<float> cv = Vector128.Create(Unsafe.Add(ref chBase, chRow + y));
                    acc += Vector128.LoadUnsafe(ref tmpBase, (nuint)((y * w) + u)) * cv;
                }
                Vector128<int> q = Vector128.ConvertToInt32(Vector128.Round(acc * vScale));
                for (int k = 0; k < 4; k++)
                    Unsafe.Add(ref dBase, ((u + k) * h) + v) = q.GetElement(k);
            }
        }
    }

    private static void ForwardDctAvx2Fma(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor)
    {
        float[] cosW = GetCosTableFlat(w);
        float[] cosH = GetCosTableFlat(h);
        ref int rBase = ref MemoryMarshal.GetReference(residualRowMajor);
        ref float cwBase = ref MemoryMarshal.GetArrayDataReference(cosW);
        ref float chBase = ref MemoryMarshal.GetArrayDataReference(cosH);
        ref int dBase = ref MemoryMarshal.GetReference(coeffColMajor);

        Span<float> srcF = stackalloc float[w * h];
        Span<float> tmp = stackalloc float[w * h];
        ref float sfBase = ref MemoryMarshal.GetReference(srcF);
        ref float tmpBase = ref MemoryMarshal.GetReference(tmp);

        int count = w * h;
        for (int i = 0; i < count; i += 8)
            Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref rBase, (nuint)i)).StoreUnsafe(ref sfBase, (nuint)i);

        // Horizontal pass: tmp[y * w + u] = sum_x srcF[y * w + x] * cosW[u * w + x]
        if (w == 8)
        {
            for (int y = 0; y < h; y++)
            {
                Vector256<float> row = Vector256.LoadUnsafe(ref sfBase, (nuint)(y * 8));
                int tRow = y * 8;
                for (int u = 0; u < 8; u++)
                {
                    Vector256<float> prod = row * Vector256.LoadUnsafe(ref cwBase, (nuint)(u * 8));
                    Unsafe.Add(ref tmpBase, tRow + u) = Vector256.Sum(prod);
                }
            }
        }
        else // w == 16
        {
            for (int y = 0; y < h; y++)
            {
                int rOff = y * 16;
                Vector256<float> row0 = Vector256.LoadUnsafe(ref sfBase, (nuint)rOff);
                Vector256<float> row1 = Vector256.LoadUnsafe(ref sfBase, (nuint)(rOff + 8));
                for (int u = 0; u < 16; u++)
                {
                    int cOff = u * 16;
                    Vector256<float> acc = Fma.MultiplyAdd(row1, Vector256.LoadUnsafe(ref cwBase, (nuint)(cOff + 8)), row0 * Vector256.LoadUnsafe(ref cwBase, (nuint)cOff));
                    Unsafe.Add(ref tmpBase, rOff + u) = Vector256.Sum(acc);
                }
            }
        }

        // Vertical pass: output col-major coeffColMajor[u * h + v] = round(scale * sum_y tmp[y * w + u] * cosH[v * h + y])
        bool isRect2 = (w * 2 == h) || (h * 2 == w);
        Vector256<float> vScale = Vector256.Create(isRect2 ? (float)(8.0 * (256.0 / 181.0)) : 8.0f);
        Span<float> colOut = stackalloc float[h];
        for (int u = 0; u < w; u += 8)
        {
            for (int v = 0; v < h; v++)
            {
                Vector256<float> acc = Vector256<float>.Zero;
                int chRow = v * h;
                for (int y = 0; y < h; y++)
                {
                    Vector256<float> cv = Vector256.Create(Unsafe.Add(ref chBase, chRow + y));
                    acc = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref tmpBase, (nuint)((y * w) + u)), cv, acc);
                }
                Vector256<int> q = Avx.ConvertToVector256Int32(acc * vScale);
                for (int k = 0; k < 8; k++)
                    Unsafe.Add(ref dBase, ((u + k) * h) + v) = q.GetElement(k);
            }
        }
        _ = colOut;
    }

    private static void ForwardDctSse2(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor)
    {
        float[] cosW = GetCosTableFlat(w);
        float[] cosH = GetCosTableFlat(h);
        ref int rBase = ref MemoryMarshal.GetReference(residualRowMajor);
        ref float cwBase = ref MemoryMarshal.GetArrayDataReference(cosW);
        ref float chBase = ref MemoryMarshal.GetArrayDataReference(cosH);
        ref int dBase = ref MemoryMarshal.GetReference(coeffColMajor);

        Span<float> srcF = stackalloc float[w * h];
        Span<float> tmp = stackalloc float[w * h];
        ref float sfBase = ref MemoryMarshal.GetReference(srcF);
        ref float tmpBase = ref MemoryMarshal.GetReference(tmp);

        int count = w * h;
        for (int i = 0; i < count; i += 4)
            Sse2.ConvertToVector128Single(Vector128.LoadUnsafe(ref rBase, (nuint)i)).StoreUnsafe(ref sfBase, (nuint)i);

        for (int y = 0; y < h; y++)
        {
            int rOff = y * w;
            for (int u = 0; u < w; u++)
            {
                int cOff = u * w;
                Vector128<float> acc = Vector128<float>.Zero;
                for (int x = 0; x < w; x += 4)
                    acc += Vector128.LoadUnsafe(ref sfBase, (nuint)(rOff + x)) * Vector128.LoadUnsafe(ref cwBase, (nuint)(cOff + x));
                Unsafe.Add(ref tmpBase, rOff + u) = Vector128.Sum(acc);
            }
        }

        bool isRect2 = (w * 2 == h) || (h * 2 == w);
        Vector128<float> vScale = Vector128.Create(isRect2 ? (float)(8.0 * (256.0 / 181.0)) : 8.0f);
        for (int u = 0; u < w; u += 4)
        {
            for (int v = 0; v < h; v++)
            {
                Vector128<float> acc = Vector128<float>.Zero;
                int chRow = v * h;
                for (int y = 0; y < h; y++)
                {
                    Vector128<float> cv = Vector128.Create(Unsafe.Add(ref chBase, chRow + y));
                    acc += Vector128.LoadUnsafe(ref tmpBase, (nuint)((y * w) + u)) * cv;
                }
                Vector128<int> q = Sse2.ConvertToVector128Int32(acc * vScale);
                for (int k = 0; k < 4; k++)
                    Unsafe.Add(ref dBase, ((u + k) * h) + v) = q.GetElement(k);
            }
        }
    }
}
