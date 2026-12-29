using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class ImageResizer
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RenderBilinearOpaqueRow(
        byte[] s, int row0, int row1,
        byte[] dst, int dstRow,
        int targetWidth,
        int[] x0Arr, int[] x1Arr, int[] wxArr,
        int wy, int wy0)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        ref int x0Ref = ref MemoryMarshal.GetArrayDataReference(x0Arr);
        ref int x1Ref = ref MemoryMarshal.GetArrayDataReference(x1Arr);
        ref int wxRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        int x = 0;
        if (Avx512F.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 4)
        {
            Vector512<int> vWy512 = Vector512.Create(wy);
            Vector512<int> vWy0_512 = Vector512.Create(wy0);
            Vector512<int> v256_512 = Vector512.Create(256);
            Vector512<int> vHalf512 = Vector512.Create(32768);
            Vector128<int> vAlpha512 = Vector128.Create(unchecked((int)0xFF000000u));

            for (; x + 4 <= targetWidth; x += 4)
            {
                int x0a = Unsafe.Add(ref x0Ref, x), x1a = Unsafe.Add(ref x1Ref, x), wxa = Unsafe.Add(ref wxRef, x);
                int x0b = Unsafe.Add(ref x0Ref, x + 1), x1b = Unsafe.Add(ref x1Ref, x + 1), wxb = Unsafe.Add(ref wxRef, x + 1);
                int x0c = Unsafe.Add(ref x0Ref, x + 2), x1c = Unsafe.Add(ref x1Ref, x + 2), wxc = Unsafe.Add(ref wxRef, x + 2);
                int x0d = Unsafe.Add(ref x0Ref, x + 3), x1d = Unsafe.Add(ref x1Ref, x + 3), wxd = Unsafe.Add(ref wxRef, x + 3);

                Vector512<int> wxV = Vector512.Create(
                    Vector256.Create(wxa, wxa, wxa, wxa, wxb, wxb, wxb, wxb),
                    Vector256.Create(wxc, wxc, wxc, wxc, wxd, wxd, wxd, wxd));
                Vector512<int> wx0V = v256_512 - wxV;
                Vector512<int> w00 = Avx512F.MultiplyLow(wx0V, vWy0_512);
                Vector512<int> w10 = Avx512F.MultiplyLow(wxV, vWy0_512);
                Vector512<int> w01 = Avx512F.MultiplyLow(wx0V, vWy512);
                Vector512<int> w11 = Avx512F.MultiplyLow(wxV, vWy512);

                Vector128<byte> p00 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0a << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0b << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0c << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0d << 2)))).AsByte();
                Vector128<byte> p10 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1a << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1b << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1c << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1d << 2)))).AsByte();
                Vector128<byte> p01 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0a << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0b << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0c << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0d << 2)))).AsByte();
                Vector128<byte> p11 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1a << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1b << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1c << 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1d << 2)))).AsByte();

                Vector512<int> sum =
                    (Avx512F.MultiplyLow(Avx512F.ConvertToVector512Int32(p00), w00) + Avx512F.MultiplyLow(Avx512F.ConvertToVector512Int32(p10), w10)) +
                    (Avx512F.MultiplyLow(Avx512F.ConvertToVector512Int32(p01), w01) + Avx512F.MultiplyLow(Avx512F.ConvertToVector512Int32(p11), w11));
                Vector512<int> res = Avx512F.ShiftRightArithmetic(sum + vHalf512, 16);
                Vector256<short> s16 = Avx512F.ConvertToVector256Int16WithSaturation(res);
                Vector128<byte> u8 = Sse2.Or(Sse2.PackUnsignedSaturate(s16.GetLower(), s16.GetUpper()).AsUInt32(), vAlpha512.AsUInt32()).AsByte();
                u8.StoreUnsafe(ref Unsafe.Add(ref dRef, dstRow + (x << 2)));
            }
        }
        if (Avx2.IsSupported && Sse41.IsSupported && BitConverter.IsLittleEndian && x + 4 <= targetWidth)
        {
            Vector128<int> vAlpha = Vector128.Create(unchecked((int)0xFF000000u));
            Vector256<int> vWy256 = Vector256.Create(wy);
            Vector256<int> vWy0_256 = Vector256.Create(wy0);
            Vector256<int> v256_256 = Vector256.Create(256);
            Vector256<int> vHalf256 = Vector256.Create(32768);

            for (; x + 4 <= targetWidth; x += 4)
            {
                for (int p = 0; p < 4; p += 2)
                {
                    int xi = x + p;
                    int x0a = Unsafe.Add(ref x0Ref, xi);
                    int x1a = Unsafe.Add(ref x1Ref, xi);
                    int wxa = Unsafe.Add(ref wxRef, xi);
                    int x0b = Unsafe.Add(ref x0Ref, xi + 1);
                    int x1b = Unsafe.Add(ref x1Ref, xi + 1);
                    int wxb = Unsafe.Add(ref wxRef, xi + 1);

                    Vector256<int> wxV = Vector256.Create(wxa, wxa, wxa, wxa, wxb, wxb, wxb, wxb);
                    Vector256<int> wx0V = v256_256 - wxV;
                    Vector256<int> w00 = Avx2.MultiplyLow(wx0V, vWy0_256);
                    Vector256<int> w10 = Avx2.MultiplyLow(wxV, vWy0_256);
                    Vector256<int> w01 = Avx2.MultiplyLow(wx0V, vWy256);
                    Vector256<int> w11 = Avx2.MultiplyLow(wxV, vWy256);

                    uint px00a = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0a << 2)));
                    uint px10a = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1a << 2)));
                    uint px01a = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0a << 2)));
                    uint px11a = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1a << 2)));

                    uint px00b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0b << 2)));
                    uint px10b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1b << 2)));
                    uint px01b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0b << 2)));
                    uint px11b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1b << 2)));

                    Vector256<int> s00 = Avx2.ConvertToVector256Int32(Vector128.Create(px00a, px00b, 0u, 0u).AsByte());
                    Vector256<int> s10 = Avx2.ConvertToVector256Int32(Vector128.Create(px10a, px10b, 0u, 0u).AsByte());
                    Vector256<int> s01 = Avx2.ConvertToVector256Int32(Vector128.Create(px01a, px01b, 0u, 0u).AsByte());
                    Vector256<int> s11 = Avx2.ConvertToVector256Int32(Vector128.Create(px11a, px11b, 0u, 0u).AsByte());

                    Vector256<int> sum = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(s00, w00), Avx2.MultiplyLow(s10, w10)),
                        Avx2.Add(Avx2.MultiplyLow(s01, w01), Avx2.MultiplyLow(s11, w11)));
                    Vector256<int> res = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vHalf256), 16);

                    Vector128<short> s16 = Sse2.PackSignedSaturate(res.GetLower(), res.GetUpper());
                    Vector128<byte> u8 = Sse2.Or(Sse2.PackUnsignedSaturate(s16, s16).AsUInt32(), vAlpha.AsUInt32()).AsByte();
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, dstRow + (xi << 2)), u8.AsUInt64().ToScalar());
                }
            }
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && (uint)wy <= 256u && (uint)wy0 <= 256u && x + 2 <= targetWidth)
        {
            x = RenderBilinearOpaqueVector128Core(ref sRef, row0, row1, ref dRef, dstRow, ref x0Ref, ref x1Ref, ref wxRef, x, targetWidth, wy, wy0);
        }

        for (; x < targetWidth; x++)
        {
            int x0 = Unsafe.Add(ref x0Ref, x);
            int x1 = Unsafe.Add(ref x1Ref, x);
            int wx = Unsafe.Add(ref wxRef, x);
            int wx0 = 256 - wx;
            int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
            int i00 = row0 + (x0 << 2), i10 = row0 + (x1 << 2), i01 = row1 + (x0 << 2), i11 = row1 + (x1 << 2);
            int di = dstRow + (x << 2);
            Unsafe.Add(ref dRef, di) = (byte)(((Unsafe.Add(ref sRef, i00) * w00) + (Unsafe.Add(ref sRef, i10) * w10) + (Unsafe.Add(ref sRef, i01) * w01) + (Unsafe.Add(ref sRef, i11) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 1) = (byte)(((Unsafe.Add(ref sRef, i00 + 1) * w00) + (Unsafe.Add(ref sRef, i10 + 1) * w10) + (Unsafe.Add(ref sRef, i01 + 1) * w01) + (Unsafe.Add(ref sRef, i11 + 1) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 2) = (byte)(((Unsafe.Add(ref sRef, i00 + 2) * w00) + (Unsafe.Add(ref sRef, i10 + 2) * w10) + (Unsafe.Add(ref sRef, i01 + 2) * w01) + (Unsafe.Add(ref sRef, i11 + 2) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 3) = 255;
        }
    }

    /// <summary>跨平台 2-px <see cref="Vector128{T}"/> 雙線性不透明列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RenderBilinearOpaqueRowVector128(
        byte[] s, int row0, int row1,
        byte[] dst, int dstRow,
        int targetWidth,
        int[] x0Arr, int[] x1Arr, int[] wxArr,
        int wy, int wy0)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref MemoryMarshal.GetArrayDataReference(s);
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        ref int x0Ref = ref MemoryMarshal.GetArrayDataReference(x0Arr);
        ref int x1Ref = ref MemoryMarshal.GetArrayDataReference(x1Arr);
        ref int wxRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        int x = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && (uint)wy <= 256u && (uint)wy0 <= 256u && targetWidth >= 2)
            x = RenderBilinearOpaqueVector128Core(ref sRef, row0, row1, ref dRef, dstRow, ref x0Ref, ref x1Ref, ref wxRef, 0, targetWidth, wy, wy0);

        for (; x < targetWidth; x++)
        {
            int x0 = Unsafe.Add(ref x0Ref, x);
            int x1 = Unsafe.Add(ref x1Ref, x);
            int wx = Unsafe.Add(ref wxRef, x);
            int wx0 = 256 - wx;
            int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
            int i00 = row0 + (x0 << 2), i10 = row0 + (x1 << 2), i01 = row1 + (x0 << 2), i11 = row1 + (x1 << 2);
            int di = dstRow + (x << 2);
            Unsafe.Add(ref dRef, di) = (byte)(((Unsafe.Add(ref sRef, i00) * w00) + (Unsafe.Add(ref sRef, i10) * w10) + (Unsafe.Add(ref sRef, i01) * w01) + (Unsafe.Add(ref sRef, i11) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 1) = (byte)(((Unsafe.Add(ref sRef, i00 + 1) * w00) + (Unsafe.Add(ref sRef, i10 + 1) * w10) + (Unsafe.Add(ref sRef, i01 + 1) * w01) + (Unsafe.Add(ref sRef, i11 + 1) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 2) = (byte)(((Unsafe.Add(ref sRef, i00 + 2) * w00) + (Unsafe.Add(ref sRef, i10 + 2) * w10) + (Unsafe.Add(ref sRef, i01 + 2) * w01) + (Unsafe.Add(ref sRef, i11 + 2) * w11) + 32768) >> 16);
            Unsafe.Add(ref dRef, di + 3) = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RenderBilinearOpaqueVector128Core(
        ref byte sRef, int row0, int row1,
        ref byte dRef, int dstRow,
        ref int x0Ref, ref int x1Ref, ref int wxRef,
        int x, int targetWidth, int wy, int wy0)
    {
        Vector128<uint> vWy = Vector128.Create((uint)wy);
        Vector128<uint> vWy0 = Vector128.Create((uint)wy0);
        Vector128<uint> vHalf = Vector128.Create(32768u);
        Vector128<ushort> v256 = Vector128.Create((ushort)256);

        for (; x + 2 <= targetWidth; x += 2)
        {
            int x0a = Unsafe.Add(ref x0Ref, x), x1a = Unsafe.Add(ref x1Ref, x), wxa = Unsafe.Add(ref wxRef, x);
            int x0b = Unsafe.Add(ref x0Ref, x + 1), x1b = Unsafe.Add(ref x1Ref, x + 1), wxb = Unsafe.Add(ref wxRef, x + 1);

            if ((uint)wxa > 256u || (uint)wxb > 256u)
                break;

            Vector128<ushort> wxV = Vector128.Create((ushort)wxa, (ushort)wxa, (ushort)wxa, (ushort)wxa, (ushort)wxb, (ushort)wxb, (ushort)wxb, (ushort)wxb);
            Vector128<ushort> wx0V = v256 - wxV;

            Vector128<ushort> s00 = Vector128.WidenLower(Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0a << 2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x0b << 2))), 0u, 0u).AsByte());
            Vector128<ushort> s10 = Vector128.WidenLower(Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1a << 2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row0 + (x1b << 2))), 0u, 0u).AsByte());
            Vector128<ushort> s01 = Vector128.WidenLower(Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0a << 2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x0b << 2))), 0u, 0u).AsByte());
            Vector128<ushort> s11 = Vector128.WidenLower(Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1a << 2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, row1 + (x1b << 2))), 0u, 0u).AsByte());

            // Max horizontal sum = 255 * 256 = 65280 <= ushort.MaxValue (65535); exact zero-overflow.
            Vector128<ushort> h0 = (s00 * wx0V) + (s10 * wxV);
            Vector128<ushort> h1 = (s01 * wx0V) + (s11 * wxV);

            Vector128<uint> resA = ((Vector128.WidenLower(h0) * vWy0) + (Vector128.WidenLower(h1) * vWy) + vHalf) >>> 16;
            Vector128<uint> resB = ((Vector128.WidenUpper(h0) * vWy0) + (Vector128.WidenUpper(h1) * vWy) + vHalf) >>> 16;

            // Guaranteed in [0..255]: Narrow avoids extra clamp instructions vs NarrowWithSaturation.
            Vector128<ushort> u16 = Vector128.Narrow(resA, resB);
            Vector128<byte> u8 = Vector128.Narrow(u16, u16);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, dstRow + (x << 2)), u8.AsUInt64().ToScalar() | 0xFF000000_FF000000UL);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RenderBicubicVerticalRow(
        float[] tmp, byte[] dst, int targetWidth, int dstRow,
        int sy0, int sy1, int sy2, int sy3,
        float w0, float w1, float w2, float w3)
    {
        if (targetWidth <= 0)
            return false;
        int rowFloats = targetWidth * 4;
        ref float tRef = ref MemoryMarshal.GetArrayDataReference(tmp);
        ref float t0 = ref Unsafe.Add(ref tRef, sy0 * rowFloats);
        ref float t1 = ref Unsafe.Add(ref tRef, sy1 * rowFloats);
        ref float t2 = ref Unsafe.Add(ref tRef, sy2 * rowFloats);
        ref float t3 = ref Unsafe.Add(ref tRef, sy3 * rowFloats);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), dstRow);

        bool rowHasAlpha = false;
        bool weightsFinite = float.IsFinite(w0) && float.IsFinite(w1) && float.IsFinite(w2) && float.IsFinite(w3);
        int x = 0;

        if (weightsFinite && Avx512F.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 4)
        {
            Vector512<float> vw0 = Vector512.Create(w0), vw1 = Vector512.Create(w1), vw2 = Vector512.Create(w2), vw3 = Vector512.Create(w3);
            Vector512<float> vZero = Vector512<float>.Zero, v255 = Vector512.Create(255f), vEps = Vector512.Create(1e-4f);
            Vector512<int> vZeroI = Vector512<int>.Zero;
            Vector512<int> permIdx = Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
            Vector512<int> alphaSelectMask = Vector512.Create(0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1);

            for (; x + 4 <= targetWidth; x += 4)
            {
                nuint fo = (nuint)(x * 4);
                Vector512<float> acc = Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t3, fo), vw3,
                    Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t2, fo), vw2,
                    Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t1, fo), vw1,
                    Vector512.LoadUnsafe(ref t0, fo) * vw0)));

                // Broadcast alpha lane (index 3, 7, 11, 15) across each 4-float pixel.
                Vector512<float> aSum = Avx512F.PermuteVar16x32(acc, permIdx);
                Vector512<float> aClamped = Avx512F.Min(v255, Avx512F.Max(vZero, aSum));
                Vector512<int> aI = Avx512F.ConvertToVector512Int32(aClamped);

                // Compute out = round(acc * rcp(safeA)), replace alpha lane with aI.
                Vector512<float> safeA = Avx512F.Max(aSum, vEps);
                Vector512<float> rcpA = Avx512F.Reciprocal14(safeA);
                Vector512<float> rgb = Avx512F.Min(v255, Avx512F.Max(vZero, acc * rcpA));
                Vector512<int> rgbI = Avx512F.ConvertToVector512Int32(rgb);

                // Clear pixels where aI == 0 or aSum <= 1e-4f.
                Vector512<int> valid = Vector512.BitwiseAnd(
                    Vector512.GreaterThan(aSum, vEps).AsInt32(),
                    Vector512.GreaterThan(aI, vZeroI));
                Vector512<int> merged = Vector512.ConditionalSelect(alphaSelectMask, aI, rgbI);
                merged = Vector512.BitwiseAnd(merged, valid);

                // Pack 16x int32 -> 16 bytes (4 RGBA pixels).
                Vector256<short> s16 = Avx512F.ConvertToVector256Int16WithSaturation(merged);
                Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16.GetLower(), s16.GetUpper());
                u8.StoreUnsafe(ref Unsafe.Add(ref dRef, fo));
                Vector128<uint> u32 = u8.AsUInt32();
                if ((u32.GetElement(0) & u32.GetElement(1) & u32.GetElement(2) & u32.GetElement(3) & 0xFF000000u) != 0xFF000000u)
                    rowHasAlpha = true;
            }
        }
        else if (weightsFinite && Avx2.IsSupported && Fma.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 2)
        {
            Vector256<float> vw0 = Vector256.Create(w0), vw1 = Vector256.Create(w1), vw2 = Vector256.Create(w2), vw3 = Vector256.Create(w3);
            Vector256<float> vZero = Vector256<float>.Zero, v255 = Vector256.Create(255f), vEps = Vector256.Create(1e-4f);
            Vector256<int> vAlphaLane = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1);
            Vector256<int> vPermA = Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7);

            for (; x + 2 <= targetWidth; x += 2)
            {
                nuint fo = (nuint)(x * 4);
                Vector256<float> acc = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t3, fo), vw3,
                    Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t2, fo), vw2,
                    Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t1, fo), vw1,
                    Vector256.LoadUnsafe(ref t0, fo) * vw0)));

                Vector256<float> aSum = Avx2.PermuteVar8x32(acc, vPermA);
                Vector256<int> aI = Avx.ConvertToVector256Int32(Avx.Min(v255, Avx.Max(vZero, aSum)));
                Vector256<float> safeA = Avx.Max(aSum, vEps);
                Vector256<int> rgbI = Avx.ConvertToVector256Int32(Avx.Min(v255, Avx.Max(vZero, acc / safeA)));
                Vector256<int> valid = Avx2.And(
                    Avx.CompareGreaterThan(aSum, vEps).AsInt32(),
                    Avx2.CompareGreaterThan(aI, Vector256<int>.Zero));
                Vector256<int> merged = Avx2.And(Avx.BlendVariable(rgbI.AsSingle(), aI.AsSingle(), vAlphaLane.AsSingle()).AsInt32(), valid);
                Vector128<short> s16 = Sse2.PackSignedSaturate(merged.GetLower(), merged.GetUpper());
                Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
                ulong twoPx = u8.AsUInt64().ToScalar();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, fo), twoPx);
                if (((uint)twoPx & (uint)(twoPx >> 32) & 0xFF000000u) != 0xFF000000u)
                    rowHasAlpha = true;
            }
        }
        if (weightsFinite && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && x < targetWidth)
        {
            rowHasAlpha |= RenderBicubicVerticalVector128Core(ref t0, ref t1, ref t2, ref t3, ref dRef, x, targetWidth, w0, w1, w2, w3);
            return rowHasAlpha;
        }

        for (; x < targetWidth; x++)
        {
            int xOff = x * 4;
            float sumR = (Unsafe.Add(ref t0, xOff) * w0) + (Unsafe.Add(ref t1, xOff) * w1) + (Unsafe.Add(ref t2, xOff) * w2) + (Unsafe.Add(ref t3, xOff) * w3);
            float sumG = (Unsafe.Add(ref t0, xOff + 1) * w0) + (Unsafe.Add(ref t1, xOff + 1) * w1) + (Unsafe.Add(ref t2, xOff + 1) * w2) + (Unsafe.Add(ref t3, xOff + 1) * w3);
            float sumB = (Unsafe.Add(ref t0, xOff + 2) * w0) + (Unsafe.Add(ref t1, xOff + 2) * w1) + (Unsafe.Add(ref t2, xOff + 2) * w2) + (Unsafe.Add(ref t3, xOff + 2) * w3);
            float sumA = (Unsafe.Add(ref t0, xOff + 3) * w0) + (Unsafe.Add(ref t1, xOff + 3) * w1) + (Unsafe.Add(ref t2, xOff + 3) * w2) + (Unsafe.Add(ref t3, xOff + 3) * w3);

            byte outA = (byte)Math.Clamp(MathF.Round(sumA), 0f, 255f);
            if (outA < 255) rowHasAlpha = true;
            if (outA == 0 || sumA <= 1e-4f)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), 0u);
                continue;
            }
            uint px = (uint)(byte)Math.Clamp(MathF.Round(sumR / sumA), 0f, 255f)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumG / sumA), 0f, 255f) << 8)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumB / sumA), 0f, 255f) << 16)
                | ((uint)outA << 24);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), px);
        }

        return rowHasAlpha;
    }

    /// <summary>跨平台 1-px (RGBA) <see cref="Vector128{T}"/> Bicubic 垂直濾波列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool RenderBicubicVerticalRowVector128(
        float[] tmp, byte[] dst, int targetWidth, int dstRow,
        int sy0, int sy1, int sy2, int sy3,
        float w0, float w1, float w2, float w3)
    {
        if (targetWidth <= 0)
            return false;
        int rowFloats = targetWidth * 4;
        ref float tRef = ref MemoryMarshal.GetArrayDataReference(tmp);
        ref float t0 = ref Unsafe.Add(ref tRef, sy0 * rowFloats);
        ref float t1 = ref Unsafe.Add(ref tRef, sy1 * rowFloats);
        ref float t2 = ref Unsafe.Add(ref tRef, sy2 * rowFloats);
        ref float t3 = ref Unsafe.Add(ref tRef, sy3 * rowFloats);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), dstRow);

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && float.IsFinite(w0) && float.IsFinite(w1) && float.IsFinite(w2) && float.IsFinite(w3))
            return RenderBicubicVerticalVector128Core(ref t0, ref t1, ref t2, ref t3, ref dRef, 0, targetWidth, w0, w1, w2, w3);

        bool rowHasAlpha = false;
        for (int x = 0; x < targetWidth; x++)
        {
            int xOff = x * 4;
            float sumR = (Unsafe.Add(ref t0, xOff) * w0) + (Unsafe.Add(ref t1, xOff) * w1) + (Unsafe.Add(ref t2, xOff) * w2) + (Unsafe.Add(ref t3, xOff) * w3);
            float sumG = (Unsafe.Add(ref t0, xOff + 1) * w0) + (Unsafe.Add(ref t1, xOff + 1) * w1) + (Unsafe.Add(ref t2, xOff + 1) * w2) + (Unsafe.Add(ref t3, xOff + 1) * w3);
            float sumB = (Unsafe.Add(ref t0, xOff + 2) * w0) + (Unsafe.Add(ref t1, xOff + 2) * w1) + (Unsafe.Add(ref t2, xOff + 2) * w2) + (Unsafe.Add(ref t3, xOff + 2) * w3);
            float sumA = (Unsafe.Add(ref t0, xOff + 3) * w0) + (Unsafe.Add(ref t1, xOff + 3) * w1) + (Unsafe.Add(ref t2, xOff + 3) * w2) + (Unsafe.Add(ref t3, xOff + 3) * w3);

            byte outA = (byte)Math.Clamp(MathF.Round(sumA), 0f, 255f);
            if (outA < 255) rowHasAlpha = true;
            if (outA == 0 || sumA <= 1e-4f)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), 0u);
                continue;
            }
            uint px = (uint)(byte)Math.Clamp(MathF.Round(sumR / sumA), 0f, 255f)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumG / sumA), 0f, 255f) << 8)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumB / sumA), 0f, 255f) << 16)
                | ((uint)outA << 24);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), px);
        }
        return rowHasAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RenderBicubicVerticalVector128Core(
        ref float t0, ref float t1, ref float t2, ref float t3, ref byte dRef,
        int x, int targetWidth, float w0, float w1, float w2, float w3)
    {
        bool rowHasAlpha = false;
        Vector128<float> vw0 = Vector128.Create(w0), vw1 = Vector128.Create(w1), vw2 = Vector128.Create(w2), vw3 = Vector128.Create(w3);
        Vector128<float> vZero = Vector128<float>.Zero, v255 = Vector128.Create(255f);
        for (; x < targetWidth; x++)
        {
            nuint fo = (nuint)(x * 4);
            Vector128<float> acc = Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t3, fo), vw3,
                Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t2, fo), vw2,
                Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t1, fo), vw1,
                Vector128.LoadUnsafe(ref t0, fo) * vw0)));
            float sumA = acc.GetElement(3);
            byte outA = (byte)Math.Clamp(MathF.Round(sumA), 0f, 255f);
            if (outA < 255) rowHasAlpha = true;
            if (outA == 0 || sumA <= 1e-4f || !float.IsFinite(sumA))
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, fo), 0u);
                continue;
            }
            Vector128<float> divided = acc / Vector128.Create(sumA);
            Vector128<float> rgb = Vector128.Min(v255, Vector128.Max(vZero, divided));
            Vector128<int> rgbI = Vector128.ConvertToInt32(Vector128.Round(rgb));
            uint px = (uint)rgbI.GetElement(0) | ((uint)rgbI.GetElement(1) << 8) | ((uint)rgbI.GetElement(2) << 16) | ((uint)outA << 24);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, fo), px);
        }
        return rowHasAlpha;
    }
}
