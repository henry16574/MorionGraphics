using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    private static readonly Vector128<byte> Rgb24ToRgbaMask = Vector128.Create(
        (byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80);
    private static readonly Vector128<byte> Rgb24ToBgraMask = Vector128.Create(
        (byte)2, 1, 0, 0x80, 5, 4, 3, 0x80, 8, 7, 6, 0x80, 11, 10, 9, 0x80);
    private static readonly Vector128<byte> RgbaToRgb24Mask = Vector128.Create(
        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> BgraToRgb24Mask = Vector128.Create(
        (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

    internal static void ConvertRgb888To8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool dstIsBgra)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 3 && dStride == w * 4) { UnpackRgb888To8888Pixels(ref sBase, ref dBase, w * h, dstIsBgra); return; }
        for (int y = 0; y < h; y++) UnpackRgb888To8888Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, dstIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnpackRgb888To8888Pixels(ref byte src, ref byte dst, int count, bool dstIsBgra)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Ssse3.IsSupported && count >= 6)
        {
            Vector128<byte> mask = dstIsBgra ? Rgb24ToBgraMask : Rgb24ToRgbaMask;
            Vector128<byte> aOr = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= count - 6; i += 4)
            {
                Vector128<byte> v = Sse2.Or(Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, (nuint)(i * 3)), mask), aOr);
                v.StoreUnsafe(ref dst, (nuint)((nint)i << 2));
            }
        }
        int rOff = dstIsBgra ? 2 : 0, bOff = dstIsBgra ? 0 : 2;
        for (; i < count; i++)
        {
            int s = i * 3, d = i << 2;
            Unsafe.Add(ref dst, d + rOff) = Unsafe.Add(ref src, s);
            Unsafe.Add(ref dst, d + 1) = Unsafe.Add(ref src, s + 1);
            Unsafe.Add(ref dst, d + bOff) = Unsafe.Add(ref src, s + 2);
            Unsafe.Add(ref dst, d + 3) = 255;
        }
    }

    internal static void Convert8888ToRgb888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool srcIsBgra)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w * 3) { Pack8888ToRgb888Pixels(ref sBase, ref dBase, w * h, srcIsBgra); return; }
        for (int y = 0; y < h; y++) Pack8888ToRgb888Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, srcIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Pack8888ToRgb888Pixels(ref byte src, ref byte dst, int count, bool srcIsBgra)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Ssse3.IsSupported && count >= 4)
        {
            Vector128<byte> mask = srcIsBgra ? BgraToRgb24Mask : RgbaToRgb24Mask;
            for (; i <= count - 4; i += 4)
            {
                Vector128<byte> v = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, (nuint)((nint)i << 2)), mask);
                nuint dOff = (nuint)(i * 3);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff), v.AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff + 8), v.AsUInt32().GetElement(2));
            }
        }
        int rOff = srcIsBgra ? 2 : 0, bOff = srcIsBgra ? 0 : 2;
        for (; i < count; i++)
        {
            int s = i << 2, d = i * 3;
            Unsafe.Add(ref dst, d) = Unsafe.Add(ref src, s + rOff);
            Unsafe.Add(ref dst, d + 1) = Unsafe.Add(ref src, s + 1);
            Unsafe.Add(ref dst, d + 2) = Unsafe.Add(ref src, s + bOff);
        }
    }

    internal static void ConvertRgb161616AndRgba16ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool toRgba16)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        int sb = toRgba16 ? 6 : 8, db = toRgba16 ? 8 : 6;
        if (sStride == w * sb && dStride == w * db) { TransferRgb161616Pixels(ref sBase, ref dBase, w * h, toRgba16); return; }
        for (int y = 0; y < h; y++) TransferRgb161616Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, toRgba16);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransferRgb161616Pixels(ref byte src, ref byte dst, int count, bool toRgba16)
    {
        if (toRgba16)
        {
            for (int i = 0; i < count; i++)
            {
                nuint s = (nuint)(i * 6), d = (nuint)((nint)i << 3);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d), Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref src, s)));
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d + 4), (uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, s + 4)) | 0xFFFF0000u);
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            nuint s = (nuint)((nint)i << 3), d = (nuint)(i * 6);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d), Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref src, s)));
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d + 4), Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, s + 4)));
        }
    }

    internal static void ConvertRgbaF32And8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool to8888, bool bgra, bool forceOpaque)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        int sb = to8888 ? 16 : 4, db = to8888 ? 4 : 16;
        if (sStride == w * sb && dStride == w * db) { TransferF32And8888Pixels(ref sBase, ref dBase, w * h, to8888, bgra, forceOpaque); return; }
        for (int y = 0; y < h; y++) TransferF32And8888Pixels(ref Unsafe.Add(ref sBase, y * sStride), ref Unsafe.Add(ref dBase, y * dStride), w, to8888, bgra, forceOpaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransferF32And8888Pixels(ref byte src, ref byte dst, int count, bool to8888, bool bgra, bool forceOpaque)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && to8888 && Avx2.IsSupported && count >= 2 && !bgra)
        {
            Vector256<float> s255 = Vector256.Create(255f), z = Vector256<float>.Zero;
            Vector256<byte> aOr = Vector256.Create(0xFF000000u).AsByte();
            for (; i <= count - 2; i += 2)
            {
                Vector256<float> f = Avx.Min(Avx.Max(Avx.Multiply(Vector256.LoadUnsafe(ref src, (nuint)((nint)i << 4)).AsSingle(), s255), z), s255);
                Vector256<int> iv = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(f));
                Vector256<ushort> u16 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(iv, iv).AsUInt64(), 0b11_01_10_00).AsUInt16();
                Vector128<byte> b8 = Sse2.PackUnsignedSaturate(u16.GetLower().AsInt16(), u16.GetLower().AsInt16());
                if (forceOpaque) b8 = Sse2.Or(b8, aOr.GetLower());
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, (nuint)((nint)i << 2)), b8.AsUInt64().ToScalar());
            }
        }
        else if (BitConverter.IsLittleEndian && !to8888 && Avx2.IsSupported && count >= 2 && !bgra)
        {
            Vector256<float> div255 = Vector256.Create(255f), oneA = Vector256.Create(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f);
            Vector256<float> maskRgb = Vector256.Create(1f, 1f, 1f, 0f, 1f, 1f, 1f, 0f);
            for (; i <= count - 2; i += 2)
            {
                Vector128<byte> b8 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.AddByteOffset(ref src, (nuint)((nint)i << 2)))).AsByte();
                Vector256<float> f = Avx.Divide(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(b8)), div255);
                if (forceOpaque) f = Avx.Add(Avx.Multiply(f, maskRgb), oneA);
                f.AsByte().StoreUnsafe(ref dst, (nuint)((nint)i << 4));
            }
        }
        int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
        for (; i < count; i++)
        {
            if (to8888)
            {
                nuint s = (nuint)((nint)i << 4), d = (nuint)((nint)i << 2);
                Unsafe.AddByteOffset(ref dst, d + (nuint)rOff) = ToByte(Unsafe.ReadUnaligned<float>(ref Unsafe.AddByteOffset(ref src, s)));
                Unsafe.AddByteOffset(ref dst, d + 1) = ToByte(Unsafe.ReadUnaligned<float>(ref Unsafe.AddByteOffset(ref src, s + 4)));
                Unsafe.AddByteOffset(ref dst, d + (nuint)bOff) = ToByte(Unsafe.ReadUnaligned<float>(ref Unsafe.AddByteOffset(ref src, s + 8)));
                Unsafe.AddByteOffset(ref dst, d + 3) = forceOpaque ? (byte)255 : ToByte(Unsafe.ReadUnaligned<float>(ref Unsafe.AddByteOffset(ref src, s + 12)));
            }
            else
            {
                nuint s = (nuint)((nint)i << 2), d = (nuint)((nint)i << 4);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d), Unsafe.AddByteOffset(ref src, s + (nuint)rOff) / 255f);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d + 4), Unsafe.AddByteOffset(ref src, s + 1) / 255f);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d + 8), Unsafe.AddByteOffset(ref src, s + (nuint)bOff) / 255f);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, d + 12), forceOpaque ? 1f : Unsafe.AddByteOffset(ref src, s + 3) / 255f);
            }
        }
    }
}
