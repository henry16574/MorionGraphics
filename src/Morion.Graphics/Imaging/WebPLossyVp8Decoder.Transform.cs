using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Decoder
{
    private static void InverseWht4x4(Span<short> input)
    {
        ref short p = ref MemoryMarshal.GetReference(input);
        if (Sse41.IsSupported)
        {
            Vector128<short> s01 = Vector128.LoadUnsafe(ref p, 0);
            Vector128<short> s23 = Vector128.LoadUnsafe(ref p, 8);
            Vector128<int> r0 = Sse41.ConvertToVector128Int32(s01);
            Vector128<int> r1 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(s01, 8));
            Vector128<int> r2 = Sse41.ConvertToVector128Int32(s23);
            Vector128<int> r3 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(s23, 8));

            Transpose4x4(ref r0, ref r1, ref r2, ref r3);

            Vector128<int> a = r0 + r3;
            Vector128<int> b = r1 + r2;
            Vector128<int> c = r1 - r2;
            Vector128<int> d = r0 - r3;
            r0 = a + b;
            r1 = c + d;
            r2 = a - b;
            r3 = d - c;

            Transpose4x4(ref r0, ref r1, ref r2, ref r3);

            Vector128<int> v3 = Vector128.Create(3);
            a = r0 + r3;
            b = r1 + r2;
            c = r1 - r2;
            d = r0 - r3;
            Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(a + b + v3, 3),
                Sse2.ShiftRightArithmetic(c + d + v3, 3)).StoreUnsafe(ref p, 0);
            Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(a - b + v3, 3),
                Sse2.ShiftRightArithmetic(d - c + v3, 3)).StoreUnsafe(ref p, 8);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            InverseWht4x4PortableVector128(ref p);
            return;
        }

        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a = Unsafe.Add(ref p, o) + Unsafe.Add(ref p, o + 3);
            int b = Unsafe.Add(ref p, o + 1) + Unsafe.Add(ref p, o + 2);
            int c = Unsafe.Add(ref p, o + 1) - Unsafe.Add(ref p, o + 2);
            int d = Unsafe.Add(ref p, o) - Unsafe.Add(ref p, o + 3);
            tmp[o] = a + b;
            tmp[o + 1] = c + d;
            tmp[o + 2] = a - b;
            tmp[o + 3] = d - c;
        }
        for (int i = 0; i < 4; i++)
        {
            int a = tmp[i] + tmp[12 + i];
            int b = tmp[4 + i] + tmp[8 + i];
            int c = tmp[4 + i] - tmp[8 + i];
            int d = tmp[i] - tmp[12 + i];
            Unsafe.Add(ref p, i) = (short)((a + b + 3) >> 3);
            Unsafe.Add(ref p, 4 + i) = (short)((c + d + 3) >> 3);
            Unsafe.Add(ref p, 8 + i) = (short)((a - b + 3) >> 3);
            Unsafe.Add(ref p, 12 + i) = (short)((d - c + 3) >> 3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddDcOnly4x4(int dc, ref byte planeBase, int stride, int px, int py)
    {
        int delta = (dc + 4) >> 3;
        if (delta == 0) return;

        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        if (Sse2.IsSupported)
        {
            Vector128<uint> r01 = Sse2.UnpackLow(
                Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref dst)),
                Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, stride))));
            Vector128<uint> r23 = Sse2.UnpackLow(
                Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 2 * stride))),
                Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 3 * stride))));
            Vector128<byte> v = Sse2.UnpackLow(r01.AsUInt64(), r23.AsUInt64()).AsByte();
            Vector128<uint> res = delta > 0
                ? Sse2.AddSaturate(v, Vector128.Create((byte)Math.Min(delta, 255))).AsUInt32()
                : Sse2.SubtractSaturate(v, Vector128.Create((byte)Math.Min(-delta, 255))).AsUInt32();
            if (Sse41.IsSupported)
            {
                Unsafe.WriteUnaligned(ref dst, res.ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), Sse41.Extract(res, 1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), Sse41.Extract(res, 2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), Sse41.Extract(res, 3));
            }
            else
            {
                Unsafe.WriteUnaligned(ref dst, res.GetElement(0));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), res.GetElement(1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), res.GetElement(2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), res.GetElement(3));
            }
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            AddDcOnly4x4Vector128(dc, ref planeBase, stride, px, py);
            return;
        }

        for (int i = 0; i < 4; i++)
        {
            ref byte row = ref Unsafe.Add(ref dst, i * stride);
            row = ClampByte(row + delta);
            Unsafe.Add(ref row, 1) = ClampByte(Unsafe.Add(ref row, 1) + delta);
            Unsafe.Add(ref row, 2) = ClampByte(Unsafe.Add(ref row, 2) + delta);
            Unsafe.Add(ref row, 3) = ClampByte(Unsafe.Add(ref row, 3) + delta);
        }
    }

    private static void AddIdct4x4Sparse(int lastIdx, ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        if (lastIdx == 1)
        {
            AddIdct4x4DcAc1(ref inRef, ref planeBase, stride, px, py);
        }
        else if (lastIdx == 2)
        {
            AddIdct4x4DcAc2(ref inRef, ref planeBase, stride, px, py);
        }
        else
        {
            AddIdct4x4AndClear(ref inRef, ref planeBase, stride, px, py);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddIdct4x4DcAc1(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        int i0 = inRef;
        int i1 = Unsafe.Add(ref inRef, 1);
        inRef = 0;
        Unsafe.Add(ref inRef, 1) = 0;

        int c1 = (i1 * sinpi8) >> 16;
        int d1 = i1 + ((i1 * cospi8) >> 16);
        int delta0 = (i0 + d1 + 4) >> 3;
        int delta1 = (i0 + c1 + 4) >> 3;
        int delta2 = (i0 - c1 + 4) >> 3;
        int delta3 = (i0 - d1 + 4) >> 3;

        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        if (Sse41.IsSupported)
        {
            short s0 = (short)Math.Clamp(delta0, short.MinValue, short.MaxValue);
            short s1 = (short)Math.Clamp(delta1, short.MinValue, short.MaxValue);
            short s2 = (short)Math.Clamp(delta2, short.MinValue, short.MaxValue);
            short s3 = (short)Math.Clamp(delta3, short.MinValue, short.MaxValue);
            Vector128<short> dRow = Vector128.Create(s0, s1, s2, s3, s0, s1, s2, s3);
            AddPackedDeltas4x4(dRow, dRow, ref dst, stride);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            short s0 = (short)Math.Clamp(delta0, short.MinValue, short.MaxValue);
            short s1 = (short)Math.Clamp(delta1, short.MinValue, short.MaxValue);
            short s2 = (short)Math.Clamp(delta2, short.MinValue, short.MaxValue);
            short s3 = (short)Math.Clamp(delta3, short.MinValue, short.MaxValue);
            Vector128<short> dRow = Vector128.Create(s0, s1, s2, s3, s0, s1, s2, s3);
            AddPackedDeltas4x4Vector128(dRow, dRow, ref dst, stride);
            return;
        }

        for (int r = 0; r < 4; r++)
        {
            ref byte row = ref Unsafe.Add(ref dst, r * stride);
            row = ClampByte(row + delta0);
            Unsafe.Add(ref row, 1) = ClampByte(Unsafe.Add(ref row, 1) + delta1);
            Unsafe.Add(ref row, 2) = ClampByte(Unsafe.Add(ref row, 2) + delta2);
            Unsafe.Add(ref row, 3) = ClampByte(Unsafe.Add(ref row, 3) + delta3);
        }
    }

    private static void AddIdct4x4DcAc2(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        int dc = inRef;
        int h1 = Unsafe.Add(ref inRef, 1);
        int v1 = Unsafe.Add(ref inRef, 4);
        inRef = 0;
        Unsafe.Add(ref inRef, 1) = 0;
        Unsafe.Add(ref inRef, 4) = 0;

        int vc1 = (v1 * sinpi8) >> 16;
        int vd1 = v1 + ((v1 * cospi8) >> 16);
        int t0 = dc + vd1;
        int t1 = dc + vc1;
        int t2 = dc - vc1;
        int t3 = dc - vd1;

        int hc1 = (h1 * sinpi8) >> 16;
        int hd1 = h1 + ((h1 * cospi8) >> 16);

        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        if (Sse41.IsSupported)
        {
            Vector128<int> hVec = Vector128.Create(hd1 + 4, hc1 + 4, -hc1 + 4, -hd1 + 4);
            Vector128<short> d01 = Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(Vector128.Create(t0) + hVec, 3),
                Sse2.ShiftRightArithmetic(Vector128.Create(t1) + hVec, 3));
            Vector128<short> d23 = Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(Vector128.Create(t2) + hVec, 3),
                Sse2.ShiftRightArithmetic(Vector128.Create(t3) + hVec, 3));
            AddPackedDeltas4x4(d01, d23, ref dst, stride);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Vector128<int> hVec = Vector128.Create(hd1 + 4, hc1 + 4, -hc1 + 4, -hd1 + 4);
            Vector128<short> d01 = V128PackSignedSaturate(
                Vector128.ShiftRightArithmetic(Vector128.Create(t0) + hVec, 3),
                Vector128.ShiftRightArithmetic(Vector128.Create(t1) + hVec, 3));
            Vector128<short> d23 = V128PackSignedSaturate(
                Vector128.ShiftRightArithmetic(Vector128.Create(t2) + hVec, 3),
                Vector128.ShiftRightArithmetic(Vector128.Create(t3) + hVec, 3));
            AddPackedDeltas4x4Vector128(d01, d23, ref dst, stride);
            return;
        }

        AddRow4Scalar(ref dst, t0, hc1, hd1);
        AddRow4Scalar(ref Unsafe.Add(ref dst, stride), t1, hc1, hd1);
        AddRow4Scalar(ref Unsafe.Add(ref dst, 2 * stride), t2, hc1, hd1);
        AddRow4Scalar(ref Unsafe.Add(ref dst, 3 * stride), t3, hc1, hd1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow4Scalar(ref byte row, int t, int hc1, int hd1)
    {
        row = ClampByte(row + ((t + hd1 + 4) >> 3));
        Unsafe.Add(ref row, 1) = ClampByte(Unsafe.Add(ref row, 1) + ((t + hc1 + 4) >> 3));
        Unsafe.Add(ref row, 2) = ClampByte(Unsafe.Add(ref row, 2) + ((t - hc1 + 4) >> 3));
        Unsafe.Add(ref row, 3) = ClampByte(Unsafe.Add(ref row, 3) + ((t - hd1 + 4) >> 3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPackedDeltas4x4(Vector128<short> d01, Vector128<short> d23, ref byte dst, int stride)
    {
        uint p0 = Unsafe.ReadUnaligned<uint>(ref dst);
        uint p1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, stride));
        uint p2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 2 * stride));
        uint p3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 3 * stride));
        Vector128<byte> pred = Vector128.Create(p0, p1, p2, p3).AsByte();
        Vector128<short> sum01 = Sse2.AddSaturate(Sse41.ConvertToVector128Int16(pred), d01);
        Vector128<short> sum23 = Sse2.AddSaturate(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pred, 8)), d23);
        Vector128<uint> res = Sse2.PackUnsignedSaturate(sum01, sum23).AsUInt32();
        Unsafe.WriteUnaligned(ref dst, res.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), res.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), res.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), res.GetElement(3));
    }

    /// <summary>
    /// RFC 6386 §14.3 16-bit <c>pmulhw</c> SSE4.1 4×4 IDCT（單次 32-byte 向量歸零、零 <c>pmulld</c>、減半轉置），
    /// 利用恆等式 <c>(x * 35468) &gt;&gt; 16 == x + ((x * -30068) &gt;&gt; 16)</c> 保持與 32-bit 運算 100% 位元級一致。
    /// </summary>
    private static void AddIdct4x4AndClear(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);

        if (Sse41.IsSupported)
        {
            Vector128<short> vCos = Vector128.Create((short)cospi8);
            Vector128<short> vSinM = Vector128.Create((short)(sinpi8 - 65536)); // -30068
            Vector128<short> vFour = Vector128.Create((short)4);

            Vector128<short> s01 = Vector128.LoadUnsafe(ref inRef, 0);
            Vector128<short> s23 = Vector128.LoadUnsafe(ref inRef, 8);
            if (Avx.IsSupported)
            {
                Vector256<short>.Zero.StoreUnsafe(ref inRef);
            }
            else
            {
                Vector128<short>.Zero.StoreUnsafe(ref inRef, 0);
                Vector128<short>.Zero.StoreUnsafe(ref inRef, 8);
            }

            Vector128<short> x0 = s01;
            Vector128<short> x1 = Sse2.ShiftRightLogical128BitLane(s01, 8);
            Vector128<short> x2 = s23;
            Vector128<short> x3 = Sse2.ShiftRightLogical128BitLane(s23, 8);

            // Pass 1 across columns (1-μop pmulhw)
            Vector128<short> a1 = x0 + x2;
            Vector128<short> b1 = x0 - x2;
            Vector128<short> t1 = x1 + Sse2.MultiplyHigh(x1, vSinM);
            Vector128<short> t2 = x3 + Sse2.MultiplyHigh(x3, vCos);
            Vector128<short> c1 = t1 - t2;
            t1 = x1 + Sse2.MultiplyHigh(x1, vCos);
            t2 = x3 + Sse2.MultiplyHigh(x3, vSinM);
            Vector128<short> d1 = t1 + t2;

            Vector128<short> r0 = a1 + d1;
            Vector128<short> r1 = b1 + c1;
            Vector128<short> r2 = b1 - c1;
            Vector128<short> r3 = a1 - d1;

            // 4×4 short transpose (4 unpacks)
            Vector128<short> u0 = Sse2.UnpackLow(r0, r1);
            Vector128<short> u1 = Sse2.UnpackLow(r2, r3);
            Vector128<short> p01 = Sse2.UnpackLow(u0.AsInt32(), u1.AsInt32()).AsInt16();
            Vector128<short> p23 = Sse2.UnpackHigh(u0.AsInt32(), u1.AsInt32()).AsInt16();
            r0 = p01;
            r1 = Sse2.ShiftRightLogical128BitLane(p01, 8);
            r2 = p23;
            r3 = Sse2.ShiftRightLogical128BitLane(p23, 8);

            // Pass 2 across rows (1-μop pmulhw)
            a1 = r0 + r2;
            b1 = r0 - r2;
            t1 = r1 + Sse2.MultiplyHigh(r1, vSinM);
            t2 = r3 + Sse2.MultiplyHigh(r3, vCos);
            c1 = t1 - t2;
            t1 = r1 + Sse2.MultiplyHigh(r1, vCos);
            t2 = r3 + Sse2.MultiplyHigh(r3, vSinM);
            d1 = t1 + t2;

            r0 = a1 + d1;
            r1 = b1 + c1;
            r2 = b1 - c1;
            r3 = a1 - d1;

            // Final 4×4 short transpose directly into packed [row0|row1] and [row2|row3]
            u0 = Sse2.UnpackLow(r0, r1);
            u1 = Sse2.UnpackLow(r2, r3);
            Vector128<short> d01 = Sse2.ShiftRightArithmetic(Sse2.UnpackLow(u0.AsInt32(), u1.AsInt32()).AsInt16() + vFour, 3);
            Vector128<short> d23 = Sse2.ShiftRightArithmetic(Sse2.UnpackHigh(u0.AsInt32(), u1.AsInt32()).AsInt16() + vFour, 3);
            AddPackedDeltas4x4(d01, d23, ref dst, stride);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            AddIdct4x4AndClearVector128(ref inRef, ref planeBase, stride, px, py);
            return;
        }

        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int i0 = Unsafe.Add(ref inRef, i);
            int i1 = Unsafe.Add(ref inRef, 4 + i);
            int i2 = Unsafe.Add(ref inRef, 8 + i);
            int i3 = Unsafe.Add(ref inRef, 12 + i);
            Unsafe.Add(ref inRef, i) = 0;
            Unsafe.Add(ref inRef, 4 + i) = 0;
            Unsafe.Add(ref inRef, 8 + i) = 0;
            Unsafe.Add(ref inRef, 12 + i) = 0;
            int a1 = i0 + i2;
            int b1 = i0 - i2;
            int t1 = (i1 * sinpi8) >> 16;
            int t2 = i3 + ((i3 * cospi8) >> 16);
            int c1 = t1 - t2;
            t1 = i1 + ((i1 * cospi8) >> 16);
            t2 = (i3 * sinpi8) >> 16;
            int d1 = t1 + t2;
            tmp[i] = a1 + d1;
            tmp[4 + i] = b1 + c1;
            tmp[8 + i] = b1 - c1;
            tmp[12 + i] = a1 - d1;
        }
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = tmp[o] + tmp[o + 2];
            int b1 = tmp[o] - tmp[o + 2];
            int t1 = (tmp[o + 1] * sinpi8) >> 16;
            int t2 = tmp[o + 3] + ((tmp[o + 3] * cospi8) >> 16);
            int c1 = t1 - t2;
            t1 = tmp[o + 1] + ((tmp[o + 1] * cospi8) >> 16);
            t2 = (tmp[o + 3] * sinpi8) >> 16;
            int d1 = t1 + t2;

            ref byte row = ref Unsafe.Add(ref dst, i * stride);
            row = ClampByte(row + ((a1 + d1 + 4) >> 3));
            Unsafe.Add(ref row, 1) = ClampByte(Unsafe.Add(ref row, 1) + ((b1 + c1 + 4) >> 3));
            Unsafe.Add(ref row, 2) = ClampByte(Unsafe.Add(ref row, 2) + ((b1 - c1 + 4) >> 3));
            Unsafe.Add(ref row, 3) = ClampByte(Unsafe.Add(ref row, 3) + ((a1 - d1 + 4) >> 3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Predict16x16(ref byte planeBase, int stride, int x, int y, int mode) =>
        PredictNxN(ref planeBase, stride, x, y, 16, mode);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Predict8x8(ref byte planeBase, int stride, int x, int y, int mode) =>
        PredictNxN(ref planeBase, stride, x, y, 8, mode);

    private static void PredictNxN(ref byte pBase, int stride, int x, int y, int n, int mode)
    {
        ref byte dst = ref Unsafe.Add(ref pBase, (y * stride) + x);

        if (mode == 0) // DC_PRED
        {
            int sum = 0, cnt = 0;
            if (y > 0)
            {
                ref byte top = ref Unsafe.Subtract(ref dst, stride);
                if (n == 16 && Sse2.IsSupported)
                {
                    Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(Vector128.LoadUnsafe(ref top), Vector128<byte>.Zero);
                    sum += sad.GetElement(0) + sad.GetElement(4);
                }
                else if (n == 8 && Sse2.IsSupported)
                {
                    Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(
                        Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref top)).AsByte(),
                        Vector128<byte>.Zero);
                    sum += sad.ToScalar();
                }
                else if (n == 16 && Vector128.IsHardwareAccelerated)
                {
                    sum += V128SumBytes16(Vector128.LoadUnsafe(ref top));
                }
                else if (n == 8 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
                {
                    sum += V128SumBytes8(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref top)).AsByte());
                }
                else
                {
                    for (int i = 0; i < n; i++) sum += Unsafe.Add(ref top, i);
                }
                cnt += n;
            }
            if (x > 0)
            {
                ref byte left = ref Unsafe.Subtract(ref dst, 1);
                for (int i = 0; i < n; i++) sum += Unsafe.Add(ref left, i * stride);
                cnt += n;
            }
            byte dc = cnt == 0 ? (byte)128 : (byte)((sum + (cnt >> 1)) / cnt);
            FillNxN(ref dst, stride, n, dc);
        }
        else if (mode == 1) // V_PRED
        {
            if (y > 0)
            {
                ref byte top = ref Unsafe.Subtract(ref dst, stride);
                if (n == 16)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref top);
                    for (int r = 0; r < 16; r++) v.StoreUnsafe(ref Unsafe.Add(ref dst, r * stride));
                }
                else if (n == 8)
                {
                    ulong v = Unsafe.ReadUnaligned<ulong>(ref top);
                    for (int r = 0; r < 8; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, r * stride), v);
                }
                else
                {
                    uint v = Unsafe.ReadUnaligned<uint>(ref top);
                    for (int r = 0; r < 4; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, r * stride), v);
                }
            }
            else
            {
                FillNxN(ref dst, stride, n, 127);
            }
        }
        else if (mode == 2) // H_PRED
        {
            if (x > 0)
            {
                if (n == 16)
                {
                    for (int r = 0; r < 16; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref dst, r * stride);
                        Vector128.Create(Unsafe.Subtract(ref row, 1)).StoreUnsafe(ref row);
                    }
                }
                else if (n == 8)
                {
                    for (int r = 0; r < 8; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref dst, r * stride);
                        Unsafe.WriteUnaligned(ref row, Unsafe.Subtract(ref row, 1) * 0x0101010101010101UL);
                    }
                }
                else
                {
                    for (int r = 0; r < 4; r++)
                    {
                        ref byte row = ref Unsafe.Add(ref dst, r * stride);
                        Unsafe.WriteUnaligned(ref row, Unsafe.Subtract(ref row, 1) * 0x01010101u);
                    }
                }
            }
            else
            {
                FillNxN(ref dst, stride, n, 129);
            }
        }
        else // TM_PRED
        {
            byte tl = y == 0 ? (byte)127 : (x == 0 ? (byte)129 : Unsafe.Subtract(ref dst, stride + 1));
            if (n == 16 && Avx2.IsSupported)
            {
                Vector256<short> topVec = y > 0
                    ? Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.Subtract(ref dst, stride)))
                    : Vector256.Create((short)127);
                Vector256<short> topDelta = topVec - Vector256.Create((short)tl);
                for (int r = 0; r < 16; r++)
                {
                    ref byte row = ref Unsafe.Add(ref dst, r * stride);
                    short lv = x > 0 ? Unsafe.Subtract(ref row, 1) : (short)129;
                    Vector256<short> v = Vector256.Create(lv) + topDelta;
                    Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).StoreUnsafe(ref row);
                }
                return;
            }
            if (n == 16 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                PredictTm16x16Vector128(ref dst, stride, x, y, tl);
                return;
            }
            if (n == 8 && Sse41.IsSupported)
            {
                Vector128<short> topVec = y > 0
                    ? Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Subtract(ref dst, stride))).AsByte())
                    : Vector128.Create((short)127);
                Vector128<short> topDelta = topVec - Vector128.Create((short)tl);
                for (int r = 0; r < 8; r++)
                {
                    ref byte row = ref Unsafe.Add(ref dst, r * stride);
                    short lv = x > 0 ? Unsafe.Subtract(ref row, 1) : (short)129;
                    Vector128<short> v = Vector128.Create(lv) + topDelta;
                    Unsafe.WriteUnaligned(ref row, Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar());
                }
                return;
            }
            if (n == 8 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                PredictTm8x8Vector128(ref dst, stride, x, y, tl);
                return;
            }

            int tlOffset = -tl;
            if (y > 0)
            {
                ref byte top = ref Unsafe.Subtract(ref dst, stride);
                for (int r = 0; r < n; r++)
                {
                    ref byte row = ref Unsafe.Add(ref dst, r * stride);
                    int lv = (x > 0 ? Unsafe.Subtract(ref row, 1) : 129) + tlOffset;
                    for (int c = 0; c < n; c++)
                        Unsafe.Add(ref row, c) = ClampByte(lv + Unsafe.Add(ref top, c));
                }
            }
            else
            {
                int baseVal = 127 + tlOffset;
                for (int r = 0; r < n; r++)
                {
                    ref byte row = ref Unsafe.Add(ref dst, r * stride);
                    byte v = ClampByte((x > 0 ? Unsafe.Subtract(ref row, 1) : 129) + baseVal);
                    for (int c = 0; c < n; c++) Unsafe.Add(ref row, c) = v;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillNxN(ref byte dst, int stride, int n, byte val)
    {
        if (n == 16)
        {
            Vector128<byte> v = Vector128.Create(val);
            for (int r = 0; r < 16; r++) v.StoreUnsafe(ref Unsafe.Add(ref dst, r * stride));
        }
        else if (n == 8)
        {
            ulong v = val * 0x0101010101010101UL;
            for (int r = 0; r < 8; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, r * stride), v);
        }
        else
        {
            uint v = val * 0x01010101u;
            for (int r = 0; r < 4; r++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, r * stride), v);
        }
    }

    private static void Predict4x4(ref byte pBase, int stride, int x, int y, int mode)
    {
        ref byte dst = ref Unsafe.Add(ref pBase, (y * stride) + x);

        if (mode == 1) // B_TM_PRED（SSE4.1 單次 4×4 向量化打包）
        {
            byte tl = y == 0 ? (byte)127 : (x == 0 ? (byte)129 : Unsafe.Subtract(ref dst, stride + 1));
            if (Sse41.IsSupported)
            {
                uint topRaw = y > 0 ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Subtract(ref dst, stride)) : 0x7F7F7F7Fu;
                Vector128<short> top4 = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(topRaw).AsByte()) - Vector128.Create((short)tl);
                Vector128<short> topDelta2 = Sse2.UnpackLow(top4.AsInt64(), top4.AsInt64()).AsInt16();
                short l0, l1, l2, l3;
                if (x > 0)
                {
                    ref byte left = ref Unsafe.Subtract(ref dst, 1);
                    l0 = left;
                    l1 = Unsafe.Add(ref left, stride);
                    l2 = Unsafe.Add(ref left, 2 * stride);
                    l3 = Unsafe.Add(ref left, 3 * stride);
                }
                else
                {
                    l0 = l1 = l2 = l3 = 129;
                }
                Vector128<short> r01 = Vector128.Create(l0, l0, l0, l0, l1, l1, l1, l1) + topDelta2;
                Vector128<short> r23 = Vector128.Create(l2, l2, l2, l2, l3, l3, l3, l3) + topDelta2;
                Vector128<uint> packed = Sse2.PackUnsignedSaturate(r01, r23).AsUInt32();
                Unsafe.WriteUnaligned(ref dst, packed.GetElement(0));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), packed.GetElement(1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), packed.GetElement(2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), packed.GetElement(3));
                return;
            }
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                Predict4x4TmVector128(ref dst, stride, x, y, tl);
                return;
            }
            PredictNxN(ref pBase, stride, x, y, 4, 3);
            return;
        }

        if (mode == 2) // B_VE_PRED
        {
            ref byte top = ref Unsafe.Subtract(ref dst, stride);
            int tl = y == 0 ? 127 : (x == 0 ? 129 : Unsafe.Subtract(ref top, 1));
            int a0 = y > 0 ? top : 127;
            int a1 = y > 0 ? Unsafe.Add(ref top, 1) : 127;
            int a2 = y > 0 ? Unsafe.Add(ref top, 2) : 127;
            int a3 = y > 0 ? Unsafe.Add(ref top, 3) : 127;
            int a4;
            if (y == 0) a4 = 127;
            else if ((x & 15) == 12)
            {
                int mbTopY = (y & ~15) - 1;
                a4 = mbTopY < 0 ? 127 : (x + 4 < stride ? Unsafe.Add(ref pBase, (mbTopY * stride) + x + 4) : Unsafe.Add(ref pBase, (mbTopY * stride) + x + 3));
            }
            else a4 = Unsafe.Add(ref top, 4);

            uint row4;
            if (Sse2.IsSupported || (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian))
            {
                uint pA = (uint)tl | ((uint)a0 << 8) | ((uint)a1 << 16) | ((uint)a2 << 24);
                uint pB = (uint)a0 | ((uint)a1 << 8) | ((uint)a2 << 16) | ((uint)a3 << 24);
                uint pC = (uint)a1 | ((uint)a2 << 8) | ((uint)a3 << 16) | ((uint)a4 << 24);
                row4 = Sse2.IsSupported ? Avg3U32(pA, pB, pC) : Avg3U32Vector128(pA, pB, pC);
            }
            else
            {
                row4 = (uint)((tl + (2 * a0) + a1 + 2) >> 2)
                    | ((uint)((a0 + (2 * a1) + a2 + 2) >> 2) << 8)
                    | ((uint)((a1 + (2 * a2) + a3 + 2) >> 2) << 16)
                    | ((uint)((a2 + (2 * a3) + a4 + 2) >> 2) << 24);
            }
            Unsafe.WriteUnaligned(ref dst, row4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), row4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), row4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), row4);
        }
        else if (mode == 0) // B_DC_PRED
        {
            int sum = 4;
            if (y > 0)
            {
                ref byte top = ref Unsafe.Subtract(ref dst, stride);
                sum += top + Unsafe.Add(ref top, 1) + Unsafe.Add(ref top, 2) + Unsafe.Add(ref top, 3);
            }
            else sum += 127 * 4;

            if (x > 0)
            {
                ref byte left = ref Unsafe.Subtract(ref dst, 1);
                sum += left + Unsafe.Add(ref left, stride) + Unsafe.Add(ref left, 2 * stride) + Unsafe.Add(ref left, 3 * stride);
            }
            else sum += 129 * 4;

            uint fill4 = (uint)(sum >> 3) * 0x01010101u;
            Unsafe.WriteUnaligned(ref dst, fill4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), fill4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), fill4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), fill4);
        }
        else if (mode == 3) // B_HE_PRED
        {
            ref byte left = ref Unsafe.Subtract(ref dst, 1);
            int tl = y == 0 ? 127 : (x == 0 ? 129 : Unsafe.Subtract(ref dst, stride + 1));
            int l0 = x > 0 ? left : 129;
            int l1 = x > 0 ? Unsafe.Add(ref left, stride) : 129;
            int l2 = x > 0 ? Unsafe.Add(ref left, 2 * stride) : 129;
            int l3 = x > 0 ? Unsafe.Add(ref left, 3 * stride) : 129;
            Unsafe.WriteUnaligned(ref dst, (uint)((tl + (2 * l0) + l1 + 2) >> 2) * 0x01010101u);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), (uint)((l0 + (2 * l1) + l2 + 2) >> 2) * 0x01010101u);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), (uint)((l1 + (2 * l2) + l3 + 2) >> 2) * 0x01010101u);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), (uint)((l2 + (2 * l3) + l3 + 2) >> 2) * 0x01010101u);
        }
        else
        {
            Predict4x4Diagonal(ref pBase, stride, x, y, mode);
        }
    }

    private static void Predict4x4Diagonal(ref byte pBase, int stride, int x, int y, int mode)
    {
        static int Avg2(int a, int b) => (a + b + 1) >> 1;
        static int Avg3(int a, int b, int c) => (a + (2 * b) + c + 2) >> 2;

        ref byte dst = ref Unsafe.Add(ref pBase, (y * stride) + x);

        if (mode == 9) // B_HU_PRED (left only)
        {
            ref byte left = ref Unsafe.Subtract(ref dst, 1);
            int l0 = x > 0 ? left : 129, l1 = x > 0 ? Unsafe.Add(ref left, stride) : 129;
            int l2 = x > 0 ? Unsafe.Add(ref left, 2 * stride) : 129, l3 = x > 0 ? Unsafe.Add(ref left, 3 * stride) : 129;
            SetRow4(ref dst, Avg2(l0, l1), Avg3(l0, l1, l2), Avg2(l1, l2), Avg3(l1, l2, l3));
            SetRow4(ref Unsafe.Add(ref dst, stride), Avg2(l1, l2), Avg3(l1, l2, l3), Avg2(l2, l3), Avg3(l2, l3, l3));
            SetRow4(ref Unsafe.Add(ref dst, 2 * stride), Avg2(l2, l3), Avg3(l2, l3, l3), l3, l3);
            SetRow4(ref Unsafe.Add(ref dst, 3 * stride), l3, l3, l3, l3);
            return;
        }

        ref byte top = ref Unsafe.Subtract(ref dst, stride);
        int a0 = y > 0 ? top : 127, a1 = y > 0 ? Unsafe.Add(ref top, 1) : 127;
        int a2 = y > 0 ? Unsafe.Add(ref top, 2) : 127, a3 = y > 0 ? Unsafe.Add(ref top, 3) : 127;

        if (mode == 4 || mode == 7) // B_LD_PRED / B_VL_PRED (top + top-right only)
        {
            int a4, a5, a6, a7;
            if (y == 0)
            {
                a4 = a5 = a6 = a7 = 127;
            }
            else if ((x & 15) == 12)
            {
                int mbTopY = (y & ~15) - 1;
                if (mbTopY < 0) a4 = a5 = a6 = a7 = 127;
                else if (x + 4 < stride)
                {
                    ref byte ar = ref Unsafe.Add(ref pBase, (mbTopY * stride) + x + 4);
                    a4 = ar; a5 = Unsafe.Add(ref ar, 1); a6 = Unsafe.Add(ref ar, 2); a7 = Unsafe.Add(ref ar, 3);
                }
                else
                {
                    a4 = a5 = a6 = a7 = Unsafe.Add(ref pBase, (mbTopY * stride) + x + 3);
                }
            }
            else
            {
                a4 = Unsafe.Add(ref top, 4); a5 = Unsafe.Add(ref top, 5); a6 = Unsafe.Add(ref top, 6); a7 = Unsafe.Add(ref top, 7);
            }

            if (mode == 4)
            {
                SetRow4(ref dst, Avg3(a0, a1, a2), Avg3(a1, a2, a3), Avg3(a2, a3, a4), Avg3(a3, a4, a5));
                SetRow4(ref Unsafe.Add(ref dst, stride), Avg3(a1, a2, a3), Avg3(a2, a3, a4), Avg3(a3, a4, a5), Avg3(a4, a5, a6));
                SetRow4(ref Unsafe.Add(ref dst, 2 * stride), Avg3(a2, a3, a4), Avg3(a3, a4, a5), Avg3(a4, a5, a6), Avg3(a5, a6, a7));
                SetRow4(ref Unsafe.Add(ref dst, 3 * stride), Avg3(a3, a4, a5), Avg3(a4, a5, a6), Avg3(a5, a6, a7), Avg3(a6, a7, a7));
            }
            else
            {
                SetRow4(ref dst, Avg2(a0, a1), Avg2(a1, a2), Avg2(a2, a3), Avg2(a3, a4));
                SetRow4(ref Unsafe.Add(ref dst, stride), Avg3(a0, a1, a2), Avg3(a1, a2, a3), Avg3(a2, a3, a4), Avg3(a3, a4, a5));
                SetRow4(ref Unsafe.Add(ref dst, 2 * stride), Avg2(a1, a2), Avg2(a2, a3), Avg2(a3, a4), Avg3(a4, a5, a6));
                SetRow4(ref Unsafe.Add(ref dst, 3 * stride), Avg3(a1, a2, a3), Avg3(a2, a3, a4), Avg3(a3, a4, a5), Avg3(a5, a6, a7));
            }
            return;
        }

        ref byte lPtr = ref Unsafe.Subtract(ref dst, 1);
        int tl = y == 0 ? 127 : (x == 0 ? 129 : Unsafe.Subtract(ref top, 1));
        int l0v = x > 0 ? lPtr : 129, l1v = x > 0 ? Unsafe.Add(ref lPtr, stride) : 129;
        int l2v = x > 0 ? Unsafe.Add(ref lPtr, 2 * stride) : 129, l3v = x > 0 ? Unsafe.Add(ref lPtr, 3 * stride) : 129;

        switch (mode)
        {
            case 5: // B_RD_PRED
            {
                int e0 = Avg3(l3v, l2v, l1v), e1 = Avg3(l2v, l1v, l0v), e2 = Avg3(l1v, l0v, tl), e3 = Avg3(l0v, tl, a0);
                int e4 = Avg3(tl, a0, a1), e5 = Avg3(a0, a1, a2), e6 = Avg3(a1, a2, a3);
                SetRow4(ref dst, e3, e4, e5, e6);
                SetRow4(ref Unsafe.Add(ref dst, stride), e2, e3, e4, e5);
                SetRow4(ref Unsafe.Add(ref dst, 2 * stride), e1, e2, e3, e4);
                SetRow4(ref Unsafe.Add(ref dst, 3 * stride), e0, e1, e2, e3);
                break;
            }
            case 6: // B_VR_PRED
                SetRow4(ref dst, Avg2(tl, a0), Avg2(a0, a1), Avg2(a1, a2), Avg2(a2, a3));
                SetRow4(ref Unsafe.Add(ref dst, stride), Avg3(l0v, tl, a0), Avg3(tl, a0, a1), Avg3(a0, a1, a2), Avg3(a1, a2, a3));
                SetRow4(ref Unsafe.Add(ref dst, 2 * stride), Avg3(l1v, l0v, tl), Avg2(tl, a0), Avg2(a0, a1), Avg2(a1, a2));
                SetRow4(ref Unsafe.Add(ref dst, 3 * stride), Avg3(l2v, l1v, l0v), Avg3(l0v, tl, a0), Avg3(tl, a0, a1), Avg3(a0, a1, a2));
                break;
            case 8: // B_HD_PRED
                SetRow4(ref dst, Avg2(tl, l0v), Avg3(l0v, tl, a0), Avg3(tl, a0, a1), Avg3(a0, a1, a2));
                SetRow4(ref Unsafe.Add(ref dst, stride), Avg2(l0v, l1v), Avg3(l1v, l0v, tl), Avg2(tl, l0v), Avg3(l0v, tl, a0));
                SetRow4(ref Unsafe.Add(ref dst, 2 * stride), Avg2(l1v, l2v), Avg3(l2v, l1v, l0v), Avg2(l0v, l1v), Avg3(l1v, l0v, tl));
                SetRow4(ref Unsafe.Add(ref dst, 3 * stride), Avg2(l2v, l3v), Avg3(l3v, l2v, l1v), Avg2(l1v, l2v), Avg3(l2v, l1v, l0v));
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Avg3U32(uint a, uint b, uint c)
    {
        Vector128<byte> va = Vector128.CreateScalarUnsafe(a).AsByte();
        Vector128<byte> vb = Vector128.CreateScalarUnsafe(b).AsByte();
        Vector128<byte> vc = Vector128.CreateScalarUnsafe(c).AsByte();
        Vector128<byte> avgAc = Sse2.Average(va, vc);
        Vector128<byte> corr = Sse2.And(Sse2.And(Sse2.Xor(va, vc), Sse2.Xor(avgAc, vb)), Vector128.Create((byte)1));
        return Sse2.Subtract(Sse2.Average(avgAc, vb), corr).AsUInt32().ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte Avg3Sse2ForTest(byte a, byte b, byte c) =>
        (byte)(Avg3U32(a, b, c) & 0xFFu);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetRow4(ref byte dst, int c0, int c1, int c2, int c3) =>
        Unsafe.WriteUnaligned(ref dst, (uint)(byte)c0 | ((uint)(byte)c1 << 8) | ((uint)(byte)c2 << 16) | ((uint)(byte)c3 << 24));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
}
