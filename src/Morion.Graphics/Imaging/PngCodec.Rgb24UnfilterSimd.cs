using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    /// <summary>
    /// RGB24 Sub (Filter 1) 4 像素展開 SSE/SSSE3 平行前綴和反濾波（直接寫入 RGBA8888 並補齊 Alpha=255）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnfilterRgb24SubToRgbaSimd(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);
        int x = 0, si = 0;

        if (Ssse3.IsSupported && width >= 6)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            Vector128<byte> leftVec = Vector128<byte>.Zero;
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

        byte r = x > 0 ? Unsafe.Add(ref dRef, (x - 1) << 2) : (byte)0;
        byte g = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 1) : (byte)0;
        byte b = x > 0 ? Unsafe.Add(ref dRef, ((x - 1) << 2) + 2) : (byte)0;

        for (; x < width; x++, si += 3)
        {
            r = unchecked((byte)(r + Unsafe.Add(ref sRef, si)));
            g = unchecked((byte)(g + Unsafe.Add(ref sRef, si + 1)));
            b = unchecked((byte)(b + Unsafe.Add(ref sRef, si + 2)));
            uint packed = 0xFF000000u | r | ((uint)g << 8) | ((uint)b << 16);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, x << 2), packed);
        }
    }

    /// <summary>
    /// RGB24 Average (Filter 3) 4 像素展開 SSSE3/SSE4.1 反濾波（直接寫入 RGBA8888 並補齊 Alpha=255）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnfilterRgb24AvgToRgbaSimd(
        ReadOnlySpan<byte> src, ReadOnlySpan<byte> prevRgba, Span<byte> dstRgba, bool hasPrev, int width)
    {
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

        if (Sse41.IsSupported && Ssse3.IsSupported && width >= 6)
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
