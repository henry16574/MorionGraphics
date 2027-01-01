using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    private static Vector128<byte> ByteDupLowMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7); }

    private static Vector128<byte> ByteDupHighMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15); }

    private static Vector128<byte> SingleByteBroadcastMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3); }

    private static Vector256<byte> Gray8BroadcastMask256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(
        (byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3,
        4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7); }

    internal static void Convert8888ToRgba16ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool srcIsBgra, bool forceOpaque)
    {
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w * 8 && (long)w * h * 8 <= int.MaxValue)
        {
            Unpack8888ToRgba16Pixels(ref sBase, ref dBase, w * h, srcIsBgra, forceOpaque);
            return;
        }
        for (int y = 0; y < h; y++)
            Unpack8888ToRgba16Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, srcIsBgra, forceOpaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Unpack8888ToRgba16Pixels(ref byte src, ref byte dst, int pixelCount, bool srcIsBgra, bool forceOpaque)
    {
        if (pixelCount <= 0)
            return;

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
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (Ssse3.IsSupported || !Sse2.IsSupported) && pixelCount >= 4)
        {
            Vector128<byte> shuf = RgbaBgraShuffleMask128;
            Vector128<byte> dupLo = ByteDupLowMask128;
            Vector128<byte> dupHi = ByteDupHighMask128;
            Vector128<byte> alphaOr = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 4; i += 4)
            {
                nuint sOff = (nuint)((nint)i << 2);
                nuint dOff = (nuint)((nint)i << 3);
                Vector128<byte> v = Vector128.LoadUnsafe(ref src, sOff);
                if (srcIsBgra) v = Vector128.ShuffleNative(v, shuf);
                if (forceOpaque) v |= alphaOr;

                Vector128.ShuffleNative(v, dupLo).StoreUnsafe(ref dst, dOff);
                Vector128.ShuffleNative(v, dupHi).StoreUnsafe(ref dst, dOff + 16);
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
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 2 && dStride == w * 4 && (long)w * h * 4 <= int.MaxValue)
        {
            UnpackRgb565To8888Pixels(ref sBase, ref dBase, w * h, dstIsBgra);
            return;
        }
        for (int y = 0; y < h; y++)
            UnpackRgb565To8888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, dstIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnpackRgb565To8888Pixels(ref byte src, ref byte dst, int pixelCount, bool dstIsBgra)
    {
        if (pixelCount <= 0)
            return;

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
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (Ssse3.IsSupported || !Sse2.IsSupported) && pixelCount >= 4)
        {
            Vector128<uint> m5 = Vector128.Create(0x1Fu), m6 = Vector128.Create(0x3Fu);
            Vector128<uint> k527 = Vector128.Create(527u), k23 = Vector128.Create(23u);
            Vector128<uint> k259 = Vector128.Create(259u), k33 = Vector128.Create(33u);
            Vector128<uint> aMask = Vector128.Create(0xFF000000u);
            for (; i <= pixelCount - 4; i += 4)
            {
                Vector128<ushort> s = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.AddByteOffset(ref src, (nuint)((nint)i << 1)))).AsUInt16();
                Vector128<uint> p = Vector128.WidenLower(s);
                Vector128<uint> r8 = Vector128.ShiftRightLogical(((Vector128.ShiftRightLogical(p, 11) & m5) * k527) + k23, 6);
                Vector128<uint> g8 = Vector128.ShiftRightLogical(((Vector128.ShiftRightLogical(p, 5) & m6) * k259) + k33, 6);
                Vector128<uint> b8 = Vector128.ShiftRightLogical(((p & m5) * k527) + k23, 6);
                Vector128<uint> c0 = dstIsBgra ? b8 : r8, c2 = dstIsBgra ? r8 : b8;
                (c0 | Vector128.ShiftLeft(g8, 8) | Vector128.ShiftLeft(c2, 16) | aMask).AsByte().StoreUnsafe(ref dst, (nuint)((nint)i << 2));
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
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w && dStride == w * 4 && (long)w * h * 4 <= int.MaxValue)
        {
            Expand8BitSingleTo8888Pixels(ref sBase, ref dBase, w * h, isAlphaOnly);
            return;
        }
        for (int y = 0; y < h; y++)
            Expand8BitSingleTo8888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, isAlphaOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Expand8BitSingleTo8888Pixels(ref byte src, ref byte dst, int pixelCount, bool isAlphaOnly)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            if (isAlphaOnly)
            {
                for (; i <= pixelCount - 8; i += 8)
                {
                    Vector128<byte> b8 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i))).AsByte();
                    Vector256<uint> px = Avx2.ShiftLeftLogical(Avx2.ConvertToVector256Int32(b8).AsUInt32(), 24);
                    px.AsByte().StoreUnsafe(ref dst, (nuint)((nint)i << 2));
                }
            }
            else
            {
                Vector256<byte> bcast = Gray8BroadcastMask256;
                Vector256<byte> aOr = Vector256.Create(0xFF000000u).AsByte();
                for (; i <= pixelCount - 16; i += 16)
                {
                    Vector256<byte> dup0 = Avx2.BroadcastScalarToVector256(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i))).AsUInt64()).AsByte();
                    Vector256<byte> dup1 = Avx2.BroadcastScalarToVector256(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i + 8))).AsUInt64()).AsByte();
                    nuint dOff = (nuint)((nint)i << 2);
                    Avx2.Or(Avx2.Shuffle(dup0, bcast), aOr).StoreUnsafe(ref dst, dOff);
                    Avx2.Or(Avx2.Shuffle(dup1, bcast), aOr).StoreUnsafe(ref dst, dOff + 32);
                }
                for (; i <= pixelCount - 8; i += 8)
                {
                    Vector256<byte> dup = Avx2.BroadcastScalarToVector256(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i))).AsUInt64()).AsByte();
                    Avx2.Or(Avx2.Shuffle(dup, bcast), aOr).StoreUnsafe(ref dst, (nuint)((nint)i << 2));
                }
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (Ssse3.IsSupported || !Sse2.IsSupported) && pixelCount >= 4)
        {
            Vector128<byte> bcast = SingleByteBroadcastMask128;
            Vector128<byte> aMask = Vector128.Create(0xFF000000u).AsByte();
            if (isAlphaOnly)
            {
                for (; i <= pixelCount - 4; i += 4)
                {
                    Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, i))).AsByte();
                    (Vector128.ShuffleNative(b4, bcast) & aMask).StoreUnsafe(ref dst, (nuint)((nint)i << 2));
                }
            }
            else
            {
                for (; i <= pixelCount - 4; i += 4)
                {
                    Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, i))).AsByte();
                    (Vector128.ShuffleNative(b4, bcast) | aMask).StoreUnsafe(ref dst, (nuint)((nint)i << 2));
                }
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
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w && (long)w * h * 4 <= int.MaxValue)
        {
            Pack8888ToSingle8Pixels(ref sBase, ref dBase, w * h, bgra, alphaOnly);
            return;
        }
        for (int y = 0; y < h; y++)
            Pack8888ToSingle8Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, bgra, alphaOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Pack8888ToSingle8Pixels(ref byte src, ref byte dst, int pixelCount, bool bgra, bool alphaOnly)
    {
        if (pixelCount <= 0)
            return;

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
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (Ssse3.IsSupported || !Sse2.IsSupported) && pixelCount >= 4)
        {
            Vector128<uint> m8 = Vector128.Create(0xFFu);
            Vector128<uint> wR = Vector128.Create(13933u), wG = Vector128.Create(46871u), wB = Vector128.Create(4732u), bias = Vector128.Create(32768u);
            for (; i <= pixelCount - 4; i += 4)
            {
                Vector128<uint> p = Vector128.LoadUnsafe(ref src, (nuint)((nint)i << 2)).AsUInt32();
                Vector128<uint> res;
                if (alphaOnly)
                {
                    res = Vector128.ShiftRightLogical(p, 24);
                }
                else
                {
                    Vector128<uint> c0 = p & m8, g = Vector128.ShiftRightLogical(p, 8) & m8, c2 = Vector128.ShiftRightLogical(p, 16) & m8;
                    Vector128<uint> r = bgra ? c2 : c0, b = bgra ? c0 : c2;
                    res = Vector128.ShiftRightLogical((r * wR) + (g * wG) + (b * wB) + bias, 16);
                }
                Vector128<ushort> u16 = Vector128.Narrow(res, res);
                Vector128<byte> b8 = Vector128.Narrow(u16, u16);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i), b8.AsUInt32().ToScalar());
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
