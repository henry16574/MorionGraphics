using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// ISO/IEC 18181-1 §H.3.2 self-correcting Weighted predictor state (predictor #6)
/// and property #15 (<c>max_error</c>) tracker. Uses <see cref="ArrayPool{T}"/> and
/// scalar unrolled sub-predictor fields to eliminate per-channel heap churn.
/// </summary>
internal sealed class JxlWeightedPredictor : IDisposable
{
    private const int NumSubPredictors = 4;

    private static readonly uint[] DivLookup = BuildDivLookup();

    [ThreadStatic]
    private static JxlWeightedPredictor? t_pooled;

    private int _width;
    private int _stride;
    private int _subStride;
    private int _p1, _p2, _p3a, _p3b, _p3c, _p3d, _p3e;
    private int _w0, _w1, _w2, _w3;
    private int[] _prevRowTrueErr = [];
    private int[] _currRowTrueErr = [];
    private int[] _prevRowSubErr = []; // stride 4 per pixel
    private int[] _currRowSubErr = []; // stride 4 per pixel
    private int _sp0, _sp1, _sp2, _sp3;
    private int _lastPred8;
    private bool _disposed;
    private bool _pooledInstance;

    private JxlWeightedPredictor() { }

    public JxlWeightedPredictor(int width, JxlWeightedParams wp) => Init(width, wp, pooled: false);

    public static JxlWeightedPredictor Rent(int width, JxlWeightedParams wp)
    {
        JxlWeightedPredictor inst = t_pooled ?? new JxlWeightedPredictor();
        t_pooled = null;
        inst.Init(width, wp, pooled: true);
        return inst;
    }

