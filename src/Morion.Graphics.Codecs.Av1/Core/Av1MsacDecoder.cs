using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 15-bit 多符號算術解碼器（MSAC，支援原始指標與 SSE4.1/AVX2 向量化符號解碼）：參考 <c>dav1d/src/msac.c</c> 實作。
/// <para>
/// 採用 <c>dav1d</c> 反向 CDF 慣例：<c>cdf[i] = 32768 - P(x &lt;= i) * 32768</c>（遞減排列），
/// 且 <c>cdf[nSymbols]</c> 存放更新計數 <c>count ∈ [0..32]</c>。
/// </para>
/// </summary>
internal unsafe ref partial struct Av1MsacDecoder
{
    private const int EcProbShift = 6;
    private const uint EcMinProb = 4u;

    private byte* _ptr;
    private readonly byte* _end;
    private ulong _dif;
    private uint _rng;
    private int _cnt;
    private int _overrunBits;
    private readonly bool _allowUpdateCdf;

    public Av1MsacDecoder(byte* data, int length, bool allowUpdateCdf = true)
    {
        _ptr = data;
        _end = data + length;
        _dif = 0;
        _rng = 0x8000u;
        _cnt = -15;
        _allowUpdateCdf = allowUpdateCdf;
        Refill();
    }

    public Av1MsacDecoder(ReadOnlySpan<byte> data, bool allowUpdateCdf = true)
    {
        _ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(data));
        _end = _ptr + data.Length;
        _dif = 0;
        _rng = 0x8000u;
        _cnt = -15;
        _allowUpdateCdf = allowUpdateCdf;
        Refill();
    }

    public readonly bool AllowUpdateCdf => _allowUpdateCdf;
    public readonly bool HasOverrun => (_overrunBits - (_cnt + 15)) > 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        int c = 40 - _cnt;
        ulong dif = _dif;
        byte* ptr = _ptr;
        byte* end = _end;

        if (end - ptr >= 8 && (uint)c < 56u)
        {
            ulong raw = BinaryPrimitives.ReverseEndianness(*(ulong*)ptr) ^ ulong.MaxValue;
            int nBytes = (c >> 3) + 1;
            int cEnd = c - (nBytes << 3);
            _dif = dif | ((raw >> (56 - c)) & (~0UL << (cEnd + 8)));
            _cnt = 40 - cEnd;
            _ptr = ptr + nBytes;
            return;
        }

        while (c >= 0)
        {
            if (ptr >= end)
            {
                int padBytes = (c >> 3) + 1;
                _overrunBits += padBytes << 3;
                dif |= ~(~0xFFUL << c);
                c -= padBytes << 3;
                break;
            }
            dif |= (ulong)(*ptr++ ^ 0xFF) << c;
            c -= 8;
        }
        _dif = dif;
        _cnt = 40 - c;
        _ptr = ptr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Norm(ulong dif, uint rng)
    {
        int d = BitOperations.LeadingZeroCount(rng) - 16;
        int cnt = _cnt;
        _dif = dif << d;
        _rng = rng << d;
        _cnt = cnt - d;
        if ((uint)cnt < (uint)d)
            Refill();
    }

    /// <summary>解碼等機率位元（<c>dav1d_msac_decode_bool_equi_c</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBoolEqui()
    {
        uint r = _rng;
        ulong dif = _dif;
        uint v = ((r & 0xFF00u) >> 1) + EcMinProb;
        ulong vw = (ulong)v << 48;
        uint ret = dif >= vw ? 1u : 0u;
        dif -= ret * vw;
        v += ret * (r - (2u * v));
        Norm(dif, v);
        return (int)(1u - ret);
    }

    /// <summary>解碼固定機率位元（<c>f</c> 為 0 機率之 Q15 反向值，對標 <c>dav1d_msac_decode_bool_c</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBool(uint f)
    {
        uint r = _rng;
        ulong dif = _dif;
        uint v = (((r >> 8) * (f >> EcProbShift)) >> (7 - EcProbShift)) + EcMinProb;
        ulong vw = (ulong)v << 48;
        uint ret = dif >= vw ? 1u : 0u;
        dif -= ret * vw;
        v += ret * (r - (2u * v));
        Norm(dif, v);
        return (int)(1u - ret);
    }

    /// <summary>解碼自適應布林值（原始指標版本）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBoolAdapt(ushort* cdf)
    {
        ushort c0 = cdf[0];
        int bit = ReadBool(c0);
        if (_allowUpdateCdf)
        {
            uint count = cdf[1];
            int rate = 4 + (int)(count >> 4);
            cdf[0] = (ushort)(bit != 0 ? c0 + ((32768 - c0) >> rate) : c0 - (c0 >> rate));
            cdf[1] = (ushort)(count + (count < 32 ? 1u : 0u));
        }
        return bit;
    }

    /// <summary>解碼自適應布林值（對標 <c>dav1d_msac_decode_bool_adapt_c</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBoolAdapt(Span<ushort> cdf)
    {
        fixed (ushort* p = cdf)
            return ReadBoolAdapt(p);
    }

    /// <summary>解碼多符號自適應值（原始指標 + SSE2/SSE4.1/AVX2/Vector128 向量化路徑）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbolAdapt(ushort* cdf, int nSymbols)
    {
        if (BitConverter.IsLittleEndian && (Sse2.IsSupported || AdvSimd.Arm64.IsSupported || Vector128.IsHardwareAccelerated) && nSymbols is >= 1 and <= 7)
            return ReadSymbolAdapt128(cdf, nSymbols);
        if (Avx2.IsSupported && nSymbols <= 15)
            return ReadSymbolAdapt256(cdf, nSymbols);
        if (BitConverter.IsLittleEndian && !Avx2.IsSupported && (Sse2.IsSupported || Vector128.IsHardwareAccelerated) && nSymbols is >= 8 and <= 15)
            return ReadSymbolAdapt128x2(cdf, nSymbols);
        return ReadSymbolAdaptScalar(cdf, nSymbols);
    }

    /// <summary>解碼多符號自適應值（對標 <c>dav1d_msac_decode_symbol_adapt_c</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbolAdapt(Span<ushort> cdf, int nSymbols)
    {
        fixed (ushort* p = cdf)
            return ReadSymbolAdapt(p, nSymbols);
    }

    private int ReadSymbolAdaptScalar(ushort* cdf, int nSymbols)
    {
        uint c = (uint)(_dif >> 48);
        uint r = _rng >> 8;
        uint u;
        uint v = _rng;
        int val = -1;

        do
        {
            val++;
            u = v;
            if (val < nSymbols)
            {
                v = (r * (uint)(cdf[val] >> EcProbShift)) >> (7 - EcProbShift);
                v += EcMinProb * (uint)(nSymbols - val);
            }
            else
            {
                v = 0;
            }
        } while (c < v);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
            UpdateCdf(cdf, val, nSymbols);

        return val;
    }

    /// <summary>AV1 規格 §8.2.3 / <c>dav1d</c> 精確 CDF 自適應更新（原始指標版本）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UpdateCdf(ushort* cdf, int val, int nSymbols)
    {
        uint count = cdf[nSymbols];
        int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
        int i = 0;
        for (; i < val; i++)
        {
            ushort cur = cdf[i];
            cdf[i] = (ushort)(cur + ((32768 - cur) >> rate));
        }
        for (; i < nSymbols; i++)
        {
            ushort cur = cdf[i];
            cdf[i] = (ushort)(cur - (cur >> rate));
        }
        cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
    }

    /// <summary>AV1 規格 §8.2.3 / <c>dav1d</c> 精確 CDF 自適應更新。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UpdateCdf(Span<ushort> cdf, int val, int nSymbols)
    {
        fixed (ushort* p = cdf)
            UpdateCdf(p, val, nSymbols);
    }

    /// <summary>解碼高位係數 token（原始指標版本，直接使用零疊加 4-slot 向量化核心）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadHiTok(ushort* cdf)
    {
        int tok = 3;
        while (true)
        {
            int tokBr = ReadSymbolAdapt4(cdf);
            tok += tokBr;
            if (tokBr < 3 || tok >= 15)
                return tok;
        }
    }

    /// <summary>解碼高位係數 token（對標 <c>dav1d_msac_decode_hi_tok_c</c>）。</summary>
    public int ReadHiTok(Span<ushort> cdf)
    {
        fixed (ushort* p = cdf)
            return ReadHiTok(p);
    }

    /// <summary>解碼 <paramref name="n"/> 個等機率位元（MSB-first，對標 <c>dav1d_msac_decode_bools</c>）。</summary>
    public uint ReadBools(int n)
    {
        uint v = 0;
        for (int i = 0; i < n; i++)
            v = (v << 1) | (uint)ReadBoolEqui();
        return v;
    }

    /// <summary>解碼均勻分佈整數 <c>[0, n)</c>（對標 <c>dav1d_msac_decode_uniform</c>）。</summary>
    public uint ReadUniform(uint n)
    {
        if (n <= 1) return 0;
        int l = Av1Constants.FloorLog2((int)n) + 1;
        uint m = (1u << l) - n;
        uint v = ReadBools(l - 1);
        return v < m ? v : (v << 1) - m + (uint)ReadBoolEqui();
    }

    /// <summary>解碼 Exp-Golomb 尾碼（供係數幅度 &gt;= 15 使用，AV1 §5.11.40）。</summary>
    public int ReadExpGolomb()
    {
        int x = 1;
        int length = 0;
        while (length < 20 && ReadBoolEqui() == 0)
            length++;
        for (int i = 0; i < length; i++)
            x = (x << 1) | ReadBoolEqui();
        return x - 1;
    }

    /// <summary>解碼 Subexp 符號（對標 <c>dav1d_msac_decode_subexp</c>）。</summary>
    public int ReadSubexp(int refVal, int n, int k)
    {
        uint a = 0;
        if (ReadBoolEqui() != 0)
        {
            if (ReadBoolEqui() != 0)
                k += ReadBoolEqui() + 1;
            a = 1u << k;
        }
        uint v = ReadBools(k) + a;
        return refVal * 2 <= n
            ? InvRecenter(refVal, (int)v)
            : n - 1 - InvRecenter(n - 1 - refVal, (int)v);
    }

    private static int InvRecenter(int r, int v)
    {
        if (v > (2 * r)) return v;
        return (v & 1) != 0 ? r - ((v + 1) >> 1) : r + (v >> 1);
    }
}
