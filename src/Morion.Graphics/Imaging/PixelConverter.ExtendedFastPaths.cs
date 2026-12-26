using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    internal static void Convert8888ToRgba16ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool srcIsBgra, bool forceOpaque)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w * 8)
        {
            Unpack8888ToRgba16Pixels(ref sBase, ref dBase, w * h, srcIsBgra, forceOpaque);
            return;
        }
        for (int y = 0; y < h; y++)
            Unpack8888ToRgba16Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, srcIsBgra, forceOpaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Unpack8888ToRgba16Pixels(ref byte src, ref byte dst, int pixelCount, bool srcIsBgra, bool forceOpaque)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            Vector256<byte> shuf = RgbaBgraShuffleMask256;
            Vector256<byte> alphaOr = Vector256.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 8; i += 8)
            {
                nuint sOff = (nuint)((nint)i << 2);
                nuint dOff = (nuint)((nint)i << 3);
                Vector256<byte> v = Vector256.LoadUnsafe(ref src, sOff);
                if (srcIsBgra) v = Avx2.Shuffle(v, shuf);
                if (forceOpaque) v = Avx2.Or(v, alphaOr);

                // b * 257 == (b << 8) | b == byte self-interleave
                Vector256<byte> lo = Avx2.UnpackLow(v, v);
                Vector256<byte> hi = Avx2.UnpackHigh(v, v);
                Avx2.Permute2x128(lo, hi, 0x20).StoreUnsafe(ref dst, dOff);
                Avx2.Permute2x128(lo, hi, 0x31).StoreUnsafe(ref dst, dOff + 32);
            }
        }

        int rIdx = srcIsBgra ? 2 : 0, bIdx = srcIsBgra ? 0 : 2;
        for (; i < pixelCount; i++)
        {
            nuint sOff = (nuint)((nint)i << 2);
            nuint dOff = (nuint)((nint)i << 3);
            ushort r = (ushort)(Unsafe.AddByteOffset(ref src, sOff + (nuint)rIdx) * 257);
            ushort g = (ushort)(Unsafe.AddByteOffset(ref src, sOff + 1) * 257);
            ushort b = (ushort)(Unsafe.AddByteOffset(ref src, sOff + (nuint)bIdx) * 257);
            ushort a = forceOpaque ? (ushort)65535 : (ushort)(Unsafe.AddByteOffset(ref src, sOff + 3) * 257);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff), r);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff + 2), g);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff + 4), b);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff + 6), a);
        }
    }

    internal static void ConvertRgb565To8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool dstIsBgra)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 2 && dStride == w * 4)
        {
            UnpackRgb565To8888Pixels(ref sBase, ref dBase, w * h, dstIsBgra);
            return;
        }
        for (int y = 0; y < h; y++)
            UnpackRgb565To8888Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, dstIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnpackRgb565To8888Pixels(ref byte src, ref byte dst, int pixelCount, bool dstIsBgra)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            Vector256<uint> m5 = Vector256.Create(0x1Fu), m6 = Vector256.Create(0x3Fu);
            Vector256<uint> k527 = Vector256.Create(527u), k23 = Vector256.Create(23u);
            Vector256<uint> k259 = Vector256.Create(259u), k33 = Vector256.Create(33u);
            Vector256<uint> aMask = Vector256.Create(0xFF000000u);
            for (; i <= pixelCount - 8; i += 8)
            {
                Vector256<uint> p = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref src, (nuint)((nint)i << 1)).AsUInt16()).AsUInt32();
                Vector256<uint> r8 = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.And(Avx2.ShiftRightLogical(p, 11), m5), k527), k23), 6);
                Vector256<uint> g8 = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.And(Avx2.ShiftRightLogical(p, 5), m6), k259), k33), 6);
                Vector256<uint> b8 = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.And(p, m5), k527), k23), 6);
                Vector256<uint> c0 = dstIsBgra ? b8 : r8, c2 = dstIsBgra ? r8 : b8;
                Vector256<uint> outPx = Avx2.Or(Avx2.Or(c0, Avx2.ShiftLeftLogical(g8, 8)), Avx2.Or(Avx2.ShiftLeftLogical(c2, 16), aMask));
                outPx.AsByte().StoreUnsafe(ref dst, (nuint)((nint)i << 2));
            }
        }

        for (; i < pixelCount; i++)
        {
            uint p = Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, (nuint)((nint)i << 1)));
            uint r8 = ((((p >> 11) & 0x1Fu) * 527u) + 23u) >> 6;
            uint g8 = ((((p >> 5) & 0x3Fu) * 259u) + 33u) >> 6;
            uint b8 = (((p & 0x1Fu) * 527u) + 23u) >> 6;
            uint px = dstIsBgra ? (b8 | (g8 << 8) | (r8 << 16) | 0xFF000000u) : (r8 | (g8 << 8) | (b8 << 16) | 0xFF000000u);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, (nuint)((nint)i << 2)), px);
        }
    }

    internal static void ConvertGray8OrAlpha8To8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool isAlphaOnly)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w && dStride == w * 4)
        {
            Expand8BitSingleTo8888Pixels(ref sBase, ref dBase, w * h, isAlphaOnly);
            return;
        }
        for (int y = 0; y < h; y++)
            Expand8BitSingleTo8888Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, isAlphaOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Expand8BitSingleTo8888Pixels(ref byte src, ref byte dst, int pixelCount, bool isAlphaOnly)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            Vector256<uint> rep = Vector256.Create(0x00010101u), aOr = Vector256.Create(0xFF000000u);
            for (; i <= pixelCount - 8; i += 8)
            {
                Vector128<byte> b8 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i))).AsByte();
                Vector256<uint> u32 = Avx2.ConvertToVector256Int32(b8).AsUInt32();
                Vector256<uint> px = isAlphaOnly ? Avx2.ShiftLeftLogical(u32, 24) : Avx2.Or(Avx2.MultiplyLow(u32, rep), aOr);
                px.AsByte().StoreUnsafe(ref dst, (nuint)((nint)i << 2));
            }
        }
        for (; i < pixelCount; i++)
        {
            uint v = Unsafe.Add(ref src, i);
            uint px = isAlphaOnly ? (v << 24) : (v | (v << 8) | (v << 16) | 0xFF000000u);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, (nuint)((nint)i << 2)), px);
        }
    }

    internal static void Convert8888ToGray8OrAlpha8ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool bgra, bool alphaOnly)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w)
        {
            Pack8888ToSingle8Pixels(ref sBase, ref dBase, w * h, bgra, alphaOnly);
            return;
        }
        for (int y = 0; y < h; y++)
            Pack8888ToSingle8Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, bgra, alphaOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Pack8888ToSingle8Pixels(ref byte src, ref byte dst, int pixelCount, bool bgra, bool alphaOnly)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            Vector256<uint> m8 = Vector256.Create(0xFFu);
            Vector256<uint> wR = Vector256.Create(13933u), wG = Vector256.Create(46871u), wB = Vector256.Create(4732u), bias = Vector256.Create(32768u);
            for (; i <= pixelCount - 8; i += 8)
            {
                Vector256<uint> p = Vector256.LoadUnsafe(ref src, (nuint)((nint)i << 2)).AsUInt32();
                Vector256<uint> res;
                if (alphaOnly)
                {
                    res = Avx2.ShiftRightLogical(p, 24);
                }
                else
                {
                    Vector256<uint> c0 = Avx2.And(p, m8), g = Avx2.And(Avx2.ShiftRightLogical(p, 8), m8), c2 = Avx2.And(Avx2.ShiftRightLogical(p, 16), m8);
                    Vector256<uint> r = bgra ? c2 : c0, b = bgra ? c0 : c2;
                    res = Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(r, wR), Avx2.MultiplyLow(g, wG)), Avx2.Add(Avx2.MultiplyLow(b, wB), bias)), 16);
                }
                Vector256<ushort> u16 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(res.AsInt32(), res.AsInt32()).AsUInt64(), 0b11_01_10_00).AsUInt16();
                Vector128<byte> b8 = Sse2.PackUnsignedSaturate(u16.GetLower().AsInt16(), u16.GetLower().AsInt16());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i), b8.AsUInt64().ToScalar());
            }
        }
        int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
        for (; i < pixelCount; i++)
        {
            nuint sOff = (nuint)((nint)i << 2);
            Unsafe.Add(ref dst, i) = alphaOnly
                ? Unsafe.AddByteOffset(ref src, sOff + 3)
                : (byte)(((13933 * Unsafe.AddByteOffset(ref src, sOff + (nuint)rOff)) + (46871 * Unsafe.AddByteOffset(ref src, sOff + 1)) + (4732 * Unsafe.AddByteOffset(ref src, sOff + (nuint)bOff)) + 32768) >> 16);
        }
    }
}
