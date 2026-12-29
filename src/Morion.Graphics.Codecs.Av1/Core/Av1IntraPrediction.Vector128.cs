using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 幀內預測跨平台 <see cref="Vector128{T}"/> 核心（x86-64-v2 / SSE2-only / ARM64 / WASM SIMD128，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1IntraPrediction
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Av1IntraLoad8BytesToInt16(byte* ptr)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int16(ptr);
        if (Sse2.IsSupported)
            return Sse2.UnpackLow(Vector128.CreateScalar(*(ulong*)ptr).AsByte(), Vector128<byte>.Zero).AsInt16();
        return Vector128.WidenLower(Vector128.CreateScalar(*(ulong*)ptr).AsByte()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Av1IntraLoad4BytesToInt32(byte* ptr)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int32(ptr);
        if (Sse2.IsSupported)
        {
            Vector128<byte> z = Vector128<byte>.Zero;
            return Sse2.UnpackLow(Sse2.UnpackLow(Vector128.CreateScalar(*(uint*)ptr).AsByte(), z), z).AsInt32();
        }
        return Vector128.Create((int)ptr[0], ptr[1], ptr[2], ptr[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Av1IntraPack8Int16ToUInt64(Vector128<short> v)
    {
        if (Sse2.IsSupported)
            return Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar();
        return Vector128.Narrow(v.AsUInt16(), v.AsUInt16()).AsUInt64().ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Av1IntraPack4Int32ToUInt32(Vector128<int> v)
    {
        if (Sse2.IsSupported)
        {
            Vector128<short> p16 = Sse2.PackSignedSaturate(v, v);
            return Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar();
        }
        Vector128<short> s16 = Vector128.Narrow(Vector128.Max(Vector128<int>.Zero, Vector128.Min(Vector128.Create(255), v)), Vector128<int>.Zero);
        return Vector128.Narrow(s16.AsUInt16(), Vector128<ushort>.Zero).AsUInt32().ToScalar();
    }

    private static bool TryPredictPaethByteVector128(byte* dst, int stride, ReadOnlySpan<int> e, int tlIdx, int w, int h)
    {
        if (w < 8) return false;
        int tl = e[tlIdx];
        Vector128<short> vTl = Vector128.Create((short)tl);
        fixed (int* pEdge = e)
        {
            int* topPtr = pEdge + tlIdx + 1;
            for (int y = 0; y < h; y++)
            {
                int left = e[tlIdx - 1 - y];
                Vector128<short> vLeft = Vector128.Create((short)left);
                Vector128<short> vLeftMinusTl = vLeft - vTl;
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<int> t0 = Vector128.LoadUnsafe(ref *(topPtr + x));
                    Vector128<int> t1 = Vector128.LoadUnsafe(ref *(topPtr + x + 4));
                    Vector128<short> top = Sse2.IsSupported ? Sse2.PackSignedSaturate(t0, t1) : Vector128.Narrow(t0, t1);
                    Vector128<short> baseP = vLeftMinusTl + top;
                    Vector128<short> dl = Vector128.Abs(vLeft - baseP);
                    Vector128<short> dt = Vector128.Abs(top - baseP);
                    Vector128<short> dtl = Vector128.Abs(vTl - baseP);

                    Vector128<short> pickTop = Vector128.Equals(Vector128.Min(dt, dtl), dt);
                    Vector128<short> res = Vector128.ConditionalSelect(pickTop, top, vTl);
                    Vector128<short> pickLeft = Vector128.Equals(Vector128.Min(dl, dt), dl) & Vector128.Equals(Vector128.Min(dl, dtl), dl);
                    res = Vector128.ConditionalSelect(pickLeft, vLeft, res);

                    Unsafe.WriteUnaligned(row + x, Av1IntraPack8Int16ToUInt64(res));
                }
                for (; x < w; x++)
                {
                    int top = topPtr[x];
                    int baseP = left + top - tl;
                    int dl = Math.Abs(left - baseP), dt = Math.Abs(top - baseP), dtl = Math.Abs(tl - baseP);
                    row[x] = (byte)(dl <= dt && dl <= dtl ? left : (dt <= dtl ? top : tl));
                }
            }
        }
        return true;
    }

    private static bool TryPredictSmoothByteVector128(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (w < 4) return false;
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int right = e[tl + w], bottom = e[tl - h];
        Vector128<int> v256 = Vector128.Create(256);
        Vector128<int> vRight = Vector128.Create(right);

        fixed (int* pEdge = e)
        fixed (byte* pWh = wH)
        {
            int* topPtr = pEdge + tl + 1;
            for (int y = 0; y < h; y++)
            {
                int wv = wV[y], iwV = 256 - wv, left = e[tl - 1 - y];
                Vector128<int> vWv = Vector128.Create(wv);
                Vector128<int> vBotTerm = Vector128.Create((iwV * bottom) + 256);
                Vector128<int> vLeft = Vector128.Create(left);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 4 <= w; x += 4)
                {
                    Vector128<int> top = Vector128.LoadUnsafe(ref *(topPtr + x));
                    Vector128<int> wh = Av1IntraLoad4BytesToInt32(pWh + x);
                    Vector128<int> iwh = v256 - wh;
                    Vector128<int> pred = ((vWv * top) + vBotTerm) + ((wh * vLeft) + (iwh * vRight));
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack4Int32ToUInt32(pred >> 9));
                }
                for (; x < w; x++)
                {
                    int wh = pWh[x];
                    row[x] = (byte)(((wv * topPtr[x]) + (iwV * bottom) + (wh * left) + ((256 - wh) * right) + 256) >> 9);
                }
            }
        }
        return true;
    }

    private static bool TryPredictSmoothVByteVector128(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (w < 4) return false;
        ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
        int bottom = e[tl - h];
        fixed (int* pEdge = e)
        {
            int* topPtr = pEdge + tl + 1;
            for (int y = 0; y < h; y++)
            {
                int wv = wV[y], iwV = 256 - wv;
                Vector128<int> vWv = Vector128.Create(wv);
                Vector128<int> vBias = Vector128.Create((iwV * bottom) + 128);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 4 <= w; x += 4)
                {
                    Vector128<int> pred = (vWv * Vector128.LoadUnsafe(ref *(topPtr + x))) + vBias;
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack4Int32ToUInt32(pred >> 8));
                }
                for (; x < w; x++)
                    row[x] = (byte)(((wv * topPtr[x]) + (iwV * bottom) + 128) >> 8);
            }
        }
        return true;
    }

    private static bool TryPredictSmoothHByteVector128(byte* dst, int stride, ReadOnlySpan<int> e, int tl, int w, int h)
    {
        if (w < 4) return false;
        ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
        int right = e[tl + w];
        Vector128<int> v256 = Vector128.Create(256);
        Vector128<int> vRight = Vector128.Create(right);
        Vector128<int> v128 = Vector128.Create(128);

        fixed (byte* pWh = wH)
        {
            for (int y = 0; y < h; y++)
            {
                int left = e[tl - 1 - y];
                Vector128<int> vLeft = Vector128.Create(left);
                byte* row = dst + (y * stride);
                int x = 0;
                for (; x + 4 <= w; x += 4)
                {
                    Vector128<int> wh = Av1IntraLoad4BytesToInt32(pWh + x);
                    Vector128<int> iwh = v256 - wh;
                    Vector128<int> pred = ((wh * vLeft) + (iwh * vRight)) + v128;
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack4Int32ToUInt32(pred >> 8));
                }
                for (; x < w; x++)
                {
                    int wh = pWh[x];
                    row[x] = (byte)(((wh * left) + ((256 - wh) * right) + 128) >> 8);
                }
            }
        }
        return true;
    }

    private static void PredictCflByteVector128(byte* dst, int stride, ReadOnlySpan<short> ac, int dc, int w, int h, int alpha)
    {
        Vector128<int> vAlpha = Vector128.Create(alpha);
        Vector128<int> vDc = Vector128.Create(dc);
        Vector128<int> v32 = Vector128.Create(32);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        fixed (short* pAc = ac)
        {
            for (int y = 0; y < h; y++)
            {
                byte* row = dst + (y * stride);
                short* aRow = pAc + (y * w);
                int x = 0;
                for (; x + 4 <= w; x += 4)
                {
                    Vector128<int> a;
                    if (Sse41.IsSupported)
                    {
                        a = Sse41.ConvertToVector128Int32(aRow + x);
                    }
                    else if (Sse2.IsSupported)
                    {
                        Vector128<short> s = Vector128.CreateScalar(*(ulong*)(aRow + x)).AsInt16();
                        a = Sse2.ShiftRightArithmetic(Sse2.UnpackLow(s, s).AsInt32(), 16);
                    }
                    else
                    {
                        a = Vector128.WidenLower(Vector128.CreateScalar(*(ulong*)(aRow + x)).AsInt16());
                    }

                    Vector128<int> diff = vAlpha * a;
                    Vector128<int> mag = (Vector128.Abs(diff) + v32) >> 6;
                    Vector128<int> negMask = Vector128.LessThan(diff, vZero);
                    Vector128<int> signedMag = Vector128.ConditionalSelect(negMask, -mag, mag);
                    Vector128<int> v = Vector128.Min(v255, Vector128.Max(vZero, vDc + signedMag));
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack4Int32ToUInt32(v));
                }
                for (; x < w; x++)
                {
                    int diff = alpha * aRow[x];
                    int mag = (Math.Abs(diff) + 32) >> 6;
                    row[x] = (byte)Math.Clamp(diff < 0 ? dc - mag : dc + mag, 0, 255);
                }
            }
        }
    }

    /// <summary>8-bit 跨平台 Vector128 方向性預測 Z1（角度 &lt; 90°，8 px/iter int16，100% Bit-Exact）。</summary>
    [SkipLocalsInit]
    private static void PredictZ1ByteVector128(
        byte* dst, int stride, int* pTop, int topCount, int maxBaseX, int w, int h, int dx, int inc)
    {
        if (w < 8)
        {
            byte edgeSmall = (byte)pTop[maxBaseX];
            for (int y = 0, xpos = dx; y < h; y++, xpos += dx)
            {
                byte* row = dst + (y * stride);
                int frac = xpos & 0x3E;
                int invFrac = 64 - frac;
                for (int x = 0, bx = xpos >> 6; x < w; x++, bx += inc)
                {
                    if (bx < maxBaseX)
                    {
                        row[x] = (byte)(((pTop[bx] * invFrac) + (pTop[bx + 1] * frac) + 32) >> 6);
                    }
                    else
                    {
                        Unsafe.InitBlockUnaligned(row + x, edgeSmall, (uint)(w - x));
                        break;
                    }
                }
            }
            return;
        }

        byte* topB = stackalloc byte[256];
        int copyN = Math.Clamp(topCount, 0, 255);
        for (int i = 0; i < copyN; i++)
            topB[i] = (byte)pTop[i];
        int safeEdgeIdx = Math.Clamp(maxBaseX, 0, Math.Max(0, copyN - 1));
        byte edge = copyN > 0 ? topB[safeEdgeIdx] : (byte)128;
        Vector128<short> v32 = Vector128.Create((short)32);

        for (int y = 0, xpos = dx; y < h; y++, xpos += dx)
        {
            byte* row = dst + (y * stride);
            int frac = xpos & 0x3E;
            int invFrac = 64 - frac;
            int bx = xpos >> 6;
            int x = 0;

            if (inc == 1)
            {
                Vector128<short> vFrac = Vector128.Create((short)frac);
                Vector128<short> vInv = Vector128.Create((short)invFrac);
                for (; x + 8 <= w && bx + 8 <= maxBaseX; x += 8, bx += 8)
                {
                    Vector128<short> a = Av1IntraLoad8BytesToInt16(topB + bx);
                    Vector128<short> b = Av1IntraLoad8BytesToInt16(topB + bx + 1);
                    Vector128<short> s = (((a * vInv) + (b * vFrac)) + v32) >> 6;
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack8Int16ToUInt64(s));
                }
            }

            for (; x < w; x++, bx += inc)
            {
                if (bx < maxBaseX)
                {
                    row[x] = (byte)(((topB[bx] * invFrac) + (topB[bx + 1] * frac) + 32) >> 6);
                }
                else
                {
                    Unsafe.InitBlockUnaligned(row + x, edge, (uint)(w - x));
                    break;
                }
            }
        }
    }

    /// <summary>8-bit 跨平台 Vector128 方向性預測 Z2（角度 90°..180°，8 px/iter int16，100% Bit-Exact）。</summary>
    [SkipLocalsInit]
    private static void PredictZ2ByteVector128(
        byte* dst, int stride, int* edgeInt, int etl, int leftStart, int topEnd,
        int w, int h, int dx, int dy, bool upAbove, bool upLeft)
    {
        int incX = upAbove ? 2 : 1;
        int leftIdx = etl - (upLeft ? 2 : 1);
        int initX = ((upAbove ? 2 : 1) << 6) - dx;
        int shiftY = 6 + (upLeft ? 1 : 0);

        if (w < 8)
        {
            for (int y = 0, xpos = initX; y < h; y++, xpos -= dx)
            {
                byte* row = dst + (y * stride);
                int bx = xpos >> 6;
                int fx = xpos & 0x3E;
                int invFx = 64 - fx;
                int ypos = (y << shiftY) - dy;
                int x = 0;

                for (; x < w && bx < 0; x++, bx += incX, ypos -= dy)
                {
                    int by = ypos >> 6;
                    int fy = ypos & 0x3E;
                    row[x] = (byte)(((edgeInt[leftIdx - by] * (64 - fy)) + (edgeInt[leftIdx - by - 1] * fy) + 32) >> 6);
                }
                for (; x < w; x++, bx += incX)
                    row[x] = (byte)(((edgeInt[etl + bx] * invFx) + (edgeInt[etl + bx + 1] * fx) + 32) >> 6);
            }
            return;
        }

        byte* edgeB = stackalloc byte[256];
        int copyFrom = Math.Max(0, leftStart - 2);
        int copyTo = Math.Min(128, topEnd);
        for (int i = copyFrom; i <= copyTo; i++)
            edgeB[i] = (byte)edgeInt[i];

        Vector128<short> v32 = Vector128.Create((short)32);

        for (int y = 0, xpos = initX; y < h; y++, xpos -= dx)
        {
            byte* row = dst + (y * stride);
            int bx = xpos >> 6;
            int fx = xpos & 0x3E;
            int invFx = 64 - fx;
            int ypos = (y << shiftY) - dy;
            int x = 0;

            for (; x < w && bx < 0; x++, bx += incX, ypos -= dy)
            {
                int by = ypos >> 6;
                int fy = ypos & 0x3E;
                row[x] = (byte)(((edgeB[leftIdx - by] * (64 - fy)) + (edgeB[leftIdx - by - 1] * fy) + 32) >> 6);
            }

            if (incX == 1 && x + 8 <= w)
            {
                Vector128<short> vFx = Vector128.Create((short)fx);
                Vector128<short> vInvFx = Vector128.Create((short)invFx);
                for (; x + 8 <= w; x += 8, bx += 8)
                {
                    Vector128<short> a = Av1IntraLoad8BytesToInt16(edgeB + etl + bx);
                    Vector128<short> b = Av1IntraLoad8BytesToInt16(edgeB + etl + bx + 1);
                    Vector128<short> s = (((a * vInvFx) + (b * vFx)) + v32) >> 6;
                    Unsafe.WriteUnaligned(row + x, Av1IntraPack8Int16ToUInt64(s));
                }
            }

            for (; x < w; x++, bx += incX)
                row[x] = (byte)(((edgeB[etl + bx] * invFx) + (edgeB[etl + bx + 1] * fx) + 32) >> 6);
        }
    }
}
