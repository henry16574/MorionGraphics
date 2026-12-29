using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管零 unsafe（<c>AllowUnsafeBlocks=false</c>）高速 Zlib (RFC 1950/1951) 與硬體向量化 Adler-32。
/// </summary>
internal static partial class PngFastZlib
{
    private const uint AdlerMod = 65521u;
    private const int AdlerNMax = 5552;

    /// <summary>純量參考 Adler-32（RFC 1950），供與 SIMD 路徑進行位元級比對。</summary>
    internal static uint ComputeAdler32Scalar(ReadOnlySpan<byte> data)
    {
        uint s1 = 1u;
        uint s2 = 0u;
        int i = 0;
        int len = data.Length;

        while (i < len)
        {
            int block = Math.Min(AdlerNMax, len - i);
            int end = i + block;
            for (; i < end; i++)
            {
                s1 += data[i];
                s2 += s1;
            }
            s1 %= AdlerMod;
            s2 %= AdlerMod;
        }

        return (s2 << 16) | s1;
    }

    /// <summary>AVX2 / Vector128 向量化 Adler-32（與 RFC 1950 純量 100% 位元級一致）。</summary>
    internal static uint ComputeAdler32(ReadOnlySpan<byte> data) => UpdateAdler32(1u, data);

    /// <summary>增量式 AVX2 / Vector128 向量化 Adler-32 更新（與 RFC 1950 純量 100% 位元級一致）。</summary>
    internal static uint UpdateAdler32(uint currentAdler, ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len == 0) return currentAdler;

        uint s1 = currentAdler & 0xFFFFu;
        uint s2 = currentAdler >> 16;
        int i = 0;
        ref byte srcRef = ref MemoryMarshal.GetReference(data);

        if (Avx2.IsSupported && len >= 32)
        {
            Vector256<sbyte> weights = Vector256.Create(
                (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector256<short> ones = Vector256.Create((short)1);
            Vector256<byte> zero = Vector256<byte>.Zero;

            const int maxIters = AdlerNMax / 32; // 173
            while (len - i >= 32)
            {
                int iters = Math.Min(maxIters, (len - i) >> 5);
                Vector256<ulong> vS1 = Vector256<ulong>.Zero;
                Vector256<ulong> vS1PrevSum = Vector256<ulong>.Zero;
                Vector256<int> vWeighted = Vector256<int>.Zero;

                for (int k = 0; k < iters; k++, i += 32)
                {
                    Vector256<byte> b = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, i));
                    vS1PrevSum = Avx2.Add(vS1PrevSum, vS1);
                    vS1 = Avx2.Add(vS1, Avx2.SumAbsoluteDifferences(b, zero).AsUInt64());
                    Vector256<short> prod16 = Avx2.MultiplyAddAdjacent(b, weights);
                    vWeighted = Avx2.Add(vWeighted, Avx2.MultiplyAddAdjacent(prod16, ones));
                }

                ulong s1Delta = vS1.GetElement(0) + vS1.GetElement(1) + vS1.GetElement(2) + vS1.GetElement(3);
                ulong prevSum = vS1PrevSum.GetElement(0) + vS1PrevSum.GetElement(1) + vS1PrevSum.GetElement(2) + vS1PrevSum.GetElement(3);
                ulong wSum = (ulong)(uint)(
                    vWeighted.GetElement(0) + vWeighted.GetElement(1) + vWeighted.GetElement(2) + vWeighted.GetElement(3) +
                    vWeighted.GetElement(4) + vWeighted.GetElement(5) + vWeighted.GetElement(6) + vWeighted.GetElement(7));

                ulong s2Long = s2 + ((ulong)s1 * (ulong)(iters * 32)) + (prevSum * 32UL) + wSum;
                s1 = (uint)((s1 + s1Delta) % AdlerMod);
                s2 = (uint)(s2Long % AdlerMod);
            }
        }
        else if (Vector128.IsHardwareAccelerated && len >= 16)
        {
            (i, s1, s2) = UpdateAdler32Vector128(ref srcRef, i, len, s1, s2);
        }

        if (i < len)
        {
            while (i < len)
            {
                int block = Math.Min(AdlerNMax, len - i);
                int end = i + block;
                for (; i < end; i++)
                {
                    s1 += Unsafe.Add(ref srcRef, i);
                    s2 += s1;
                }
                s1 %= AdlerMod;
                s2 %= AdlerMod;
            }
        }

