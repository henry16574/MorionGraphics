using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal unsafe ref partial struct Av1MsacDecoder
{
    private static readonly ushort* SymMask128Ptr = BuildSymMaskTablePinned(8, 7);
    private static readonly ushort* MinProb128Ptr = BuildMinProbTablePinned(8, 7);
    private static readonly ushort* SymMask256Ptr = BuildSymMaskTablePinned(16, 15);
    private static readonly ushort* MinProb256Ptr = BuildMinProbTablePinned(16, 15);

    private static ushort* BuildSymMaskTablePinned(int width, int maxNSym)
    {
        int count = (maxNSym + 1) * width;
        var ptr = (ushort*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Av1MsacDecoder), count * sizeof(ushort));
        for (int n = 1; n <= maxNSym; n++)
        {
            int b = n * width;
            for (int i = 0; i < n; i++) ptr[b + i] = 0xFFFF;
        }
        return ptr;
    }

    private static ushort* BuildMinProbTablePinned(int width, int maxNSym)
    {
        int count = (maxNSym + 1) * width;
        var ptr = (ushort*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Av1MsacDecoder), count * sizeof(ushort));
        for (int n = 1; n <= maxNSym; n++)
        {
            int b = n * width;
            for (int i = 0; i < n; i++) ptr[b + i] = (ushort)(EcMinProb * (n - i));
        }
        return ptr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MultiplyHighU16AdvSimd(Vector128<ushort> a, Vector128<ushort> b)
    {
        Vector128<uint> lo = AdvSimd.MultiplyWideningLower(a.GetLower(), b.GetLower());
        Vector128<uint> hi = AdvSimd.MultiplyWideningUpper(a, b);
        return AdvSimd.Arm64.UnzipOdd(lo.AsUInt16(), hi.AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt4AdvSimd(ushort* cdf)
    {
        ulong raw64 = *(ulong*)cdf;
        Vector128<ushort> vCdf = Vector128.CreateScalar(raw64).AsUInt16();
        Vector128<ushort> vMask = Vector128.Create((ushort)0xFFFF, 0xFFFF, 0xFFFF, 0, 0, 0, 0, 0);
        Vector128<ushort> vMinP = Vector128.Create((ushort)(EcMinProb * 3), (ushort)(EcMinProb * 2), (ushort)EcMinProb, 0, 0, 0, 0, 0);
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = AdvSimd.ShiftLeftLogical(AdvSimd.ShiftRightLogical(AdvSimd.And(vCdf, vMask), 6), 7);
        Vector128<ushort> vV = AdvSimd.Add(MultiplyHighU16AdvSimd(vSh, vRng), vMinP);
        Vector128<ushort> vCmp = AdvSimd.CompareGreaterThan(vV, vC);

        Vector128<ushort> vBits = Vector128.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128);
        uint mask = AdvSimd.Arm64.AddAcross(AdvSimd.And(vCmp, vBits)).ToScalar();
        int val = BitOperations.TrailingZeroCount(~mask);

        ulong vLo = vV.AsUInt64().ToScalar();
        int sh = val << 4;
        uint u = (ushort)(((vLo << 16) | (ushort)rng) >> sh);
        uint v = (ushort)(vLo >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = (ushort)(raw64 >> 48);
            int rate = 5 + (int)(count >> 4);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = AdvSimd.Add(AdvSimd.Xor(vCdf, vCmp), AdvSimd.And(vCmp, Vector128.Create((ushort)32769)));
            Vector128<ushort> vDelta = MultiplyHighU16AdvSimd(vTerm, vMul);
            Vector128<ushort> vSignedDelta = AdvSimd.Subtract(AdvSimd.Xor(vDelta, vCmp), vCmp);
            Vector128<ushort> vOut = AdvSimd.Subtract(vCdf, AdvSimd.And(vSignedDelta, vMask));
            ulong out64 = (vOut.AsUInt64().ToScalar() & 0x0000_FFFF_FFFF_FFFFUL)
                | ((ulong)(count + (count < 32 ? 1u : 0u)) << 48);
            *(ulong*)cdf = out64;
        }
        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt128AdvSimd(ushort* cdf, int nSymbols)
    {
        Vector128<ushort> vCdf = AdvSimd.LoadVector128(cdf);
        Vector128<ushort> vMask = AdvSimd.LoadVector128(SymMask128Ptr + (nSymbols * 8));
        Vector128<ushort> vMinP = AdvSimd.LoadVector128(MinProb128Ptr + (nSymbols * 8));
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = AdvSimd.ShiftLeftLogical(AdvSimd.ShiftRightLogical(AdvSimd.And(vCdf, vMask), 6), 7);
        Vector128<ushort> vV = AdvSimd.Add(MultiplyHighU16AdvSimd(vSh, vRng), vMinP);
        Vector128<ushort> vCmp = AdvSimd.CompareGreaterThan(vV, vC);

        Vector128<ushort> vBits = Vector128.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128);
        uint mask = AdvSimd.Arm64.AddAcross(AdvSimd.And(vCmp, vBits)).ToScalar();
        int val = BitOperations.TrailingZeroCount(~mask);

        Vector128<ushort> vU = AdvSimd.Or(AdvSimd.ExtractVector128(Vector128<byte>.Zero, vV.AsByte(), 14).AsUInt16(), Vector128.CreateScalar((ushort)rng));
        int sh = (val & 3) << 4;
        uint u = (ushort)(((val < 4) ? vU.AsUInt64().GetElement(0) : vU.AsUInt64().GetElement(1)) >> sh);
        uint v = (ushort)(((val < 4) ? vV.AsUInt64().GetElement(0) : vV.AsUInt64().GetElement(1)) >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = cdf[nSymbols];
            int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = AdvSimd.Add(AdvSimd.Xor(vCdf, vCmp), AdvSimd.And(vCmp, Vector128.Create((ushort)32769)));
            Vector128<ushort> vDelta = MultiplyHighU16AdvSimd(vTerm, vMul);
            Vector128<ushort> vSignedDelta = AdvSimd.Subtract(AdvSimd.Xor(vDelta, vCmp), vCmp);
            Vector128<ushort> vOut = AdvSimd.Subtract(vCdf, AdvSimd.And(vSignedDelta, vMask));
            AdvSimd.Store(cdf, vOut);
            cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
        }
        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MultiplyHighU16MsacPortable(Vector128<ushort> a, Vector128<ushort> b)
    {
        (Vector128<uint> aLo, Vector128<uint> aHi) = Vector128.Widen(a);
        (Vector128<uint> bLo, Vector128<uint> bHi) = Vector128.Widen(b);
        return Vector128.Narrow((aLo * bLo) >>> 16, (aHi * bHi) >>> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt4Portable(ushort* cdf)
    {
        ulong raw64 = *(ulong*)cdf;
        Vector128<ushort> vCdf = Vector128.CreateScalar(raw64).AsUInt16();
        Vector128<ushort> vMask = Vector128.Create((ushort)0xFFFF, 0xFFFF, 0xFFFF, 0, 0, 0, 0, 0);
        Vector128<ushort> vMinP = Vector128.Create((ushort)(EcMinProb * 3), (ushort)(EcMinProb * 2), (ushort)EcMinProb, 0, 0, 0, 0, 0);
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = ((vCdf & vMask) >>> 6) << 7;
        Vector128<ushort> vV = MultiplyHighU16MsacPortable(vSh, vRng) + vMinP;
        Vector128<ushort> vCmp = Vector128.GreaterThan(vV, vC);
        int val = BitOperations.TrailingZeroCount(~Vector128.ExtractMostSignificantBits(vCmp));

        ulong vLo = vV.AsUInt64().ToScalar();
        int sh = val << 4;
        uint u = (ushort)(((vLo << 16) | (ushort)rng) >> sh);
        uint v = (ushort)(vLo >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = (ushort)(raw64 >> 48);
            int rate = 5 + (int)(count >> 4);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = (vCdf ^ vCmp) + (vCmp & Vector128.Create((ushort)32769));
            Vector128<ushort> vDelta = MultiplyHighU16MsacPortable(vTerm, vMul);
            Vector128<ushort> vSignedDelta = (vDelta ^ vCmp) - vCmp;
            Vector128<ushort> vOut = vCdf - (vSignedDelta & vMask);
            ulong out64 = (vOut.AsUInt64().ToScalar() & 0x0000_FFFF_FFFF_FFFFUL)
                | ((ulong)(count + (count < 32 ? 1u : 0u)) << 48);
            *(ulong*)cdf = out64;
        }
        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt128Portable(ushort* cdf, int nSymbols)
    {
        Vector128<ushort> vCdf = Vector128.Load(cdf);
        Vector128<ushort> vMask = Vector128.Load(SymMask128Ptr + (nSymbols * 8));
        Vector128<ushort> vMinP = Vector128.Load(MinProb128Ptr + (nSymbols * 8));
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = ((vCdf & vMask) >>> 6) << 7;
        Vector128<ushort> vV = MultiplyHighU16MsacPortable(vSh, vRng) + vMinP;
        Vector128<ushort> vCmp = Vector128.GreaterThan(vV, vC);
        int val = BitOperations.TrailingZeroCount(~Vector128.ExtractMostSignificantBits(vCmp));

        uint u = val == 0 ? (ushort)rng : vV.GetElement(val - 1);
        uint v = vV.GetElement(val);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = cdf[nSymbols];
            int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = (vCdf ^ vCmp) + (vCmp & Vector128.Create((ushort)32769));
            Vector128<ushort> vDelta = MultiplyHighU16MsacPortable(vTerm, vMul);
            Vector128<ushort> vSignedDelta = (vDelta ^ vCmp) - vCmp;
            Vector128<ushort> vOut = vCdf - (vSignedDelta & vMask);
            vOut.Store(cdf);
            cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
        }
        return val;
    }

    /// <summary>零疊加 4-slot（3 符號）極速解碼與 CDF 更新（單一 64-bit load/store，零 stackalloc，100% Bit-Exact）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbolAdapt4(ushort* cdf)
    {
        if (AdvSimd.Arm64.IsSupported)
            return ReadSymbolAdapt4AdvSimd(cdf);
        if (!Sse2.IsSupported)
            return BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated
                ? ReadSymbolAdapt4Portable(cdf)
                : ReadSymbolAdaptScalar(cdf, 3);

        ulong raw64 = *(ulong*)cdf;
        Vector128<ushort> vCdf = Vector128.CreateScalar(raw64).AsUInt16();
        Vector128<ushort> vMask = Vector128.Create((ushort)0xFFFF, 0xFFFF, 0xFFFF, 0, 0, 0, 0, 0);
        Vector128<ushort> vMinP = Vector128.Create((ushort)(EcMinProb * 3), (ushort)(EcMinProb * 2), (ushort)EcMinProb, 0, 0, 0, 0, 0);
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = Sse2.ShiftLeftLogical(Sse2.ShiftRightLogical(Sse2.And(vCdf, vMask), 6), 7);
        Vector128<ushort> vV = Sse2.Add(Sse2.MultiplyHigh(vSh, vRng), vMinP);

        Vector128<ushort> vCmp;
        if (Avx512BW.VL.IsSupported)
        {
            vCmp = Avx512BW.VL.CompareGreaterThan(vV, vC);
        }
        else
        {
            Vector128<short> vBias = Vector128.Create(short.MinValue);
            vCmp = Sse2.CompareGreaterThan(Sse2.Xor(vV.AsInt16(), vBias), Sse2.Xor(vC.AsInt16(), vBias)).AsUInt16();
        }

        int val = BitOperations.TrailingZeroCount(~(uint)Sse2.MoveMask(vCmp.AsByte())) >> 1;

        ulong vLo = vV.AsUInt64().ToScalar();
        int sh = val << 4;
        uint u = (ushort)(((vLo << 16) | (ushort)rng) >> sh);
        uint v = (ushort)(vLo >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = (ushort)(raw64 >> 48);
            int rate = 5 + (int)(count >> 4);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = Sse2.Add(Sse2.Xor(vCdf, vCmp), Sse2.And(vCmp, Vector128.Create((ushort)32769)));
            Vector128<ushort> vDelta = Sse2.MultiplyHigh(vTerm, vMul);
            Vector128<ushort> vSignedDelta = Sse2.Subtract(Sse2.Xor(vDelta, vCmp), vCmp);
            Vector128<ushort> vOut = Sse2.Subtract(vCdf, Sse2.And(vSignedDelta, vMask));
            ulong out64 = (vOut.AsUInt64().ToScalar() & 0x0000_FFFF_FFFF_FFFFUL)
                | ((ulong)(count + (count < 32 ? 1u : 0u)) << 48);
            *(ulong*)cdf = out64;
        }

        return val;
    }

    /// <summary>SSE2/SSE4.1 零分支 1–7 符號解碼與 CDF 更新（零 stackalloc，100% Bit-Exact）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt128(ushort* cdf, int nSymbols)
    {
        if (nSymbols == 3)
            return ReadSymbolAdapt4(cdf);
        if (AdvSimd.Arm64.IsSupported)
            return ReadSymbolAdapt128AdvSimd(cdf, nSymbols);
        if (!Sse2.IsSupported)
            return ReadSymbolAdapt128Portable(cdf, nSymbols);

        Vector128<ushort> vCdf = Sse2.LoadVector128(cdf);
        Vector128<ushort> vMask = Sse2.LoadVector128(SymMask128Ptr + (nSymbols * 8));
        Vector128<ushort> vMinP = Sse2.LoadVector128(MinProb128Ptr + (nSymbols * 8));
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vSh = Sse2.ShiftLeftLogical(Sse2.ShiftRightLogical(Sse2.And(vCdf, vMask), 6), 7);
        Vector128<ushort> vV = Sse2.Add(Sse2.MultiplyHigh(vSh, vRng), vMinP);

        Vector128<ushort> vCmp;
        if (Avx512BW.VL.IsSupported)
        {
            vCmp = Avx512BW.VL.CompareGreaterThan(vV, vC);
        }
        else
        {
            Vector128<short> vBias = Vector128.Create(short.MinValue);
            vCmp = Sse2.CompareGreaterThan(Sse2.Xor(vV.AsInt16(), vBias), Sse2.Xor(vC.AsInt16(), vBias)).AsUInt16();
        }

        int val = BitOperations.TrailingZeroCount(~(uint)Sse2.MoveMask(vCmp.AsByte())) >> 1;

        // Extract u, v in-register without stackalloc store-to-load stall.
        Vector128<ushort> vU = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(vV, 2), Vector128.CreateScalar((ushort)rng));
        int sh = (val & 3) << 4;
        uint u = (ushort)(((val < 4) ? vU.AsUInt64().GetElement(0) : vU.AsUInt64().GetElement(1)) >> sh);
        uint v = (ushort)(((val < 4) ? vV.AsUInt64().GetElement(0) : vV.AsUInt64().GetElement(1)) >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = cdf[nSymbols];
            int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
            Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
            Vector128<ushort> vTerm = Sse2.Add(Sse2.Xor(vCdf, vCmp), Sse2.And(vCmp, Vector128.Create((ushort)32769)));
            Vector128<ushort> vDelta = Sse2.MultiplyHigh(vTerm, vMul);
            Vector128<ushort> vSignedDelta = Sse2.Subtract(Sse2.Xor(vDelta, vCmp), vCmp);
            Vector128<ushort> vOut = Sse2.Subtract(vCdf, Sse2.And(vSignedDelta, vMask));
            Sse2.Store(cdf, vOut);
            cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
        }

        return val;
    }

    /// <summary>AVX2 零分支 8–15 符號解碼與 CDF 更新（零 stackalloc，100% Bit-Exact）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt256(ushort* cdf, int nSymbols)
    {
        Vector256<ushort> vCdf = Avx.LoadVector256(cdf);
        Vector256<ushort> vMask = Avx.LoadVector256(SymMask256Ptr + (nSymbols * 16));
        Vector256<ushort> vMinP = Avx.LoadVector256(MinProb256Ptr + (nSymbols * 16));
        uint rng = _rng;
        Vector256<ushort> vRng = Vector256.Create((ushort)(rng & 0xFF00u));
        Vector256<ushort> vC = Vector256.Create((ushort)(_dif >> 48));

        Vector256<ushort> vSh = Avx2.ShiftLeftLogical(Avx2.ShiftRightLogical(Avx2.And(vCdf, vMask), 6), 7);
        Vector256<ushort> vV = Avx2.Add(Avx2.MultiplyHigh(vSh, vRng), vMinP);

        Vector256<ushort> vCmp;
        if (Avx512BW.VL.IsSupported)
        {
            vCmp = Avx512BW.VL.CompareGreaterThan(vV, vC);
        }
        else
        {
            Vector256<short> vBias = Vector256.Create(short.MinValue);
            vCmp = Avx2.CompareGreaterThan(Avx2.Xor(vV.AsInt16(), vBias), Avx2.Xor(vC.AsInt16(), vBias)).AsUInt16();
        }

        int val = BitOperations.TrailingZeroCount(~(uint)Avx2.MoveMask(vCmp.AsByte())) >> 1;

        // Extract u, v in-register via 128-bit lane select (no stackalloc stall).
        Vector128<ushort> vLo = vV.GetLower();
        Vector128<ushort> vHi = vV.GetUpper();
        Vector128<ushort> vULo = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(vLo, 2), Vector128.CreateScalar((ushort)rng));
        Vector128<ushort> vUHi = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(vHi, 2), Sse2.ShiftRightLogical128BitLane(vLo, 14));
        Vector128<ushort> selV = val < 8 ? vLo : vHi;
        Vector128<ushort> selU = val < 8 ? vULo : vUHi;
        int sh = (val & 3) << 4;
        uint u = (ushort)(((val & 4) == 0 ? selU.AsUInt64().GetElement(0) : selU.AsUInt64().GetElement(1)) >> sh);
        uint v = (ushort)(((val & 4) == 0 ? selV.AsUInt64().GetElement(0) : selV.AsUInt64().GetElement(1)) >> sh);

        Norm(_dif - ((ulong)v << 48), u - v);

        if (_allowUpdateCdf)
        {
            uint count = cdf[nSymbols];
            int rate = 4 + (int)(count >> 4) + 1;
            Vector256<ushort> vMul = Vector256.Create((ushort)(1 << (16 - rate)));
            Vector256<ushort> vTerm = Avx2.Add(Avx2.Xor(vCdf, vCmp), Avx2.And(vCmp, Vector256.Create((ushort)32769)));
            Vector256<ushort> vDelta = Avx2.MultiplyHigh(vTerm, vMul);
            Vector256<ushort> vSignedDelta = Avx2.Subtract(Avx2.Xor(vDelta, vCmp), vCmp);
            Vector256<ushort> vOut = Avx2.Subtract(vCdf, Avx2.And(vSignedDelta, vMask));
            Avx.Store(cdf, vOut);
            cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
        }

        return val;
    }

    /// <summary>跨平台雙 128-bit 零分支 8–15 符號解碼與 CDF 更新（僅於 <c>!Avx2.IsSupported</c> 啟用，100% Bit-Exact）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolAdapt128x2(ushort* cdf, int nSymbols)
    {
        Vector128<ushort> vCdfLo = Vector128.Load(cdf);
        Vector128<ushort> vCdfHi = Vector128.Load(cdf + 8);
        int tblOff = nSymbols * 16;
        Vector128<ushort> vMaskLo = Vector128.Load(SymMask256Ptr + tblOff);
        Vector128<ushort> vMaskHi = Vector128.Load(SymMask256Ptr + tblOff + 8);
        Vector128<ushort> vMinPLo = Vector128.Load(MinProb256Ptr + tblOff);
        Vector128<ushort> vMinPHi = Vector128.Load(MinProb256Ptr + tblOff + 8);
        uint rng = _rng;
        Vector128<ushort> vRng = Vector128.Create((ushort)(rng & 0xFF00u));
        Vector128<ushort> vC = Vector128.Create((ushort)(_dif >> 48));

        Vector128<ushort> vShLo = ((vCdfLo & vMaskLo) >>> 6) << 7;
        Vector128<ushort> vShHi = ((vCdfHi & vMaskHi) >>> 6) << 7;
        Vector128<ushort> vVLo, vVHi, vCmpLo, vCmpHi;
        int val;
        if (Sse2.IsSupported)
        {
            vVLo = Sse2.Add(Sse2.MultiplyHigh(vShLo, vRng), vMinPLo);
            vVHi = Sse2.Add(Sse2.MultiplyHigh(vShHi, vRng), vMinPHi);
            Vector128<short> vBias = Vector128.Create(short.MinValue);
            Vector128<short> vCB = Sse2.Xor(vC.AsInt16(), vBias);
            vCmpLo = Sse2.CompareGreaterThan(Sse2.Xor(vVLo.AsInt16(), vBias), vCB).AsUInt16();
            vCmpHi = Sse2.CompareGreaterThan(Sse2.Xor(vVHi.AsInt16(), vBias), vCB).AsUInt16();
            uint mask = (uint)Sse2.MoveMask(vCmpLo.AsByte()) | ((uint)Sse2.MoveMask(vCmpHi.AsByte()) << 16);
            val = BitOperations.TrailingZeroCount(~mask) >> 1;

            Vector128<ushort> vULo = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(vVLo, 2), Vector128.CreateScalar((ushort)rng));
            Vector128<ushort> vUHi = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(vVHi, 2), Sse2.ShiftRightLogical128BitLane(vVLo, 14));
            Vector128<ushort> selV = val < 8 ? vVLo : vVHi;
            Vector128<ushort> selU = val < 8 ? vULo : vUHi;
            int sh = (val & 3) << 4;
            uint u = (ushort)(((val & 4) == 0 ? selU.AsUInt64().GetElement(0) : selU.AsUInt64().GetElement(1)) >> sh);
            uint v = (ushort)(((val & 4) == 0 ? selV.AsUInt64().GetElement(0) : selV.AsUInt64().GetElement(1)) >> sh);
            Norm(_dif - ((ulong)v << 48), u - v);

            if (_allowUpdateCdf)
            {
                uint count = cdf[nSymbols];
                int rate = 4 + (int)(count >> 4) + 1;
                Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
                Vector128<ushort> v32769 = Vector128.Create((ushort)32769);
                Vector128<ushort> vTermLo = Sse2.Add(Sse2.Xor(vCdfLo, vCmpLo), Sse2.And(vCmpLo, v32769));
                Vector128<ushort> vTermHi = Sse2.Add(Sse2.Xor(vCdfHi, vCmpHi), Sse2.And(vCmpHi, v32769));
                Vector128<ushort> vDeltaLo = Sse2.MultiplyHigh(vTermLo, vMul);
                Vector128<ushort> vDeltaHi = Sse2.MultiplyHigh(vTermHi, vMul);
                Vector128<ushort> vSignedLo = Sse2.Subtract(Sse2.Xor(vDeltaLo, vCmpLo), vCmpLo);
                Vector128<ushort> vSignedHi = Sse2.Subtract(Sse2.Xor(vDeltaHi, vCmpHi), vCmpHi);
                Sse2.Store(cdf, Sse2.Subtract(vCdfLo, Sse2.And(vSignedLo, vMaskLo)));
                Sse2.Store(cdf + 8, Sse2.Subtract(vCdfHi, Sse2.And(vSignedHi, vMaskHi)));
                cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
            }
        }
        else
        {
            vVLo = MultiplyHighU16MsacPortable(vShLo, vRng) + vMinPLo;
            vVHi = MultiplyHighU16MsacPortable(vShHi, vRng) + vMinPHi;
            vCmpLo = Vector128.GreaterThan(vVLo, vC);
            vCmpHi = Vector128.GreaterThan(vVHi, vC);
            uint mask = Vector128.ExtractMostSignificantBits(vCmpLo) | (Vector128.ExtractMostSignificantBits(vCmpHi) << 8);
            val = BitOperations.TrailingZeroCount(~mask);

            uint u = val == 0 ? (ushort)rng : (val <= 8 ? vVLo.GetElement(val - 1) : vVHi.GetElement(val - 9));
            uint v = val < 8 ? vVLo.GetElement(val) : vVHi.GetElement(val - 8);
            Norm(_dif - ((ulong)v << 48), u - v);

            if (_allowUpdateCdf)
            {
                uint count = cdf[nSymbols];
                int rate = 4 + (int)(count >> 4) + 1;
                Vector128<ushort> vMul = Vector128.Create((ushort)(1 << (16 - rate)));
                Vector128<ushort> v32769 = Vector128.Create((ushort)32769);
                Vector128<ushort> vTermLo = (vCdfLo ^ vCmpLo) + (vCmpLo & v32769);
                Vector128<ushort> vTermHi = (vCdfHi ^ vCmpHi) + (vCmpHi & v32769);
                Vector128<ushort> vDeltaLo = MultiplyHighU16MsacPortable(vTermLo, vMul);
                Vector128<ushort> vDeltaHi = MultiplyHighU16MsacPortable(vTermHi, vMul);
                Vector128<ushort> vSignedLo = (vDeltaLo ^ vCmpLo) - vCmpLo;
                Vector128<ushort> vSignedHi = (vDeltaHi ^ vCmpHi) - vCmpHi;
                (vCdfLo - (vSignedLo & vMaskLo)).Store(cdf);
                (vCdfHi - (vSignedHi & vMaskHi)).Store(cdf + 8);
                cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
            }
        }
        return val;
    }
}
