using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    internal static void CopyOrForceOpaqueContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        if (w <= 0 || h <= 0)
            return;

        int minRow = w * 4;
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (srcRowBytes == minRow && dstRowBytes == minRow && (long)w * h * 4 <= int.MaxValue)
        {
            if (!forceOpaque)
            {
                src[..(minRow * h)].CopyTo(dst);
                return;
            }
            ForceOpaquePixels32(ref sBase, ref dBase, w * h);
            return;
        }

        if (!forceOpaque)
        {
            for (int y = 0; y < h; y++)
                src.Slice(y * srcRowBytes, minRow).CopyTo(dst.Slice(y * dstRowBytes, minRow));
            return;
        }

        for (int y = 0; y < h; y++)
            ForceOpaquePixels32(ref Unsafe.Add(ref sBase, (nint)y * srcRowBytes), ref Unsafe.Add(ref dBase, (nint)y * dstRowBytes), w);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ForceOpaquePixels32(ref byte src, ref byte dst, int pixelCount)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Avx512F.IsSupported && pixelCount >= 16)
        {
            Vector512<uint> alpha512 = Vector512.Create(0xFF000000u);
            for (; i <= pixelCount - 64; i += 64)
            {
                nuint off = (nuint)((nint)i << 2);
                Vector512.BitwiseOr(Vector512.LoadUnsafe(ref src, off).AsUInt32(), alpha512).AsByte().StoreUnsafe(ref dst, off);
                Vector512.BitwiseOr(Vector512.LoadUnsafe(ref src, off + 64).AsUInt32(), alpha512).AsByte().StoreUnsafe(ref dst, off + 64);
                Vector512.BitwiseOr(Vector512.LoadUnsafe(ref src, off + 128).AsUInt32(), alpha512).AsByte().StoreUnsafe(ref dst, off + 128);
                Vector512.BitwiseOr(Vector512.LoadUnsafe(ref src, off + 192).AsUInt32(), alpha512).AsByte().StoreUnsafe(ref dst, off + 192);
            }
            for (; i <= pixelCount - 16; i += 16)
            {
                nuint off = (nuint)((nint)i << 2);
                Vector512.BitwiseOr(Vector512.LoadUnsafe(ref src, off).AsUInt32(), alpha512).AsByte().StoreUnsafe(ref dst, off);
            }
        }
        else if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            Vector256<byte> alpha256 = Vector256.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 32; i += 32)
            {
                nuint off = (nuint)((nint)i << 2);
                Avx2.Or(Vector256.LoadUnsafe(ref src, off), alpha256).StoreUnsafe(ref dst, off);
                Avx2.Or(Vector256.LoadUnsafe(ref src, off + 32), alpha256).StoreUnsafe(ref dst, off + 32);
                Avx2.Or(Vector256.LoadUnsafe(ref src, off + 64), alpha256).StoreUnsafe(ref dst, off + 64);
                Avx2.Or(Vector256.LoadUnsafe(ref src, off + 96), alpha256).StoreUnsafe(ref dst, off + 96);
            }
            for (; i <= pixelCount - 8; i += 8)
            {
                nuint off = (nuint)((nint)i << 2);
                Avx2.Or(Vector256.LoadUnsafe(ref src, off), alpha256).StoreUnsafe(ref dst, off);
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            Vector128<byte> alpha128 = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 4; i += 4)
            {
                nuint off = (nuint)((nint)i << 2);
                (Vector128.LoadUnsafe(ref src, off) | alpha128).StoreUnsafe(ref dst, off);
            }
        }

        for (; i < pixelCount; i++)
        {
            nuint off = (nuint)((nint)i << 2);
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref dst, off), Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref src, off)) | 0xFF000000u);
        }
    }

    internal static void ConvertRgba16To8888ContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride, bool dstIsBgra, bool forceOpaque)
    {
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        if (sStride == w * 8 && dStride == w * 4 && (long)w * h * 8 <= int.MaxValue)
        {
            PackRgba16To8888Pixels(ref sBase, ref dBase, w * h, dstIsBgra, forceOpaque);
            return;
        }
        for (int y = 0; y < h; y++)
            PackRgba16To8888Pixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w, dstIsBgra, forceOpaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void PackRgba16To8888Pixels(ref byte src, ref byte dst, int pixelCount, bool dstIsBgra, bool forceOpaque)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
        {
            // 對所有 v in 0..65535，(((uint)v + 128u) * 65281u) >> 24 與 (v + 128) / 257 100% 位元精確相等 (257 * 65281 = 2^24 + 1)
            Vector256<uint> v128 = Vector256.Create(128u);
            Vector256<uint> v65281 = Vector256.Create(65281u);
            Vector256<byte> shuf = RgbaBgraShuffleMask256;
            Vector256<byte> alphaOr = Vector256.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 8; i += 8)
            {
                nuint sOff = (nuint)((nint)i << 3);
                nuint dOff = (nuint)((nint)i << 2);
                Vector256<uint> c0 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref src, sOff).AsUInt16()).AsUInt32(), v128), v65281), 24);
                Vector256<uint> c1 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref src, sOff + 16).AsUInt16()).AsUInt32(), v128), v65281), 24);
                Vector256<uint> c2 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref src, sOff + 32).AsUInt16()).AsUInt32(), v128), v65281), 24);
                Vector256<uint> c3 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref src, sOff + 48).AsUInt16()).AsUInt32(), v128), v65281), 24);

                Vector256<ushort> u01 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(c0.AsInt32(), c1.AsInt32()).AsUInt64(), 0b11_01_10_00).AsUInt16();
                Vector256<ushort> u23 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(c2.AsInt32(), c3.AsInt32()).AsUInt64(), 0b11_01_10_00).AsUInt16();
                Vector256<byte> b8 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u01.AsInt16(), u23.AsInt16()).AsUInt64(), 0b11_01_10_00).AsByte();
                if (dstIsBgra) b8 = Avx2.Shuffle(b8, shuf);
                if (forceOpaque) b8 = Avx2.Or(b8, alphaOr);
                b8.StoreUnsafe(ref dst, dOff);
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            Vector128<uint> v128 = Vector128.Create(128u);
            Vector128<uint> v65281 = Vector128.Create(65281u);
            Vector128<byte> shuf = RgbaBgraShuffleMask128;
            Vector128<byte> alphaOr = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= pixelCount - 4; i += 4)
            {
                nuint sOff = (nuint)((nint)i << 3);
                nuint dOff = (nuint)((nint)i << 2);
                Vector128<ushort> p01 = Vector128.LoadUnsafe(ref src, sOff).AsUInt16();
                Vector128<ushort> p23 = Vector128.LoadUnsafe(ref src, sOff + 16).AsUInt16();
                Vector128<uint> c0 = Vector128.ShiftRightLogical((Vector128.WidenLower(p01) + v128) * v65281, 24);
                Vector128<uint> c1 = Vector128.ShiftRightLogical((Vector128.WidenUpper(p01) + v128) * v65281, 24);
                Vector128<uint> c2 = Vector128.ShiftRightLogical((Vector128.WidenLower(p23) + v128) * v65281, 24);
                Vector128<uint> c3 = Vector128.ShiftRightLogical((Vector128.WidenUpper(p23) + v128) * v65281, 24);

                Vector128<byte> b8 = Vector128.Narrow(Vector128.Narrow(c0, c1), Vector128.Narrow(c2, c3));
                if (dstIsBgra) b8 = (Ssse3.IsSupported || !Sse2.IsSupported) ? Vector128.ShuffleNative(b8, shuf) : ((b8.AsUInt32() & Vector128.Create(0xFF00FF00u)) | ((b8.AsUInt32() & Vector128.Create(0x00FF0000u)) >> 16) | ((b8.AsUInt32() & Vector128.Create(0x000000FFu)) << 16)).AsByte();
                if (forceOpaque) b8 |= alphaOr;
                b8.StoreUnsafe(ref dst, dOff);
            }
        }

        int rIdx = dstIsBgra ? 2 : 0, bIdx = dstIsBgra ? 0 : 2;
        for (; i < pixelCount; i++)
        {
            nuint sOff = (nuint)((nint)i << 3);
            nuint dOff = (nuint)((nint)i << 2);
            uint r = ((uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, sOff)) + 128u) * 65281u >> 24;
            uint g = ((uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, sOff + 2)) + 128u) * 65281u >> 24;
            uint b = ((uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, sOff + 4)) + 128u) * 65281u >> 24;
            uint a = forceOpaque ? 255u : (((uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.AddByteOffset(ref src, sOff + 6)) + 128u) * 65281u >> 24);
            Unsafe.AddByteOffset(ref dst, dOff + (nuint)rIdx) = (byte)r;
            Unsafe.AddByteOffset(ref dst, dOff + 1) = (byte)g;
            Unsafe.AddByteOffset(ref dst, dOff + (nuint)bIdx) = (byte)b;
            Unsafe.AddByteOffset(ref dst, dOff + 3) = (byte)a;
        }
    }
}
