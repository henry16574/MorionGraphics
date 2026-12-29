using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Hardware;

/// <summary>
/// 跨平台 <see cref="Vector128{T}"/> 硬體回讀與 BGRA/RGBA 通道交換／預乘輔助核心（無靜態 <c>.cctor</c>）。
/// </summary>
internal static unsafe class HardwareSwizzleVector128
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ReadbackPremulRgbaRowVector128(byte* srcRowBytes, byte* dstRowBytes, int x, int width)
    {
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);
        int lim4 = width - 3;
        for (; x < lim4; x += 4)
        {
            int off = x << 2;
            Vector128<uint> v = Vector128.Load((uint*)(srcRowBytes + off));
            if (Vector128.EqualsAll(v & alphaMask, alphaMask))
            {
                v.Store((uint*)(dstRowBytes + off));
            }
            else
            {
                UnpremulRgbaScalar((uint*)(srcRowBytes + off), (uint*)(dstRowBytes + off), 4);
            }
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ReadbackPremulBgraRowVector128(byte* srcRowBytes, byte* dstRowBytes, int x, int width)
    {
        Vector128<byte> shuf = Vector128.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);
        int lim4 = width - 3;
        for (; x < lim4; x += 4)
        {
            int off = x << 2;
            Vector128<byte> v = Vector128.Load(srcRowBytes + off);
            if (Vector128.EqualsAll(v.AsUInt32() & alphaMask, alphaMask))
            {
                if (Ssse3.IsSupported)
                {
                    Ssse3.Shuffle(v, shuf).Store(dstRowBytes + off);
                }
                else
                {
                    Vector128.ShuffleNative(v, shuf).Store(dstRowBytes + off);
                }
            }
            else
            {
                UnpremulBgraToRgbaScalar((uint*)(srcRowBytes + off), (uint*)(dstRowBytes + off), 4);
            }
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ConvertStraightRgbaToPremulBgraVector128(byte[] rgba, byte[] bgra, int i, int pixels)
    {
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(rgba);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(bgra);
        Vector128<byte> swapShuf = Vector128.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector128<byte> alphaBcast = Vector128.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        Vector128<ushort> bias128 = Vector128.Create((ushort)128);
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> rgbMask = Vector128.Create(0x00FFFFFFu);
        int lim4 = pixels - 3;

        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            for (; i < lim4; i += 4)
            {
                int off = i << 2;
                Vector128<byte> v = Ssse3.Shuffle(Vector128.LoadUnsafe(ref srcRef, (nuint)off), swapShuf);
                Vector128<byte> a = Ssse3.Shuffle(v, alphaBcast);
                Vector128<ushort> lo = Sse2.MultiplyLow(Sse2.UnpackLow(v, zero).AsUInt16(), Sse2.UnpackLow(a, zero).AsUInt16());
                lo = Sse2.Add(lo, bias128);
                lo = Sse2.ShiftRightLogical(Sse2.Add(lo, Sse2.ShiftRightLogical(lo, 8)), 8);
                Vector128<ushort> hi = Sse2.MultiplyLow(Sse2.UnpackHigh(v, zero).AsUInt16(), Sse2.UnpackHigh(a, zero).AsUInt16());
                hi = Sse2.Add(hi, bias128);
                hi = Sse2.ShiftRightLogical(Sse2.Add(hi, Sse2.ShiftRightLogical(hi, 8)), 8);
                Vector128<uint> packed = Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).AsUInt32();
                Sse2.Or(Sse2.And(packed, rgbMask), Sse2.And(v.AsUInt32(), alphaMask)).AsByte().StoreUnsafe(ref dstRef, (nuint)off);
            }
            return i;
        }

        for (; i < lim4; i += 4)
        {
            int off = i << 2;
            Vector128<byte> v = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref srcRef, (nuint)off), swapShuf);
            Vector128<byte> a = Vector128.ShuffleNative(v, alphaBcast);
            Vector128<ushort> lo = (Vector128.WidenLower(v) * Vector128.WidenLower(a)) + bias128;
            lo = (lo + Vector128.ShiftRightLogical(lo, 8)) >> 8;
            Vector128<ushort> hi = (Vector128.WidenUpper(v) * Vector128.WidenUpper(a)) + bias128;
            hi = (hi + Vector128.ShiftRightLogical(hi, 8)) >> 8;
            Vector128<uint> packed = Vector128.Narrow(lo, hi).AsUInt32();
            ((packed & rgbMask) | (v.AsUInt32() & alphaMask)).AsByte().StoreUnsafe(ref dstRef, (nuint)off);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int PremultiplyRgbaVector128(byte[] src, byte[] dst, int i, int pixels)
    {
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        Vector128<byte> alphaBcast = Vector128.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        Vector128<ushort> bias128 = Vector128.Create((ushort)128);
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> rgbMask = Vector128.Create(0x00FFFFFFu);
        int lim4 = pixels - 3;

        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            for (; i < lim4; i += 4)
            {
                int off = i << 2;
                Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)off);
                Vector128<byte> a = Ssse3.Shuffle(v, alphaBcast);
                Vector128<ushort> lo = Sse2.MultiplyLow(Sse2.UnpackLow(v, zero).AsUInt16(), Sse2.UnpackLow(a, zero).AsUInt16());
                lo = Sse2.Add(lo, bias128);
                lo = Sse2.ShiftRightLogical(Sse2.Add(lo, Sse2.ShiftRightLogical(lo, 8)), 8);
                Vector128<ushort> hi = Sse2.MultiplyLow(Sse2.UnpackHigh(v, zero).AsUInt16(), Sse2.UnpackHigh(a, zero).AsUInt16());
                hi = Sse2.Add(hi, bias128);
                hi = Sse2.ShiftRightLogical(Sse2.Add(hi, Sse2.ShiftRightLogical(hi, 8)), 8);
                Vector128<uint> packed = Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).AsUInt32();
                Sse2.Or(Sse2.And(packed, rgbMask), Sse2.And(v.AsUInt32(), alphaMask)).AsByte().StoreUnsafe(ref dstRef, (nuint)off);
            }
            return i;
        }

        for (; i < lim4; i += 4)
        {
            int off = i << 2;
            Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)off);
            Vector128<byte> a = Vector128.ShuffleNative(v, alphaBcast);
            Vector128<ushort> lo = (Vector128.WidenLower(v) * Vector128.WidenLower(a)) + bias128;
            lo = (lo + Vector128.ShiftRightLogical(lo, 8)) >> 8;
            Vector128<ushort> hi = (Vector128.WidenUpper(v) * Vector128.WidenUpper(a)) + bias128;
            hi = (hi + Vector128.ShiftRightLogical(hi, 8)) >> 8;
            Vector128<uint> packed = Vector128.Narrow(lo, hi).AsUInt32();
            ((packed & rgbMask) | (v.AsUInt32() & alphaMask)).AsByte().StoreUnsafe(ref dstRef, (nuint)off);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpremulRgbaScalar(uint* srcRow, uint* dstRow, int count)
    {
        for (int i = 0; i < count; i++)
        {
            uint px = srcRow[i];
            uint a = px >> 24;
            if (a == 255u)
            {
                dstRow[i] = px;
            }
            else if (a == 0u)
            {
                dstRow[i] = 0u;
            }
            else
            {
                uint r = px & 0xFFu;
                uint g = (px >> 8) & 0xFFu;
                uint b = (px >> 16) & 0xFFu;
                uint halfA = a >> 1;
                uint ur = Math.Min(255u, ((r * 255u) + halfA) / a);
                uint ug = Math.Min(255u, ((g * 255u) + halfA) / a);
                uint ub = Math.Min(255u, ((b * 255u) + halfA) / a);
                dstRow[i] = ur | (ug << 8) | (ub << 16) | (a << 24);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpremulBgraToRgbaScalar(uint* srcRow, uint* dstRow, int count)
    {
        for (int i = 0; i < count; i++)
        {
            uint px = srcRow[i];
            uint a = px >> 24;
            if (a == 255u)
            {
                dstRow[i] = (px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16);
            }
            else if (a == 0u)
            {
                dstRow[i] = 0u;
            }
            else
            {
                uint b = px & 0xFFu;
                uint g = (px >> 8) & 0xFFu;
                uint r = (px >> 16) & 0xFFu;
                uint halfA = a >> 1;
                uint ur = Math.Min(255u, ((r * 255u) + halfA) / a);
                uint ug = Math.Min(255u, ((g * 255u) + halfA) / a);
                uint ub = Math.Min(255u, ((b * 255u) + halfA) / a);
                dstRow[i] = ur | (ug << 8) | (ub << 16) | (a << 24);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ConvertStraightRgbaToPremulBgraScalar(byte[] rgba, byte[] bgra, int start, int end)
    {
        for (int i = start; i < end; i += 4)
        {
            byte a = rgba[i + 3];
            if (a == 255)
            {
                bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = 255;
            }
            else if (a > 0)
            {
                bgra[i] = (byte)(((rgba[i + 2] * a) + 127) / 255);
                bgra[i + 1] = (byte)(((rgba[i + 1] * a) + 127) / 255);
                bgra[i + 2] = (byte)(((rgba[i] * a) + 127) / 255);
                bgra[i + 3] = a;
            }
            else
            {
                bgra[i] = 0; bgra[i + 1] = 0; bgra[i + 2] = 0; bgra[i + 3] = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PremultiplyRgbaScalar(byte[] src, byte[] dst, int start, int end)
    {
        for (int i = start; i < end; i += 4)
        {
            byte a = src[i + 3];
            if (a == 255)
            {
                dst[i] = src[i]; dst[i + 1] = src[i + 1]; dst[i + 2] = src[i + 2]; dst[i + 3] = 255;
            }
            else if (a > 0)
            {
                dst[i] = (byte)(((src[i] * a) + 127) / 255);
                dst[i + 1] = (byte)(((src[i + 1] * a) + 127) / 255);
                dst[i + 2] = (byte)(((src[i + 2] * a) + 127) / 255);
                dst[i + 3] = a;
            }
            else
            {
                dst[i] = 0; dst[i + 1] = 0; dst[i + 2] = 0; dst[i + 3] = 0;
            }
        }
    }

    // Internal test / benchmark entry points (zero-overhead forwarding).
    internal static void ReadbackPremulRgbaRowsVector128ForTest(byte[] src, byte[] dst, int width, int height, int pitch)
    {
        if (width <= 0 || height <= 0)
            return;
        fixed (byte* sBase = src)
        fixed (byte* dBase = dst)
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                byte* sRow = sBase + (y * pitch);
                byte* dRow = dBase + (y * rowBytes);
                int x = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 4
                    ? ReadbackPremulRgbaRowVector128(sRow, dRow, 0, width)
                    : 0;
                if (x < width)
                    UnpremulRgbaScalar((uint*)(sRow + (x << 2)), (uint*)(dRow + (x << 2)), width - x);
            }
        }
    }

    internal static void ReadbackPremulBgraRowsVector128ForTest(byte[] src, byte[] dst, int width, int height, int pitch)
    {
        if (width <= 0 || height <= 0)
            return;
        fixed (byte* sBase = src)
        fixed (byte* dBase = dst)
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                byte* sRow = sBase + (y * pitch);
                byte* dRow = dBase + (y * rowBytes);
                int x = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 4
                    ? ReadbackPremulBgraRowVector128(sRow, dRow, 0, width)
                    : 0;
                if (x < width)
                    UnpremulBgraToRgbaScalar((uint*)(sRow + (x << 2)), (uint*)(dRow + (x << 2)), width - x);
            }
        }
    }

    internal static void ConvertStraightRgbaToPremulBgraVector128ForTest(byte[] rgba, byte[] bgra, int pixels)
    {
        if (pixels <= 0)
            return;
        int i = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixels >= 4
            ? ConvertStraightRgbaToPremulBgraVector128(rgba, bgra, 0, pixels)
            : 0;
        if (i < pixels)
            ConvertStraightRgbaToPremulBgraScalar(rgba, bgra, i << 2, pixels << 2);
    }

    internal static void PremultiplyRgbaVector128ForTest(byte[] src, byte[] dst, int pixels)
    {
        if (pixels <= 0)
            return;
        int i = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixels >= 4
            ? PremultiplyRgbaVector128(src, dst, 0, pixels)
            : 0;
        if (i < pixels)
            PremultiplyRgbaScalar(src, dst, i << 2, pixels << 2);
    }
}
