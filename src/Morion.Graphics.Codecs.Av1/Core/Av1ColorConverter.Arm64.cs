using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 8-bit 4:2:0 centered chroma ARM64 NEON (<see cref="AdvSimd"/>) 向量化色彩轉換核心（100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1ColorConverter
{
    private static int Process420RowAdvSimd(
        int x, int w, int cropX, int maxX,
        short intW0, short intW1, short intW2, short intW3,
        byte* yRow, byte* uRow0, byte* uRow1, byte* vRow0, byte* vRow1, byte* dstRow,
        int iYBias, int iYScale, int iUvBias, int iCrToR, int iCbToG, int iCrToG, int iCbToB)
    {
        if (x + 16 > w || (cropX + x) < 2 || (((cropX + x + 15) >> 1) >= maxX))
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
            Upsample16ChromaAdvSimd(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8,
                out Vector128<int> u0, out Vector128<int> u1, out Vector128<int> u2, out Vector128<int> u3);
            Upsample16ChromaAdvSimd(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8,
                out Vector128<int> v0, out Vector128<int> v1, out Vector128<int> v2, out Vector128<int> v3);

            Write4AdvSimd(dstRow + (x * 4), yRow + x, u0, v0, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Write4AdvSimd(dstRow + ((x + 4) * 4), yRow + x + 4, u1, v1, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Write4AdvSimd(dstRow + ((x + 8) * 4), yRow + x + 8, u2, v2, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            Write4AdvSimd(dstRow + ((x + 12) * 4), yRow + x + 12, u3, v3, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample16ChromaAdvSimd(
        byte* r0, byte* r1,
        Vector128<short> vw0, Vector128<short> vw1, Vector128<short> vw2, Vector128<short> vw3, Vector128<short> v8,
        out Vector128<int> o0, out Vector128<int> o1, out Vector128<int> o2, out Vector128<int> o3)
    {
        Vector128<short> c0m = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r0 - 1)).AsInt16();
        Vector128<short> c00 = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r0)).AsInt16();
        Vector128<short> c0p = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r0 + 1)).AsInt16();
        Vector128<short> c1m = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r1 - 1)).AsInt16();
        Vector128<short> c10 = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r1)).AsInt16();
        Vector128<short> c1p = AdvSimd.ZeroExtendWideningLower(Vector64.Load(r1 + 1)).AsInt16();

        Vector128<short> even8 = AdvSimd.ShiftRightArithmetic(
            AdvSimd.Add(
                AdvSimd.Add(AdvSimd.Add(AdvSimd.Multiply(vw0, c0m), AdvSimd.Multiply(vw1, c00)),
                            AdvSimd.Add(AdvSimd.Multiply(vw2, c1m), AdvSimd.Multiply(vw3, c10))),
                v8), 4);
        Vector128<short> odd8 = AdvSimd.ShiftRightArithmetic(
            AdvSimd.Add(
                AdvSimd.Add(AdvSimd.Add(AdvSimd.Multiply(vw1, c00), AdvSimd.Multiply(vw0, c0p)),
                            AdvSimd.Add(AdvSimd.Multiply(vw3, c10), AdvSimd.Multiply(vw2, c1p))),
                v8), 4);

        Vector128<short> lo16 = AdvSimd.Arm64.ZipLow(even8, odd8);
        Vector128<short> hi16 = AdvSimd.Arm64.ZipHigh(even8, odd8);
        o0 = AdvSimd.SignExtendWideningLower(lo16.GetLower());
        o1 = AdvSimd.SignExtendWideningUpper(lo16);
        o2 = AdvSimd.SignExtendWideningLower(hi16.GetLower());
        o3 = AdvSimd.SignExtendWideningUpper(hi16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write4AdvSimd(
        byte* dst, byte* ySrc, Vector128<int> uVec, Vector128<int> vVec,
        Vector128<int> vYBias, Vector128<int> vYScale, Vector128<int> vUvBias,
        Vector128<int> vCrR, Vector128<int> vCbG, Vector128<int> vCrG, Vector128<int> vCbB,
        Vector128<int> vHalf, Vector128<int> vZero, Vector128<int> v255, Vector128<int> vAlpha)
    {
        Vector128<int> yVec = Vector128.Create((int)ySrc[0], ySrc[1], ySrc[2], ySrc[3]);
        Vector128<int> yVal = AdvSimd.Multiply(AdvSimd.Subtract(yVec, vYBias), vYScale);
        Vector128<int> cb = AdvSimd.Subtract(uVec, vUvBias);
        Vector128<int> cr = AdvSimd.Subtract(vVec, vUvBias);
        Vector128<int> r = AdvSimd.Min(v255, AdvSimd.Max(vZero, AdvSimd.ShiftRightArithmetic(AdvSimd.Add(yVal, AdvSimd.Add(AdvSimd.Multiply(vCrR, cr), vHalf)), 16)));
        Vector128<int> g = AdvSimd.Min(v255, AdvSimd.Max(vZero, AdvSimd.ShiftRightArithmetic(AdvSimd.Add(yVal, AdvSimd.Add(AdvSimd.Add(AdvSimd.Multiply(vCbG, cb), AdvSimd.Multiply(vCrG, cr)), vHalf)), 16)));
        Vector128<int> b = AdvSimd.Min(v255, AdvSimd.Max(vZero, AdvSimd.ShiftRightArithmetic(AdvSimd.Add(yVal, AdvSimd.Add(AdvSimd.Multiply(vCbB, cb), vHalf)), 16)));
        Vector128<int> packed = AdvSimd.Or(AdvSimd.Or(r, g << 8), AdvSimd.Or(b << 16, vAlpha));
        AdvSimd.Store((int*)dst, packed);
    }
}
