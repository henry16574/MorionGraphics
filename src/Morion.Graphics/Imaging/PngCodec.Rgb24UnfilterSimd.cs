using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static Vector256<byte> Rgb24ToRgbaMask256Lo0Hi8 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(
        (byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80,
        4, 5, 6, 0x80, 7, 8, 9, 0x80, 10, 11, 12, 0x80, 13, 14, 15, 0x80); }

    private static Vector256<byte> AlphaOpaque256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(0xFF000000u).AsByte(); }

    private static Vector256<int> BroadcastLastDwordMask256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(7); }

    /// <summary>
    /// RGB24 Sub (Filter 1) 8 像素 AVX2 / 4 像素 SSSE3 展開平行前綴和反濾波（直接寫入 RGBA8888 並補齊 Alpha=255）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnfilterRgb24SubToRgbaSimd(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        if (width == 0)
            return;

        if (width < 0 || (long)width * 3 > src.Length || (long)width * 4 > dstRgba.Length)
            ThrowInvalidUnfilterArgs(width, src.Length, dstRgba.Length);

        int srcRequired = width * 3;
        int dstRequired = width * 4;
        if (dstRgba[..dstRequired].Overlaps(src[..srcRequired], out int srcOffsetFromDst) && srcOffsetFromDst < width)
        {
            UnfilterRgb24SubToRgbaOverlapping(src[..srcRequired], dstRgba[..dstRequired], width);
            return;
        }

        UnfilterRgb24SubToRgbaCore(src, dstRgba, width);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterRgb24SubToRgbaCore(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);
        int x = 0, si = 0;
        Vector128<byte> leftVec = Vector128<byte>.Zero;

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && width >= 8)
        {
            Vector256<byte> mask256 = Rgb24ToRgbaMask256Lo0Hi8;
            Vector256<byte> alphaOr256 = AlphaOpaque256;
            Vector256<int> idx7 = BroadcastLastDwordMask256;
            Vector256<byte> leftVec256 = Vector256<byte>.Zero;

            // Load [si..si+15] and [si+8..si+23]: max read offset is si+23, strictly within (x+8)*3 <= width*3.
            for (; x + 8 <= width; x += 8, si += 24)
            {
                Vector128<byte> lo = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                Vector128<byte> hi = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si + 8));
                Vector256<byte> v = Avx2.Shuffle(Avx.InsertVector128(lo.ToVector256Unsafe(), hi, 1), mask256);
                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 4));
                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 8));
                Vector256<byte> lane0Sum = Avx2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
                Vector256<byte> carry = Avx2.Permute2x128(lane0Sum, lane0Sum, 0x08);
                v = Avx2.Add(v, carry);
                Vector256<byte> blockSum = Avx2.PermuteVar8x32(v.AsInt32(), idx7).AsByte();
                Avx2.Or(Avx2.Add(v, leftVec256), alphaOr256).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
                leftVec256 = Avx2.Add(leftVec256, blockSum);
            }

            leftVec = leftVec256.GetLower();
        }

        if (BitConverter.IsLittleEndian && x + 4 <= width - 2)
        {
            if (Ssse3.IsSupported)
            {
                Vector128<byte> mask = Rgb24ToRgbaMask128;
                Vector128<byte> alphaOr = AlphaOpaque128;
                int safeLimit = width - 2; // Load 16 bytes only when >= 6 bytes (2 px) remain

                for (; x + 4 <= safeLimit; x += 4, si += 12)
                {
                    Vector128<byte> v = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                    v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 4));
                    v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 8));
                    v = Sse2.Add(v, leftVec);
                    Sse2.Or(v, alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
                    leftVec = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                (x, si, leftVec) = UnfilterRgb24SubToRgbaVector128Core(ref sRef, ref dRef, x, si, width, leftVec);
            }
        }

        byte r = x > 0 ? Unsafe.Add(ref dRef, (x - 1) << 2) : (byte)0;
        byte g = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 1) : (byte)0;
        byte b = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 2) : (byte)0;

        for (; x < width; x++, si += 3)
        {
            r = unchecked((byte)(r + Unsafe.Add(ref sRef, si)));
            g = unchecked((byte)(g + Unsafe.Add(ref sRef, si + 1)));
            b = unchecked((byte)(b + Unsafe.Add(ref sRef, si + 2)));
            int di = x << 2;
            if (BitConverter.IsLittleEndian)
            {
                uint packed = 0xFF000000u | r | ((uint)g << 8) | ((uint)b << 16);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, di), packed);
            }
            else
            {
                Unsafe.Add(ref dRef, di) = r;
                Unsafe.Add(ref dRef, di + 1) = g;
                Unsafe.Add(ref dRef, di + 2) = b;
                Unsafe.Add(ref dRef, di + 3) = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnfilterRgb24SubToRgbaOverlapping(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        if (src.Length <= 1024)
        {
            Span<byte> staged = stackalloc byte[src.Length];
            src.CopyTo(staged);
            UnfilterRgb24SubToRgbaCore(staged, dstRgba, width);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(src.Length);
        try
        {
            Span<byte> staged = rented.AsSpan(0, src.Length);
            src.CopyTo(staged);
            UnfilterRgb24SubToRgbaCore(staged, dstRgba, width);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidUnfilterArgs(int width, int srcLength, int dstLength)
    {
        if (width < 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be non-negative.");
        if ((long)width * 3 > srcLength)
            throw new ArgumentOutOfRangeException(nameof(srcLength), srcLength, $"Source span is too short for width {width} (requires {(long)width * 3} bytes).");
        throw new ArgumentOutOfRangeException(nameof(dstLength), dstLength, $"Destination span is too short for width {width} (requires {(long)width * 4} bytes).");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static (int X, int Si, Vector128<byte> LeftVec) UnfilterRgb24SubToRgbaVector128Core(
        ref byte sRef, ref byte dRef, int x, int si, int width, Vector128<byte> leftVec)
    {
        Vector128<byte> mask = Rgb24ToRgbaMask128Native;
        Vector128<byte> alphaOr = AlphaOpaque128;
        int safeLimit = width - 2;

        for (; x + 4 <= safeLimit; x += 4, si += 12)
        {
            Vector128<byte> v = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
            Vector128<uint> u = v.AsUInt32();
            v += Vector128.Create(0u, u.GetElement(0), u.GetElement(1), u.GetElement(2)).AsByte();
            Vector128<uint> u2 = v.AsUInt32();
            v += Vector128.Create(0u, 0u, u2.GetElement(0), u2.GetElement(1)).AsByte();
            v += leftVec;
            (v | alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            leftVec = Vector128.Create(v.AsUInt32().GetElement(3)).AsByte();
        }
        return (x, si, leftVec);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static (int Px, int SIdx) UnfilterRgb24AvgToRgbaVector128Core(
        ref byte sRef, ref byte pRef, ref byte dRef, int px, int sIdx, int width)
    {
        Vector128<byte> mask = Rgb24ToRgbaMask128Native;
        Vector128<byte> alphaOr = AlphaOpaque128;
        Vector128<ushort> vMask = Vector128.Create((ushort)0x00FF);
        Vector128<ushort> aVec = Vector128<ushort>.Zero;
        int safeLimit = width - 2;

        for (; px + 4 <= safeLimit; px += 4, sIdx += 12)
        {
            int di = px << 2;
            Vector128<byte> sBlock = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, sIdx)), mask);
            Vector128<byte> pBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));

            Vector128<ushort> s0 = Vector128.WidenLower(sBlock);
            Vector128<ushort> s1 = Vector128.WidenUpper(sBlock);
            Vector128<ushort> b0 = Vector128.WidenLower(pBlock);
            Vector128<ushort> b1 = Vector128.WidenUpper(pBlock);

            Vector128<ushort> p0 = (s0 + Vector128.ShiftRightLogical(aVec + b0, 1)) & vMask;
            Vector128<ushort> p1 = (Vector128.Create(s0.GetElement(4), s0.GetElement(5), s0.GetElement(6), s0.GetElement(7), 0, 0, 0, 0) +
                                    Vector128.ShiftRightLogical(p0 + Vector128.Create(b0.GetElement(4), b0.GetElement(5), b0.GetElement(6), b0.GetElement(7), 0, 0, 0, 0), 1)) & vMask;
            Vector128<ushort> p2 = (s1 + Vector128.ShiftRightLogical(p1 + b1, 1)) & vMask;
            Vector128<ushort> p3 = (Vector128.Create(s1.GetElement(4), s1.GetElement(5), s1.GetElement(6), s1.GetElement(7), 0, 0, 0, 0) +
                                    Vector128.ShiftRightLogical(p2 + Vector128.Create(b1.GetElement(4), b1.GetElement(5), b1.GetElement(6), b1.GetElement(7), 0, 0, 0, 0), 1)) & vMask;
            aVec = p3;

            Vector128<ushort> p01 = Vector128.Create(p0.AsUInt64().GetElement(0), p1.AsUInt64().GetElement(0)).AsUInt16();
            Vector128<ushort> p23 = Vector128.Create(p2.AsUInt64().GetElement(0), p3.AsUInt64().GetElement(0)).AsUInt16();
            (Vector128.Narrow(p01, p23) | alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, di));
        }
        return (px, sIdx);
    }

    /// <summary>
    /// RGB24 Average (Filter 3) 4 像素展開 SSSE3/SSE4.1 與跨平台 Vector128 反濾波（直接寫入 RGBA8888 並補齊 Alpha=255）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnfilterRgb24AvgToRgbaSimd(
        ReadOnlySpan<byte> src, ReadOnlySpan<byte> prevRgba, Span<byte> dstRgba, bool hasPrev, int width)
    {
        if (width <= 0)
            return;

        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);

        if (!hasPrev)
        {
            byte r0 = sRef;
            byte g0 = Unsafe.Add(ref sRef, 1);
            byte b0 = Unsafe.Add(ref sRef, 2);
            Unsafe.WriteUnaligned(ref dRef, 0xFF000000u | r0 | ((uint)g0 << 8) | ((uint)b0 << 16));
            for (int x = 1, si = 3; x < width; x++, si += 3)
            {
                r0 = unchecked((byte)(Unsafe.Add(ref sRef, si) + (r0 >> 1)));
                g0 = unchecked((byte)(Unsafe.Add(ref sRef, si + 1) + (g0 >> 1)));
                b0 = unchecked((byte)(Unsafe.Add(ref sRef, si + 2) + (b0 >> 1)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, x << 2), 0xFF000000u | r0 | ((uint)g0 << 8) | ((uint)b0 << 16));
            }
            return;
        }

        ref byte pRef = ref MemoryMarshal.GetReference(prevRgba);
        int px = 0, sIdx = 0;

        if (BitConverter.IsLittleEndian && width >= 6)
        {
            if (Sse41.IsSupported && Ssse3.IsSupported)
            {
                Vector128<byte> mask = Rgb24ToRgbaMask128;
                Vector128<byte> alphaOr = AlphaOpaque128;
                Vector128<short> vMask = Vector128.Create((short)0x00FF);
                Vector128<short> aVec = Vector128<short>.Zero;
                int safeLimit = width - 2;

                for (; px + 4 <= safeLimit; px += 4, sIdx += 12)
                {
                    int di = px << 2;
                    Vector128<byte> sBlock = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, sIdx)), mask);
                    Vector128<byte> pBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));

                    Vector128<short> p0 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(sBlock), Sse2.ShiftRightLogical(Sse2.Add(aVec, Sse41.ConvertToVector128Int16(pBlock)), 1)), vMask);
                    Vector128<short> p1 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 4)), Sse2.ShiftRightLogical(Sse2.Add(p0, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 4))), 1)), vMask);
                    Vector128<short> p2 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 8)), Sse2.ShiftRightLogical(Sse2.Add(p1, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 8))), 1)), vMask);
                    Vector128<short> p3 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 12)), Sse2.ShiftRightLogical(Sse2.Add(p2, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 12))), 1)), vMask);
                    aVec = p3;

                    Vector128<short> p01 = Sse2.UnpackLow(p0.AsInt64(), p1.AsInt64()).AsInt16();
                    Vector128<short> p23 = Sse2.UnpackLow(p2.AsInt64(), p3.AsInt64()).AsInt16();
                    Sse2.Or(Sse2.PackUnsignedSaturate(p01, p23), alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, di));
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                (px, sIdx) = UnfilterRgb24AvgToRgbaVector128Core(ref sRef, ref pRef, ref dRef, px, sIdx, width);
            }
        }

        byte r = px > 0 ? Unsafe.Add(ref dRef, (px - 1) << 2) : (byte)0;
        byte g = px > 0 ? Unsafe.Add(ref dRef, ((px - 1) << 2) + 1) : (byte)0;
        byte b = px > 0 ? Unsafe.Add(ref dRef, ((px - 1) << 2) + 2) : (byte)0;

        for (; px < width; px++, sIdx += 3)
        {
            int di = px << 2;
            r = unchecked((byte)(Unsafe.Add(ref sRef, sIdx) + ((r + Unsafe.Add(ref pRef, di)) >> 1)));
            g = unchecked((byte)(Unsafe.Add(ref sRef, sIdx + 1) + ((g + Unsafe.Add(ref pRef, di + 1)) >> 1)));
            b = unchecked((byte)(Unsafe.Add(ref sRef, sIdx + 2) + ((b + Unsafe.Add(ref pRef, di + 2)) >> 1)));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, di), 0xFF000000u | r | ((uint)g << 8) | ((uint)b << 16));
        }
    }

    /// <summary>
    /// RGB24 Paeth (Filter 4) 4 像素展開 SSSE3/SSE4.1 預計算差值反濾波（直接寫入 RGBA8888 並補齊 Alpha=255）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnfilterRgb24PaethToRgbaSimd(
        ReadOnlySpan<byte> src, ReadOnlySpan<byte> prevRgba, Span<byte> dstRgba, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte pRef = ref MemoryMarshal.GetReference(prevRgba);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);
        int x = 0, si = 0;

        if (Sse41.IsSupported && Ssse3.IsSupported && width >= 6)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            Vector128<short> vMask = Vector128.Create((short)0x00FF);
            Vector128<short> aVec = Vector128<short>.Zero;
            Vector128<short> cVec = Vector128<short>.Zero;
            int safeLimit = width - 2;

            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                int di = x << 2;
                Vector128<byte> sBlock = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                Vector128<byte> pBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));

                Vector128<short> b0 = Sse41.ConvertToVector128Int16(pBlock);
                Vector128<short> b1 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 4));
                Vector128<short> b2 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 8));
                Vector128<short> b3 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 12));

                Vector128<short> dA0 = Sse2.Subtract(b0, cVec);
                Vector128<short> dA1 = Sse2.Subtract(b1, b0);
                Vector128<short> dA2 = Sse2.Subtract(b2, b1);
                Vector128<short> dA3 = Sse2.Subtract(b3, b2);
                Vector128<short> pa0 = Ssse3.Abs(dA0).AsInt16();
                Vector128<short> pa1 = Ssse3.Abs(dA1).AsInt16();
                Vector128<short> pa2 = Ssse3.Abs(dA2).AsInt16();
                Vector128<short> pa3 = Ssse3.Abs(dA3).AsInt16();

                Vector128<short> p0 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(sBlock), PaethStep4Pre(aVec, b0, cVec, dA0, pa0)), vMask);
                Vector128<short> p1 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 4)), PaethStep4Pre(p0, b1, b0, dA1, pa1)), vMask);
                Vector128<short> p2 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 8)), PaethStep4Pre(p1, b2, b1, dA2, pa2)), vMask);
                Vector128<short> p3 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 12)), PaethStep4Pre(p2, b3, b2, dA3, pa3)), vMask);
                aVec = p3;
                cVec = b3;

                Vector128<short> p01 = Sse2.UnpackLow(p0.AsInt64(), p1.AsInt64()).AsInt16();
                Vector128<short> p23 = Sse2.UnpackLow(p2.AsInt64(), p3.AsInt64()).AsInt16();
                Sse2.Or(Sse2.PackUnsignedSaturate(p01, p23), alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }

        byte a0 = x > 0 ? Unsafe.Add(ref dRef, (x - 1) << 2) : (byte)0;
        byte a1 = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 1) : (byte)0;
        byte a2 = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 2) : (byte)0;
        byte c0 = x > 0 ? Unsafe.Add(ref pRef, (x - 1) << 2) : (byte)0;
        byte c1 = x > 0 ? Unsafe.Add(ref pRef, ((x - 1) << 2) + 1) : (byte)0;
        byte c2 = x > 0 ? Unsafe.Add(ref pRef, ((x - 1) << 2) + 2) : (byte)0;

        for (; x < width; x++, si += 3)
        {
            int di = x << 2;
            byte b0 = Unsafe.Add(ref pRef, di);
            byte b1 = Unsafe.Add(ref pRef, di + 1);
            byte b2 = Unsafe.Add(ref pRef, di + 2);
            a0 = unchecked((byte)(Unsafe.Add(ref sRef, si) + PaethPredictor(a0, b0, c0)));
            a1 = unchecked((byte)(Unsafe.Add(ref sRef, si + 1) + PaethPredictor(a1, b1, c1)));
            a2 = unchecked((byte)(Unsafe.Add(ref sRef, si + 2) + PaethPredictor(a2, b2, c2)));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, di), 0xFF000000u | a0 | ((uint)a1 << 8) | ((uint)a2 << 16));
            c0 = b0; c1 = b1; c2 = b2;
        }
    }
}
