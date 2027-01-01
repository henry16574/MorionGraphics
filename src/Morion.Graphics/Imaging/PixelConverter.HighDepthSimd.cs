using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    private static Vector128<byte> Rgb24ToRgbaMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 2, 0, 3, 4, 5, 0, 6, 7, 8, 0, 9, 10, 11, 0); }
    private static Vector128<byte> Rgb24ToBgraMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 1, 0, 0, 5, 4, 3, 0, 8, 7, 6, 0, 11, 10, 9, 0); }
    private static Vector128<byte> RgbaToRgb24MaskSsse3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80); }
    private static Vector128<byte> BgraToRgb24MaskSsse3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80); }
    private static Vector128<byte> RgbaToRgb24Mask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0, 0, 0, 0); }
    private static Vector128<byte> BgraToRgb24Mask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0, 0, 0, 0); }
    private static Vector128<int> SwapRbIndexMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(2, 1, 0, 3); }

    internal static void ConvertRgb888To8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool dstIsBgra)
    {
        if (w <= 0 || h <= 0) return;
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 3 && dStride == w * 4 && (long)w * h * 4 <= int.MaxValue) { UnpackRgb888To8888Pixels(ref sBase, ref dBase, w * h, dstIsBgra); return; }
        for (int y = 0; y < h; y++) UnpackRgb888To8888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, dstIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UnpackRgb888To8888Pixels(ref byte src, ref byte dst, int count, bool dstIsBgra)
    {
        if (count <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count >= 6)
        {
            Vector128<byte> mask = dstIsBgra ? Rgb24ToBgraMask : Rgb24ToRgbaMask;
            Vector128<byte> aOr = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= count - 6; i += 4)
            {
                Vector128<byte> v = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, (nuint)((nint)i * 3)), mask) | aOr;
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
        if (w <= 0 || h <= 0) return;
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 4 && dStride == w * 3 && (long)w * h * 4 <= int.MaxValue) { Pack8888ToRgb888Pixels(ref sBase, ref dBase, w * h, srcIsBgra); return; }
        for (int y = 0; y < h; y++) Pack8888ToRgb888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, srcIsBgra);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Pack8888ToRgb888Pixels(ref byte src, ref byte dst, int count, bool srcIsBgra)
    {
        if (count <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Ssse3.IsSupported && count >= 4)
        {
            Vector128<byte> mask = srcIsBgra ? BgraToRgb24MaskSsse3 : RgbaToRgb24MaskSsse3;
            nuint sOff = 0, dOff = 0;

            // Process 16 pixels (64 B src -> 48 B dst) as 3 full non-overlapping 16-byte stores
            // (eliminates vpextrd/vmovq split stores and store-forwarding stalls; safe even when src == dst).
            for (; i <= count - 16; i += 16, sOff += 64, dOff += 48)
            {
                Vector128<byte> v0 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, sOff), mask);
                Vector128<byte> v1 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, sOff + 16), mask);
                Vector128<byte> v2 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, sOff + 32), mask);
                Vector128<byte> v3 = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, sOff + 48), mask);

                Vector128<byte> out0 = Sse2.Or(v0, Sse2.ShiftLeftLogical128BitLane(v1, 12));
                Vector128<byte> out1 = Sse2.Or(Sse2.ShiftRightLogical128BitLane(v1, 4), Sse2.ShiftLeftLogical128BitLane(v2, 8));
                Vector128<byte> out2 = Sse2.Or(Sse2.ShiftRightLogical128BitLane(v2, 8), Sse2.ShiftLeftLogical128BitLane(v3, 4));

                out0.StoreUnsafe(ref dst, dOff);
                out1.StoreUnsafe(ref dst, dOff + 16);
                out2.StoreUnsafe(ref dst, dOff + 32);
            }

            for (; i <= count - 4; i += 4, sOff += 16, dOff += 12)
            {
                Vector128<byte> v = Ssse3.Shuffle(Vector128.LoadUnsafe(ref src, sOff), mask);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff), v.AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, dOff + 8), v.AsUInt32().GetElement(2));
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count >= 4)
        {
            Vector128<byte> mask = srcIsBgra ? BgraToRgb24Mask : RgbaToRgb24Mask;
            nuint sOff = 0, dOff = 0;
            for (; i <= count - 4; i += 4, sOff += 16, dOff += 12)
            {
                Vector128<byte> v = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, sOff), mask);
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
        if (w <= 0 || h <= 0) return;
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        int sb = toRgba16 ? 6 : 8, db = toRgba16 ? 8 : 6;
        if (sStride == w * sb && dStride == w * db && (long)w * h * 8 <= int.MaxValue) { TransferRgb161616Pixels(ref sBase, ref dBase, w * h, toRgba16); return; }
        for (int y = 0; y < h; y++) TransferRgb161616Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, toRgba16);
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
        if (w <= 0 || h <= 0) return;
        ref byte sBase = ref MemoryMarshal.GetReference(src), dBase = ref MemoryMarshal.GetReference(dst);
        int sb = to8888 ? 16 : 4, db = to8888 ? 4 : 16;
        if (sStride == w * sb && dStride == w * db && (long)w * h * 16 <= int.MaxValue) { TransferF32And8888Pixels(ref sBase, ref dBase, w * h, to8888, bgra, forceOpaque); return; }
        for (int y = 0; y < h; y++) TransferF32And8888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, to8888, bgra, forceOpaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void TransferF32And8888Pixels(ref byte src, ref byte dst, int count, bool to8888, bool bgra, bool forceOpaque)
    {
        if (count <= 0)
            return;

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
        else if (BitConverter.IsLittleEndian && to8888 && Vector128.IsHardwareAccelerated)
        {
            Vector128<float> s255 = Vector128.Create(255f), z = Vector128<float>.Zero;
            Vector128<byte> aOr = Vector128.Create(0xFF000000u).AsByte();
            Vector128<int> rbSwap = SwapRbIndexMask;
            for (; i < count; i++)
            {
                Vector128<float> f = Vector128.LoadUnsafe(ref src, (nuint)((nint)i << 4)).AsSingle() * s255;
                // Using GreaterThanOrEqual ensures NaN, -Inf, and negative values map cleanly to 0f.
                f = Vector128.ConditionalSelect(Vector128.GreaterThanOrEqual(f, z), Vector128.Min(f, s255), z);
                if (bgra) f = Vector128.ShuffleNative(f, rbSwap);
                Vector128<uint> iv = Vector128.ConvertToInt32(Vector128.Round(f)).AsUInt32();
                Vector128<ushort> u16 = Vector128.Narrow(iv, iv);
                Vector128<byte> b8 = Vector128.Narrow(u16, u16);
                if (forceOpaque) b8 |= aOr;
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, (nuint)((nint)i << 2)), b8.AsUInt32().ToScalar());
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
        else if (BitConverter.IsLittleEndian && !to8888 && Vector128.IsHardwareAccelerated)
        {
            Vector128<float> div255 = Vector128.Create(255f);
            Vector128<float> oneA = Vector128.Create(0f, 0f, 0f, 1f);
            Vector128<int> alphaMask = Vector128.Create(0, 0, 0, -1);
            Vector128<int> rbSwap = SwapRbIndexMask;
            for (; i < count; i++)
            {
                Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref src, (nuint)((nint)i << 2)))).AsByte();
                Vector128<float> f = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(b4)).AsInt32()) / div255;
                if (bgra) f = Vector128.ShuffleNative(f, rbSwap);
                if (forceOpaque) f = Vector128.ConditionalSelect(alphaMask.AsSingle(), oneA, f);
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
