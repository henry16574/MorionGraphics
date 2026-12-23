using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Decoder
{
    private static ReadOnlySpan<byte> Cat3Probs => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129];

    /// <summary>合併 BandOffset（低 8 位元）與 ZigZag（高 8 位元）為單一查表，節省熱迴圈暫存器與記憶體載入。</summary>
    private static ReadOnlySpan<ushort> BandAndZigZag =>
    [
        0 | (0 << 8),    33 | (1 << 8),   66 | (4 << 8),   99 | (8 << 8),
        198 | (5 << 8),  132 | (2 << 8),  165 | (3 << 8),  198 | (6 << 8),
        198 | (9 << 8),  198 | (12 << 8), 198 | (13 << 8), 198 | (10 << 8),
        198 | (7 << 8),  198 | (11 << 8), 198 | (14 << 8), 231 | (15 << 8),
    ];

    /// <summary>
    /// 高速 56-bit 後置裝填布林算術解碼器：
    /// 維持「任一函式進出皆保證 <c>bits &gt;= 0</c>」不變量，於 <c>bits -= shift</c> 後直接使用 CPU Sign Flag (<c>js</c>)
    /// 觸發單次 56-bit（7-byte）內聯裝填，使裝填延遲與下一位元查表及 <c>rm1 * prob</c> 亂序重疊消匿，並確保 100% 暫存器駐留。
    /// </summary>
    private ref struct BoolDecoder
    {
        internal ref byte _dataBase;
        internal int _pos;
        internal readonly int _safeLimit;
        internal readonly int _len;
        internal ulong _value;
        internal uint _rm1;
        internal int _bitCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public BoolDecoder(ReadOnlySpan<byte> data)
        {
            _dataBase = ref MemoryMarshal.GetReference(data);
            _len = data.Length;
            _safeLimit = data.Length - 8;
            _rm1 = 254u;
            if (data.Length >= 8)
            {
                _value = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref _dataBase));
                _pos = 8;
                _bitCount = 56;
            }
            else
            {
                _pos = 0;
                _value = 0;
                _bitCount = -8;
                RefillTail();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public BoolDecoder(ReadOnlySpan<byte> data, (int Pos, ulong Value, uint Rm1, int BitCount) state)
        {
            _dataBase = ref MemoryMarshal.GetReference(data);
            _len = data.Length;
            _safeLimit = data.Length - 8;
            _pos = state.Pos;
            _value = state.Value;
            _rm1 = state.Rm1;
            _bitCount = state.BitCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (int Pos, ulong Value, uint Rm1, int BitCount) SaveState() => (_pos, _value, _rm1, _bitCount);

        /// <summary>尾端不足 8 bytes 時之冷路徑逐位元組補齊（不接受外部 <c>ref</c> 參數，避免呼叫端區域變數溢出至堆疊）。</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void RefillTail()
        {
            int pos = _pos;
            int len = _len;
            ulong val = _value;
            int bits = _bitCount;
            while (bits <= 48)
            {
                uint b = pos < len ? Unsafe.Add(ref _dataBase, pos++) : 0u;
                val |= (ulong)b << (48 - bits);
                bits += 8;
            }
            _pos = pos;
            _value = val;
            _bitCount = bits;
        }

        /// <summary>當 <c>bits &lt; 0</c>（[-8, -1]）時單次內聯裝填完整 56 bits（7 bytes），不佔用熱迴圈額外暫存器。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Refill56(ref ulong val, ref int bits)
        {
            int pos = _pos;
            if (pos <= _safeLimit)
            {
                ulong raw56 = BinaryPrimitives.ReverseEndianness(
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref _dataBase, pos))) >> 8;
                val |= raw56 << (-bits);
                _pos = pos + 7;
                bits += 56;
            }
            else
            {
                _value = val;
                _bitCount = bits;
                RefillTail();
                val = _value;
                bits = _bitCount;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadBool(int prob)
        {
            ulong val = _value;
            uint rm1 = _rm1;
            uint s = (rm1 * (uint)prob) >> 8;
            uint top = (uint)(val >> 56);
            uint split = s + 1u;
            uint r1 = rm1 - s;
            ulong val1 = val - ((ulong)split << 56);
            bool isOne = top > s;
            uint newRange = isOne ? r1 : split;
            val = isOne ? val1 : val;
            int shift = BitOperations.LeadingZeroCount(newRange) - 24;
            _rm1 = (newRange << shift) - 1u;
            val <<= shift;
            int bits = _bitCount - shift;
            if (bits < 0) Refill56(ref val, ref bits);
            _value = val;
            _bitCount = bits;
            return isOne ? 1 : 0;
        }

        public int ReadBits(int count)
        {
            ulong val = _value;
            uint rm1 = _rm1;
            int bits = _bitCount;
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                v = (v << 1) | ReadHalfBitNoRefill(ref val, ref rm1, ref bits);
                if (bits < 0) Refill56(ref val, ref bits);
            }
            _value = val;
            _rm1 = rm1;
            _bitCount = bits;
            return v;
        }

        public int ReadSignedBits(int count)
        {
            int v = ReadBits(count);
            return ReadBool(128) == 1 ? -v : v;
        }
    }

    /// <summary>無分支 CMOV 等機率位元解碼（prob == 128），呼叫端須保證進入時 <c>bits &gt;= 0</c>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadHalfBitNoRefill(ref ulong val, ref uint rm1, ref int bits)
    {
        uint s = rm1 >> 1;
        uint top = (uint)(val >> 56);
        uint split = s + 1u;
        uint r1 = rm1 - s;
        ulong val1 = val - ((ulong)split << 56);
        bool isOne = top > s;
        uint newRange = isOne ? r1 : split;
        val = isOne ? val1 : val;
        int shift = (int)((newRange >> 7) ^ 1u);
        rm1 = (newRange << shift) - 1u;
        val <<= shift;
        bits -= shift;
        return isOne ? 1 : 0;
    }

    /// <summary>無分支 CMOV 正負號套用（prob == 128）並於 <c>bits &lt; 0</c> 時後置裝填完整 56 bits。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ApplySign56(ref BoolDecoder br, ref ulong val, ref uint rm1, ref int bits, int coeffVal)
    {
        uint s = rm1 >> 1;
        uint top = (uint)(val >> 56);
        uint split = s + 1u;
        uint r1 = rm1 - s;
        ulong val1 = val - ((ulong)split << 56);
        bool isNeg = top > s;
        uint newRange = isNeg ? r1 : split;
        val = isNeg ? val1 : val;
        int shift = (int)((newRange >> 7) ^ 1u);
        rm1 = (newRange << shift) - 1u;
        val <<= shift;
        bits -= shift;
        if (bits < 0) br.Refill56(ref val, ref bits);
        return isNeg ? -coeffVal : coeffVal;
    }

    /// <summary>讀取 8-bit 等機率常數（供標頭機率更新與 skipProb 使用）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadBits8Local(ref BoolDecoder br, ref ulong val, ref uint rm1, ref int bits)
    {
        int v = 0;
        for (int k = 0; k < 8; k++)
        {
            v = (v << 1) | ReadHalfBitNoRefill(ref val, ref rm1, ref bits);
            if (bits < 0) br.Refill56(ref val, ref bits);
        }
        return v;
    }

    /// <summary>無分支 CMOV 數值位元解碼，並於移位後立即檢查 <c>bits &lt; 0</c>（複用 <c>sub</c> 符號旗標 <c>js</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadBitLocal56(ref BoolDecoder br, ref ulong val, ref uint rm1, ref int bits, int prob)
    {
        uint s = (rm1 * (uint)prob) >> 8;
        uint top = (uint)(val >> 56);
        uint split = s + 1u;
        uint r1 = rm1 - s;
        ulong val1 = val - ((ulong)split << 56);
        bool isOne = top > s;
        uint newRange = isOne ? r1 : split;
        val = isOne ? val1 : val;
        int shift = BitOperations.LeadingZeroCount(newRange) - 24;
        rm1 = (newRange << shift) - 1u;
        val <<= shift;
        bits -= shift;
        if (bits < 0) br.Refill56(ref val, ref bits);
        return isOne ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadTreeLocal(
        ref BoolDecoder br, ref ulong val, ref uint rm1, ref int bits,
        ref sbyte treeRef, ref byte probRef)
    {
        int i = 0;
        do
        {
            int bit = ReadBitLocal56(ref br, ref val, ref rm1, ref bits, Unsafe.Add(ref probRef, i >> 1));
            i = Unsafe.Add(ref treeRef, i + bit);
        } while (i > 0);
        return -i;
    }

    /// <summary>
    /// 內聯首 token EOB 快路徑：約 50% 的 4×4 區塊首個位元即為 EOB，
    /// 直接於呼叫端暫存器內完成單一位元解碼、後置 56-bit 裝填並早退，完全免除函式呼叫開銷。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeBlockFast(
        ref BoolDecoder tok, ref ulong lVal, ref uint lRm1, ref int lBits,
        ref byte planeProbs, ref short dstBase, int first, int ctx, int metaBase)
    {
        byte prob0 = Unsafe.Add(ref planeProbs, (first * 33) + (ctx * 11));
        uint s = (lRm1 * prob0) >> 8;
        if ((uint)(lVal >> 56) <= s)
        {
            uint nr = s + 1u;
            int sh = BitOperations.LeadingZeroCount(nr) - 24;
            lRm1 = (nr << sh) - 1u;
            lVal <<= sh;
            lBits -= sh;
            if (lBits < 0) tok.Refill56(ref lVal, ref lBits);
            return -1;
        }

        uint nr1 = lRm1 - s;
        lVal -= (ulong)(s + 1u) << 56;
        int sh1 = BitOperations.LeadingZeroCount(nr1) - 24;
        lRm1 = (nr1 << sh1) - 1u;
        lVal <<= sh1;
        lBits -= sh1;
        if (lBits < 0) tok.Refill56(ref lVal, ref lBits);

        tok._rm1 = lRm1;
        tok._value = lVal;
        tok._bitCount = lBits;
        int lastIdx = DecodeBlockCoeffsNonEmpty(ref tok, ref planeProbs, ref dstBase, metaBase | ctx);
        lVal = tok._value;
        lRm1 = tok._rm1;
        lBits = tok._bitCount;
        return lastIdx;
    }

    /// <summary>
    /// 單分支融合、後置 56-bit 延遲消匿裝填、零暫存器溢出之 4×4 非空係數區塊解碼器：
    /// 呼叫端已完成首個 token 的 EOB=1 判斷，本函式直接進入 <c>SkipEob</c> 並對 EOB / 0 / ±1 採用單一分支直接跳轉，
    /// 讓下一係數之表單載入與正規化/56-bit 裝填完全亂序重疊執行。
    /// </summary>
    private static int DecodeBlockCoeffsNonEmpty(ref BoolDecoder br, ref byte planeProbs, ref short dstBase, int meta)
    {
        ulong lVal = br._value;
        uint lRm1 = br._rm1;
        int lBits = br._bitCount;
        int i = (meta >> 2) & 1;
        int cOff = (meta & 3) * 11;
        int lastIdx = -1;
        ref ushort bzBase = ref MemoryMarshal.GetReference(BandAndZigZag);
        ref byte probs = ref Unsafe.Add(ref planeProbs, (i * 33) + cOff);

        for (; ; )
        {
        SkipEob:
            // Bit 1: 0 = 零係數（單分支直接跳轉，免第二分支並提早載入下一 band），1 = 非零係數
            uint s1 = (lRm1 * Unsafe.Add(ref probs, 1)) >> 8;
            if ((uint)(lVal >> 56) <= s1)
            {
                uint nr = s1 + 1u;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);

                cOff = 0;
                if (++i < 16)
                {
                    probs = ref Unsafe.Add(ref planeProbs, Unsafe.Add(ref bzBase, i) & 0xFF);
                    goto SkipEob;
                }
                break;
            }
            else
            {
                uint nr = lRm1 - s1;
                lVal -= (ulong)(s1 + 1u) << 56;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);
            }

            // Bit 2: 0 = ±1（最常見非零值，單分支直接進入符號解碼），1 = > 1
            int coeffVal;
            uint s2 = (lRm1 * Unsafe.Add(ref probs, 2)) >> 8;
            if ((uint)(lVal >> 56) <= s2)
            {
                uint nr = s2 + 1u;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);

                coeffVal = 1;
                cOff = 11;
            }
            else
            {
                uint nr = lRm1 - s2;
                lVal -= (ulong)(s2 + 1u) << 56;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);

                cOff = 22;
                if (ReadBitLocal56(ref br, ref lVal, ref lRm1, ref lBits, Unsafe.Add(ref probs, 3)) == 0)
                {
                    coeffVal = ReadBitLocal56(ref br, ref lVal, ref lRm1, ref lBits, Unsafe.Add(ref probs, 4)) == 0
                        ? 2
                        : 3 + ReadBitLocal56(ref br, ref lVal, ref lRm1, ref lBits, Unsafe.Add(ref probs, 5));
                }
                else
                {
                    br._value = lVal;
                    br._rm1 = lRm1;
                    br._bitCount = lBits;
                    coeffVal = DecodeCoeffGe5(ref br, ref probs);
                    lVal = br._value;
                    lRm1 = br._rm1;
                    lBits = br._bitCount;
                }
            }

            coeffVal = ApplySign56(ref br, ref lVal, ref lRm1, ref lBits, coeffVal);
            int q = i == 0 ? ((meta >> 3) & 0x3FF) : (meta >> 13);
            Unsafe.Add(ref dstBase, Unsafe.Add(ref bzBase, i) >> 8) = (short)(coeffVal * q);
            lastIdx = i;
            if (++i >= 16) break;

            // Bit 0: EOB 檢查（0 = 單分支直接 break，1 = 繼續下一係數）
            probs = ref Unsafe.Add(ref planeProbs, (Unsafe.Add(ref bzBase, i) & 0xFF) + cOff);
            uint s0 = (lRm1 * probs) >> 8;
            if ((uint)(lVal >> 56) <= s0)
            {
                uint nr = s0 + 1u;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);
                break;
            }
            else
            {
                uint nr = lRm1 - s0;
                lVal -= (ulong)(s0 + 1u) << 56;
                int sh = BitOperations.LeadingZeroCount(nr) - 24;
                lRm1 = (nr << sh) - 1u;
                lVal <<= sh;
                lBits -= sh;
                if (lBits < 0) br.Refill56(ref lVal, ref lBits);
            }
        }

        br._value = lVal;
        br._rm1 = lRm1;
        br._bitCount = lBits;
        return lastIdx;
    }

    /// <summary>冷路徑：解碼絕對值 &gt;= 5 之大係數（透過 <paramref name="br"/> 欄位同步狀態，零位址暴露）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DecodeCoeffGe5(ref BoolDecoder br, ref byte probs)
    {
        ulong val = br._value;
        uint rm1 = br._rm1;
        int bits = br._bitCount;
        int coeffVal;

        if (ReadBitLocal56(ref br, ref val, ref rm1, ref bits, Unsafe.Add(ref probs, 6)) == 0)
        {
            if (ReadBitLocal56(ref br, ref val, ref rm1, ref bits, Unsafe.Add(ref probs, 7)) == 0)
            {
                coeffVal = 5 + ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 159);
            }
            else
            {
                int b0 = ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 165);
                int b1 = ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 145);
                coeffVal = 7 + ((b0 << 1) | b1);
            }
        }
        else
        {
            int b8 = ReadBitLocal56(ref br, ref val, ref rm1, ref bits, Unsafe.Add(ref probs, 8));
            int cat = (b8 << 1) | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, Unsafe.Add(ref probs, 9 + b8));
            coeffVal = cat switch
            {
                0 => 11 + ((((ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 173) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 148)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 140)),
                1 => 19 + ((((((ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 176) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 155)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 140)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 135)),
                2 => 35 + ((((((((ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 180) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 157)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 141)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 134)) << 1)
                    | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 130)),
                _ => 67 + ReadCat3ExtraBits(ref br, ref val, ref rm1, ref bits)
            };
        }

        br._value = val;
        br._rm1 = rm1;
        br._bitCount = bits;
        return coeffVal;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadCat3ExtraBits(ref BoolDecoder br, ref ulong val, ref uint rm1, ref int bits)
    {
        ReadOnlySpan<byte> p = Cat3Probs;
        int v = 0;
        for (int k = 0; k < p.Length; k++)
        {
            v = (v << 1) | ReadBitLocal56(ref br, ref val, ref rm1, ref bits, p[k]);
        }
        return v;
    }
}
