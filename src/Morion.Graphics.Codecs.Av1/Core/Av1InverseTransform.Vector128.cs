// Ported from dav1d 1.4.1 src/itx_1d.c & src/itx_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1InverseTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> MulInt4_V128(Vector128<int> a, Vector128<int> b) =>
        Sse41.IsSupported ? Sse41.MultiplyLow(a, b) : (a * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Clamp_V128(Vector128<int> v, Vector128<int> min, Vector128<int> max) =>
        Sse41.IsSupported ? Sse41.Min(max, Sse41.Max(min, v)) : Vector128.Clamp(v, min, max);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ShiftRightVar_V128(Vector128<int> v, int shift) => shift switch
    {
        0 => v,
        1 => Vector128.ShiftRightArithmetic(v, 1),
        _ => Vector128.ShiftRightArithmetic(v, 2)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mul12_V128(Vector128<int> a, int ca) =>
        Vector128.ShiftRightArithmetic(MulInt4_V128(a, Vector128.Create(ca)) + Vector128.Create(2048), 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> MulAdd12_V128(Vector128<int> a, int ca, Vector128<int> b, int cb) =>
        Vector128.ShiftRightArithmetic(
            (MulInt4_V128(a, Vector128.Create(ca)) + MulInt4_V128(b, Vector128.Create(cb))) + Vector128.Create(2048), 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> MulAdd11_V128(Vector128<int> a, int ca, Vector128<int> b, int cb) =>
        Vector128.ShiftRightArithmetic(
            (MulInt4_V128(a, Vector128.Create(ca)) + MulInt4_V128(b, Vector128.Create(cb))) + Vector128.Create(1024), 11);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mul181_V128(Vector128<int> a) =>
        Vector128.ShiftRightArithmetic(MulInt4_V128(a, Vector128.Create(181)) + Vector128.Create(128), 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4_V128(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
            Vector128<int> t1 = Sse2.UnpackHigh(r0, r1);
            Vector128<int> t2 = Sse2.UnpackLow(r2, r3);
            Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
            r0 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32();
            r1 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32();
            r2 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32();
            r3 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32();
            return;
        }

        Vector128<int> c0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        Vector128<int> c1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        Vector128<int> c2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        Vector128<int> c3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = c0; r1 = c1; r2 = c2; r3 = c3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4Bytes_V128(ref byte dst, Vector128<int> res)
    {
        Vector128<byte> d4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref dst)).AsByte();
        Vector128<int> px;
        if (Sse41.IsSupported)
        {
            px = Sse41.ConvertToVector128Int32(d4);
        }
        else if (Sse2.IsSupported)
        {
            Vector128<ushort> u16 = Sse2.UnpackLow(d4, Vector128<byte>.Zero).AsUInt16();
            px = Sse2.UnpackLow(u16, Vector128<ushort>.Zero).AsInt32();
        }
        else
        {
            px = Vector128.WidenLower(Vector128.WidenLower(d4)).AsInt32();
        }

        Vector128<int> sum = Clamp_V128(
            px + Vector128.ShiftRightArithmetic(res + Vector128.Create(8), 4),
            Vector128<int>.Zero, Vector128.Create(255));
        uint packed;
        if (Sse2.IsSupported)
        {
            Vector128<short> p16 = Sse2.PackSignedSaturate(sum, sum);
            packed = Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar();
        }
        else
        {
            Vector128<ushort> u16 = Vector128.Narrow(sum.AsUInt32(), sum.AsUInt32());
            packed = Vector128.Narrow(u16, u16).AsUInt32().ToScalar();
        }
        Unsafe.WriteUnaligned(ref dst, packed);
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 捨入右移與區間夾取（非 AVX2 路徑）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RoundShiftClipMidVector128(Span<int> tmp, int midCount, int rnd, int shift, int colClipMin, int colClipMax)
    {
        ref int tRef = ref MemoryMarshal.GetReference(tmp);
        Vector128<int> vRnd = Vector128.Create(rnd);
        Vector128<int> vMin = Vector128.Create(colClipMin);
        Vector128<int> vMax = Vector128.Create(colClipMax);
        int i = 0;
        for (; i + 4 <= midCount; i += 4)
        {
            Vector128<int> v = Vector128.LoadUnsafe(ref tRef, (nuint)i);
            Clamp_V128(Vector128.ShiftRightArithmetic(v + vRnd, shift), vMin, vMax).StoreUnsafe(ref tRef, (nuint)i);
        }
        for (; i < midCount; i++)
            Unsafe.Add(ref tRef, i) = Clip((Unsafe.Add(ref tRef, i) + rnd) >> shift, colClipMin, colClipMax);
    }

    /// <summary>可攜式 <c>Vector128&lt;byte&gt;</c> 飽和常數區塊累加（非 AVX2 路徑）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddConstantBlockByteVector128(Span<byte> d, int dstOffset, int stride, int w, int h, int dc)
    {
        if (w <= 0 || h <= 0) return;
        ref byte dBase = ref MemoryMarshal.GetReference(d);
        bool add = dc > 0;
        byte mag = (byte)(add ? dc : -dc);
        Vector128<byte> vMag = Vector128.Create(mag);
        Vector128<byte> vInvMag = Vector128.Create((byte)(255 - mag));

        for (int y = 0; y < h; y++)
        {
            long ro = dstOffset + ((long)y * stride);
            ref byte r = ref Unsafe.Add(ref dBase, (nint)ro);
            int x = 0;
            for (; x + 16 <= w; x += 16)
            {
                Vector128<byte> pv = Vector128.LoadUnsafe(ref r, (nuint)x);
                Vector128<byte> rv = Sse2.IsSupported
                    ? (add ? Sse2.AddSaturate(pv, vMag) : Sse2.SubtractSaturate(pv, vMag))
                    : (add ? Vector128.Min(pv, vInvMag) + vMag : Vector128.Max(pv, vMag) - vMag);
                rv.StoreUnsafe(ref r, (nuint)x);
            }
            for (; x + 8 <= w; x += 8)
            {
                Vector128<byte> pv = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, x))).AsByte();
                Vector128<byte> rv = Sse2.IsSupported
                    ? (add ? Sse2.AddSaturate(pv, vMag) : Sse2.SubtractSaturate(pv, vMag))
                    : (add ? Vector128.Min(pv, vInvMag) + vMag : Vector128.Max(pv, vMag) - vMag);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, x), rv.AsUInt64().ToScalar());
            }
            for (; x + 4 <= w; x += 4)
            {
                Vector128<byte> pv = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, x))).AsByte();
                Vector128<byte> rv = Sse2.IsSupported
                    ? (add ? Sse2.AddSaturate(pv, vMag) : Sse2.SubtractSaturate(pv, vMag))
                    : (add ? Vector128.Min(pv, vInvMag) + vMag : Vector128.Max(pv, vMag) - vMag);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, x), rv.AsUInt32().ToScalar());
            }
            for (; x < w; x++)
                Unsafe.Add(ref r, x) = (byte)Av1Constants.ClipBitDepth(Unsafe.Add(ref r, x) + dc, 255);
        }
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 殘差區塊累加（非 AVX2 路徑）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddResidualBlockByteVector128(Span<byte> d, int dstOffset, int stride, ReadOnlySpan<int> tmp, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        ref byte dBase = ref MemoryMarshal.GetReference(d);
        ref int tBase = ref MemoryMarshal.GetReference(tmp);
        int ti = 0;
        for (int y = 0; y < h; y++)
        {
            long ro = dstOffset + ((long)y * stride);
            int x = 0;
            for (; x + 4 <= w; x += 4)
            {
                Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(ro + x)), Vector128.LoadUnsafe(ref tBase, (nuint)ti));
                ti += 4;
            }
            for (; x < w; x++)
            {
                ref byte p = ref Unsafe.Add(ref dBase, (nint)(ro + x));
                p = (byte)Av1Constants.ClipBitDepth(p + ((Unsafe.Add(ref tBase, ti++) + 8) >> 4), 255);
            }
        }
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 4×4 逆變換與融合殘差寫回（零配置）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryAddInverseTransform4x4ByteVector128(
        Span<byte> dst, int dstOffset, int stride, Span<int> coeff, int shift, int rnd, Transform1d hKind, Transform1d vKind)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian) return false;
        Vector128<int> vMin = Vector128.Create((int)short.MinValue);
        Vector128<int> vMax = Vector128.Create((int)short.MaxValue);
        Vector128<int> vRnd = Vector128.Create(rnd);

        ref int cRef = ref MemoryMarshal.GetReference(coeff);
        Span<Vector128<int>> v = stackalloc Vector128<int>[4];
        v[0] = Vector128.LoadUnsafe(ref cRef, 0);
        v[1] = Vector128.LoadUnsafe(ref cRef, 4);
        v[2] = Vector128.LoadUnsafe(ref cRef, 8);
        v[3] = Vector128.LoadUnsafe(ref cRef, 12);
        coeff.Slice(0, 16).Clear();

        Run1d_V128(v, 0, 1, 4, hKind, vMin, vMax);
        for (int i = 0; i < 4; i++)
            v[i] = Clamp_V128(ShiftRightVar_V128(v[i] + vRnd, shift), vMin, vMax);

        Transpose4x4_V128(ref v[0], ref v[1], ref v[2], ref v[3]);
        Run1d_V128(v, 0, 1, 4, vKind, vMin, vMax);

        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        for (int y = 0; y < 4; y++)
            Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride))), v[y]);
        return true;
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 4×8 / 8×4 / 4×16 / 16×4 矩形逆變換（支援全 16 種 TxType）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryAddInverseTransformRect4ByteVector128(
        Span<byte> dst, int dstOffset, int stride, Span<int> coeff, int w, int h, int shift, int rnd,
        bool isRect2, Transform1d hKind, Transform1d vKind)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian) return false;
        if (!((w == 4 && (h == 8 || h == 16)) || ((w == 8 || w == 16) && h == 4))) return false;

        Vector128<int> vMin = Vector128.Create((int)short.MinValue);
        Vector128<int> vMax = Vector128.Create((int)short.MaxValue);
        Vector128<int> vRnd = Vector128.Create(rnd);
        Vector128<int> v181 = Vector128.Create(181);
        Vector128<int> v128 = Vector128.Create(128);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        ref int cRef = ref MemoryMarshal.GetReference(coeff);

        if (w == 4)
        {
            Span<Vector128<int>> hVec = stackalloc Vector128<int>[4];
            Span<Vector128<int>> vVec = stackalloc Vector128<int>[h];
            for (int y = 0; y < h; y += 4)
            {
                for (int x = 0; x < 4; x++)
                {
                    Vector128<int> ld = Vector128.LoadUnsafe(ref cRef, (nuint)((x * h) + y));
                    hVec[x] = isRect2 ? Vector128.ShiftRightArithmetic(MulInt4_V128(ld, v181) + v128, 8) : ld;
                }
                Run1d_V128(hVec, 0, 1, 4, hKind, vMin, vMax);
                for (int x = 0; x < 4; x++)
                    hVec[x] = Clamp_V128(ShiftRightVar_V128(hVec[x] + vRnd, shift), vMin, vMax);
                Transpose4x4_V128(ref hVec[0], ref hVec[1], ref hVec[2], ref hVec[3]);
                for (int r = 0; r < 4; r++)
                    vVec[y + r] = hVec[r];
            }
            coeff.Slice(0, 4 * h).Clear();
            Run1d_V128(vVec, 0, 1, h, vKind, vMin, vMax);
            for (int y = 0; y < h; y++)
                Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride))), vVec[y]);
            return true;
        }
        else // h == 4, w == 8 or 16
        {
            Span<Vector128<int>> hVec = stackalloc Vector128<int>[w];
            Span<Vector128<int>> vVec = stackalloc Vector128<int>[4];
            Span<int> tmp = stackalloc int[w * 4];
            ref int tRef = ref MemoryMarshal.GetReference(tmp);

            for (int x = 0; x < w; x++)
            {
                Vector128<int> ld = Vector128.LoadUnsafe(ref cRef, (nuint)(x * 4));
                hVec[x] = isRect2 ? Vector128.ShiftRightArithmetic(MulInt4_V128(ld, v181) + v128, 8) : ld;
            }
            coeff.Slice(0, w * 4).Clear();

            Run1d_V128(hVec, 0, 1, w, hKind, vMin, vMax);
            for (int x = 0; x < w; x += 4)
            {
                Vector128<int> r0 = Clamp_V128(ShiftRightVar_V128(hVec[x + 0] + vRnd, shift), vMin, vMax);
                Vector128<int> r1 = Clamp_V128(ShiftRightVar_V128(hVec[x + 1] + vRnd, shift), vMin, vMax);
                Vector128<int> r2 = Clamp_V128(ShiftRightVar_V128(hVec[x + 2] + vRnd, shift), vMin, vMax);
                Vector128<int> r3 = Clamp_V128(ShiftRightVar_V128(hVec[x + 3] + vRnd, shift), vMin, vMax);
                Transpose4x4_V128(ref r0, ref r1, ref r2, ref r3);
                r0.StoreUnsafe(ref tRef, (nuint)((0 * w) + x));
                r1.StoreUnsafe(ref tRef, (nuint)((1 * w) + x));
                r2.StoreUnsafe(ref tRef, (nuint)((2 * w) + x));
                r3.StoreUnsafe(ref tRef, (nuint)((3 * w) + x));
            }
            for (int x = 0; x < w; x += 4)
            {
                for (int y = 0; y < 4; y++)
                    vVec[y] = Vector128.LoadUnsafe(ref tRef, (nuint)((y * w) + x));
                Run1d_V128(vVec, 0, 1, 4, vKind, vMin, vMax);
                for (int y = 0; y < 4; y++)
                    Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride) + x)), vVec[y]);
            }
            return true;
        }
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 8..32 × 8..32 逆變換（4-wide 條帶轉置 + 融合寫回）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryAddInverseTransformByteVector128(
        Span<byte> dst, int dstOffset, int stride, Span<int> coeff, int w, int h, int shift, int rnd,
        bool isRect2, Transform1d hKind, Transform1d vKind, int[]? scratchTmp)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || w < 8 || h < 8 || w > 32 || h > 32)
            return false;

        int need = w * h;
        int[]? rented = (scratchTmp is not null && scratchTmp.Length >= need) ? null : ArrayPool<int>.Shared.Rent(need);
        Span<int> tmp = rented is null ? scratchTmp.AsSpan(0, need) : rented.AsSpan(0, need);
        try
        {
            Vector128<int> vMin = Vector128.Create((int)short.MinValue);
            Vector128<int> vMax = Vector128.Create((int)short.MaxValue);
            Vector128<int> vRnd = Vector128.Create(rnd);
            Vector128<int> v181 = Vector128.Create(181);
            Vector128<int> v128 = Vector128.Create(128);
            ref byte dBase = ref MemoryMarshal.GetReference(dst);
            ref int cRef = ref MemoryMarshal.GetReference(coeff);
            ref int tRef = ref MemoryMarshal.GetReference(tmp);

            Span<Vector128<int>> hVec = stackalloc Vector128<int>[32];
            for (int y = 0; y < h; y += 4)
            {
                if (isRect2)
                {
                    for (int x = 0; x < w; x++)
                    {
                        Vector128<int> ld = Vector128.LoadUnsafe(ref cRef, (nuint)((x * h) + y));
                        hVec[x] = Vector128.ShiftRightArithmetic(MulInt4_V128(ld, v181) + v128, 8);
                    }
                }
                else
                {
                    for (int x = 0; x < w; x++)
                        hVec[x] = Vector128.LoadUnsafe(ref cRef, (nuint)((x * h) + y));
                }
                Run1d_V128(hVec, 0, 1, w, hKind, vMin, vMax);
                for (int x = 0; x < w; x += 4)
                {
                    Vector128<int> r0 = Clamp_V128(ShiftRightVar_V128(hVec[x + 0] + vRnd, shift), vMin, vMax);
                    Vector128<int> r1 = Clamp_V128(ShiftRightVar_V128(hVec[x + 1] + vRnd, shift), vMin, vMax);
                    Vector128<int> r2 = Clamp_V128(ShiftRightVar_V128(hVec[x + 2] + vRnd, shift), vMin, vMax);
                    Vector128<int> r3 = Clamp_V128(ShiftRightVar_V128(hVec[x + 3] + vRnd, shift), vMin, vMax);
                    Transpose4x4_V128(ref r0, ref r1, ref r2, ref r3);
                    r0.StoreUnsafe(ref tRef, (nuint)(((y + 0) * w) + x));
                    r1.StoreUnsafe(ref tRef, (nuint)(((y + 1) * w) + x));
                    r2.StoreUnsafe(ref tRef, (nuint)(((y + 2) * w) + x));
                    r3.StoreUnsafe(ref tRef, (nuint)(((y + 3) * w) + x));
                }
            }
            coeff.Slice(0, need).Clear();

            for (int x = 0; x < w; x += 4)
            {
                for (int y = 0; y < h; y++)
                    hVec[y] = Vector128.LoadUnsafe(ref tRef, (nuint)((y * w) + x));
                Run1d_V128(hVec, 0, 1, h, vKind, vMin, vMax);
                for (int y = 0; y < h; y++)
                    Add4Bytes_V128(ref Unsafe.Add(ref dBase, (nint)(dstOffset + ((long)y * stride) + x)), hVec[y]);
            }
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>可攜式 <c>Vector128&lt;int&gt;</c> 大型 <c>DCT_DCT</c>（32×64 / 64×32 / 64×64，含全零條帶跳過）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run1d_V128(
        Span<Vector128<int>> c, int o, int s, int size, Transform1d kind, Vector128<int> min, Vector128<int> max)
    {
        switch (kind)
        {
            case Transform1d.Dct:
                if (size == 4) InvDct4_V128(c, o, s, min, max);
                else if (size == 8) InvDct8_V128(c, o, s, min, max);
                else if (size == 16) InvDct16_V128(c, o, s, min, max);
                else InvDct32_V128(c, o, s, min, max);
                break;
            case Transform1d.Adst:
            case Transform1d.FlipAdst:
                bool flip = kind == Transform1d.FlipAdst;
                if (size == 4)
                {
                    InvAdst4_V128(c, o, s);
                    if (flip)
                    {
                        (c[o], c[o + (3 * s)]) = (c[o + (3 * s)], c[o]);
                        (c[o + s], c[o + (2 * s)]) = (c[o + (2 * s)], c[o + s]);
                    }
                }
                else if (size == 8) InvAdst8_V128(c, o, s, min, max, flip);
                else InvAdst16_V128(c, o, s, min, max, flip);
                break;
            case Transform1d.Identity:
                if (size == 4) InvIdentity4_V128(c, o, s);
                else if (size == 8) InvIdentity8_V128(c, o, s);
                else if (size == 16) InvIdentity16_V128(c, o, s);
                else InvIdentity32_V128(c, o, s);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvDct4_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max)
    {
        Vector128<int> in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        Vector128<int> t0 = Mul181_V128(in0 + in2);
        Vector128<int> t1 = Mul181_V128(in0 - in2);
        Vector128<int> t2 = MulAdd12_V128(in1, 1567, in3, 312) - in3;
        Vector128<int> t3 = MulAdd12_V128(in1, -312, in3, 1567) + in1;
        c[o] = Clamp_V128(t0 + t3, min, max);
        c[o + s] = Clamp_V128(t1 + t2, min, max);
        c[o + (2 * s)] = Clamp_V128(t1 - t2, min, max);
        c[o + (3 * s)] = Clamp_V128(t0 - t3, min, max);
    }

    private static void InvDct8_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max)
    {
        InvDct4_V128(c, o, s << 1, min, max);
        Vector128<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector128<int> t4a = MulAdd12_V128(in1, 799, in7, 79) - in7;
        Vector128<int> t5a = MulAdd11_V128(in5, 1703, in3, -1138);
        Vector128<int> t6a = MulAdd11_V128(in5, 1138, in3, 1703);
        Vector128<int> t7a = MulAdd12_V128(in1, -79, in7, 799) + in1;
        Vector128<int> t4 = Clamp_V128(t4a + t5a, min, max);
        t5a = Clamp_V128(t4a - t5a, min, max);
        Vector128<int> t7 = Clamp_V128(t7a + t6a, min, max);
        t6a = Clamp_V128(t7a - t6a, min, max);
        Vector128<int> t5 = Mul181_V128(t6a - t5a);
        Vector128<int> t6 = Mul181_V128(t6a + t5a);
        Vector128<int> t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        c[o] = Clamp_V128(t0 + t7, min, max); c[o + s] = Clamp_V128(t1 + t6, min, max);
        c[o + (2 * s)] = Clamp_V128(t2 + t5, min, max); c[o + (3 * s)] = Clamp_V128(t3 + t4, min, max);
        c[o + (4 * s)] = Clamp_V128(t3 - t4, min, max); c[o + (5 * s)] = Clamp_V128(t2 - t5, min, max);
        c[o + (6 * s)] = Clamp_V128(t1 - t6, min, max); c[o + (7 * s)] = Clamp_V128(t0 - t7, min, max);
    }

    private static void InvDct16_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max)
    {
        InvDct8_V128(c, o, s << 1, min, max);
        Vector128<int> in1 = c[o + s], in3 = c[o + (3 * s)], in5 = c[o + (5 * s)], in7 = c[o + (7 * s)];
        Vector128<int> in9 = c[o + (9 * s)], in11 = c[o + (11 * s)], in13 = c[o + (13 * s)], in15 = c[o + (15 * s)];
        Vector128<int> t8a = MulAdd12_V128(in1, 401, in15, 20) - in15;
        Vector128<int> t9a = MulAdd11_V128(in9, 1583, in7, -1299);
        Vector128<int> t10a = MulAdd12_V128(in5, 1931, in11, 484) - in11;
        Vector128<int> t11a = MulAdd12_V128(in13, -176, in3, -1189) + in13;
        Vector128<int> t12a = MulAdd12_V128(in13, 1189, in3, -176) + in3;
        Vector128<int> t13a = MulAdd12_V128(in5, -484, in11, 1931) + in5;
        Vector128<int> t14a = MulAdd11_V128(in9, 1299, in7, 1583);
        Vector128<int> t15a = MulAdd12_V128(in1, -20, in15, 401) + in1;

        Vector128<int> t8 = Clamp_V128(t8a + t9a, min, max), t9 = Clamp_V128(t8a - t9a, min, max);
        Vector128<int> t10 = Clamp_V128(t11a - t10a, min, max), t11 = Clamp_V128(t11a + t10a, min, max);
        Vector128<int> t12 = Clamp_V128(t12a + t13a, min, max), t13 = Clamp_V128(t12a - t13a, min, max);
        Vector128<int> t14 = Clamp_V128(t15a - t14a, min, max), t15 = Clamp_V128(t15a + t14a, min, max);

        t9a = MulAdd12_V128(t14, 1567, t9, 312) - t9;
        t14a = MulAdd12_V128(t14, -312, t9, 1567) + t14;
        t10a = MulAdd12_V128(t13, 312, t10, -1567) - t13;
        t13a = MulAdd12_V128(t13, 1567, t10, 312) - t10;

        t8a = Clamp_V128(t8 + t11, min, max); t9 = Clamp_V128(t9a + t10a, min, max);
        t10 = Clamp_V128(t9a - t10a, min, max); t11a = Clamp_V128(t8 - t11, min, max);
        t12a = Clamp_V128(t15 - t12, min, max); t13 = Clamp_V128(t14a - t13a, min, max);
        t14 = Clamp_V128(t14a + t13a, min, max); t15a = Clamp_V128(t15 + t12, min, max);

        t10a = Mul181_V128(t13 - t10); t13a = Mul181_V128(t13 + t10);
        t11 = Mul181_V128(t12a - t11a); t12 = Mul181_V128(t12a + t11a);

        Vector128<int> t0 = c[o], t1 = c[o + (2 * s)], t2 = c[o + (4 * s)], t3 = c[o + (6 * s)];
        Vector128<int> t4 = c[o + (8 * s)], t5 = c[o + (10 * s)], t6 = c[o + (12 * s)], t7 = c[o + (14 * s)];
        c[o] = Clamp_V128(t0 + t15a, min, max); c[o + s] = Clamp_V128(t1 + t14, min, max);
        c[o + (2 * s)] = Clamp_V128(t2 + t13a, min, max); c[o + (3 * s)] = Clamp_V128(t3 + t12, min, max);
        c[o + (4 * s)] = Clamp_V128(t4 + t11, min, max); c[o + (5 * s)] = Clamp_V128(t5 + t10a, min, max);
        c[o + (6 * s)] = Clamp_V128(t6 + t9, min, max); c[o + (7 * s)] = Clamp_V128(t7 + t8a, min, max);
        c[o + (8 * s)] = Clamp_V128(t7 - t8a, min, max); c[o + (9 * s)] = Clamp_V128(t6 - t9, min, max);
        c[o + (10 * s)] = Clamp_V128(t5 - t10a, min, max); c[o + (11 * s)] = Clamp_V128(t4 - t11, min, max);
        c[o + (12 * s)] = Clamp_V128(t3 - t12, min, max); c[o + (13 * s)] = Clamp_V128(t2 - t13a, min, max);
        c[o + (14 * s)] = Clamp_V128(t1 - t14, min, max); c[o + (15 * s)] = Clamp_V128(t0 - t15a, min, max);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvAdst4_V128(Span<Vector128<int>> c, int o, int s)
    {
        Vector128<int> i0 = c[o], i1 = c[o + s], i2 = c[o + (2 * s)], i3 = c[o + (3 * s)];
        Vector128<int> v1321 = Vector128.Create(1321);
        Vector128<int> v2482 = Vector128.Create(2482);
        Vector128<int> v3803 = Vector128.Create(3803);
        Vector128<int> v3344 = Vector128.Create(3344);
        Vector128<int> v209 = Vector128.Create(209);
        Vector128<int> v2048 = Vector128.Create(2048);
        Vector128<int> v128 = Vector128.Create(128);

        Vector128<int> r0 = Vector128.ShiftRightArithmetic(
            (((MulInt4_V128(i0, v1321) + MulInt4_V128(i1, v3344)) +
              (MulInt4_V128(i2, v3803) + MulInt4_V128(i3, v2482))) + v2048), 12);
        Vector128<int> r1 = Vector128.ShiftRightArithmetic(
            (((MulInt4_V128(i0, v2482) + MulInt4_V128(i1, v3344)) -
              (MulInt4_V128(i2, v1321) + MulInt4_V128(i3, v3803))) + v2048), 12);
        Vector128<int> r2 = Vector128.ShiftRightArithmetic(MulInt4_V128((i0 - i2) + i3, v209) + v128, 8);
        Vector128<int> r3 = Vector128.ShiftRightArithmetic(
            (((MulInt4_V128(i0, v3803) + MulInt4_V128(i2, v2482)) -
              (MulInt4_V128(i3, v1321) + MulInt4_V128(i1, v3344))) + v2048), 12);

        c[o] = r0;
        c[o + s] = r1;
        c[o + (2 * s)] = r2;
        c[o + (3 * s)] = r3;
    }

    private static void InvAdst8_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max, bool flip)
    {
        Vector128<int> in0 = c[o], in1 = c[o + s], in2 = c[o + (2 * s)], in3 = c[o + (3 * s)];
        Vector128<int> in4 = c[o + (4 * s)], in5 = c[o + (5 * s)], in6 = c[o + (6 * s)], in7 = c[o + (7 * s)];
        Vector128<int> t0a = MulAdd12_V128(in7, -20, in0, 401) + in7;
        Vector128<int> t1a = MulAdd12_V128(in7, 401, in0, 20) - in0;
        Vector128<int> t2a = MulAdd12_V128(in5, -484, in2, 1931) + in5;
        Vector128<int> t3a = MulAdd12_V128(in5, 1931, in2, 484) - in2;
        Vector128<int> t4a = MulAdd11_V128(in3, 1299, in4, 1583);
        Vector128<int> t5a = MulAdd11_V128(in3, 1583, in4, -1299);
        Vector128<int> t6a = MulAdd12_V128(in1, 1189, in6, -176) + in6;
        Vector128<int> t7a = MulAdd12_V128(in1, -176, in6, -1189) + in1;

        Vector128<int> t0 = Clamp_V128(t0a + t4a, min, max), t1 = Clamp_V128(t1a + t5a, min, max);
        Vector128<int> t2 = Clamp_V128(t2a + t6a, min, max), t3 = Clamp_V128(t3a + t7a, min, max);
        Vector128<int> t4 = Clamp_V128(t0a - t4a, min, max), t5 = Clamp_V128(t1a - t5a, min, max);
        Vector128<int> t6 = Clamp_V128(t2a - t6a, min, max), t7 = Clamp_V128(t3a - t7a, min, max);

        t4a = MulAdd12_V128(t4, -312, t5, 1567) + t4;
        t5a = MulAdd12_V128(t4, 1567, t5, 312) - t5;
        t6a = MulAdd12_V128(t7, -312, t6, -1567) + t7;
        t7a = MulAdd12_V128(t7, 1567, t6, -312) + t6;

        Vector128<int> r0 = Clamp_V128(t0 + t2, min, max), r7 = -Clamp_V128(t1 + t3, min, max);
        t2 = Clamp_V128(t0 - t2, min, max); t3 = Clamp_V128(t1 - t3, min, max);
        Vector128<int> r1 = -Clamp_V128(t4a + t6a, min, max), r6 = Clamp_V128(t5a + t7a, min, max);
        t6 = Clamp_V128(t4a - t6a, min, max); t7 = Clamp_V128(t5a - t7a, min, max);
        Vector128<int> r3 = -Mul181_V128(t2 + t3), r4 = Mul181_V128(t2 - t3);
        Vector128<int> r2 = Mul181_V128(t6 + t7), r5 = -Mul181_V128(t6 - t7);

        if (flip)
        {
            c[o] = r7; c[o + s] = r6; c[o + (2 * s)] = r5; c[o + (3 * s)] = r4;
            c[o + (4 * s)] = r3; c[o + (5 * s)] = r2; c[o + (6 * s)] = r1; c[o + (7 * s)] = r0;
        }
        else
        {
            c[o] = r0; c[o + s] = r1; c[o + (2 * s)] = r2; c[o + (3 * s)] = r3;
            c[o + (4 * s)] = r4; c[o + (5 * s)] = r5; c[o + (6 * s)] = r6; c[o + (7 * s)] = r7;
        }
    }

    private static void InvAdst16_V128(Span<Vector128<int>> c, int o, int s, Vector128<int> min, Vector128<int> max, bool flip)
    {
        Span<Vector128<int>> inp = stackalloc Vector128<int>[16];
        for (int i = 0; i < 16; i++) inp[i] = c[o + (i * s)];

        Vector128<int> t0 = MulAdd12_V128(inp[15], -5, inp[0], 201) + inp[15];
        Vector128<int> t1 = MulAdd12_V128(inp[15], 201, inp[0], 5) - inp[0];
        Vector128<int> t2 = MulAdd12_V128(inp[13], -123, inp[2], 995) + inp[13];
        Vector128<int> t3 = MulAdd12_V128(inp[13], 995, inp[2], 123) - inp[2];
        Vector128<int> t4 = MulAdd12_V128(inp[11], -393, inp[4], 1751) + inp[11];
        Vector128<int> t5 = MulAdd12_V128(inp[11], 1751, inp[4], 393) - inp[4];
        Vector128<int> t6 = MulAdd11_V128(inp[9], 1645, inp[6], 1220);
        Vector128<int> t7 = MulAdd11_V128(inp[9], 1220, inp[6], -1645);
        Vector128<int> t8 = MulAdd12_V128(inp[7], 2751, inp[8], -1061) + inp[8];
        Vector128<int> t9 = MulAdd12_V128(inp[7], -1061, inp[8], -2751) + inp[7];
        Vector128<int> t10 = MulAdd12_V128(inp[5], 2106, inp[10], -583) + inp[10];
        Vector128<int> t11 = MulAdd12_V128(inp[5], -583, inp[10], -2106) + inp[5];
        Vector128<int> t12 = MulAdd12_V128(inp[3], 1380, inp[12], -239) + inp[12];
        Vector128<int> t13 = MulAdd12_V128(inp[3], -239, inp[12], -1380) + inp[3];
        Vector128<int> t14 = MulAdd12_V128(inp[1], 601, inp[14], -44) + inp[14];
        Vector128<int> t15 = MulAdd12_V128(inp[1], -44, inp[14], -601) + inp[1];

        Vector128<int> t0a = Clamp_V128(t0 + t8, min, max), t1a = Clamp_V128(t1 + t9, min, max);
        Vector128<int> t2a = Clamp_V128(t2 + t10, min, max), t3a = Clamp_V128(t3 + t11, min, max);
        Vector128<int> t4a = Clamp_V128(t4 + t12, min, max), t5a = Clamp_V128(t5 + t13, min, max);
        Vector128<int> t6a = Clamp_V128(t6 + t14, min, max), t7a = Clamp_V128(t7 + t15, min, max);
        Vector128<int> t8a = Clamp_V128(t0 - t8, min, max), t9a = Clamp_V128(t1 - t9, min, max);
        Vector128<int> t10a = Clamp_V128(t2 - t10, min, max), t11a = Clamp_V128(t3 - t11, min, max);
        Vector128<int> t12a = Clamp_V128(t4 - t12, min, max), t13a = Clamp_V128(t5 - t13, min, max);
        Vector128<int> t14a = Clamp_V128(t6 - t14, min, max), t15a = Clamp_V128(t7 - t15, min, max);

        t8 = MulAdd12_V128(t8a, -79, t9a, 799) + t8a;
        t9 = MulAdd12_V128(t8a, 799, t9a, 79) - t9a;
        t10 = MulAdd12_V128(t10a, 2276, t11a, -690) + t11a;
        t11 = MulAdd12_V128(t10a, -690, t11a, -2276) + t10a;
        t12 = MulAdd12_V128(t13a, -79, t12a, -799) + t13a;
        t13 = MulAdd12_V128(t13a, 799, t12a, -79) + t12a;
        t14 = MulAdd12_V128(t15a, 2276, t14a, 690) - t14a;
        t15 = MulAdd12_V128(t15a, -690, t14a, 2276) + t15a;

        t0 = Clamp_V128(t0a + t4a, min, max); t1 = Clamp_V128(t1a + t5a, min, max);
        t2 = Clamp_V128(t2a + t6a, min, max); t3 = Clamp_V128(t3a + t7a, min, max);
        t4 = Clamp_V128(t0a - t4a, min, max); t5 = Clamp_V128(t1a - t5a, min, max);
        t6 = Clamp_V128(t2a - t6a, min, max); t7 = Clamp_V128(t3a - t7a, min, max);
        t8a = Clamp_V128(t8 + t12, min, max); t9a = Clamp_V128(t9 + t13, min, max);
        t10a = Clamp_V128(t10 + t14, min, max); t11a = Clamp_V128(t11 + t15, min, max);
        t12a = Clamp_V128(t8 - t12, min, max); t13a = Clamp_V128(t9 - t13, min, max);
        t14a = Clamp_V128(t10 - t14, min, max); t15a = Clamp_V128(t11 - t15, min, max);

        t4a = MulAdd12_V128(t4, -312, t5, 1567) + t4;
        t5a = MulAdd12_V128(t4, 1567, t5, 312) - t5;
        t6a = MulAdd12_V128(t7, -312, t6, -1567) + t7;
        t7a = MulAdd12_V128(t7, 1567, t6, -312) + t6;
        t12 = MulAdd12_V128(t12a, -312, t13a, 1567) + t12a;
        t13 = MulAdd12_V128(t12a, 1567, t13a, 312) - t13a;
        t14 = MulAdd12_V128(t15a, -312, t14a, -1567) + t15a;
        t15 = MulAdd12_V128(t15a, 1567, t14a, -312) + t14a;

        Vector128<int> r0 = Clamp_V128(t0 + t2, min, max), r15 = -Clamp_V128(t1 + t3, min, max);
        t2a = Clamp_V128(t0 - t2, min, max); t3a = Clamp_V128(t1 - t3, min, max);
        Vector128<int> r3 = -Clamp_V128(t4a + t6a, min, max), r12 = Clamp_V128(t5a + t7a, min, max);
        t6 = Clamp_V128(t4a - t6a, min, max); t7 = Clamp_V128(t5a - t7a, min, max);
        Vector128<int> r1 = -Clamp_V128(t8a + t10a, min, max), r14 = Clamp_V128(t9a + t11a, min, max);
        t10 = Clamp_V128(t8a - t10a, min, max); t11 = Clamp_V128(t9a - t11a, min, max);
        Vector128<int> r2 = Clamp_V128(t12 + t14, min, max), r13 = -Clamp_V128(t13 + t15, min, max);
        t14a = Clamp_V128(t12 - t14, min, max); t15a = Clamp_V128(t13 - t15, min, max);

        inp[0] = r0; inp[1] = r1; inp[2] = r2; inp[3] = r3;
        inp[4] = Mul181_V128(t6 + t7);
        inp[5] = -Mul181_V128(t14a + t15a);
        inp[6] = Mul181_V128(t10 + t11);
        inp[7] = -Mul181_V128(t2a + t3a);
        inp[8] = Mul181_V128(t2a - t3a);
        inp[9] = -Mul181_V128(t10 - t11);
        inp[10] = Mul181_V128(t14a - t15a);
        inp[11] = -Mul181_V128(t6 - t7);
        inp[12] = r12; inp[13] = r13; inp[14] = r14; inp[15] = r15;
        for (int i = 0; i < 16; i++)
            c[o + ((flip ? 15 - i : i) * s)] = inp[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvIdentity4_V128(Span<Vector128<int>> c, int o, int s)
    {
        Vector128<int> v1697 = Vector128.Create(1697), v2048 = Vector128.Create(2048);
        for (int i = 0; i < 4; i++)
        {
            Vector128<int> v = c[o + (i * s)];
            c[o + (i * s)] = v + Vector128.ShiftRightArithmetic(MulInt4_V128(v, v1697) + v2048, 12);
        }
    }

    private static void InvIdentity8_V128(Span<Vector128<int>> c, int o, int s)
    {
        for (int i = 0; i < 8; i++) c[o + (i * s)] <<= 1;
    }

    private static void InvIdentity16_V128(Span<Vector128<int>> c, int o, int s)
    {
        Vector128<int> v1697 = Vector128.Create(1697), v1024 = Vector128.Create(1024);
        for (int i = 0; i < 16; i++)
        {
            Vector128<int> v = c[o + (i * s)];
            c[o + (i * s)] = (v << 1) + Vector128.ShiftRightArithmetic(MulInt4_V128(v, v1697) + v1024, 11);
        }
    }

    private static void InvIdentity32_V128(Span<Vector128<int>> c, int o, int s)
    {
        for (int i = 0; i < 32; i++) c[o + (i * s)] <<= 2;
    }
}