    private void Init(int width, JxlWeightedParams wp, bool pooled)
    {
        _width = width;
        _stride = width + 1;
        _subStride = _stride * NumSubPredictors;
        _p1 = wp.P1;
        _p2 = wp.P2;
        _p3a = wp.P3a;
        _p3b = wp.P3b;
        _p3c = wp.P3c;
        _p3d = wp.P3d;
        _p3e = wp.P3e;
        _w0 = wp.Weight[0];
        _w1 = wp.Weight[1];
        _w2 = wp.Weight[2];
        _w3 = wp.Weight[3];

        _prevRowTrueErr = ArrayPool<int>.Shared.Rent(_stride);
        _currRowTrueErr = ArrayPool<int>.Shared.Rent(_stride);
        _prevRowSubErr = ArrayPool<int>.Shared.Rent(_subStride);
        _currRowSubErr = ArrayPool<int>.Shared.Rent(_subStride);
        Array.Clear(_prevRowTrueErr, 0, _stride);
        Array.Clear(_currRowTrueErr, 0, _stride);
        Array.Clear(_prevRowSubErr, 0, _subStride);
        Array.Clear(_currRowSubErr, 0, _subStride);
        _sp0 = _sp1 = _sp2 = _sp3 = _lastPred8 = 0;
        _disposed = false;
        _pooledInstance = pooled;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ArrayPool<int>.Shared.Return(_prevRowTrueErr);
        ArrayPool<int>.Shared.Return(_currRowTrueErr);
        ArrayPool<int>.Shared.Return(_prevRowSubErr);
        ArrayPool<int>.Shared.Return(_currRowSubErr);
        _prevRowTrueErr = [];
        _currRowTrueErr = [];
        _prevRowSubErr = [];
        _currRowSubErr = [];
        if (_pooledInstance)
        {
            _pooledInstance = false;
            t_pooled ??= this;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AdvanceRow()
    {
        (_prevRowTrueErr, _currRowTrueErr) = (_currRowTrueErr, _prevRowTrueErr);
        (_prevRowSubErr, _currRowSubErr) = (_currRowSubErr, _prevRowSubErr);
        Array.Clear(_currRowTrueErr, 0, _stride);
        Array.Clear(_currRowSubErr, 0, _subStride);
    }

    /// <summary>
    /// Computes the weighted prediction (integer sample units) and ISO/IEC 18181-1 §H.4.1
    /// property #15 (<c>max_error</c>) for pixel <paramref name="x"/>, <paramref name="y"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Predict(
        int x, int y,
        int left, int top, int topleft, int topright,
        int leftleft, int toptop, int toprightright,
        out int maxError)
    {
        ref int currTe = ref MemoryMarshal.GetArrayDataReference(_currRowTrueErr);
        ref int prevTe = ref MemoryMarshal.GetArrayDataReference(_prevRowTrueErr);
        int teW = x > 0 ? Unsafe.Add(ref currTe, x - 1) : 0;
        int teN = y > 0 ? Unsafe.Add(ref prevTe, x) : 0;
        int teNW = (x > 0 && y > 0) ? Unsafe.Add(ref prevTe, x - 1) : teN;
        int teNE = (x + 1 < _width && y > 0) ? Unsafe.Add(ref prevTe, x + 1) : teN;

        // ISO/IEC 18181-1 §H.4.1 property #15: largest-magnitude signed error (pred8 - val8, 1/8-sample units)
        int maxE = teW;
        if (Math.Abs(teN) > Math.Abs(maxE)) maxE = teN;
        if (Math.Abs(teNW) > Math.Abs(maxE)) maxE = teNW;
        if (Math.Abs(teNE) > Math.Abs(maxE)) maxE = teNE;
        maxError = -maxE;

        int w8 = left << 3;
        int n8 = top << 3;
        int ne8 = topright << 3;
        int nn8 = toptop << 3;
        _ = leftleft;
        _ = toprightright;

        int sp0 = w8 + ne8 - n8;
        int sp1 = n8 + (int)((((long)(teW + teN + teNE) * _p1) + 31) >> 5);
        int sp2 = w8 + (int)((((long)(teW + teN + teNW) * _p2) + 31) >> 5);
        int sp3 = n8 + (int)((((long)teNW * _p3a
                             + (long)teN * _p3b
                             + (long)teNE * _p3c
                             + (long)(n8 - nn8) * _p3d
                             + (long)(w8 - (topleft << 3)) * _p3e) + 31) >> 5);

        _sp0 = sp0;
        _sp1 = sp1;
        _sp2 = sp2;
        _sp3 = sp3;

        if (x == 0 && y == 0)
        {
            _lastPred8 = 0;
            return 0;
        }

        ref int prevSub = ref MemoryMarshal.GetArrayDataReference(_prevRowSubErr);
        ref uint divRef = ref MemoryMarshal.GetArrayDataReference(DivLookup);
        int bX = x * NumSubPredictors;
        int bNE = (x + 1 < _width ? x + 1 : x) * NumSubPredictors;
        int bNW = (x > 0 ? x - 1 : 0) * NumSubPredictors;

        long wt0 = SubWeight(_w0, (uint)Unsafe.Add(ref prevSub, bX) + (uint)Unsafe.Add(ref prevSub, bNE) + (uint)Unsafe.Add(ref prevSub, bNW), ref divRef);
        long wt1 = SubWeight(_w1, (uint)Unsafe.Add(ref prevSub, bX + 1) + (uint)Unsafe.Add(ref prevSub, bNE + 1) + (uint)Unsafe.Add(ref prevSub, bNW + 1), ref divRef);
        long wt2 = SubWeight(_w2, (uint)Unsafe.Add(ref prevSub, bX + 2) + (uint)Unsafe.Add(ref prevSub, bNE + 2) + (uint)Unsafe.Add(ref prevSub, bNW + 2), ref divRef);
        long wt3 = SubWeight(_w3, (uint)Unsafe.Add(ref prevSub, bX + 3) + (uint)Unsafe.Add(ref prevSub, bNE + 3) + (uint)Unsafe.Add(ref prevSub, bNW + 3), ref divRef);
        long total = wt0 + wt1 + wt2 + wt3;

        int pred8 = 0;
        if (total > 0)
        {
            int logWeight = BitLength((ulong)total) - 1;
            int wShift = Math.Max(0, logWeight - 4);
            long w0s = wt0 >> wShift;
            long w1s = wt1 >> wShift;
            long w2s = wt2 >> wShift;
            long w3s = wt3 >> wShift;
            long weightSum = w0s + w1s + w2s + w3s;
            if (weightSum > 0)
            {
                long sum = (weightSum >> 1) - 1
                    + (w0s * sp0)
                    + (w1s * sp1)
                    + (w2s * sp2)
                    + (w3s * sp3);
                pred8 = (int)((sum * Unsafe.Add(ref divRef, Math.Min(63, (int)weightSum - 1))) >> 24);
            }
        }

        // ISO/IEC 18181-1 §H.3.2 sign-agreement clamp on true errors (pred8 - val8).
        int pteW = -teW;
        int pteN = -teN;
        int pteNW = -teNW;
        if (((pteN ^ pteW) | (pteN ^ pteNW)) <= 0)
        {
            int lo8 = Math.Min(Math.Min(left, top), topright) << 3;
            int hi8 = Math.Max(Math.Max(left, top), topright) << 3;
            pred8 = JxlMath.Clamp(pred8, lo8, hi8);
        }

        _lastPred8 = pred8;
        return (pred8 + 3) >> 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SubWeight(int wk, uint errSum, ref uint divRef)
    {
        if (wk == 0) return 0L;
        int shift = Math.Max(0, BitLength(errSum + 1u) - 6);
        uint idx = Math.Min(63u, errSum >> shift);
        return 4L + (((long)wk * Unsafe.Add(ref divRef, (int)idx)) >> shift);
    }

    /// <summary>Updates the causal true-error and sub-predictor error buffers after reconstructing <paramref name="val"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UpdateErrors(int x, int val)
    {
        int val8 = val << 3;
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_currRowTrueErr), x) = val8 - _lastPred8;
        int baseIdx = x * NumSubPredictors;
        int prevBase = (x + 1) * NumSubPredictors;
        ref int currSub = ref MemoryMarshal.GetArrayDataReference(_currRowSubErr);
        ref int prevSub = ref MemoryMarshal.GetArrayDataReference(_prevRowSubErr);

        int e0 = (Math.Abs(val8 - _sp0) + 3) >> 3;
        int e1 = (Math.Abs(val8 - _sp1) + 3) >> 3;
        int e2 = (Math.Abs(val8 - _sp2) + 3) >> 3;
        int e3 = (Math.Abs(val8 - _sp3) + 3) >> 3;

        Unsafe.Add(ref currSub, baseIdx) = e0;
        Unsafe.Add(ref currSub, baseIdx + 1) = e1;
        Unsafe.Add(ref currSub, baseIdx + 2) = e2;
        Unsafe.Add(ref currSub, baseIdx + 3) = e3;

        Unsafe.Add(ref prevSub, prevBase) += e0;
        Unsafe.Add(ref prevSub, prevBase + 1) += e1;
        Unsafe.Add(ref prevSub, prevBase + 2) += e2;
        Unsafe.Add(ref prevSub, prevBase + 3) += e3;
    }

    private static uint[] BuildDivLookup()
    {
        var table = new uint[64];
        for (uint i = 0; i < 64; i++)
            table[i] = (1u << 24) / (i + 1u);
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BitLength(ulong v) => v == 0 ? 0 : 64 - BitOperations.LeadingZeroCount(v);
}
