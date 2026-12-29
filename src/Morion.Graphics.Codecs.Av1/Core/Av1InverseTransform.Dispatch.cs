// Ported from dav1d 1.4.1 src/itx_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1InverseTransform
{
    internal enum Transform1d : byte
    {
        Dct,
        Adst,
        FlipAdst,
        Identity
    }

    /// <summary>AV1 規格 <c>itx_tmpl.c</c> 19 種 <c>TxSize</c> × 16 種 <c>TxType</c> + 無損 4×4 WHT 逆變換累加。</summary>
    public static void AddInverseTransform<TPixel>(
        Span<TPixel> dst,
        int dstOffset,
        int stride,
        Span<int> coeff,
        int eob,
        Av1TxSize txSize,
        Av1TxType txType,
        int bitDepth,
        int[]? scratchTmp = null)
        where TPixel : unmanaged
    {
        int maxSample = (1 << bitDepth) - 1;
        if (txType == Av1TxType.WhtWht)
        {
            InvWht4x4Add(dst, dstOffset, stride, coeff, maxSample);
            return;
        }

        Av1TxDim dim = Av1Tables.TxfmDimensions[(int)txSize];
        int w = dim.W * 4;
        int h = dim.H * 4;
        int shift = GetRowShift(txSize);
        int rnd = (1 << shift) >> 1;
        bool isRect2 = (w * 2 == h) || (h * 2 == w);
        bool hasDcOnly = txType == Av1TxType.DctDct;

        // dav1d: if (eob < has_dconly) -> DC-only fast path (eob == 0 for DCT_DCT).
        if (hasDcOnly && eob == 0)
        {
            int dc = coeff[0];
            coeff[0] = 0;
            if (isRect2) dc = ((dc * 181) + 128) >> 8;
            dc = ((dc * 181) + 128) >> 8;
            dc = (dc + rnd) >> shift;
            dc = ((dc * 181) + 128 + 2048) >> 12;
            AddConstantBlock(dst, dstOffset, stride, w, h, dc, maxSample);
            return;
        }

        int sw = Math.Min(w, 32);
        int sh = Math.Min(h, 32);
        int rowClipMin = bitDepth == 8 ? short.MinValue : (~maxSample) << 7;
        int colClipMin = bitDepth == 8 ? short.MinValue : (~maxSample) << 5;
        int rowClipMax = ~rowClipMin;
        int colClipMax = ~colClipMin;

        (Transform1d hKind, Transform1d vKind) = DecomposeTxType(txType);

        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && w <= 64 && h <= 64)
        {
            if (w == 4 && h == 4 && Sse41.IsSupported)
            {
                unsafe
                {
                    fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                    fixed (int* pCoeff = coeff)
                    {
                        if (TryAddInverseTransform4x4ByteSse41(pDst + dstOffset, stride, pCoeff, shift, rnd, hKind, vKind))
                            return;
                    }
                }
            }
            else if (w == 4 && h == 4 && !Sse41.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                if (TryAddInverseTransform4x4ByteVector128(MemoryMarshal.Cast<TPixel, byte>(dst), dstOffset, stride, coeff, shift, rnd, hKind, vKind))
                    return;
            }
            else if (((w == 4 && h == 8) || (w == 8 && h == 4)) && Avx2.IsSupported)
            {
                unsafe
                {
                    fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                    fixed (int* pCoeff = coeff)
                    {
                        if (TryAddInverseTransformRect4ByteAvx2(pDst + dstOffset, stride, pCoeff, w, h, shift, rnd, isRect2, hKind, vKind))
                            return;
                    }
                }
            }
            else if (((w == 4 && (h == 8 || h == 16)) || ((w == 8 || w == 16) && h == 4)) &&
                     !Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                if (TryAddInverseTransformRect4ByteVector128(MemoryMarshal.Cast<TPixel, byte>(dst), dstOffset, stride, coeff, w, h, shift, rnd, isRect2, hKind, vKind))
                    return;
            }
            else if (((w == 4 && h == 16) || (w == 16 && h == 4)) && Avx2.IsSupported)
            {
                unsafe
                {
                    fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                    fixed (int* pCoeff = coeff)
                    {
                        if (TryAddInverseTransformRect4x16ByteAvx2(pDst + dstOffset, stride, pCoeff, w, h, shift, rnd, hKind, vKind))
                            return;
                    }
                }
            }
            else if ((w > 32 || h > 32) && hKind == Transform1d.Dct && vKind == Transform1d.Dct && Avx2.IsSupported)
            {
                int[]? useArr = (scratchTmp is not null && scratchTmp.Length >= w * h) ? scratchTmp : null;
                int[]? rentedFast = useArr is null ? System.Buffers.ArrayPool<int>.Shared.Rent(w * h) : null;
                int[] tmpArr = useArr ?? rentedFast!;
                try
                {
                    unsafe
                    {
                        fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                        fixed (int* pCoeff = coeff, pTmp = tmpArr)
                        {
                            if (TryAddInverseTransformLargeDctByteAvx2(pDst + dstOffset, stride, pCoeff, w, h, shift, rnd, isRect2, pTmp))
                                return;
                        }
                    }
                }
                finally
                {
                    if (rentedFast is not null) System.Buffers.ArrayPool<int>.Shared.Return(rentedFast);
                }
            }
            else if ((w > 32 || h > 32) && hKind == Transform1d.Dct && vKind == Transform1d.Dct &&
                     !Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                if (TryAddInverseTransformLargeDctByteVector128(MemoryMarshal.Cast<TPixel, byte>(dst), dstOffset, stride, coeff, w, h, shift, rnd, isRect2, scratchTmp))
                    return;
            }
            else if (w >= 8 && h >= 8 && w <= 32 && h <= 32 && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                if (TryAddInverseTransformByteVector128(MemoryMarshal.Cast<TPixel, byte>(dst), dstOffset, stride, coeff, w, h, shift, rnd, isRect2, hKind, vKind, scratchTmp))
                    return;
            }
            else if (w >= 8 && h >= 8 && w <= 32 && h <= 32 && Avx2.IsSupported)
            {
                if (w == 16 && h == 16 && hKind == Transform1d.Dct && vKind == Transform1d.Dct)
                {
                    unsafe
                    {
                        fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                        fixed (int* pCoeff = coeff)
                        {
                            if (TryAddInverseTransformDct16ByteAvx2(pDst + dstOffset, stride, pCoeff, w, h, shift, rnd, isRect2))
                                return;
                        }
                    }
                }
                int[]? useArr = (scratchTmp is not null && scratchTmp.Length >= w * h) ? scratchTmp : null;
                int[]? rentedFast = (useArr is null && w * h > 64) ? System.Buffers.ArrayPool<int>.Shared.Rent(w * h) : null;
                int[] tmpArr = useArr ?? rentedFast ?? [];
                try
                {
                    unsafe
                    {
                        fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                        fixed (int* pCoeff = coeff, pTmp = tmpArr)
                        {
                            if (TryAddInverseTransformByteAvx2(pDst + dstOffset, stride, pCoeff, w, h, shift, rnd, isRect2, hKind, vKind, pTmp))
                                return;
                        }
                    }
                }
                finally
                {
                    if (rentedFast is not null) System.Buffers.ArrayPool<int>.Shared.Return(rentedFast);
                }
            }
        }

        int[]? useTmpArr = (scratchTmp is not null && scratchTmp.Length >= w * h) ? scratchTmp : null;
        int[]? rented = (useTmpArr is null && (w * h) > 1024) ? System.Buffers.ArrayPool<int>.Shared.Rent(w * h) : null;
        Span<int> tmp = useTmpArr is not null
            ? useTmpArr.AsSpan(0, w * h)
            : (rented is not null ? rented.AsSpan(0, w * h) : stackalloc int[w * h]);
        try
        {
            if (w > 32 || h > 32) tmp.Clear();
            for (int y = 0; y < sh; y++)
            {
                int rowOff = y * w;
                if (isRect2)
                {
                    for (int x = 0; x < sw; x++)
                        tmp[rowOff + x] = ((coeff[y + (x * sh)] * 181) + 128) >> 8;
                }
                else
                {
                    for (int x = 0; x < sw; x++)
                        tmp[rowOff + x] = coeff[y + (x * sh)];
                }
                Run1d(tmp, rowOff, 1, w, hKind, rowClipMin, rowClipMax);
            }

            coeff.Slice(0, sw * sh).Clear();
            int midCount = w * sh;
            if (Avx2.IsSupported)
            {
                ref int tRef = ref MemoryMarshal.GetReference(tmp);
                Vector256<int> vRnd = Vector256.Create(rnd);
                Vector256<int> vMin = Vector256.Create(colClipMin);
                Vector256<int> vMax = Vector256.Create(colClipMax);
                int i = 0;
                for (; i + 8 <= midCount; i += 8)
                {
                    Vector256<int> v = Vector256.LoadUnsafe(ref tRef, (nuint)i);
                    Vector256.Clamp(Vector256.ShiftRightArithmetic(v + vRnd, shift), vMin, vMax).StoreUnsafe(ref tRef, (nuint)i);
                }
                for (; i < midCount; i++)
                    Unsafe.Add(ref tRef, i) = Clip((Unsafe.Add(ref tRef, i) + rnd) >> shift, colClipMin, colClipMax);
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                RoundShiftClipMidVector128(tmp, midCount, rnd, shift, colClipMin, colClipMax);
            }
            else
            {
                ref int tRef = ref MemoryMarshal.GetReference(tmp);
                for (int i = 0; i < midCount; i++)
                    Unsafe.Add(ref tRef, i) = Clip((Unsafe.Add(ref tRef, i) + rnd) >> shift, colClipMin, colClipMax);
            }

            for (int x = 0; x < w; x++)
                Run1d(tmp, x, w, h, vKind, colClipMin, colClipMax);

            AddResidualBlock(dst, dstOffset, stride, tmp, w, h, maxSample);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static void InvWht4x4Add<TPixel>(
        Span<TPixel> dst, int dstOffset, int stride, Span<int> coeff, int maxSample)
        where TPixel : unmanaged
    {
        Span<int> tmp = stackalloc int[16];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                tmp[(y * 4) + x] = coeff[y + (x * 4)] >> 2;
        coeff.Slice(0, 16).Clear();

        for (int y = 0; y < 4; y++) InvWht4_1d(tmp, y * 4, 1);
        for (int x = 0; x < 4; x++) InvWht4_1d(tmp, x, 4);

        if (typeof(TPixel) == typeof(byte))
        {
            Span<byte> d = MemoryMarshal.Cast<TPixel, byte>(dst);
            for (int y = 0; y < 4; y++)
            {
                int ro = dstOffset + (y * stride);
                int to = y * 4;
                for (int x = 0; x < 4; x++)
                    d[ro + x] = (byte)Av1Constants.ClipBitDepth(d[ro + x] + tmp[to + x], 255);
            }
        }
        else
        {
            Span<ushort> d = MemoryMarshal.Cast<TPixel, ushort>(dst);
            for (int y = 0; y < 4; y++)
            {
                int ro = dstOffset + (y * stride);
                int to = y * 4;
                for (int x = 0; x < 4; x++)
                    d[ro + x] = (ushort)Av1Constants.ClipBitDepth(d[ro + x] + tmp[to + x], maxSample);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddConstantBlock<TPixel>(
        Span<TPixel> dst, int dstOffset, int stride, int w, int h, int dc, int maxSample)
        where TPixel : unmanaged
    {
        if (dc == 0) return;
        if (typeof(TPixel) == typeof(byte))
        {
            Span<byte> d = MemoryMarshal.Cast<TPixel, byte>(dst);
            if (dc >= 255)
            {
                for (int y = 0; y < h; y++) d.Slice(dstOffset + (y * stride), w).Fill(255);
                return;
            }
            if (dc <= -255)
            {
                for (int y = 0; y < h; y++) d.Slice(dstOffset + (y * stride), w).Clear();
                return;
            }
            if (Sse2.IsSupported && w == 4)
            {
                unsafe
                {
                    fixed (byte* pDst = d)
                        Add4BytesConstant(pDst + dstOffset, stride, h, dc);
                }
                return;
            }
            if (Avx2.IsSupported && w >= 8)
            {
                unsafe
                {
                    fixed (byte* pDst = d)
                    {
                        bool add = dc > 0;
                        byte mag = (byte)(add ? dc : -dc);
                        Vector256<byte> vMag256 = Vector256.Create(mag);
                        Vector128<byte> vMag128 = vMag256.GetLower();
                        for (int y = 0; y < h; y++)
                        {
                            byte* r = pDst + dstOffset + (y * stride);
                            int x = 0;
                            for (; x + 32 <= w; x += 32)
                            {
                                Vector256<byte> pv = Avx.LoadVector256(r + x);
                                Avx.Store(r + x, add ? Avx2.AddSaturate(pv, vMag256) : Avx2.SubtractSaturate(pv, vMag256));
                            }
                            for (; x + 16 <= w; x += 16)
                            {
                                Vector128<byte> pv = Sse2.LoadVector128(r + x);
                                Sse2.Store(r + x, add ? Sse2.AddSaturate(pv, vMag128) : Sse2.SubtractSaturate(pv, vMag128));
                            }
                            for (; x + 8 <= w; x += 8)
                            {
                                Vector128<byte> pv = Vector128.Create(Unsafe.ReadUnaligned<ulong>(r + x), 0UL).AsByte();
                                Vector128<byte> rv = add ? Sse2.AddSaturate(pv, vMag128) : Sse2.SubtractSaturate(pv, vMag128);
                                Unsafe.WriteUnaligned(r + x, rv.AsUInt64().ToScalar());
                            }
                            for (; x < w; x++)
                                r[x] = (byte)Av1Constants.ClipBitDepth(r[x] + dc, 255);
                        }
                    }
                }
                return;
            }
            if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                AddConstantBlockByteVector128(d, dstOffset, stride, w, h, dc);
                return;
            }
            for (int y = 0; y < h; y++)
            {
                int ro = dstOffset + (y * stride);
                for (int x = 0; x < w; x++)
                    d[ro + x] = (byte)Av1Constants.ClipBitDepth(d[ro + x] + dc, 255);
            }
        }
        else
        {
            Span<ushort> d = MemoryMarshal.Cast<TPixel, ushort>(dst);
            for (int y = 0; y < h; y++)
            {
                int ro = dstOffset + (y * stride);
                for (int x = 0; x < w; x++)
                    d[ro + x] = (ushort)Av1Constants.ClipBitDepth(d[ro + x] + dc, maxSample);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddResidualBlock<TPixel>(
        Span<TPixel> dst, int dstOffset, int stride, Span<int> tmp, int w, int h, int maxSample)
        where TPixel : unmanaged
    {
        int ti = 0;
        if (typeof(TPixel) == typeof(byte))
        {
            Span<byte> d = MemoryMarshal.Cast<TPixel, byte>(dst);
            if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                AddResidualBlockByteVector128(d, dstOffset, stride, tmp, w, h);
                return;
            }
            ref byte dBase = ref MemoryMarshal.GetReference(d);
            ref int tBase = ref MemoryMarshal.GetReference(tmp);
            if (Avx2.IsSupported)
            {
                Vector256<int> v8 = Vector256.Create(8);
                Vector256<int> vZero = Vector256<int>.Zero;
                Vector256<int> v255 = Vector256.Create(255);
                for (int y = 0; y < h; y++)
                {
                    int ro = dstOffset + (y * stride);
                    int x = 0;
                    for (; x + 8 <= w; x += 8)
                    {
                        ulong raw = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dBase, ro + x));
                        Vector128<ushort> u16 = Vector128.WidenLower(Vector128.Create(raw, 0UL).AsByte());
                        Vector256<int> px = Vector256.Create(Vector128.WidenLower(u16).AsInt32(), Vector128.WidenUpper(u16).AsInt32());
                        Vector256<int> rv = Vector256.ShiftRightArithmetic(Vector256.LoadUnsafe(ref tBase, (nuint)ti) + v8, 4);
                        Vector256<int> res = Vector256.Clamp(px + rv, vZero, v255);
                        if (BitConverter.IsLittleEndian)
                        {
                            Vector128<ushort> r16 = Vector128.Narrow(res.GetLower().AsUInt32(), res.GetUpper().AsUInt32());
                            ulong packed = Vector128.Narrow(r16, Vector128<ushort>.Zero).AsUInt64().ToScalar();
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, ro + x), packed);
                        }
                        else
                        {
                            Unsafe.Add(ref dBase, ro + x) = (byte)res.GetElement(0);
                            Unsafe.Add(ref dBase, ro + x + 1) = (byte)res.GetElement(1);
                            Unsafe.Add(ref dBase, ro + x + 2) = (byte)res.GetElement(2);
                            Unsafe.Add(ref dBase, ro + x + 3) = (byte)res.GetElement(3);
                            Unsafe.Add(ref dBase, ro + x + 4) = (byte)res.GetElement(4);
                            Unsafe.Add(ref dBase, ro + x + 5) = (byte)res.GetElement(5);
                            Unsafe.Add(ref dBase, ro + x + 6) = (byte)res.GetElement(6);
                            Unsafe.Add(ref dBase, ro + x + 7) = (byte)res.GetElement(7);
                        }
                        ti += 8;
                    }
                    for (; x < w; x++)
                        Unsafe.Add(ref dBase, ro + x) = (byte)Av1Constants.ClipBitDepth(Unsafe.Add(ref dBase, ro + x) + ((Unsafe.Add(ref tBase, ti++) + 8) >> 4), 255);
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int ro = dstOffset + (y * stride);
                    for (int x = 0; x < w; x++)
                        Unsafe.Add(ref dBase, ro + x) = (byte)Av1Constants.ClipBitDepth(Unsafe.Add(ref dBase, ro + x) + ((Unsafe.Add(ref tBase, ti++) + 8) >> 4), 255);
                }
            }
        }
        else
        {
            Span<ushort> d = MemoryMarshal.Cast<TPixel, ushort>(dst);
            for (int y = 0; y < h; y++)
            {
                int ro = dstOffset + (y * stride);
                for (int x = 0; x < w; x++)
                    d[ro + x] = (ushort)Av1Constants.ClipBitDepth(d[ro + x] + ((tmp[ti++] + 8) >> 4), maxSample);
            }
        }
    }

    private static void Run1d(Span<int> buf, int offset, int stride, int size, Transform1d kind, int min, int max)
    {
        switch (kind)
        {
            case Transform1d.Dct:
                switch (size)
                {
                    case 4: InvDct4_1d(buf, offset, stride, min, max); break;
                    case 8: InvDct8_1d(buf, offset, stride, min, max); break;
                    case 16: InvDct16_1d(buf, offset, stride, min, max); break;
                    case 32: InvDct32_1d(buf, offset, stride, min, max); break;
                    case 64: InvDct64_1d(buf, offset, stride, min, max); break;
                }
                break;
            case Transform1d.Adst:
            case Transform1d.FlipAdst:
                bool flip = kind == Transform1d.FlipAdst;
                switch (size)
                {
                    case 4: InvAdst4_1d(buf, offset, stride, min, max, flip); break;
                    case 8: InvAdst8_1d(buf, offset, stride, min, max, flip); break;
                    case 16: InvAdst16_1d(buf, offset, stride, min, max, flip); break;
                }
                break;
            case Transform1d.Identity:
                switch (size)
                {
                    case 4: InvIdentity4_1d(buf, offset, stride); break;
                    case 8: InvIdentity8_1d(buf, offset, stride); break;
                    case 16: InvIdentity16_1d(buf, offset, stride); break;
                    case 32: InvIdentity32_1d(buf, offset, stride); break;
                }
                break;
        }
    }

    private static (Transform1d H, Transform1d V) DecomposeTxType(Av1TxType t) => t switch
    {
        Av1TxType.DctDct => (Transform1d.Dct, Transform1d.Dct),
        Av1TxType.AdstDct => (Transform1d.Dct, Transform1d.Adst),
        Av1TxType.DctAdst => (Transform1d.Adst, Transform1d.Dct),
        Av1TxType.AdstAdst => (Transform1d.Adst, Transform1d.Adst),
        Av1TxType.FlipAdstDct => (Transform1d.Dct, Transform1d.FlipAdst),
        Av1TxType.DctFlipAdst => (Transform1d.FlipAdst, Transform1d.Dct),
        Av1TxType.FlipAdstFlipAdst => (Transform1d.FlipAdst, Transform1d.FlipAdst),
        Av1TxType.AdstFlipAdst => (Transform1d.FlipAdst, Transform1d.Adst),
        Av1TxType.FlipAdstAdst => (Transform1d.Adst, Transform1d.FlipAdst),
        Av1TxType.Idtx => (Transform1d.Identity, Transform1d.Identity),
        Av1TxType.VDct => (Transform1d.Identity, Transform1d.Dct),
        Av1TxType.HDct => (Transform1d.Dct, Transform1d.Identity),
        Av1TxType.VAdst => (Transform1d.Identity, Transform1d.Adst),
        Av1TxType.HAdst => (Transform1d.Adst, Transform1d.Identity),
        Av1TxType.VFlipAdst => (Transform1d.Identity, Transform1d.FlipAdst),
        Av1TxType.HFlipAdst => (Transform1d.FlipAdst, Transform1d.Identity),
        _ => (Transform1d.Dct, Transform1d.Dct)
    };

    public static int GetRowShift(Av1TxSize txSize) => txSize switch
    {
        Av1TxSize.Tx4x4 => 0,
        Av1TxSize.Tx4x8 => 0,
        Av1TxSize.Tx4x16 => 1,
        Av1TxSize.Tx8x4 => 0,
        Av1TxSize.Tx8x8 => 1,
        Av1TxSize.Tx8x16 => 1,
        Av1TxSize.Tx8x32 => 2,
        Av1TxSize.Tx16x4 => 1,
        Av1TxSize.Tx16x8 => 1,
        Av1TxSize.Tx16x16 => 2,
        Av1TxSize.Tx16x32 => 1,
        Av1TxSize.Tx16x64 => 2,
        Av1TxSize.Tx32x8 => 2,
        Av1TxSize.Tx32x16 => 1,
        Av1TxSize.Tx32x32 => 2,
        Av1TxSize.Tx32x64 => 1,
        Av1TxSize.Tx64x16 => 2,
        Av1TxSize.Tx64x32 => 1,
        Av1TxSize.Tx64x64 => 2,
        _ => 0
    };
}
