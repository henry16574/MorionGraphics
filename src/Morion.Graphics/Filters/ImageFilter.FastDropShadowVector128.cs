using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> MulHighPack16ToBytes(Vector128<ushort> acc0, Vector128<ushort> acc1, Vector128<ushort> vHalf, Vector128<ushort> vRecip)
    {
        if (Sse2.IsSupported)
        {
            Vector128<ushort> q0 = Sse2.MultiplyHigh(Sse2.Add(acc0, vHalf), vRecip);
            Vector128<ushort> q1 = Sse2.MultiplyHigh(Sse2.Add(acc1, vHalf), vRecip);
            return Sse2.PackUnsignedSaturate(q0.AsInt16(), q1.AsInt16());
        }

        Vector128<uint> vRecip32 = Vector128.Create((uint)vRecip.GetElement(0));
        Vector128<ushort> s0 = acc0 + vHalf;
        Vector128<ushort> s1 = acc1 + vHalf;
        Vector128<uint> r00 = (Vector128.WidenLower(s0) * vRecip32) >>> 16;
        Vector128<uint> r01 = (Vector128.WidenUpper(s0) * vRecip32) >>> 16;
        Vector128<uint> r10 = (Vector128.WidenLower(s1) * vRecip32) >>> 16;
        Vector128<uint> r11 = (Vector128.WidenUpper(s1) * vRecip32) >>> 16;
        return Vector128.Narrow(Vector128.Narrow(r00, r01), Vector128.Narrow(r10, r11));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MulHighU16(Vector128<ushort> value, Vector128<ushort> vRecip)
    {
        if (Sse2.IsSupported)
            return Sse2.MultiplyHigh(value, vRecip);

        Vector128<uint> vRecip32 = Vector128.Create((uint)vRecip.GetElement(0));
        return Vector128.Narrow((Vector128.WidenLower(value) * vRecip32) >>> 16, (Vector128.WidenUpper(value) * vRecip32) >>> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackU16PairToBytes(Vector128<ushort> lo, Vector128<ushort> hi)
    {
        if (Sse2.IsSupported)
            return Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());

        return Vector128.Narrow(lo, hi);
    }

    private static void Gather16RowsAlphaDecal(
        byte[] s, int w, int h, int yStart, int idxDx, int idxDy, int xStart, int xEnd, Span<byte> dstBand)
    {
        if (Sse2.IsSupported && Ssse3.IsSupported && xStart == 0 && xEnd == w && yStart - idxDy >= 0 && yStart + 16 - idxDy <= h && w >= 16)
        {
            Vector128<byte> shufA = Vector128.Create(
                (byte)3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(s);
            ref byte dstRef = ref MemoryMarshal.GetReference(dstBand);
            int srcStride = w << 2;
            int srcBaseY = (yStart - idxDy) * srcStride;
            int x = 0;
            Span<Vector128<byte>> rows = stackalloc Vector128<byte>[16];
            for (; x + 16 <= w; x += 16)
            {
                int colByte = (x - idxDx) << 2;
                for (int r = 0; r < 16; r++)
                {
                    ref byte rp = ref Unsafe.Add(ref srcRef, srcBaseY + (r * srcStride) + colByte);
                    Vector128<byte> a0 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 0), shufA);
                    Vector128<byte> a1 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 16), shufA);
                    Vector128<byte> a2 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 32), shufA);
                    Vector128<byte> a3 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 48), shufA);
                    Vector128<byte> lo = Sse2.UnpackLow(a0.AsUInt32(), a1.AsUInt32()).AsByte();
                    Vector128<byte> hi = Sse2.UnpackLow(a2.AsUInt32(), a3.AsUInt32()).AsByte();
                    rows[r] = Sse2.UnpackLow(lo.AsUInt64(), hi.AsUInt64()).AsByte();
                }
                Transpose16x16Store(rows, ref Unsafe.Add(ref dstRef, x * 16), 16);
            }
            if (x < w)
            {
                for (int rx = x; rx < w; rx++)
                {
                    int colOff = rx * 16;
                    for (int r = 0; r < 16; r++)
                        Unsafe.Add(ref dstRef, colOff + r) = s[srcBaseY + (r * srcStride) + ((rx - idxDx) << 2) + 3];
                }
            }
            return;
        }

        dstBand.Clear();
        if (Ssse3.IsSupported && Sse2.IsSupported && xEnd - xStart >= 16)
        {
            Vector128<byte> shufA = Vector128.Create(
                (byte)3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(s);
            ref byte dstRef = ref MemoryMarshal.GetReference(dstBand);
            int srcStride = w << 2;
            int x = xStart;
            Span<Vector128<byte>> rows = stackalloc Vector128<byte>[16];
            for (; x + 16 <= xEnd; x += 16)
            {
                int colByte = (x - idxDx) << 2;
                for (int r = 0; r < 16; r++)
                {
                    int sy0 = yStart + r - idxDy;
                    if ((uint)sy0 >= (uint)h)
                    {
                        rows[r] = Vector128<byte>.Zero;
                        continue;
                    }
                    ref byte rp = ref Unsafe.Add(ref srcRef, (sy0 * srcStride) + colByte);
                    Vector128<byte> a0 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 0), shufA);
                    Vector128<byte> a1 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 16), shufA);
                    Vector128<byte> a2 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 32), shufA);
                    Vector128<byte> a3 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref rp, 48), shufA);
                    Vector128<byte> lo = Sse2.UnpackLow(a0.AsUInt32(), a1.AsUInt32()).AsByte();
                    Vector128<byte> hi = Sse2.UnpackLow(a2.AsUInt32(), a3.AsUInt32()).AsByte();
                    rows[r] = Sse2.UnpackLow(lo.AsUInt64(), hi.AsUInt64()).AsByte();
                }
                Transpose16x16Store(rows, ref Unsafe.Add(ref dstRef, x * 16), 16);
            }
            for (int r = 0; r < 16; r++)
            {
                int sy0 = yStart + r - idxDy;
                if ((uint)sy0 >= (uint)h) continue;
                int srcRow = sy0 * w;
                for (int rx = x; rx < xEnd; rx++)
                    Unsafe.Add(ref dstRef, (rx * 16) + r) = s[((srcRow + (rx - idxDx)) << 2) + 3];
            }
            return;
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && xEnd - xStart >= 4)
        {
            Vector128<byte> shufA = Vector128.Create((byte)3, 7, 11, 15, 3, 7, 11, 15, 3, 7, 11, 15, 3, 7, 11, 15);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(s);
            ref byte dstRef = ref MemoryMarshal.GetReference(dstBand);
            int srcStride = w << 2;
            for (int r = 0; r < 16; r++)
            {
                int sy0 = yStart + r - idxDy;
                if ((uint)sy0 >= (uint)h) continue;
                int rowByte = sy0 * srcStride;
                int x = xStart;
                for (; x + 4 <= xEnd; x += 4)
                {
                    uint a4 = Vector128.ShuffleNative(
                        Vector128.LoadUnsafe(ref srcRef, (nuint)(rowByte + ((x - idxDx) << 2))), shufA).AsUInt32().ToScalar();
                    Unsafe.Add(ref dstRef, (x * 16) + r) = (byte)a4;
                    Unsafe.Add(ref dstRef, ((x + 1) * 16) + r) = (byte)(a4 >> 8);
                    Unsafe.Add(ref dstRef, ((x + 2) * 16) + r) = (byte)(a4 >> 16);
                    Unsafe.Add(ref dstRef, ((x + 3) * 16) + r) = (byte)(a4 >> 24);
                }
                for (; x < xEnd; x++)
                    Unsafe.Add(ref dstRef, (x * 16) + r) = Unsafe.Add(ref srcRef, rowByte + ((x - idxDx) << 2) + 3);
            }
            return;
        }

        for (int r = 0; r < 16; r++)
        {
            int sy0 = yStart + r - idxDy;
            if ((uint)sy0 >= (uint)h) continue;
            int srcRow = sy0 * w;
            for (int x = xStart; x < xEnd; x++)
                dstBand[(x * 16) + r] = s[((srcRow + (x - idxDx)) * 4) + 3];
        }
    }

    private static void ScatterBand16Alpha(ReadOnlySpan<byte> srcBand, byte[] midAlpha, int w, int yStart)
    {
        if (Sse2.IsSupported && w >= 16)
        {
            ref byte srcRef = ref MemoryMarshal.GetReference(srcBand);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(midAlpha);
            int dstBase = yStart * w;
            int x = 0;
            Span<Vector128<byte>> cols = stackalloc Vector128<byte>[16];
            for (; x + 16 <= w; x += 16)
            {
                int sOff = x * 16;
                for (int c = 0; c < 16; c++)
                    cols[c] = Vector128.LoadUnsafe(ref srcRef, (nuint)(sOff + (c * 16)));
                Transpose16x16Store(cols, ref Unsafe.Add(ref dstRef, dstBase + x), w);
            }
            for (; x < w; x++)
            {
                int sOff = x * 16;
                for (int r = 0; r < 16; r++)
                    Unsafe.Add(ref dstRef, ((yStart + r) * w) + x) = Unsafe.Add(ref srcRef, sOff + r);
            }
            return;
        }

        for (int r = 0; r < 16; r++)
        {
            int dstRow = (yStart + r) * w;
            for (int x = 0; x < w; x++)
                midAlpha[dstRow + x] = srcBand[(x * 16) + r];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose16x16Store(Span<Vector128<byte>> r, ref byte dst, int dstStride)
    {
        // Stage 1: interleave bytes (16-bit pairs)
        Vector128<byte> t00 = Sse2.UnpackLow(r[0], r[1]);
        Vector128<byte> t01 = Sse2.UnpackHigh(r[0], r[1]);
        Vector128<byte> t02 = Sse2.UnpackLow(r[2], r[3]);
        Vector128<byte> t03 = Sse2.UnpackHigh(r[2], r[3]);
        Vector128<byte> t04 = Sse2.UnpackLow(r[4], r[5]);
        Vector128<byte> t05 = Sse2.UnpackHigh(r[4], r[5]);
        Vector128<byte> t06 = Sse2.UnpackLow(r[6], r[7]);
        Vector128<byte> t07 = Sse2.UnpackHigh(r[6], r[7]);
        Vector128<byte> t08 = Sse2.UnpackLow(r[8], r[9]);
        Vector128<byte> t09 = Sse2.UnpackHigh(r[8], r[9]);
        Vector128<byte> t10 = Sse2.UnpackLow(r[10], r[11]);
        Vector128<byte> t11 = Sse2.UnpackHigh(r[10], r[11]);
        Vector128<byte> t12 = Sse2.UnpackLow(r[12], r[13]);
        Vector128<byte> t13 = Sse2.UnpackHigh(r[12], r[13]);
        Vector128<byte> t14 = Sse2.UnpackLow(r[14], r[15]);
        Vector128<byte> t15 = Sse2.UnpackHigh(r[14], r[15]);

        // Stage 2: interleave 16-bit words (32-bit quads)
        Vector128<byte> u00 = Sse2.UnpackLow(t00.AsUInt16(), t02.AsUInt16()).AsByte();
        Vector128<byte> u01 = Sse2.UnpackHigh(t00.AsUInt16(), t02.AsUInt16()).AsByte();
        Vector128<byte> u02 = Sse2.UnpackLow(t01.AsUInt16(), t03.AsUInt16()).AsByte();
        Vector128<byte> u03 = Sse2.UnpackHigh(t01.AsUInt16(), t03.AsUInt16()).AsByte();
        Vector128<byte> u04 = Sse2.UnpackLow(t04.AsUInt16(), t06.AsUInt16()).AsByte();
        Vector128<byte> u05 = Sse2.UnpackHigh(t04.AsUInt16(), t06.AsUInt16()).AsByte();
        Vector128<byte> u06 = Sse2.UnpackLow(t05.AsUInt16(), t07.AsUInt16()).AsByte();
        Vector128<byte> u07 = Sse2.UnpackHigh(t05.AsUInt16(), t07.AsUInt16()).AsByte();
        Vector128<byte> u08 = Sse2.UnpackLow(t08.AsUInt16(), t10.AsUInt16()).AsByte();
        Vector128<byte> u09 = Sse2.UnpackHigh(t08.AsUInt16(), t10.AsUInt16()).AsByte();
        Vector128<byte> u10 = Sse2.UnpackLow(t09.AsUInt16(), t11.AsUInt16()).AsByte();
        Vector128<byte> u11 = Sse2.UnpackHigh(t09.AsUInt16(), t11.AsUInt16()).AsByte();
        Vector128<byte> u12 = Sse2.UnpackLow(t12.AsUInt16(), t14.AsUInt16()).AsByte();
        Vector128<byte> u13 = Sse2.UnpackHigh(t12.AsUInt16(), t14.AsUInt16()).AsByte();
        Vector128<byte> u14 = Sse2.UnpackLow(t13.AsUInt16(), t15.AsUInt16()).AsByte();
        Vector128<byte> u15 = Sse2.UnpackHigh(t13.AsUInt16(), t15.AsUInt16()).AsByte();

        // Stage 3: interleave 32-bit dwords (64-bit halves)
        Vector128<byte> v00 = Sse2.UnpackLow(u00.AsUInt32(), u04.AsUInt32()).AsByte();
        Vector128<byte> v01 = Sse2.UnpackHigh(u00.AsUInt32(), u04.AsUInt32()).AsByte();
        Vector128<byte> v02 = Sse2.UnpackLow(u01.AsUInt32(), u05.AsUInt32()).AsByte();
        Vector128<byte> v03 = Sse2.UnpackHigh(u01.AsUInt32(), u05.AsUInt32()).AsByte();
        Vector128<byte> v04 = Sse2.UnpackLow(u02.AsUInt32(), u06.AsUInt32()).AsByte();
        Vector128<byte> v05 = Sse2.UnpackHigh(u02.AsUInt32(), u06.AsUInt32()).AsByte();
        Vector128<byte> v06 = Sse2.UnpackLow(u03.AsUInt32(), u07.AsUInt32()).AsByte();
        Vector128<byte> v07 = Sse2.UnpackHigh(u03.AsUInt32(), u07.AsUInt32()).AsByte();
        Vector128<byte> v08 = Sse2.UnpackLow(u08.AsUInt32(), u12.AsUInt32()).AsByte();
        Vector128<byte> v09 = Sse2.UnpackHigh(u08.AsUInt32(), u12.AsUInt32()).AsByte();
        Vector128<byte> v10 = Sse2.UnpackLow(u09.AsUInt32(), u13.AsUInt32()).AsByte();
        Vector128<byte> v11 = Sse2.UnpackHigh(u09.AsUInt32(), u13.AsUInt32()).AsByte();
        Vector128<byte> v12 = Sse2.UnpackLow(u10.AsUInt32(), u14.AsUInt32()).AsByte();
        Vector128<byte> v13 = Sse2.UnpackHigh(u10.AsUInt32(), u14.AsUInt32()).AsByte();
        Vector128<byte> v14 = Sse2.UnpackLow(u11.AsUInt32(), u15.AsUInt32()).AsByte();
        Vector128<byte> v15 = Sse2.UnpackHigh(u11.AsUInt32(), u15.AsUInt32()).AsByte();

        // Stage 4: interleave 64-bit qwords and store 16 contiguous rows
        Sse2.UnpackLow(v00.AsUInt64(), v08.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(0 * dstStride));
        Sse2.UnpackHigh(v00.AsUInt64(), v08.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(1 * dstStride));
        Sse2.UnpackLow(v01.AsUInt64(), v09.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(2 * dstStride));
        Sse2.UnpackHigh(v01.AsUInt64(), v09.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(3 * dstStride));
        Sse2.UnpackLow(v02.AsUInt64(), v10.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(4 * dstStride));
        Sse2.UnpackHigh(v02.AsUInt64(), v10.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(5 * dstStride));
        Sse2.UnpackLow(v03.AsUInt64(), v11.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(6 * dstStride));
        Sse2.UnpackHigh(v03.AsUInt64(), v11.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(7 * dstStride));
        Sse2.UnpackLow(v04.AsUInt64(), v12.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(8 * dstStride));
        Sse2.UnpackHigh(v04.AsUInt64(), v12.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(9 * dstStride));
        Sse2.UnpackLow(v05.AsUInt64(), v13.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(10 * dstStride));
        Sse2.UnpackHigh(v05.AsUInt64(), v13.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(11 * dstStride));
        Sse2.UnpackLow(v06.AsUInt64(), v14.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(12 * dstStride));
        Sse2.UnpackHigh(v06.AsUInt64(), v14.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(13 * dstStride));
        Sse2.UnpackLow(v07.AsUInt64(), v15.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(14 * dstStride));
        Sse2.UnpackHigh(v07.AsUInt64(), v15.AsUInt64()).AsByte().StoreUnsafe(ref dst, (nuint)(15 * dstStride));
    }

    /// <summary>跨平台 16 列 <see cref="Vector128{T}"/> 水平 1-byte Box 模糊核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void BoxBlurHorizontalQuad16DecalVector128(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (w <= 0)
            return;
        if (r <= 0)
        {
            src[..(w * 16)].CopyTo(dst);
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);

        Vector128<ushort> acc0 = Vector128<ushort>.Zero;
        Vector128<ushort> acc1 = Vector128<ushort>.Zero;
        int initEnd = Math.Min(w - 1, r);
        for (int k = 0; k <= initEnd; k++)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref sRef, (nuint)(k * 16));
            acc0 += Vector128.WidenLower(v);
            acc1 += Vector128.WidenUpper(v);
        }

        int leftEnd = Math.Min(w, r);
        for (int x = 0; x < leftEnd; x++)
        {
            MulHighPack16ToBytes(acc0, acc1, vHalf, vRecip).StoreUnsafe(ref dRef, (nuint)(x * 16));
            if (x + r + 1 < w)
            {
                Vector128<byte> enter = Vector128.LoadUnsafe(ref sRef, (nuint)((x + r + 1) * 16));
                acc0 += Vector128.WidenLower(enter);
                acc1 += Vector128.WidenUpper(enter);
            }
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            MulHighPack16ToBytes(acc0, acc1, vHalf, vRecip).StoreUnsafe(ref dRef, (nuint)(x * 16));
            Vector128<byte> enter = Vector128.LoadUnsafe(ref sRef, (nuint)((x + r + 1) * 16));
            Vector128<byte> leave = Vector128.LoadUnsafe(ref sRef, (nuint)((x - r) * 16));
            acc0 = acc0 + Vector128.WidenLower(enter) - Vector128.WidenLower(leave);
            acc1 = acc1 + Vector128.WidenUpper(enter) - Vector128.WidenUpper(leave);
        }

        for (int x = midEnd; x < w; x++)
        {
            MulHighPack16ToBytes(acc0, acc1, vHalf, vRecip).StoreUnsafe(ref dRef, (nuint)(x * 16));
            if (x - r >= 0)
            {
                Vector128<byte> leave = Vector128.LoadUnsafe(ref sRef, (nuint)((x - r) * 16));
                acc0 -= Vector128.WidenLower(leave);
                acc1 -= Vector128.WidenUpper(leave);
            }
        }
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 垂直 Box 模糊核心（供非 AVX2 平台、尾帶與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void BoxBlurVerticalBytesDecalVector128(
        ReadOnlySpan<byte> src, int srcStride, int srcColOff,
        Span<byte> dst, int dstStride, int dstColOff,
        int h, int colLen, int r)
    {
        if (h <= 0 || colLen <= 0)
            return;
        if (r <= 0)
        {
            for (int y = 0; y < h; y++)
                src.Slice((y * srcStride) + srcColOff, colLen).CopyTo(dst.Slice((y * dstStride) + dstColOff, colLen));
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);
        int initEnd = Math.Min(h - 1, r);
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);

        int x = 0;
        for (; x + 16 <= colLen; x += 16)
        {
            Vector128<ushort> acc0 = Vector128<ushort>.Zero;
            Vector128<ushort> acc1 = Vector128<ushort>.Zero;
            for (int k = 0; k <= initEnd; k++)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref sRef, (nuint)((k * srcStride) + srcColOff + x));
                acc0 += Vector128.WidenLower(v);
                acc1 += Vector128.WidenUpper(v);
            }

            for (int y = 0; y < h; y++)
            {
                MulHighPack16ToBytes(acc0, acc1, vHalf, vRecip).StoreUnsafe(ref dRef, (nuint)((y * dstStride) + dstColOff + x));
                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    Vector128<byte> enter = Vector128.LoadUnsafe(ref sRef, (nuint)((ey * srcStride) + srcColOff + x));
                    acc0 += Vector128.WidenLower(enter);
                    acc1 += Vector128.WidenUpper(enter);
                }
                if (ly >= 0)
                {
                    Vector128<byte> leave = Vector128.LoadUnsafe(ref sRef, (nuint)((ly * srcStride) + srcColOff + x));
                    acc0 -= Vector128.WidenLower(leave);
                    acc1 -= Vector128.WidenUpper(leave);
                }
            }
        }

        if (x < colLen)
        {
            int rem = colLen - x;
            Span<ushort> accArr = stackalloc ushort[rem];
            accArr.Clear();
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = (k * srcStride) + srcColOff + x;
                for (int i = 0; i < rem; i++) accArr[i] += Unsafe.Add(ref sRef, kOff + i);
            }
            for (int y = 0; y < h; y++)
            {
                int dstOff = (y * dstStride) + dstColOff + x;
                for (int i = 0; i < rem; i++)
                    Unsafe.Add(ref dRef, dstOff + i) = (byte)(((accArr[i] + half) * recip) >> 16);
                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = (ey * srcStride) + srcColOff + x;
                    for (int i = 0; i < rem; i++) accArr[i] += Unsafe.Add(ref sRef, enterOff + i);
                }
                if (ly >= 0)
                {
                    int leaveOff = (ly * srcStride) + srcColOff + x;
                    for (int i = 0; i < rem; i++) accArr[i] -= Unsafe.Add(ref sRef, leaveOff + i);
                }
            }
        }
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 垂直 Box 模糊＋陰影合成核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool BoxBlurVerticalBytesDecalAndCompositeVector128(
        ReadOnlySpan<byte> src, int srcStride, byte[] sPixels, byte[] dstPixels, int imgW, int colStart,
        int h, int colLen, int r, Color shadowColor, bool shadowOnly)
    {
        if (h <= 0 || colLen <= 0)
            return false;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(colLen, 64);

        Span<byte> shRow = stackalloc byte[64];
        bool hasAnyNonOpaqueAlpha = false;
        int colorA = shadowColor.A;
        bool scaleShadowA = colorA < 255;

        if (r <= 0)
        {
            for (int y = 0; y < h; y++)
            {
                int sOff = y * srcStride;
                for (int x = 0; x < colLen; x++)
                {
                    byte a = src[sOff + x];
                    shRow[x] = scaleShadowA ? (byte)((((a * colorA) + 128) * 257) >> 16) : a;
                }
                if (CompositeShadowBandRow(sPixels, dstPixels, imgW, colStart, y, colLen, shRow, shadowColor, shadowOnly))
                    hasAnyNonOpaqueAlpha = true;
            }
            return hasAnyNonOpaqueAlpha;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        int initEnd = Math.Min(h - 1, r);

        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);
        Vector128<ushort> vColorA = Vector128.Create((ushort)colorA);
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Vector128<ushort> v257 = Vector128.Create((ushort)257);

        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte shRef = ref MemoryMarshal.GetReference(shRow);

        int simdCols = colLen & ~15;
        int remCols = colLen - simdCols;
        Span<Vector128<ushort>> accLo = stackalloc Vector128<ushort>[4];
        Span<Vector128<ushort>> accHi = stackalloc Vector128<ushort>[4];
        int chunks = simdCols >> 4;
        for (int c = 0; c < chunks; c++)
        {
            accLo[c] = Vector128<ushort>.Zero;
            accHi[c] = Vector128<ushort>.Zero;
        }
        Span<ushort> accRem = stackalloc ushort[16];
        accRem.Clear();

        for (int k = 0; k <= initEnd; k++)
        {
            int kOff = k * srcStride;
            for (int c = 0; c < chunks; c++)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref sRef, (nuint)(kOff + (c << 4)));
                accLo[c] += Vector128.WidenLower(v);
                accHi[c] += Vector128.WidenUpper(v);
            }
            for (int i = 0; i < remCols; i++)
                accRem[i] += Unsafe.Add(ref sRef, kOff + simdCols + i);
        }

        for (int y = 0; y < h; y++)
        {
            for (int c = 0; c < chunks; c++)
            {
                Vector128<ushort> q0 = MulHighU16(accLo[c] + vHalf, vRecip);
                Vector128<ushort> q1 = MulHighU16(accHi[c] + vHalf, vRecip);
                if (scaleShadowA)
                {
                    q0 = MulHighU16((q0 * vColorA) + v128, v257);
                    q1 = MulHighU16((q1 * vColorA) + v128, v257);
                }
                PackU16PairToBytes(q0, q1).StoreUnsafe(ref shRef, (nuint)(c << 4));
            }
            for (int i = 0; i < remCols; i++)
            {
                int a = ((accRem[i] + half) * recip) >> 16;
                shRow[simdCols + i] = scaleShadowA ? (byte)((((a * colorA) + 128) * 257) >> 16) : (byte)a;
            }

            int ey = y + r + 1;
            int ly = y - r;
            if (ey < h)
            {
                int enterOff = ey * srcStride;
                for (int c = 0; c < chunks; c++)
                {
                    Vector128<byte> enter = Vector128.LoadUnsafe(ref sRef, (nuint)(enterOff + (c << 4)));
                    accLo[c] += Vector128.WidenLower(enter);
                    accHi[c] += Vector128.WidenUpper(enter);
                }
                for (int i = 0; i < remCols; i++)
                    accRem[i] += Unsafe.Add(ref sRef, enterOff + simdCols + i);
            }
            if (ly >= 0)
            {
                int leaveOff = ly * srcStride;
                for (int c = 0; c < chunks; c++)
                {
                    Vector128<byte> leave = Vector128.LoadUnsafe(ref sRef, (nuint)(leaveOff + (c << 4)));
                    accLo[c] -= Vector128.WidenLower(leave);
                    accHi[c] -= Vector128.WidenUpper(leave);
                }
                for (int i = 0; i < remCols; i++)
                    accRem[i] -= Unsafe.Add(ref sRef, leaveOff + simdCols + i);
            }

            if (CompositeShadowBandRow(sPixels, dstPixels, imgW, colStart, y, colLen, shRow, shadowColor, shadowOnly))
                hasAnyNonOpaqueAlpha = true;
        }
        return hasAnyNonOpaqueAlpha;
    }
}
