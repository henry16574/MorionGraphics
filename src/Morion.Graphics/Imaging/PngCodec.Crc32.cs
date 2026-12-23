using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static readonly uint[] CrcTable = BuildCrcTable8();

    private static uint[] BuildCrcTable8()
    {
        var table = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        for (int t = 1; t < 8; t++)
        {
            int prevBase = (t - 1) * 256;
            int curBase = t * 256;
            for (int n = 0; n < 256; n++)
            {
                uint prev = table[prevBase + n];
                table[curBase + n] = (prev >> 8) ^ table[prev & 0xFF];
            }
        }
        return table;
    }

    /// <summary>純量 IEEE 802.3 CRC32（供與硬體/Slicing-by-8 路徑進行位元級驗證）。</summary>
    internal static uint UpdateCrcScalar(uint crc, ReadOnlySpan<byte> data)
    {
        ref uint tbl = ref MemoryMarshal.GetArrayDataReference(CrcTable);
        for (int i = 0; i < data.Length; i++)
            crc = Unsafe.Add(ref tbl, (int)((crc ^ data[i]) & 0xFF)) ^ (crc >> 8);
        return crc;
    }

    /// <summary>IEEE 802.3 CRC32：ARM64 使用硬體指令，x64 使用 PCLMULQDQ 64-byte 折疊，其餘使用 Slicing-by-8。</summary>
    internal static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len <= 0) return crc;

        ref byte ptr = ref MemoryMarshal.GetReference(data);
        int i = 0;

        if (ArmCrc32.Arm64.IsSupported)
        {
            for (; i + 8 <= len; i += 8)
                crc = ArmCrc32.Arm64.ComputeCrc32(crc, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref ptr, i)));
            for (; i + 4 <= len; i += 4)
                crc = ArmCrc32.ComputeCrc32(crc, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref ptr, i)));
            for (; i < len; i++)
                crc = ArmCrc32.ComputeCrc32(crc, Unsafe.Add(ref ptr, i));
            return crc;
        }

        if (BitConverter.IsLittleEndian && Pclmulqdq.IsSupported && Sse41.IsSupported && len >= 64)
        {
            crc = UpdateCrcPclmulqdq(crc, ref ptr, ref i, len);
        }

        ref uint tbl = ref MemoryMarshal.GetArrayDataReference(CrcTable);
        if (BitConverter.IsLittleEndian)
        {
            for (; i + 8 <= len; i += 8)
            {
                uint lo = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref ptr, i)) ^ crc;
                uint hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref ptr, i + 4));
                crc = Unsafe.Add(ref tbl, (7 * 256) + (int)(lo & 0xFF)) ^
                      Unsafe.Add(ref tbl, (6 * 256) + (int)((lo >> 8) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (5 * 256) + (int)((lo >> 16) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (4 * 256) + (int)(lo >> 24)) ^
                      Unsafe.Add(ref tbl, (3 * 256) + (int)(hi & 0xFF)) ^
                      Unsafe.Add(ref tbl, (2 * 256) + (int)((hi >> 8) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (1 * 256) + (int)((hi >> 16) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (int)(hi >> 24));
            }
        }
        else
        {
            for (; i + 4 <= len; i += 4)
            {
                crc ^= BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                crc = Unsafe.Add(ref tbl, (3 * 256) + (int)(crc & 0xFF)) ^
                      Unsafe.Add(ref tbl, (2 * 256) + (int)((crc >> 8) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (1 * 256) + (int)((crc >> 16) & 0xFF)) ^
                      Unsafe.Add(ref tbl, (int)(crc >> 24));
            }
        }

        for (; i < len; i++)
            crc = Unsafe.Add(ref tbl, (int)((crc ^ Unsafe.Add(ref ptr, i)) & 0xFF)) ^ (crc >> 8);
        return crc;
    }

    /// <summary>
    /// 純託管零 unsafe Intel PCLMULQDQ 64-byte 平行折疊 IEEE 802.3 反射式 CRC32。
    /// 常數對應多項式 <c>0x1DB710641</c>（反射後 <c>0xEDB88320</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateCrcPclmulqdq(uint crc, ref byte ptr, ref int i, int len)
    {
        // Reflected IEEE 802.3 folding constants (Intel whitepaper Table 1 / zlib-ng / System.IO.Hashing)
        Vector128<ulong> k1k2 = Vector128.Create(0x0000000154442bd4UL, 0x00000001c6e41596UL); // 512-bit fold (4 vectors)
        Vector128<ulong> k3k4 = Vector128.Create(0x00000001751997d0UL, 0x00000000ccaa009eUL); // 128-bit fold (1 vector)
        Vector128<ulong> k5k6 = Vector128.Create(0x00000000ccaa009eUL, 0x0000000163cd6124UL); // 128->64->32 fold
        Vector128<ulong> muPoly = Vector128.Create(0x00000001db710641UL, 0x00000001f7011641UL); // [poly, mu]

        Vector128<ulong> x0 = Vector128.LoadUnsafe(ref ptr, (nuint)i).AsUInt64();
        Vector128<ulong> x1 = Vector128.LoadUnsafe(ref ptr, (nuint)(i + 16)).AsUInt64();
        Vector128<ulong> x2 = Vector128.LoadUnsafe(ref ptr, (nuint)(i + 32)).AsUInt64();
        Vector128<ulong> x3 = Vector128.LoadUnsafe(ref ptr, (nuint)(i + 48)).AsUInt64();
        i += 64;

        x0 = Sse2.Xor(x0, Vector128.CreateScalar(crc).AsUInt64());

        while (i + 64 <= len)
        {
            x0 = Sse2.Xor(Fold16(x0, k1k2), Vector128.LoadUnsafe(ref ptr, (nuint)i).AsUInt64());
            x1 = Sse2.Xor(Fold16(x1, k1k2), Vector128.LoadUnsafe(ref ptr, (nuint)(i + 16)).AsUInt64());
            x2 = Sse2.Xor(Fold16(x2, k1k2), Vector128.LoadUnsafe(ref ptr, (nuint)(i + 32)).AsUInt64());
            x3 = Sse2.Xor(Fold16(x3, k1k2), Vector128.LoadUnsafe(ref ptr, (nuint)(i + 48)).AsUInt64());
            i += 64;
        }

        // Fold 4 vectors -> 1 vector
        x1 = Sse2.Xor(Fold16(x0, k3k4), x1);
        x2 = Sse2.Xor(Fold16(x1, k3k4), x2);
        x3 = Sse2.Xor(Fold16(x2, k3k4), x3);

        // Fold remaining 16-byte blocks
        while (i + 16 <= len)
        {
            x3 = Sse2.Xor(Fold16(x3, k3k4), Vector128.LoadUnsafe(ref ptr, (nuint)i).AsUInt64());
            i += 16;
        }

        // Fold 128 bits -> 64 bits
        Vector128<ulong> t1 = Pclmulqdq.CarrylessMultiply(x3, k5k6, 0x00); // lo(x3) * k5(0x0ccaa009e)
        Vector128<ulong> t2 = Sse2.ShiftRightLogical128BitLane(x3, 8);
        x3 = Sse2.Xor(t1, t2);

        // Fold 96 -> 64 bits using mask
        Vector128<ulong> mask32 = Vector128.Create(0x00000000FFFFFFFFUL, 0x0UL);
        Vector128<ulong> t3 = Sse2.ShiftRightLogical128BitLane(x3, 4);
        Vector128<ulong> t4 = Sse2.And(x3, mask32);
        t4 = Pclmulqdq.CarrylessMultiply(t4, k5k6, 0x10); // lo(x3) * k6(0x163cd6124)
        x3 = Sse2.Xor(t3, t4);

        // Barrett reduction (64 bits -> 32 bits)
        Vector128<ulong> b1 = Sse2.And(x3, mask32);
        Vector128<ulong> b2 = Pclmulqdq.CarrylessMultiply(b1, muPoly, 0x10); // b1 * mu
        b2 = Sse2.And(b2, mask32);
        Vector128<ulong> b3 = Pclmulqdq.CarrylessMultiply(b2, muPoly, 0x00); // b2 * poly
        return Sse2.Xor(x3, b3).AsUInt32().GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Fold16(Vector128<ulong> x, Vector128<ulong> k)
    {
        Vector128<ulong> hi = Pclmulqdq.CarrylessMultiply(x, k, 0x11);
        Vector128<ulong> lo = Pclmulqdq.CarrylessMultiply(x, k, 0x00);
        return Sse2.Xor(hi, lo);
    }

    /// <summary>
    /// 依據 zlib <c>crc32_combine_</c> GF(2) 矩陣平方演算法於 O(log len2) 時間合併兩段連續資料之最終 IEEE CRC32（零堆積配置）。
    /// </summary>
    internal static uint Crc32Combine(uint crc1, uint crc2, long len2)
    {
        if (len2 <= 0) return crc1;

        Span<uint> even = stackalloc uint[32];
        Span<uint> odd = stackalloc uint[32];
        odd[0] = 0xEDB88320u;
        uint row = 1u;
        for (int n = 1; n < 32; n++)
        {
            odd[n] = row;
            row <<= 1;
        }

        Gf2MatrixSquare(even, odd);
        Gf2MatrixSquare(odd, even);

        while (true)
        {
            Gf2MatrixSquare(even, odd);
            if ((len2 & 1L) != 0)
                crc1 = Gf2MatrixTimes(even, crc1);
            len2 >>= 1;
            if (len2 == 0) break;

            Gf2MatrixSquare(odd, even);
            if ((len2 & 1L) != 0)
                crc1 = Gf2MatrixTimes(odd, crc1);
            len2 >>= 1;
            if (len2 == 0) break;
        }

        return crc1 ^ crc2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Gf2MatrixTimes(ReadOnlySpan<uint> mat, uint vec)
    {
        uint sum = 0u;
        int idx = 0;
        while (vec != 0)
        {
            if ((vec & 1u) != 0)
                sum ^= mat[idx];
            vec >>= 1;
            idx++;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gf2MatrixSquare(Span<uint> square, ReadOnlySpan<uint> mat)
    {
        for (int n = 0; n < 32; n++)
            square[n] = Gf2MatrixTimes(mat, mat[n]);
    }
}
