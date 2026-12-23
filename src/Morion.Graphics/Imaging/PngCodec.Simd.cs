using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static readonly Vector128<byte> Rgb24ToRgbaMask128 = Vector128.Create(
        (byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80);

    private static readonly Vector512<byte> Rgb24ToRgbaMask512 = Vector512.Create(
        (byte)0, 1, 2, 63, 3, 4, 5, 63, 6, 7, 8, 63, 9, 10, 11, 63,
        12, 13, 14, 63, 15, 16, 17, 63, 18, 19, 20, 63, 21, 22, 23, 63,
        24, 25, 26, 63, 27, 28, 29, 63, 30, 31, 32, 63, 33, 34, 35, 63,
        36, 37, 38, 63, 39, 40, 41, 63, 42, 43, 44, 63, 45, 46, 47, 63);

    private static readonly Vector512<byte> AlphaOpaque512 = Vector512.Create(0xFF000000u).AsByte();

    private static readonly Vector128<byte> AlphaOpaque128 = Vector128.Create(0xFF000000u).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UnfilterUpBpp4Simd(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        int i = 0;
        uint alphaAnd = 0xFF000000u;

        if (Avx512BW.IsSupported && len >= 64)
        {
            Vector512<uint> vAlphaAnd = Vector512.Create(0xFF000000u);
            for (; i + 64 <= len; i += 64)
            {
                Vector512<byte> res = Avx512BW.Add(
                    Vector512.LoadUnsafe(ref Unsafe.Add(ref sRef, i)),
                    Vector512.LoadUnsafe(ref Unsafe.Add(ref pRef, i)));
                vAlphaAnd = Vector512.BitwiseAnd(vAlphaAnd, res.AsUInt32());
                res.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
            }
            Vector512<uint> vMask = Avx512F.Or(vAlphaAnd, Vector512.Create(0x00FFFFFFu));
            if (vMask != Vector512.Create(0xFFFFFFFFu))
                alphaAnd = 0u;
        }

        if (Avx2.IsSupported && i + 32 <= len)
        {
            Vector256<uint> vAlphaAnd = Vector256.Create(0xFF000000u);
            Vector256<uint> vRgbMask = Vector256.Create(0x00FFFFFFu);
            for (; i + 32 <= len; i += 32)
            {
                Vector256<byte> res = Avx2.Add(
                    Vector256.LoadUnsafe(ref Unsafe.Add(ref sRef, i)),
                    Vector256.LoadUnsafe(ref Unsafe.Add(ref pRef, i)));
                vAlphaAnd = Avx2.And(vAlphaAnd, res.AsUInt32());
                res.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
            }
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(vAlphaAnd, vRgbMask).AsByte(), Vector256.Create((byte)0xFF))) != -1)
                alphaAnd = 0u;
        }
        else if (AdvSimd.Arm64.IsSupported && i + 16 <= len)
        {
            Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);
            for (; i + 16 <= len; i += 16)
            {
                Vector128<byte> res = AdvSimd.Add(
                    Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i)),
                    Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, i)));
                vAlphaAnd = AdvSimd.And(vAlphaAnd, res.AsUInt32());
                res.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
            }
            if ((vAlphaAnd.GetElement(0) & vAlphaAnd.GetElement(1) & vAlphaAnd.GetElement(2) & vAlphaAnd.GetElement(3) & 0xFF000000u) != 0xFF000000u)
                alphaAnd = 0u;
        }

        for (; i < len; i += 4)
        {
            byte r = unchecked((byte)(Unsafe.Add(ref sRef, i) + Unsafe.Add(ref pRef, i)));
            byte g = unchecked((byte)(Unsafe.Add(ref sRef, i + 1) + Unsafe.Add(ref pRef, i + 1)));
            byte b = unchecked((byte)(Unsafe.Add(ref sRef, i + 2) + Unsafe.Add(ref pRef, i + 2)));
            byte a = unchecked((byte)(Unsafe.Add(ref sRef, i + 3) + Unsafe.Add(ref pRef, i + 3)));
            Unsafe.Add(ref dRef, i) = r;
            Unsafe.Add(ref dRef, i + 1) = g;
            Unsafe.Add(ref dRef, i + 2) = b;
            Unsafe.Add(ref dRef, i + 3) = a;
            alphaAnd &= (uint)a << 24;
        }
        return alphaAnd != 0xFF000000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterSubBpp4(ref byte sRef, ref byte dRef, int len, ref uint alphaAnd)
    {
        int i = 0;
        if (Avx2.IsSupported && len >= 32)
        {
            Vector256<byte> leftVec = Vector256<byte>.Zero;
            Vector256<uint> vAlphaAnd = Vector256.Create(0xFF000000u);
            Vector256<uint> vRgbMask = Vector256.Create(0x00FFFFFFu);
            for (; i + 32 <= len; i += 32)
            {
                Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 4));
                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 8));
                Vector256<byte> lane0Last = Avx2.Shuffle(Avx2.Permute2x128(v, v, 0x00).AsUInt32(), 0xFF).AsByte();
                Vector256<byte> carry = Avx2.Permute2x128(Vector256<byte>.Zero, lane0Last, 0x20);
                v = Avx2.Add(v, carry);
                v = Avx2.Add(v, leftVec);
                v.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
                vAlphaAnd = Avx2.And(vAlphaAnd, v.AsUInt32());
                leftVec = Avx2.Shuffle(Avx2.Permute2x128(v, v, 0x11).AsUInt32(), 0xFF).AsByte();
            }
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(vAlphaAnd, vRgbMask).AsByte(), Vector256.Create((byte)0xFF))) != -1)
                alphaAnd = 0u;
        }
        if (Sse2.IsSupported && i + 16 <= len)
        {
            Vector128<byte> leftVec = i > 0
                ? Vector128.Create(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dRef, i - 4))).AsByte()
                : Vector128<byte>.Zero;
            Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);
            for (; i + 16 <= len; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 4));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 8));
                v = Sse2.Add(v, leftVec);
                v.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
                vAlphaAnd = Sse2.And(vAlphaAnd, v.AsUInt32());
                leftVec = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
            }
            if ((vAlphaAnd.GetElement(0) & vAlphaAnd.GetElement(1) & vAlphaAnd.GetElement(2) & vAlphaAnd.GetElement(3) & 0xFF000000u) != 0xFF000000u)
                alphaAnd = 0u;
        }
        else if (AdvSimd.Arm64.IsSupported && len >= 16)
        {
            Vector128<byte> zero = Vector128<byte>.Zero;
            Vector128<byte> leftVec = zero;
            Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);
            for (; i + 16 <= len; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
                v = AdvSimd.Add(v, AdvSimd.ExtractVector128(zero, v, 12));
                v = AdvSimd.Add(v, AdvSimd.ExtractVector128(zero, v, 8));
                v = AdvSimd.Add(v, leftVec);
                v.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
                vAlphaAnd = AdvSimd.And(vAlphaAnd, v.AsUInt32());
                leftVec = Vector128.Create(v.AsUInt32().GetElement(3)).AsByte();
            }
            if ((vAlphaAnd.GetElement(0) & vAlphaAnd.GetElement(1) & vAlphaAnd.GetElement(2) & vAlphaAnd.GetElement(3) & 0xFF000000u) != 0xFF000000u)
                alphaAnd = 0u;
        }

        byte r = i > 0 ? Unsafe.Add(ref dRef, i - 4) : (byte)0;
        byte g = i > 0 ? Unsafe.Add(ref dRef, i - 3) : (byte)0;
        byte b = i > 0 ? Unsafe.Add(ref dRef, i - 2) : (byte)0;
        byte a = i > 0 ? Unsafe.Add(ref dRef, i - 1) : (byte)0;
        for (; i < len; i += 4)
        {
            r = unchecked((byte)(r + Unsafe.Add(ref sRef, i)));
            g = unchecked((byte)(g + Unsafe.Add(ref sRef, i + 1)));
            b = unchecked((byte)(b + Unsafe.Add(ref sRef, i + 2)));
            a = unchecked((byte)(a + Unsafe.Add(ref sRef, i + 3)));
            Unsafe.Add(ref dRef, i) = r;
            Unsafe.Add(ref dRef, i + 1) = g;
            Unsafe.Add(ref dRef, i + 2) = b;
            Unsafe.Add(ref dRef, i + 3) = a;
            alphaAnd &= (uint)a << 24;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UnfilterAverageBpp4Simd(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        uint alphaAnd = 0xFF000000u;
        if (Sse41.IsSupported)
        {
            Vector128<short> vMask = Vector128.Create((short)0x00FF);
            Vector128<short> aVec = Vector128<short>.Zero;
            Vector128<short> vAlphaAnd = Vector128.Create((short)0x00FF);
            int i = 0;
            for (; i + 16 <= len; i += 16)
            {
                Vector128<byte> sBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
                Vector128<byte> pBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, i));

                Vector128<short> p0 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(sBlock), Sse2.ShiftRightLogical(Sse2.Add(aVec, Sse41.ConvertToVector128Int16(pBlock)), 1)), vMask);
                Vector128<short> p1 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 4)), Sse2.ShiftRightLogical(Sse2.Add(p0, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 4))), 1)), vMask);
                Vector128<short> p2 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 8)), Sse2.ShiftRightLogical(Sse2.Add(p1, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 8))), 1)), vMask);
                Vector128<short> p3 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 12)), Sse2.ShiftRightLogical(Sse2.Add(p2, Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 12))), 1)), vMask);
                aVec = p3;

                Vector128<short> p01 = Sse2.UnpackLow(p0.AsInt64(), p1.AsInt64()).AsInt16();
                Vector128<short> p23 = Sse2.UnpackLow(p2.AsInt64(), p3.AsInt64()).AsInt16();
                vAlphaAnd = Sse2.And(vAlphaAnd, Sse2.And(p01, p23));
                Sse2.PackUnsignedSaturate(p01, p23).StoreUnsafe(ref Unsafe.Add(ref dRef, i));
            }
            if ((vAlphaAnd.GetElement(3) & vAlphaAnd.GetElement(7)) != 0x00FF) alphaAnd = 0u;
            for (; i < len; i += 4)
            {
                Vector128<short> sVec = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte());
                Vector128<short> bVec = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte());
                aVec = Sse2.And(Sse2.Add(sVec, Sse2.ShiftRightLogical(Sse2.Add(aVec, bVec), 1)), vMask);
                uint outPx = Sse2.PackUnsignedSaturate(aVec, aVec).AsUInt32().ToScalar();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
                alphaAnd &= outPx;
            }
            return (alphaAnd & 0xFF000000u) != 0xFF000000u;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<ushort> vMask = Vector128.Create((ushort)0x00FF);
            Vector128<ushort> aVec = Vector128<ushort>.Zero;
            for (int i = 0; i < len; i += 4)
            {
                Vector128<ushort> sVec = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte());
                Vector128<ushort> bVec = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte());
                Vector128<ushort> avg = AdvSimd.ShiftRightLogical(AdvSimd.Add(aVec, bVec), 1);
                aVec = AdvSimd.And(AdvSimd.Add(sVec, avg), vMask);
                uint outPx = AdvSimd.ExtractNarrowingSaturateUnsignedLower(aVec.AsInt16()).AsUInt32().ToScalar();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
                alphaAnd &= outPx;
            }
            return (alphaAnd & 0xFF000000u) != 0xFF000000u;
        }

        byte r = unchecked((byte)(sRef + (pRef >> 1)));
        byte g = unchecked((byte)(Unsafe.Add(ref sRef, 1) + (Unsafe.Add(ref pRef, 1) >> 1)));
        byte b = unchecked((byte)(Unsafe.Add(ref sRef, 2) + (Unsafe.Add(ref pRef, 2) >> 1)));
        byte a = unchecked((byte)(Unsafe.Add(ref sRef, 3) + (Unsafe.Add(ref pRef, 3) >> 1)));
        dRef = r; Unsafe.Add(ref dRef, 1) = g; Unsafe.Add(ref dRef, 2) = b; Unsafe.Add(ref dRef, 3) = a;
        alphaAnd &= (uint)a << 24;
        for (int i = 4; i < len; i += 4)
        {
            r = unchecked((byte)(Unsafe.Add(ref sRef, i) + ((r + Unsafe.Add(ref pRef, i)) >> 1)));
            g = unchecked((byte)(Unsafe.Add(ref sRef, i + 1) + ((g + Unsafe.Add(ref pRef, i + 1)) >> 1)));
            b = unchecked((byte)(Unsafe.Add(ref sRef, i + 2) + ((b + Unsafe.Add(ref pRef, i + 2)) >> 1)));
            a = unchecked((byte)(Unsafe.Add(ref sRef, i + 3) + ((a + Unsafe.Add(ref pRef, i + 3)) >> 1)));
            Unsafe.Add(ref dRef, i) = r;
            Unsafe.Add(ref dRef, i + 1) = g;
            Unsafe.Add(ref dRef, i + 2) = b;
            Unsafe.Add(ref dRef, i + 3) = a;
            alphaAnd &= (uint)a << 24;
        }
        return alphaAnd != 0xFF000000u;
    }

    /// <summary>批次 4-像素 SSE4.1 Paeth 反濾波（減少非對齊載入並將 Alpha 檢測留在 XMM 暫存器內）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UnfilterPaethBpp4Sse41(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        uint alphaAnd = 0xFF000000u;
        Vector128<short> vMask = Vector128.Create((short)0x00FF);
        Vector128<short> s0 = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref sRef)).AsByte());
        Vector128<short> cVec = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref pRef)).AsByte());
        Vector128<short> aVec = Sse2.And(Sse2.Add(s0, cVec), vMask);
        Vector128<short> vAlphaAnd = Sse2.UnpackLow(aVec.AsInt64(), aVec.AsInt64()).AsInt16();
        uint out0 = Sse2.PackUnsignedSaturate(aVec, aVec).AsUInt32().ToScalar();
        Unsafe.WriteUnaligned(ref dRef, out0);

        int i = 4;
        for (; i + 16 <= len; i += 16)
        {
            Vector128<byte> sBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
            Vector128<byte> pBlock = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, i));

            // Precompute all 4 pixels' (b - c) and |b - c| outside the serial aVec dependency chain.
            Vector128<short> b0 = Sse41.ConvertToVector128Int16(pBlock);
            Vector128<short> b1 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 4));
            Vector128<short> b2 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 8));
            Vector128<short> b3 = Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(pBlock, 12));

            Vector128<short> dA0 = Sse2.Subtract(b0, cVec), pa0 = Ssse3.Abs(dA0).AsInt16();
            Vector128<short> dA1 = Sse2.Subtract(b1, b0),   pa1 = Ssse3.Abs(dA1).AsInt16();
            Vector128<short> dA2 = Sse2.Subtract(b2, b1),   pa2 = Ssse3.Abs(dA2).AsInt16();
            Vector128<short> dA3 = Sse2.Subtract(b3, b2),   pa3 = Ssse3.Abs(dA3).AsInt16();

            Vector128<short> p0 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(sBlock), PaethStep4Pre(aVec, b0, cVec, dA0, pa0)), vMask);
            Vector128<short> p1 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 4)), PaethStep4Pre(p0, b1, b0, dA1, pa1)), vMask);
            Vector128<short> p2 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 8)), PaethStep4Pre(p1, b2, b1, dA2, pa2)), vMask);
            Vector128<short> p3 = Sse2.And(Sse2.Add(Sse41.ConvertToVector128Int16(Sse2.ShiftRightLogical128BitLane(sBlock, 12)), PaethStep4Pre(p2, b3, b2, dA3, pa3)), vMask);
            aVec = p3;
            cVec = b3;

            Vector128<short> p01 = Sse2.UnpackLow(p0.AsInt64(), p1.AsInt64()).AsInt16();
            Vector128<short> p23 = Sse2.UnpackLow(p2.AsInt64(), p3.AsInt64()).AsInt16();
            vAlphaAnd = Sse2.And(vAlphaAnd, Sse2.And(p01, p23));
            Sse2.PackUnsignedSaturate(p01, p23).StoreUnsafe(ref Unsafe.Add(ref dRef, i));
        }

        if ((vAlphaAnd.GetElement(3) & vAlphaAnd.GetElement(7)) != 0x00FF) alphaAnd = 0u;

        for (; i < len; i += 4)
        {
            Vector128<short> sVec = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte());
            Vector128<short> bVec = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte());
            aVec = Sse2.And(Sse2.Add(sVec, PaethStep4(aVec, bVec, cVec)), vMask);
            uint outPx = Sse2.PackUnsignedSaturate(aVec, aVec).AsUInt32().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
            alphaAnd &= outPx;
            cVec = bVec;
        }
        return (alphaAnd & 0xFF000000u) != 0xFF000000u;
    }

    /// <summary>
    /// 單 pass AVX-512BW / AVX2 平行 PNG RGBA 自適應濾波：
    /// 單次讀取 <c>cur</c> 與 <c>prev</c> 同時評估 None / Sub / Up 並以 <c>Parallel.For</c> 分帶輸出至連續 scanline 緩衝區。
    /// </summary>
    private static void FilterRowsRgbaFastSimd(ReadOnlySpan<byte> rgba, int width, int height, byte[] outScanlines)
    {
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1)
        {
            FilterRowsRgbaFastSimdParallel(rgba, width, height, outScanlines);
            return;
        }

        FilterRowBandSimd(rgba, width, 0, height, outScanlines);
    }

    private static void FilterRowsRgbaFastSimdParallel(ReadOnlySpan<byte> rgba, int width, int height, byte[] outScanlines)
    {
        int rgbaLen = width * height * 4;
        byte[] copied = ArrayPool<byte>.Shared.Rent(rgbaLen);
        try
        {
            rgba[..rgbaLen].CopyTo(copied);
            int strips = Math.Min(Environment.ProcessorCount, height / 16);
            int rowsPerStrip = (height + strips - 1) / strips;
            Parallel.For(0, strips, s =>
            {
                int y0 = s * rowsPerStrip;
                int y1 = Math.Min(height, y0 + rowsPerStrip);
                if (y0 < y1)
                    FilterRowBandSimd(copied.AsSpan(0, rgbaLen), width, y0, y1, outScanlines);
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copied);
        }
    }

    private static void FilterRowBandSimd(
        ReadOnlySpan<byte> rgba, int width, int yStart, int yEnd, byte[] outScanlines)
    {
        int stride = width * 4;
        int rowBytes = stride + 1;
        byte[] subBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] upBuf = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            ref byte srcBase = ref MemoryMarshal.GetReference(rgba);
            ref byte outBase = ref MemoryMarshal.GetArrayDataReference(outScanlines);
            ref byte subRef = ref MemoryMarshal.GetArrayDataReference(subBuf);
            ref byte upRef = ref MemoryMarshal.GetArrayDataReference(upBuf);
            bool useAvx512 = Avx512BW.IsSupported && stride >= 68;
            bool useAvx2 = Avx2.IsSupported && stride >= 36;
            bool useArm = AdvSimd.Arm64.IsSupported && stride >= 20;

            for (int y = yStart; y < yEnd; y++)
            {
                ref byte cur = ref Unsafe.Add(ref srcBase, y * stride);
                ref byte dst = ref Unsafe.Add(ref outBase, y * rowBytes);
                bool hasPrev = y > 0;
                ref byte prev = ref (hasPrev ? ref Unsafe.Add(ref srcBase, (y - 1) * stride) : ref cur);

                ulong sadNone = 0, sadSub = 0, sadUp = 0;
                int i = 0;

                if (stride >= 4)
                {
                    uint p0 = Unsafe.ReadUnaligned<uint>(ref cur);
                    Unsafe.WriteUnaligned(ref subRef, p0);
                    sadNone += SumAbsSigned4(ref cur);
                    sadSub += SumAbsSigned4(ref subRef);
                    if (hasPrev)
                    {
                        upRef = unchecked((byte)(cur - prev));
                        Unsafe.Add(ref upRef, 1) = unchecked((byte)(Unsafe.Add(ref cur, 1) - Unsafe.Add(ref prev, 1)));
                        Unsafe.Add(ref upRef, 2) = unchecked((byte)(Unsafe.Add(ref cur, 2) - Unsafe.Add(ref prev, 2)));
                        Unsafe.Add(ref upRef, 3) = unchecked((byte)(Unsafe.Add(ref cur, 3) - Unsafe.Add(ref prev, 3)));
                        sadUp += SumAbsSigned4(ref upRef);
                    }
                    i = 4;
                }
                else
                {
                    sadSub = ulong.MaxValue;
                }

                if (hasPrev)
                {
                    if (useAvx512 && i + 64 <= stride)
                    {
                        Vector512<ulong> vNone = Vector512<ulong>.Zero;
                        Vector512<ulong> vSub = Vector512<ulong>.Zero;
                        Vector512<ulong> vUp = Vector512<ulong>.Zero;
                        Vector512<byte> zero = Vector512<byte>.Zero;
                        for (; i + 64 <= stride; i += 64)
                        {
                            Vector512<byte> c = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, i));
                            Vector512<byte> l = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, i - 4));
                            Vector512<byte> p = Vector512.LoadUnsafe(ref Unsafe.Add(ref prev, i));
                            Vector512<byte> dSub = Avx512BW.Subtract(c, l);
                            Vector512<byte> dUp = Avx512BW.Subtract(c, p);
                            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, i));
                            dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, i));
                            vNone = Avx512F.Add(vNone, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(c.AsSByte()), zero).AsUInt64());
                            vSub = Avx512F.Add(vSub, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dSub.AsSByte()), zero).AsUInt64());
                            vUp = Avx512F.Add(vUp, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dUp.AsSByte()), zero).AsUInt64());
                        }
                        sadNone += HorizontalSum512(vNone);
                        sadSub += HorizontalSum512(vSub);
                        sadUp += HorizontalSum512(vUp);
                    }
                    if (useAvx2 && i + 32 <= stride)
                    {
                        Vector256<ulong> vNone = Vector256<ulong>.Zero;
                        Vector256<ulong> vSub = Vector256<ulong>.Zero;
                        Vector256<ulong> vUp = Vector256<ulong>.Zero;
                        Vector256<byte> zero = Vector256<byte>.Zero;
                        for (; i + 32 <= stride; i += 32)
                        {
                            Vector256<byte> c = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, i));
                            Vector256<byte> l = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, i - 4));
                            Vector256<byte> p = Vector256.LoadUnsafe(ref Unsafe.Add(ref prev, i));
                            Vector256<byte> dSub = Avx2.Subtract(c, l);
                            Vector256<byte> dUp = Avx2.Subtract(c, p);
                            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, i));
                            dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, i));
                            vNone = Avx2.Add(vNone, Avx2.SumAbsoluteDifferences(Avx2.Abs(c.AsSByte()), zero).AsUInt64());
                            vSub = Avx2.Add(vSub, Avx2.SumAbsoluteDifferences(Avx2.Abs(dSub.AsSByte()), zero).AsUInt64());
                            vUp = Avx2.Add(vUp, Avx2.SumAbsoluteDifferences(Avx2.Abs(dUp.AsSByte()), zero).AsUInt64());
                        }
                        sadNone += HorizontalSum(vNone);
                        sadSub += HorizontalSum(vSub);
                        sadUp += HorizontalSum(vUp);
                    }
                    else if (useArm && i + 16 <= stride)
                    {
                        for (; i + 16 <= stride; i += 16)
                        {
                            Vector128<byte> c = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, i));
                            Vector128<byte> l = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, i - 4));
                            Vector128<byte> p = Vector128.LoadUnsafe(ref Unsafe.Add(ref prev, i));
                            Vector128<byte> dSub = AdvSimd.Subtract(c, l);
                            Vector128<byte> dUp = AdvSimd.Subtract(c, p);
                            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, i));
                            dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, i));
                            sadNone += SumAbsSigned128(c);
                            sadSub += SumAbsSigned128(dSub);
                            sadUp += SumAbsSigned128(dUp);
                        }
                    }
                    for (; i < stride; i++)
                    {
                        byte cv = Unsafe.Add(ref cur, i);
                        byte ds = unchecked((byte)(cv - Unsafe.Add(ref cur, i - 4)));
                        byte du = unchecked((byte)(cv - Unsafe.Add(ref prev, i)));
                        Unsafe.Add(ref subRef, i) = ds;
                        Unsafe.Add(ref upRef, i) = du;
                        sadNone += (uint)Math.Abs((int)(sbyte)cv);
                        sadSub += (uint)Math.Abs((int)(sbyte)ds);
                        sadUp += (uint)Math.Abs((int)(sbyte)du);
                    }
                }
                else
                {
                    if (useAvx512 && i + 64 <= stride)
                    {
                        Vector512<ulong> vNone = Vector512<ulong>.Zero;
                        Vector512<ulong> vSub = Vector512<ulong>.Zero;
                        Vector512<byte> zero = Vector512<byte>.Zero;
                        for (; i + 64 <= stride; i += 64)
                        {
                            Vector512<byte> c = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, i));
                            Vector512<byte> l = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, i - 4));
                            Vector512<byte> dSub = Avx512BW.Subtract(c, l);
                            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, i));
                            vNone = Avx512F.Add(vNone, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(c.AsSByte()), zero).AsUInt64());
                            vSub = Avx512F.Add(vSub, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dSub.AsSByte()), zero).AsUInt64());
                        }
                        sadNone += HorizontalSum512(vNone);
                        sadSub += HorizontalSum512(vSub);
                    }
                    if (useAvx2 && i + 32 <= stride)
                    {
                        Vector256<ulong> vNone = Vector256<ulong>.Zero;
                        Vector256<ulong> vSub = Vector256<ulong>.Zero;
                        Vector256<byte> zero = Vector256<byte>.Zero;
                        for (; i + 32 <= stride; i += 32)
                        {
                            Vector256<byte> c = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, i));
                            Vector256<byte> l = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, i - 4));
                            Vector256<byte> dSub = Avx2.Subtract(c, l);
                            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, i));
                            vNone = Avx2.Add(vNone, Avx2.SumAbsoluteDifferences(Avx2.Abs(c.AsSByte()), zero).AsUInt64());
                            vSub = Avx2.Add(vSub, Avx2.SumAbsoluteDifferences(Avx2.Abs(dSub.AsSByte()), zero).AsUInt64());
                        }
                        sadNone += HorizontalSum(vNone);
                        sadSub += HorizontalSum(vSub);
                    }
                    for (; i < stride; i++)
                    {
                        byte cv = Unsafe.Add(ref cur, i);
                        byte ds = unchecked((byte)(cv - Unsafe.Add(ref cur, i - 4)));
                        Unsafe.Add(ref subRef, i) = ds;
                        sadNone += (uint)Math.Abs((int)(sbyte)cv);
                        sadSub += (uint)Math.Abs((int)(sbyte)ds);
                    }
                }

                byte bestFilter = 0;
                ulong bestSad = sadNone;
                if (sadSub < bestSad) { bestFilter = 1; bestSad = sadSub; }
                if (hasPrev && sadUp < bestSad) bestFilter = 2;

                dst = bestFilter;
                ref byte chosen = ref cur;
                if (bestFilter == 1) chosen = ref subRef;
                else if (bestFilter == 2) chosen = ref upRef;
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, 1), ref chosen, (uint)stride);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(subBuf);
            ArrayPool<byte>.Shared.Return(upBuf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HorizontalSum512(Vector512<ulong> v) =>
        v.GetElement(0) + v.GetElement(1) + v.GetElement(2) + v.GetElement(3) +
        v.GetElement(4) + v.GetElement(5) + v.GetElement(6) + v.GetElement(7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumAbsSigned4(ref byte p) =>
        (uint)(Math.Abs((int)(sbyte)p) + Math.Abs((int)(sbyte)Unsafe.Add(ref p, 1)) +
               Math.Abs((int)(sbyte)Unsafe.Add(ref p, 2)) + Math.Abs((int)(sbyte)Unsafe.Add(ref p, 3)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HorizontalSum(Vector256<ulong> v) =>
        v.GetElement(0) + v.GetElement(1) + v.GetElement(2) + v.GetElement(3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumAbsSigned256(Vector256<byte> v)
    {
        Vector256<byte> abs = Avx2.Abs(v.AsSByte());
        Vector256<ushort> s = Avx2.SumAbsoluteDifferences(abs, Vector256<byte>.Zero);
        return (ulong)(s.GetElement(0) + s.GetElement(4) + s.GetElement(8) + s.GetElement(12));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumAbsSigned128(Vector128<byte> v)
    {
        Vector128<byte> abs = AdvSimd.Abs(v.AsSByte());
        Vector128<ushort> s = AdvSimd.AddPairwiseWidening(abs);
        return (ulong)(s.GetElement(0) + s.GetElement(1) + s.GetElement(2) + s.GetElement(3)
             + s.GetElement(4) + s.GetElement(5) + s.GetElement(6) + s.GetElement(7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumAbsSignedSimd(ref byte ptr, int len, bool useAvx2, bool useArm)
    {
        ulong sum = 0;
        int i = 0;
        if (useAvx2)
        {
            Vector256<ulong> vSum = Vector256<ulong>.Zero;
            Vector256<byte> zero = Vector256<byte>.Zero;
            for (; i + 32 <= len; i += 32)
            {
                Vector256<byte> abs = Avx2.Abs(Vector256.LoadUnsafe(ref Unsafe.Add(ref ptr, i)).AsSByte());
                vSum = Avx2.Add(vSum, Avx2.SumAbsoluteDifferences(abs, zero).AsUInt64());
            }
            sum = HorizontalSum(vSum);
        }
        else if (useArm)
        {
            for (; i + 16 <= len; i += 16)
                sum += SumAbsSigned128(Vector128.LoadUnsafe(ref Unsafe.Add(ref ptr, i)));
        }
        for (; i < len; i++)
            sum += (uint)Math.Abs((int)(sbyte)Unsafe.Add(ref ptr, i));
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UnfilterPaethBpp4AdvSimd(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        uint alphaAnd = 0xFF000000u;
        Vector128<short> vMask = Vector128.Create((short)0x00FF);
        Vector128<short> s0 = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref sRef)).AsByte()).AsInt16();
        Vector128<short> cVec = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref pRef)).AsByte()).AsInt16();
        Vector128<short> aVec = AdvSimd.And(AdvSimd.Add(s0, cVec), vMask);
        uint out0 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(aVec).AsUInt32().ToScalar();
        Unsafe.WriteUnaligned(ref dRef, out0);
        alphaAnd &= out0;

        for (int i = 4; i < len; i += 4)
        {
            Vector128<short> sVec = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte()).AsInt16();
            Vector128<short> bVec = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte()).AsInt16();
            aVec = AdvSimd.And(AdvSimd.Add(sVec, PaethStep4AdvSimd(aVec, bVec, cVec)), vMask);
            uint outPx = AdvSimd.ExtractNarrowingSaturateUnsignedLower(aVec).AsUInt32().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
            alphaAnd &= outPx;
            cVec = bVec;
        }
        return (alphaAnd & 0xFF000000u) != 0xFF000000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethStep4AdvSimd(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        Vector128<short> dA = AdvSimd.Subtract(b, c);
        Vector128<short> dB = AdvSimd.Subtract(a, c);
        Vector128<short> dC = AdvSimd.Add(dA, dB);
        Vector128<short> pa = AdvSimd.Abs(dA).AsInt16();
        Vector128<short> pb = AdvSimd.Abs(dB).AsInt16();
        Vector128<short> pc = AdvSimd.Abs(dC).AsInt16();
        Vector128<short> minAll = AdvSimd.Min(AdvSimd.Min(pa, pb), pc);
        Vector128<short> pickB = AdvSimd.CompareEqual(pb, minAll);
        Vector128<short> bc = AdvSimd.BitwiseSelect(pickB, b, c);
        Vector128<short> pickA = AdvSimd.CompareEqual(pa, minAll);
        return AdvSimd.BitwiseSelect(pickA, a, bc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethStep4Pre(
        Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> dA, Vector128<short> pa)
    {
        Vector128<short> dB = Sse2.Subtract(a, c);
        Vector128<short> dC = Sse2.Add(dA, dB);
        Vector128<short> pb = Ssse3.Abs(dB).AsInt16();
        Vector128<short> pc = Ssse3.Abs(dC).AsInt16();
        Vector128<short> minBC = Sse2.Min(pb, pc);
        Vector128<short> pickC = Sse2.CompareGreaterThan(pb, pc);
        Vector128<short> pickBC = Sse2.CompareGreaterThan(pa, minBC);
        Vector128<short> bc = Sse41.BlendVariable(b.AsByte(), c.AsByte(), pickC.AsByte()).AsInt16();
        return Sse41.BlendVariable(a.AsByte(), bc.AsByte(), pickBC.AsByte()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethStep4(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        Vector128<short> dA = Sse2.Subtract(b, c);
        return PaethStep4Pre(a, b, c, dA, Ssse3.Abs(dA).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckAlphaNonOpaqueBpp4(ref byte dRef, int len)
    {
        int i = 0;
        if (Avx512BW.IsSupported && len >= 64)
        {
            Vector512<uint> vAlpha = Vector512.Create(0xFF000000u);
            for (; i + 64 <= len; i += 64)
                vAlpha = Vector512.BitwiseAnd(vAlpha, Vector512.LoadUnsafe(ref Unsafe.Add(ref dRef, i)).AsUInt32());
            if (Avx512F.Or(vAlpha, Vector512.Create(0x00FFFFFFu)) != Vector512.Create(0xFFFFFFFFu))
                return true;
        }
        if (Avx2.IsSupported && i + 32 <= len)
        {
            Vector256<uint> vAlpha = Vector256.Create(0xFF000000u);
            Vector256<uint> vRgb = Vector256.Create(0x00FFFFFFu);
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);
            for (; i + 32 <= len; i += 32)
                vAlpha = Avx2.And(vAlpha, Vector256.LoadUnsafe(ref Unsafe.Add(ref dRef, i)).AsUInt32());
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(vAlpha, vRgb).AsByte(), allFF)) != -1)
                return true;
        }
        else if (AdvSimd.Arm64.IsSupported && i + 16 <= len)
        {
            Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);
            for (; i + 16 <= len; i += 16)
                vAlpha = AdvSimd.And(vAlpha, Vector128.LoadUnsafe(ref Unsafe.Add(ref dRef, i)).AsUInt32());
            if ((vAlpha.GetElement(0) & vAlpha.GetElement(1) & vAlpha.GetElement(2) & vAlpha.GetElement(3) & 0xFF000000u) != 0xFF000000u)
                return true;
        }
        for (; i < len; i += 4)
        {
            if (Unsafe.Add(ref dRef, i + 3) != 255) return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandRgb24NoneToRgbaSimd(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);
        int x = 0, si = 0;

        if (Avx512Vbmi.IsSupported && width >= 22)
        {
            Vector512<byte> mask512 = Rgb24ToRgbaMask512;
            Vector512<byte> alphaOr512 = AlphaOpaque512;
            int safeLimit512 = width - 6;
            for (; x + 16 <= safeLimit512; x += 16, si += 48)
            {
                Vector512<byte> raw = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                Vector512<byte> rgba = Avx512F.Or(Avx512Vbmi.PermuteVar64x8(raw, mask512), alphaOr512);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
        }
        if (Ssse3.IsSupported && x + 4 <= width - 2)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            int safeLimit = width - 2; // Load 16 bytes when remaining >= 6 bytes (2 extra pixels)
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                Vector128<byte> rgba = Sse2.Or(Ssse3.Shuffle(raw, mask), alphaOr);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
        }
        else if (AdvSimd.Arm64.IsSupported && width >= 6)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            int safeLimit = width - 2;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                Vector128<byte> rgba = AdvSimd.Or(AdvSimd.Arm64.VectorTableLookup(raw, mask), alphaOr);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
        }

        for (; x < width; x++, si += 3)
        {
            uint packed = 0xFF000000u
                | Unsafe.Add(ref sRef, si)
                | ((uint)Unsafe.Add(ref sRef, si + 1) << 8)
                | ((uint)Unsafe.Add(ref sRef, si + 2) << 16);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, x << 2), packed);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterRgb24UpToRgbaSimd(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prevRgba, Span<byte> dstRgba, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte pRef = ref MemoryMarshal.GetReference(prevRgba);
        ref byte dRef = ref MemoryMarshal.GetReference(dstRgba);
        int x = 0, si = 0;

        if (Avx512Vbmi.IsSupported && width >= 22)
        {
            Vector512<byte> mask512 = Rgb24ToRgbaMask512;
            Vector512<byte> alphaOr512 = AlphaOpaque512;
            int safeLimit512 = width - 6;
            for (; x + 16 <= safeLimit512; x += 16, si += 48)
            {
                int di = x << 2;
                Vector512<byte> raw = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask512);
                Vector512<byte> prev = Vector512.LoadUnsafe(ref Unsafe.Add(ref pRef, di));
                Vector512<byte> rgba = Avx512F.Or(Avx512BW.Add(raw, prev), alphaOr512);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }
        if (Ssse3.IsSupported && x + 4 <= width - 2)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            int safeLimit = width - 2;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                int di = x << 2;
                Vector128<byte> raw = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                Vector128<byte> prev = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));
                Vector128<byte> rgba = Sse2.Or(Sse2.Add(raw, prev), alphaOr);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }
        else if (AdvSimd.Arm64.IsSupported && width >= 6)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            Vector128<byte> alphaOr = AlphaOpaque128;
            int safeLimit = width - 2;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                int di = x << 2;
                Vector128<byte> raw = AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                Vector128<byte> prev = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));
                Vector128<byte> rgba = AdvSimd.Or(AdvSimd.Add(raw, prev), alphaOr);
                rgba.StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }

        for (; x < width; x++, si += 3)
        {
            int di = x << 2;
            byte r = unchecked((byte)(Unsafe.Add(ref sRef, si) + Unsafe.Add(ref pRef, di)));
            byte g = unchecked((byte)(Unsafe.Add(ref sRef, si + 1) + Unsafe.Add(ref pRef, di + 1)));
            byte b = unchecked((byte)(Unsafe.Add(ref sRef, si + 2) + Unsafe.Add(ref pRef, di + 2)));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, di), 0xFF000000u | r | ((uint)g << 8) | ((uint)b << 16));
        }
    }
}
