using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 標準 AV1 15-bit 多符號算術編碼器（與 <see cref="Av1MsacDecoder"/> 及 <c>dav1d 1.4.1</c> 完全對偶）。
/// 演算法嚴格對應 AV1 規格 §8.2.2 / Daala <c>od_ec_enc</c> 含 <c>precarry</c> 進位傳播與結尾位元對齊。
/// </summary>
internal sealed class Av1MsacEncoder
{
    private const int EcProbShift = 6;
    private const uint EcMinProb = 4u;

    // precarry buffer: each element stores 0..255 byte, or 0x100..0x1FF when a carry occurred.
    private ushort[] _precarry = ArrayPool<ushort>.Shared.Rent(512);
    private int _precarryCount;
    private uint _low;
    private uint _rng = 0x8000u;
    private int _cnt = -9;
    private readonly bool _allowUpdateCdf;

    public Av1MsacEncoder(bool allowUpdateCdf = true)
    {
        _allowUpdateCdf = allowUpdateCdf;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddPrecarry(ushort v)
    {
        if (_precarryCount >= _precarry.Length)
        {
            ushort[] grown = ArrayPool<ushort>.Shared.Rent(_precarry.Length * 2);
            _precarry.AsSpan(0, _precarryCount).CopyTo(grown);
            ArrayPool<ushort>.Shared.Return(_precarry);
            _precarry = grown;
        }
        _precarry[_precarryCount++] = v;
    }

    /// <summary>寫入等機率位元（與 <c>dav1d_msac_decode_bool_equi_c</c> 精確對偶）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolEqui(int bit)
    {
        uint r = _rng;
        uint v = ((r >> 8) << 7) + EcMinProb;
        if (bit != 0)
        {
            _low += r - v;
            _rng = v;
        }
        else
        {
            _rng = r - v;
        }
        Norm();
    }

    /// <summary>寫入固定機率位元（<c>f</c> 為 0 機率之 Q15 反向值）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBool(int bit, uint f)
    {
        uint r = _rng;
        uint v = (((r >> 8) * (f >> EcProbShift)) >> (7 - EcProbShift)) + EcMinProb;
        if (bit != 0)
        {
            _low += r - v;
            _rng = v;
        }
        else
        {
            _rng = r - v;
        }
        Norm();
    }

    /// <summary>寫入自適應布林值並依 AV1 §8.2.3 更新 CDF。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolAdapt(Span<ushort> cdf, int bit)
    {
        WriteBool(bit, cdf[0]);
        if (_allowUpdateCdf)
        {
            uint count = cdf[1];
            int rate = 4 + (int)(count >> 4);
            if (bit != 0)
                cdf[0] = (ushort)(cdf[0] + ((32768 - cdf[0]) >> rate));
            else
                cdf[0] = (ushort)(cdf[0] - (cdf[0] >> rate));
            cdf[1] = (ushort)(count + (count < 32 ? 1u : 0u));
        }
    }

    /// <summary>寫入多符號自適應值並依 AV1 §8.2.3 更新 CDF（採 <c>dav1d</c> 反向 CDF 慣例）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSymbolAdapt(Span<ushort> cdf, int val, int nSymbols)
    {
        uint r = _rng >> 8;
        uint u = val == 0
            ? _rng
            : ((r * (uint)(cdf[val - 1] >> EcProbShift)) >> (7 - EcProbShift)) + (EcMinProb * (uint)(nSymbols - (val - 1)));
        uint v = val == nSymbols
            ? 0u
            : ((r * (uint)(cdf[val] >> EcProbShift)) >> (7 - EcProbShift)) + (EcMinProb * (uint)(nSymbols - val));

        // dav1d stores inverted stream bytes (b ^ 0xFF), so interval [v, u) in inverted space maps to [rng - u, rng - v).
        _low += _rng - u;
        _rng = u - v;
        Norm();

        if (_allowUpdateCdf)
            UpdateCdfSimd(cdf, val, nSymbols);
    }

    /// <summary>SSE2 無分支向量化 AV1 §8.2.3 CDF 更新（與 <c>Av1MsacDecoder.UpdateCdf</c> 100% 位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateCdfSimd(Span<ushort> cdf, int val, int nSymbols)
    {
        if (Sse2.IsSupported && nSymbols is >= 1 and <= 7 && cdf.Length >= 8)
        {
            ref ushort p = ref MemoryMarshal.GetReference(cdf);
            uint count = Unsafe.Add(ref p, nSymbols);
            int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
            Vector128<ushort> vCdf = Vector128.LoadUnsafe(ref p);
            Vector128<ushort> vIdx = Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7);
            Vector128<ushort> vVal = Vector128.Create((ushort)val);
            Vector128<ushort> vNs = Vector128.Create((ushort)nSymbols);
            Vector128<short> vBias = Vector128.Create(short.MinValue);
            // mask = (i < val) ? 0xFFFF : 0x0000; active = (i < nSymbols) ? 0xFFFF : 0x0000
            Vector128<ushort> vCmp = Sse2.CompareGreaterThan(Sse2.Xor(vVal.AsInt16(), vBias), Sse2.Xor(vIdx.AsInt16(), vBias)).AsUInt16();
            Vector128<ushort> vMask = Sse2.CompareGreaterThan(Sse2.Xor(vNs.AsInt16(), vBias), Sse2.Xor(vIdx.AsInt16(), vBias)).AsUInt16();
            // For i < val: new = cdf + ((32768 - cdf) >> rate)  =>  cdf - (-( (32769 + ~cdf) >> rate ))
            // Wait: 32768 - cdf = (65535 - cdf) + 1 - 32768 = (~cdf) - 32767 = (~cdf) + 32769 (mod 65536)
            // Exact formula matching Av1MsacDecoder.Simd.cs lines 174-178:
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = Sse2.Add(Sse2.Xor(vCdf, vCmp), Sse2.And(vCmp, Vector128.Create((ushort)32769)));
            Vector128<ushort> vDelta = Sse2.MultiplyHigh(vTerm, vMul);
            Vector128<ushort> vSignedDelta = Sse2.Subtract(Sse2.Xor(vDelta, vCmp), vCmp);
            Vector128<ushort> vOut = Sse2.Subtract(vCdf, Sse2.And(vSignedDelta, vMask));
            vOut.StoreUnsafe(ref p);
            Unsafe.Add(ref p, nSymbols) = (ushort)(count + (count < 32 ? 1u : 0u));
            return;
        }
        if (BitConverter.IsLittleEndian && !Sse2.IsSupported && Vector128.IsHardwareAccelerated && nSymbols is >= 1 and <= 7 && cdf.Length >= 8)
        {
            ref ushort p = ref MemoryMarshal.GetReference(cdf);
            uint count = Unsafe.Add(ref p, nSymbols);
            int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
            Vector128<ushort> vCdf = Vector128.LoadUnsafe(ref p);
            Vector128<ushort> vIdx = Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7);
            Vector128<ushort> vVal = Vector128.Create((ushort)val);
            Vector128<ushort> vNs = Vector128.Create((ushort)nSymbols);
            Vector128<ushort> vCmp = Vector128.LessThan(vIdx, vVal);
            Vector128<ushort> vMask = Vector128.LessThan(vIdx, vNs);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = (vCdf ^ vCmp) + (vCmp & Vector128.Create((ushort)32769));
            (Vector128<uint> tLo, Vector128<uint> tHi) = Vector128.Widen(vTerm);
            (Vector128<uint> mLo, Vector128<uint> mHi) = Vector128.Widen(vMul);
            Vector128<ushort> vDelta = Vector128.Narrow((tLo * mLo) >>> 16, (tHi * mHi) >>> 16);
            Vector128<ushort> vSignedDelta = (vDelta ^ vCmp) - vCmp;
            Vector128<ushort> vOut = vCdf - (vSignedDelta & vMask);
            vOut.StoreUnsafe(ref p);
            Unsafe.Add(ref p, nSymbols) = (ushort)(count + (count < 32 ? 1u : 0u));
            return;
        }
        Av1MsacDecoder.UpdateCdf(cdf, val, nSymbols);
    }

    /// <summary>寫入高位係數 token（與 <see cref="Av1MsacDecoder.ReadHiTok(Span{ushort})"/> 對偶）。</summary>
    public void WriteHiTok(Span<ushort> cdf, int tok)
    {
        int rem = tok - 3;
        for (int i = 0; i < 4; i++)
        {
            int br = Math.Min(3, rem);
            WriteSymbolAdapt(cdf, br, 3);
            if (br < 3) break;
            rem -= 3;
        }
    }

    /// <summary>寫入 <paramref name="n"/> 個等機率位元（MSB-first）。</summary>
    public void WriteBools(uint value, int n)
    {
        for (int i = n - 1; i >= 0; i--)
            WriteBoolEqui((int)((value >> i) & 1u));
    }

    /// <summary>寫入均勻分佈整數 <c>[0, n)</c>。</summary>
    public void WriteUniform(uint value, uint n)
    {
        if (n <= 1) return;
        int l = Av1Constants.FloorLog2((int)n) + 1;
        uint m = (1u << l) - n;
        if (value < m)
        {
            WriteBools(value, l - 1);
        }
        else
        {
            WriteBools((value + m) >> 1, l - 1);
            WriteBoolEqui((int)((value + m) & 1u));
        }
    }

    /// <summary>寫入 Exp-Golomb 尾碼（與 <see cref="Av1MsacDecoder.ReadExpGolomb"/> 對偶）。</summary>
    public void WriteExpGolomb(int value)
    {
        int x = value + 1;
        int length = Av1Constants.FloorLog2(x);
        for (int i = 0; i < length; i++)
            WriteBoolEqui(0);
        WriteBoolEqui(1);
        for (int i = length - 1; i >= 0; i--)
            WriteBoolEqui((x >> i) & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Norm()
    {
        uint rng = _rng;
        uint low = _low;
        int d = BitOperations.LeadingZeroCount(rng) - 16;
        int c = _cnt;
        int s = c + d;
        if (s >= 0)
        {
            c += 16;
            uint m = (1u << c) - 1u;
            if (s >= 8)
            {
                AddPrecarry((ushort)(low >> c));
                low &= m;
                c -= 8;
                m >>= 8;
            }
            AddPrecarry((ushort)(low >> c));
            s = c + d - 24;
            low &= m;
        }
        _low = low << d;
        _rng = rng << d;
        _cnt = s;
    }

    public void Reset()
    {
        if (_precarry.Length == 0)
            _precarry = ArrayPool<ushort>.Shared.Rent(1024);
        _precarryCount = 0;
        _low = 0;
        _rng = 0x8000u;
        _cnt = -9;
    }

    /// <summary>
    /// 執行 Daala/AV1 <c>od_ec_enc_done</c> 精確結尾與進位傳播。
    /// </summary>
    public byte[] Flush()
    {
        FinishPrecarry();
        byte[] result = ResolveCarries();
        if (_precarry.Length > 0)
        {
            ArrayPool<ushort>.Shared.Return(_precarry);
            _precarry = [];
            _precarryCount = 0;
        }
        return result;
    }

    /// <summary>零堆積配置進位解析：直接寫入池化緩衝區 <paramref name="rentedDst"/>（不足時自動擴充）並保留 <c>_precarry</c> 供下次 <see cref="Reset"/> 複用。</summary>
    public int FlushIntoPooled(ref byte[] rentedDst, int dstOffset)
    {
        FinishPrecarry();
        int n = _precarryCount;
        int need = dstOffset + Math.Max(2, n + 1);
        if (rentedDst.Length < need)
        {
            byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(need, rentedDst.Length * 2));
            rentedDst.AsSpan(0, Math.Min(dstOffset, rentedDst.Length)).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(rentedDst);
            rentedDst = grown;
        }

        if (n == 0)
        {
            rentedDst[dstOffset] = 0;
            ResetIfOversized();
            return 1;
        }

        int carry = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            int v = _precarry[i] + carry;
            rentedDst[dstOffset + 1 + i] = (byte)(v & 0xFF);
            carry = v >> 8;
        }

        int written;
        if (carry != 0)
        {
            rentedDst[dstOffset] = (byte)carry;
            written = n + 1;
        }
        else
        {
            rentedDst.AsSpan(dstOffset + 1, n).CopyTo(rentedDst.AsSpan(dstOffset, n));
            written = n;
        }

        ResetIfOversized();
        return written;
    }

    private void ResetIfOversized()
    {
        _precarryCount = 0;
        if (_precarry.Length > 65536)
        {
            ArrayPool<ushort>.Shared.Return(_precarry);
            _precarry = ArrayPool<ushort>.Shared.Rent(4096);
        }
    }

    public void ReleasePrecarry()
    {
        if (_precarry.Length > 0)
        {
            ArrayPool<ushort>.Shared.Return(_precarry);
            _precarry = [];
            _precarryCount = 0;
        }
    }

    private void FinishPrecarry()
    {
        uint low = _low;
        int c = _cnt;
        int s = 10;

        uint m = 0x3FFFu;
        uint e = ((low + m) & ~m) | (m + 1u);

        s += c;
        if (s > 0)
        {
            uint n = 1u << (c + 16);
            do
            {
                AddPrecarry((ushort)(e >> (c + 16)));
                e &= n - 1u;
                s -= 8;
                c -= 8;
                n >>= 8;
            } while (s > 0);
        }
    }

    private byte[] ResolveCarries()
    {
        int n = _precarryCount;
        int carry = 0;
        byte[] result = new byte[n];
        for (int i = n - 1; i >= 0; i--)
        {
            int v = _precarry[i] + carry;
            result[i] = (byte)(v & 0xFF);
            carry = v >> 8;
        }
        if (carry != 0)
        {
            byte[] grown = new byte[n + 1];
            grown[0] = (byte)carry;
            result.CopyTo(grown.AsSpan(1));
            result = grown;
        }
        if (result.Length == 0) return [0];
        return result;
    }
}
