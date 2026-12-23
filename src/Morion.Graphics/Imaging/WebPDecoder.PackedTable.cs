using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public static partial class WebPDecoder
{
    internal const int PackedTableBits = 8;
    internal const int PackedTableSize = 1 << PackedTableBits;
    internal const int PackedTableMask = PackedTableSize - 1;
    internal const int MaxPackedGroups = 64;

    /// <summary>
    /// VP8L 8-bit 合併查表（Packed Huffman Lookup Table）：
    /// 單次查表直接解出完整 ARGB 字面像素（<c>totalLen &lt;= 8</c>）或 Color Cache 索引（<c>gLen &lt;= 8</c>），
    /// 將多通道連續 Huffman 查詢合併為單一記憶體讀取與單一移位。
    /// <para>位元配置：<br/>
    /// - <c>0</c>：Miss（回退至標準 4 通道/LZ77 查表）<br/>
    /// - bit 63 = 0, bit 48 = 1：字面像素 <c>(1UL &lt;&lt; 48) | (totalLen &lt;&lt; 32) | argb32</c><br/>
    /// - bit 63 = 1：色票快取命中 <c>(1UL &lt;&lt; 63) | (gLen &lt;&lt; 32) | ccIdx</c>
    /// </para>
    /// </summary>
    private struct PackedHuffArena
    {
        public ulong[]? Buffer;

        public static PackedHuffArena Build(uint[] huffArena, HuffGroup[] groups, int numGroups)
        {
            if (numGroups <= 0 || numGroups > MaxPackedGroups)
                return default;

            int totalEntries = numGroups << PackedTableBits;
            ulong[] buf = ArrayPool<ulong>.Shared.Rent(totalEntries);
            ref uint arenaRef = ref MemoryMarshal.GetArrayDataReference(huffArena);
            ref ulong dstBase = ref MemoryMarshal.GetArrayDataReference(buf);

            for (int g = 0; g < numGroups; g++)
            {
                ref readonly HuffGroup grp = ref groups[g];
                ref uint gRef = ref Unsafe.Add(ref arenaRef, grp.Green.Offset);
                ref uint rRef = ref Unsafe.Add(ref arenaRef, grp.Red.Offset);
                ref uint bRef = ref Unsafe.Add(ref arenaRef, grp.Blue.Offset);
                ref uint aRef = ref Unsafe.Add(ref arenaRef, grp.Alpha.Offset);

                int gMask = grp.Green.RootMask;
                int rMask = grp.Red.RootMask;
                int bMask = grp.Blue.RootMask;
                int aMask = grp.Alpha.RootMask;
                bool constAlpha = aMask == 0;
                uint fixedAlpha = constAlpha ? (aRef & 0xFFu) << 24 : 0u;

                ref ulong gDst = ref Unsafe.Add(ref dstBase, g << PackedTableBits);
                for (int bits = 0; bits < PackedTableSize; bits++)
                {
                    uint gEntry = Unsafe.Add(ref gRef, bits & gMask);
                    if ((int)gEntry < 0)
                    {
                        Unsafe.Add(ref gDst, bits) = 0UL;
                        continue;
                    }
                    int gLen = (int)(gEntry >> 16);
                    if (gLen > PackedTableBits)
                    {
                        Unsafe.Add(ref gDst, bits) = 0UL;
                        continue;
                    }

                    int gSym = (int)(gEntry & 0xFFFFu);
                    if (gSym < 256)
                    {
                        int rem1 = bits >> gLen;
                        uint rEntry = Unsafe.Add(ref rRef, rem1 & rMask);
                        if ((int)rEntry < 0) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }
                        int rLen = (int)(rEntry >> 16);
                        int lenGR = gLen + rLen;
                        if (lenGR > PackedTableBits) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }

                        int rem2 = bits >> lenGR;
                        uint bEntry = Unsafe.Add(ref bRef, rem2 & bMask);
                        if ((int)bEntry < 0) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }
                        int bLen = (int)(bEntry >> 16);
                        int lenGRB = lenGR + bLen;
                        if (lenGRB > PackedTableBits) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }

                        uint alphaBits;
                        int totalLen;
                        if (constAlpha)
                        {
                            alphaBits = fixedAlpha;
                            totalLen = lenGRB;
                        }
                        else
                        {
                            int rem3 = bits >> lenGRB;
                            uint aEntry = Unsafe.Add(ref aRef, rem3 & aMask);
                            if ((int)aEntry < 0) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }
                            int aLen = (int)(aEntry >> 16);
                            totalLen = lenGRB + aLen;
                            if (totalLen > PackedTableBits) { Unsafe.Add(ref gDst, bits) = 0UL; continue; }
                            alphaBits = (aEntry & 0xFFu) << 24;
                        }

                        uint argb = alphaBits | ((rEntry & 0xFFu) << 16) | ((uint)gSym << 8) | (bEntry & 0xFFu);
                        Unsafe.Add(ref gDst, bits) = (1UL << 48) | ((ulong)(uint)totalLen << 32) | argb;
                    }
                    else if (gSym >= 280)
                    {
                        Unsafe.Add(ref gDst, bits) = (1UL << 63) | ((ulong)(uint)gLen << 32) | (uint)(gSym - 280);
                    }
                    else
                    {
                        Unsafe.Add(ref gDst, bits) = 0UL;
                    }
                }
            }

            return new PackedHuffArena { Buffer = buf };
        }

        public void Dispose()
        {
            if (Buffer is not null)
            {
                ArrayPool<ulong>.Shared.Return(Buffer);
                Buffer = null;
            }
        }
    }
}
