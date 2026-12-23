using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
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

    /// <summary>AVX2 / ARM64 AdvSimd 向量化 Adler-32（與 RFC 1950 純量 100% 位元級一致）。</summary>
    internal static uint ComputeAdler32(ReadOnlySpan<byte> data) => UpdateAdler32(1u, data);

    /// <summary>增量式 AVX2 / ARM64 AdvSimd 向量化 Adler-32 更新（與 RFC 1950 純量 100% 位元級一致）。</summary>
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
        else if (AdvSimd.Arm64.IsSupported && len >= 16)
        {
            Vector128<byte> wLo = Vector128.Create((byte)16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector64<byte> wLo8 = wLo.GetLower();
            Vector64<byte> wHi8 = wLo.GetUpper();
            const int maxIters = AdlerNMax / 16; // 347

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
                    Vector128<ushort> p0 = AdvSimd.AddPairwiseWidening(b);
                    Vector128<uint> p1 = AdvSimd.AddPairwiseWidening(p0);
                    Vector128<ulong> p2 = AdvSimd.AddPairwiseWidening(p1);
                    s1Delta += p2.GetElement(0) + p2.GetElement(1);

                    Vector128<ushort> mulLo = AdvSimd.MultiplyWideningLower(b.GetLower(), wLo8);
                    Vector128<ushort> mulHi = AdvSimd.MultiplyWideningLower(b.GetUpper(), wHi8);
                    vWeighted = AdvSimd.Add(vWeighted, AdvSimd.AddPairwiseWidening(AdvSimd.Add(mulLo, mulHi)));
                }

                ulong wSum = (ulong)vWeighted.GetElement(0) + vWeighted.GetElement(1) + vWeighted.GetElement(2) + vWeighted.GetElement(3);
                ulong s2Long = s2 + ((ulong)s1 * (ulong)(iters * 16)) + (s1PrevSum * 16UL) + wSum;
                s1 = (uint)((s1 + s1Delta) % AdlerMod);
                s2 = (uint)(s2Long % AdlerMod);
            }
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
}