        return (s2 << 16) | s1;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static (int I, uint S1, uint S2) UpdateAdler32Vector128(
        ref byte srcRef, int i, int len, uint s1, uint s2)
    {
        const int maxIters = AdlerNMax / 16; // 347

        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            Vector128<sbyte> weights = Vector128.Create(
                (sbyte)16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector128<short> ones = Vector128.Create((short)1);
            Vector128<byte> zero = Vector128<byte>.Zero;

            while (len - i >= 16)
            {
                int iters = Math.Min(maxIters, (len - i) >> 4);
                Vector128<ulong> vS1 = Vector128<ulong>.Zero;
                Vector128<ulong> vS1PrevSum = Vector128<ulong>.Zero;
                Vector128<int> vWeighted = Vector128<int>.Zero;

                for (int k = 0; k < iters; k++, i += 16)
                {
                    Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, i));
                    vS1PrevSum = Sse2.Add(vS1PrevSum, vS1);
                    vS1 = Sse2.Add(vS1, Sse2.SumAbsoluteDifferences(b, zero).AsUInt64());
                    Vector128<short> prod16 = Ssse3.MultiplyAddAdjacent(b, weights);
                    vWeighted = Sse2.Add(vWeighted, Sse2.MultiplyAddAdjacent(prod16, ones));
                }

                ulong s1Delta = vS1.GetElement(0) + vS1.GetElement(1);
                ulong prevSum = vS1PrevSum.GetElement(0) + vS1PrevSum.GetElement(1);
                ulong wSum = (ulong)(uint)(
                    vWeighted.GetElement(0) + vWeighted.GetElement(1) + vWeighted.GetElement(2) + vWeighted.GetElement(3));
                ulong s2Long = s2 + ((ulong)s1 * (ulong)(iters * 16)) + (prevSum * 16UL) + wSum;
                s1 = (uint)((s1 + s1Delta) % AdlerMod);
                s2 = (uint)(s2Long % AdlerMod);
            }
            return (i, s1, s2);
        }

        Vector128<ushort> wLo = Vector128.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9);
        Vector128<ushort> wHi = Vector128.Create((ushort)8, 7, 6, 5, 4, 3, 2, 1);

        while (len - i >= 16)
        {
            int iters = Math.Min(maxIters, (len - i) >> 4);
            ulong s1PrevSum = 0;
            ulong s1Delta = 0;
            Vector128<uint> vWeighted = Vector128<uint>.Zero;

            for (int k = 0; k < iters; k++, i += 16)
            {
                Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, i));
                s1PrevSum += s1Delta;
                Vector128<ushort> lo = Vector128.WidenLower(b);
                Vector128<ushort> hi = Vector128.WidenUpper(b);
                Vector128<ushort> sum16 = lo + hi;
                s1Delta += (ulong)(sum16.GetElement(0) + sum16.GetElement(1) + sum16.GetElement(2) + sum16.GetElement(3) +
                                   sum16.GetElement(4) + sum16.GetElement(5) + sum16.GetElement(6) + sum16.GetElement(7));

                Vector128<ushort> prod = (lo * wLo) + (hi * wHi);
                vWeighted += Vector128.WidenLower(prod) + Vector128.WidenUpper(prod);
            }

            ulong wSum = (ulong)vWeighted.GetElement(0) + vWeighted.GetElement(1) + vWeighted.GetElement(2) + vWeighted.GetElement(3);
            ulong s2Long = s2 + ((ulong)s1 * (ulong)(iters * 16)) + (s1PrevSum * 16UL) + wSum;
            s1 = (uint)((s1 + s1Delta) % AdlerMod);
            s2 = (uint)(s2Long % AdlerMod);
        }
        return (i, s1, s2);
    }

    internal static uint UpdateAdler32Vector128ForTest(uint currentAdler, ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len == 0) return currentAdler;
        uint s1 = currentAdler & 0xFFFFu;
        uint s2 = currentAdler >> 16;
        int i = 0;
        ref byte srcRef = ref MemoryMarshal.GetReference(data);
        if (Vector128.IsHardwareAccelerated && len >= 16)
            (i, s1, s2) = UpdateAdler32Vector128(ref srcRef, i, len, s1, s2);
        while (i < len)
        {
            int block = Math.Min(AdlerNMax, len - i);
            int end = i + block;
            for (; i < end; i++)
            {
                s1 += Unsafe.Add(ref srcRef, i);
                s2 += s1;
            }
            s1 %= AdlerMod;
            s2 %= AdlerMod;
        }
        return (s2 << 16) | s1;
    }
}
