using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 跨平台 <see cref="Vector128{T}"/> 色彩轉換核心（x86-64-v2 / SSE2-only / ARM64 / WASM SIMD128，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1ColorConverter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Av1ColorLoad8BytesToInt16(byte* ptr)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int16(ptr);
        if (Sse2.IsSupported)
            return Sse2.UnpackLow(Vector128.CreateScalar(*(ulong*)ptr).AsByte(), Vector128<byte>.Zero).AsInt16();
        return Vector128.WidenLower(Vector128.CreateScalar(*(ulong*)ptr).AsByte()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Av1ColorLoad4BytesToInt16(byte* ptr)
    {
        if (Sse2.IsSupported)
            return Sse2.UnpackLow(Vector128.CreateScalar(*(uint*)ptr).AsByte(), Vector128<byte>.Zero).AsInt16();
        return Vector128.WidenLower(Vector128.CreateScalar(*(uint*)ptr).AsByte()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Av1ColorLoad4BytesToInt32(byte* ptr)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int32(ptr);
        if (Sse2.IsSupported)
        {
            Vector128<byte> z = Vector128<byte>.Zero;
            return Sse2.UnpackLow(Sse2.UnpackLow(Vector128.CreateScalar(*(uint*)ptr).AsByte(), z), z).AsInt32();
        }
        return Vector128.Create((int)ptr[0], ptr[1], ptr[2], ptr[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Av1ColorLoad4UShortsToInt32(ushort* ptr)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int32(ptr);
        if (Sse2.IsSupported)
            return Sse2.UnpackLow(Vector128.CreateScalar(*(ulong*)ptr).AsUInt16(), Vector128<ushort>.Zero).AsInt32();
        return Vector128.WidenLower(Vector128.CreateScalar(*(ulong*)ptr).AsUInt16()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Av1ColorWrite4Int(
        byte* dst, Vector128<int> yVec, Vector128<int> uVec, Vector128<int> vVec,
        Vector128<int> vYBias, Vector128<int> vYScale, Vector128<int> vUvBias,
        Vector128<int> vCrR, Vector128<int> vCbG, Vector128<int> vCrG, Vector128<int> vCbB,
        Vector128<int> vHalf, Vector128<int> vZero, Vector128<int> v255, Vector128<int> vAlpha)
    {
        Vector128<int> yVal = ((yVec - vYBias) * vYScale) + vHalf;
        Vector128<int> cb = uVec - vUvBias;
        Vector128<int> cr = vVec - vUvBias;
        Vector128<int> r = Vector128.Min(v255, Vector128.Max(vZero, (yVal + (cr * vCrR)) >> 16));
        Vector128<int> g = Vector128.Min(v255, Vector128.Max(vZero, (yVal + ((cb * vCbG) + (cr * vCrG))) >> 16));
        Vector128<int> b = Vector128.Min(v255, Vector128.Max(vZero, (yVal + (cb * vCbB)) >> 16));
        Vector128<int> packed = (r | (g << 8)) | ((b << 16) | vAlpha);
        Vector128.StoreUnsafe(packed, ref *(int*)dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Av1ColorUpsample16Chroma(
        byte* r0, byte* r1,
        Vector128<short> vw0, Vector128<short> vw1, Vector128<short> vw2, Vector128<short> vw3, Vector128<short> v8,
        out Vector128<int> o0, out Vector128<int> o1, out Vector128<int> o2, out Vector128<int> o3)
    {
        Vector128<short> c0m = Av1ColorLoad8BytesToInt16(r0 - 1);
        Vector128<short> c00 = Av1ColorLoad8BytesToInt16(r0);
        Vector128<short> c0p = Av1ColorLoad8BytesToInt16(r0 + 1);
        Vector128<short> c1m = Av1ColorLoad8BytesToInt16(r1 - 1);
        Vector128<short> c10 = Av1ColorLoad8BytesToInt16(r1);
        Vector128<short> c1p = Av1ColorLoad8BytesToInt16(r1 + 1);

        Vector128<short> even8 = ((((vw0 * c0m) + (vw1 * c00)) + ((vw2 * c1m) + (vw3 * c10))) + v8) >> 4;
        Vector128<short> odd8 = ((((vw1 * c00) + (vw0 * c0p)) + ((vw3 * c10) + (vw2 * c1p))) + v8) >> 4;

        if (Sse2.IsSupported)
        {
            Vector128<short> lo16 = Sse2.UnpackLow(even8, odd8);
            Vector128<short> hi16 = Sse2.UnpackHigh(even8, odd8);
            Vector128<short> zero = Vector128<short>.Zero;
            o0 = Sse2.UnpackLow(lo16, zero).AsInt32();
            o1 = Sse2.UnpackHigh(lo16, zero).AsInt32();
            o2 = Sse2.UnpackLow(hi16, zero).AsInt32();
            o3 = Sse2.UnpackHigh(hi16, zero).AsInt32();
        }
        else
        {
            o0 = Vector128.Create((int)even8.GetElement(0), odd8.GetElement(0), even8.GetElement(1), odd8.GetElement(1));
            o1 = Vector128.Create((int)even8.GetElement(2), odd8.GetElement(2), even8.GetElement(3), odd8.GetElement(3));
            o2 = Vector128.Create((int)even8.GetElement(4), odd8.GetElement(4), even8.GetElement(5), odd8.GetElement(5));
            o3 = Vector128.Create((int)even8.GetElement(6), odd8.GetElement(6), even8.GetElement(7), odd8.GetElement(7));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Av1ColorUpsample8Chroma(
        byte* r0, byte* r1,
        Vector128<short> vw0, Vector128<short> vw1, Vector128<short> vw2, Vector128<short> vw3, Vector128<short> v8,
        out Vector128<int> o0, out Vector128<int> o1)
    {
        Vector128<short> c0m = Av1ColorLoad4BytesToInt16(r0 - 1);
        Vector128<short> c00 = Av1ColorLoad4BytesToInt16(r0);
        Vector128<short> c0p = Av1ColorLoad4BytesToInt16(r0 + 1);
        Vector128<short> c1m = Av1ColorLoad4BytesToInt16(r1 - 1);
        Vector128<short> c10 = Av1ColorLoad4BytesToInt16(r1);
        Vector128<short> c1p = Av1ColorLoad4BytesToInt16(r1 + 1);

        Vector128<short> even8 = ((((vw0 * c0m) + (vw1 * c00)) + ((vw2 * c1m) + (vw3 * c10))) + v8) >> 4;
        Vector128<short> odd8 = ((((vw1 * c00) + (vw0 * c0p)) + ((vw3 * c10) + (vw2 * c1p))) + v8) >> 4;

        if (Sse2.IsSupported)
        {
            Vector128<short> lo16 = Sse2.UnpackLow(even8, odd8);
            Vector128<short> zero = Vector128<short>.Zero;
            o0 = Sse2.UnpackLow(lo16, zero).AsInt32();
            o1 = Sse2.UnpackHigh(lo16, zero).AsInt32();
        }
        else
        {
            o0 = Vector128.Create((int)even8.GetElement(0), odd8.GetElement(0), even8.GetElement(1), odd8.GetElement(1));
            o1 = Vector128.Create((int)even8.GetElement(2), odd8.GetElement(2), even8.GetElement(3), odd8.GetElement(3));
        }
    }

    private static int Process420RowVector128(
        int x, int w, int cropX, int maxX,
        short intW0, short intW1, short intW2, short intW3,
        byte* yRow, byte* uRow0, byte* uRow1, byte* vRow0, byte* vRow1, byte* dstRow,
        int iYBias, int iYScale, int iUvBias, int iCrToR, int iCbToG, int iCrToG, int iCbToB)
    {
        if (x + 8 > w || (cropX + x) < 2 || (((cropX + x + 7) >> 1) >= maxX))
            return x;

        Vector128<short> vw0 = Vector128.Create(intW0);
        Vector128<short> vw1 = Vector128.Create(intW1);
        Vector128<short> vw2 = Vector128.Create(intW2);
        Vector128<short> vw3 = Vector128.Create(intW3);
        Vector128<short> v8 = Vector128.Create((short)8);
        Vector128<int> vYBias = Vector128.Create(iYBias);
        Vector128<int> vYScale = Vector128.Create(iYScale);
        Vector128<int> vUvBias = Vector128.Create(iUvBias);
        Vector128<int> vCrR = Vector128.Create(iCrToR);
        Vector128<int> vCbB = Vector128.Create(iCbToB);
        Vector128<int> vCbG = Vector128.Create(iCbToG);
        Vector128<int> vCrG = Vector128.Create(iCrToG);
        Vector128<int> vHalf = Vector128.Create(32768);
        Vector128<int> v255 = Vector128.Create(255);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vAlpha = Vector128.Create(unchecked((int)0xFF000000));

        for (; x + 16 <= w && (((cropX + x + 15) >> 1) < maxX); x += 16)
        {
            int k = (cropX + x) >> 1;
            Av1ColorUpsample16Chroma(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8,
                out Vector128<int> u0, out Vector128<int> u1, out Vector128<int> u2, out Vector128<int> u3);
            Av1ColorUpsample16Chroma(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8,
                out Vector128<int> v0, out Vector128<int> v1, out Vector128<int> v2, out Vector128<int> v3);

            Av1ColorWrite4Int(dstRow + (x * 4), Av1ColorLoad4BytesToInt32(yRow + x), u0, v0, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Av1ColorWrite4Int(dstRow + ((x + 4) * 4), Av1ColorLoad4BytesToInt32(yRow + x + 4), u1, v1, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Av1ColorWrite4Int(dstRow + ((x + 8) * 4), Av1ColorLoad4BytesToInt32(yRow + x + 8), u2, v2, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Av1ColorWrite4Int(dstRow + ((x + 12) * 4), Av1ColorLoad4BytesToInt32(yRow + x + 12), u3, v3, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
        }

        if (x + 8 <= w && (((cropX + x + 7) >> 1) < maxX))
        {
            int k = (cropX + x) >> 1;
            Av1ColorUpsample8Chroma(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector128<int> u0, out Vector128<int> u1);
            Av1ColorUpsample8Chroma(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector128<int> v0, out Vector128<int> v1);

            Av1ColorWrite4Int(dstRow + (x * 4), Av1ColorLoad4BytesToInt32(yRow + x), u0, v0, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Av1ColorWrite4Int(dstRow + ((x + 4) * 4), Av1ColorLoad4BytesToInt32(yRow + x + 4), u1, v1, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            x += 8;
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Av1ColorStore16InterleavedRgbaPortable(byte* dst, Vector128<byte> r8, Vector128<byte> g8, Vector128<byte> b8, Vector128<byte> a8)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<byte> rgLo = AdvSimd.Arm64.ZipLow(r8, g8);
            Vector128<byte> baLo = AdvSimd.Arm64.ZipLow(b8, a8);
            Vector128<byte> rgHi = AdvSimd.Arm64.ZipHigh(r8, g8);
            Vector128<byte> baHi = AdvSimd.Arm64.ZipHigh(b8, a8);
            AdvSimd.Store(dst, AdvSimd.Arm64.ZipLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte());
            AdvSimd.Store(dst + 16, AdvSimd.Arm64.ZipHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte());
            AdvSimd.Store(dst + 32, AdvSimd.Arm64.ZipLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte());
            AdvSimd.Store(dst + 48, AdvSimd.Arm64.ZipHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte());
            return;
        }

        Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);
        (Vector128<ushort> rLo16, Vector128<ushort> rHi16) = Vector128.Widen(r8);
        (Vector128<ushort> gLo16, Vector128<ushort> gHi16) = Vector128.Widen(g8);
        (Vector128<ushort> bLo16, Vector128<ushort> bHi16) = Vector128.Widen(b8);

        (Vector128<uint> r0, Vector128<uint> r1) = Vector128.Widen(rLo16);
        (Vector128<uint> r2, Vector128<uint> r3) = Vector128.Widen(rHi16);
        (Vector128<uint> g0, Vector128<uint> g1) = Vector128.Widen(gLo16);
        (Vector128<uint> g2, Vector128<uint> g3) = Vector128.Widen(gHi16);
        (Vector128<uint> b0, Vector128<uint> b1) = Vector128.Widen(bLo16);
        (Vector128<uint> b2, Vector128<uint> b3) = Vector128.Widen(bHi16);

        Vector128.StoreUnsafe((r0 | (g0 << 8)) | ((b0 << 16) | vAlpha), ref *(uint*)dst);
        Vector128.StoreUnsafe((r1 | (g1 << 8)) | ((b1 << 16) | vAlpha), ref *(uint*)(dst + 16));
        Vector128.StoreUnsafe((r2 | (g2 << 8)) | ((b2 << 16) | vAlpha), ref *(uint*)(dst + 32));
        Vector128.StoreUnsafe((r3 | (g3 << 8)) | ((b3 << 16) | vAlpha), ref *(uint*)(dst + 48));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Av1ColorUpsample8ChromaU16(
        ushort* r0, ushort* r1,
        Vector128<int> vw0, Vector128<int> vw1, Vector128<int> vw2, Vector128<int> vw3, Vector128<int> v8,
        out Vector128<int> lo, out Vector128<int> hi)
    {
        Vector128<int> c0m = Av1ColorLoad4UShortsToInt32(r0 - 1);
        Vector128<int> c00 = Av1ColorLoad4UShortsToInt32(r0);
        Vector128<int> c0p = Av1ColorLoad4UShortsToInt32(r0 + 1);
        Vector128<int> c1m = Av1ColorLoad4UShortsToInt32(r1 - 1);
        Vector128<int> c10 = Av1ColorLoad4UShortsToInt32(r1);
        Vector128<int> c1p = Av1ColorLoad4UShortsToInt32(r1 + 1);

        Vector128<int> even4 = ((((vw0 * c0m) + (vw1 * c00)) + ((vw2 * c1m) + (vw3 * c10))) + v8) >> 4;
        Vector128<int> odd4 = ((((vw1 * c00) + (vw0 * c0p)) + ((vw3 * c10) + (vw2 * c1p))) + v8) >> 4;

        if (Sse2.IsSupported)
        {
            lo = Sse2.UnpackLow(even4, odd4);
            hi = Sse2.UnpackHigh(even4, odd4);
        }
        else
        {
            lo = Vector128.Create(even4.GetElement(0), odd4.GetElement(0), even4.GetElement(1), odd4.GetElement(1));
            hi = Vector128.Create(even4.GetElement(2), odd4.GetElement(2), even4.GetElement(3), odd4.GetElement(3));
        }
    }
}
