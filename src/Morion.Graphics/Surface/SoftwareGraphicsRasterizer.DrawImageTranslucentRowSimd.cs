using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    private static void DrawTranslucentStripRowFallback(
        byte[] buffer, int dstStride, int sx0, int sx1, int y0, int y1,
        byte[] pxData, int iw, int ih, RectF dest, RectF src, bool flipV,
        float opacity, int fxStart16, int fxStep16, int maxFx16)
    {
        float invDestH = 1f / dest.Height;
        int srcStride = iw << 2;
        for (int py = y0; py < y1; py++)
        {
            float v = (py + 0.5f - dest.Y) * invDestH;
            if (flipV) v = 1f - v;
            float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
            int sy0 = (int)fy;
            int sy1 = sy0 + 1 < ih ? sy0 + 1 : sy0;
            float wy = fy - sy0;
            int rowByte = py * dstStride;
            int row0 = sy0 * srcStride;
            int row1 = sy1 * srcStride;
            if (!TryDrawTranslucentScaledRowSimd(
                buffer, rowByte, sx0, sx1, pxData, iw, ih, row0, row1, wy, opacity, fxStart16, fxStep16, maxFx16))
            {
                DrawTranslucentScaledRowScalar(
                    buffer, rowByte, sx0, sx1, pxData, iw, row0, row1, wy, opacity, fxStart16, fxStep16, maxFx16);
            }
        }
    }

    /// <summary>
    /// 單列半透明雙線性縮放之 AVX-512F（16 像素）與 AVX2（8 像素）直接採樣快速路徑，
    /// 適用於重度水平縮小或寬度大於 8 但未進入分離式整圖快取路徑之列。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawTranslucentScaledRowWideSimd(
        byte[] buffer,
        int dstRow,
        int x0,
        int x1,
        byte[] pxData,
        int iw,
        int row0,
        int row1,
        float wy,
        float opacity,
        int fxStart16,
        int fxStep16,
        int maxFx16)
    {
        int count = x1 - x0;
        if (!BitConverter.IsLittleEndian || !Avx2.IsSupported || !float.IsFinite(opacity) || opacity > 1f || count < 8)
            return false;
        if (opacity <= 0f) return true;
        if (iw <= 0 || x0 < 0 || row0 < 0 || row1 < 0 || dstRow < 0 || !float.IsFinite(wy))
            return false;
        if (maxFx16 < 0 || maxFx16 > ((iw - 1) << 16))
            return false;
        if ((long)fxStep16 == int.MinValue || Math.Abs(fxStep16) > (int.MaxValue >> 4))
            return false;

        long fxEnd = (long)fxStart16 + ((long)(count - 1) * fxStep16);
        if (fxEnd < int.MinValue || fxEnd > int.MaxValue)
            return false;

        long minSrcLen = (long)Math.Max(row0, row1) + (iw * 4L);
        long minDstLen = (long)dstRow + (x1 * 4L);
        if (minSrcLen > int.MaxValue || minDstLen > int.MaxValue ||
            pxData.Length < minSrcLen || buffer.Length < minDstLen)
        {
            return false;
        }

        float wy0 = 1f - wy;
        float rgbScale = opacity * (1f / 255f);
        bool useFma = Fma.IsSupported;
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(pxData);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(buffer);

        int px = x0;
        int di = dstRow + (x0 << 2);
        int fxCur = fxStart16;

        Span<int> tmpSx0 = stackalloc int[16];
        Span<int> tmpSx1 = stackalloc int[16];
        Span<int> tmpSr = stackalloc int[16];
        Span<int> tmpSg = stackalloc int[16];
        Span<int> tmpSb = stackalloc int[16];
        Span<int> tmpSa = stackalloc int[16];
        ref int sx0Ref = ref MemoryMarshal.GetReference(tmpSx0);
        ref int sx1Ref = ref MemoryMarshal.GetReference(tmpSx1);

        if (Avx512F.IsSupported && count >= 16)
        {
            Vector512<int> vZero = Vector512<int>.Zero;
            Vector512<int> vMaxFx = Vector512.Create(maxFx16);
            Vector512<int> vMaxSx = Vector512.Create(iw - 1);
            Vector512<int> vOne = Vector512.Create(1);
            Vector512<int> vFF = Vector512.Create(0xFF);
            Vector512<int> vAlphaMask = Vector512.Create(unchecked((int)0xFF000000));
            Vector512<float> vInv256 = Vector512.Create(1f / 256f);
            Vector512<float> vOneF = Vector512.Create(1f);
            Vector512<float> vWy = Vector512.Create(wy);
            Vector512<float> vWy0 = Vector512.Create(wy0);
            Vector512<float> vOpacity = Vector512.Create(opacity);
            Vector512<float> vRgbScale = Vector512.Create(rgbScale);
            Vector512<float> vInv255 = Vector512.Create(1f / 255f);
            Vector512<float> v255 = Vector512.Create(255f);
            Vector512<float> vEps = Vector512.Create(1e-4f);
            Vector512<float> vZeroF = Vector512<float>.Zero;
            Vector512<float> vHalfF = Vector512.Create(0.5f);
            Vector512<int> vLaneOffsets = Vector512.Create(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
            Vector512<int> vFx = Avx512F.Add(Vector512.Create(fxCur), Avx512F.MultiplyLow(vLaneOffsets, Vector512.Create(fxStep16)));
            Vector512<int> vStep16 = Vector512.Create(fxStep16 * 16);

            int lim16 = x1 - 15;
            for (; px < lim16; px += 16, di += 64, fxCur += fxStep16 * 16, vFx = Avx512F.Add(vFx, vStep16))
            {
                Vector512<int> fc = Avx512F.Min(Avx512F.Max(vFx, vZero), vMaxFx);
                Vector512<int> sx0 = Avx512F.ShiftRightLogical(fc, 16);
                Vector512<int> sx1 = Avx512F.Min(Avx512F.Add(sx0, vOne), vMaxSx);
                Avx512F.ShiftLeftLogical(sx0, 2).StoreUnsafe(ref sx0Ref);
                Avx512F.ShiftLeftLogical(sx1, 2).StoreUnsafe(ref sx1Ref);

                Vector512<float> wx = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(fc, 8), vFF)), vInv256);
                Vector512<float> wx0 = Avx512F.Subtract(vOneF, wx);
                Vector512<float> w00 = Avx512F.Multiply(wx0, vWy0);
                Vector512<float> w10 = Avx512F.Multiply(wx, vWy0);
                Vector512<float> w01 = Avx512F.Multiply(wx0, vWy);
                Vector512<float> w11 = Avx512F.Multiply(wx, vWy);

                Vector512<int> c00 = GatherRow16(ref srcRef, row0, ref sx0Ref);
                Vector512<int> c10 = GatherRow16(ref srcRef, row0, ref sx1Ref);
                Vector512<int> c01 = GatherRow16(ref srcRef, row1, ref sx0Ref);
                Vector512<int> c11 = GatherRow16(ref srcRef, row1, ref sx1Ref);

                Vector512<float> a00w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(c00, 24)), w00);
                Vector512<float> a10w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(c10, 24)), w10);
                Vector512<float> a01w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(c01, 24)), w01);
                Vector512<float> a11w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(c11, 24)), w11);

                Vector512<float> aSum = Avx512F.Add(Avx512F.Add(a00w, a10w), Avx512F.Add(a01w, a11w));
                Vector512<float> outAF = Avx512F.Min(Avx512F.Multiply(aSum, vOpacity), v255);
                if (Vector512.LessThanOrEqualAll(outAF, vHalfF))
                    continue;

                Vector512<float> rSum = Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(c11, vFF)), a11w,
                    Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(c01, vFF)), a01w,
                        Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(c10, vFF)), a10w,
                            Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.And(c00, vFF)), a00w))));
                Vector512<float> gSum = Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c11, 8), vFF)), a11w,
                    Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c01, 8), vFF)), a01w,
                        Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c10, 8), vFF)), a10w,
                            Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c00, 8), vFF)), a00w))));
                Vector512<float> bSum = Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c11, 16), vFF)), a11w,
                    Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c01, 16), vFF)), a01w,
                        Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c10, 16), vFF)), a10w,
                            Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(c00, 16), vFF)), a00w))));

                ref byte dstPtr = ref Unsafe.Add(ref dstRef, di);
                Vector512<int> dst = Vector512.LoadUnsafe(ref dstPtr).AsInt32();
                Vector512<int> dstA = Avx512F.And(dst, vAlphaMask);
                Vector512<float> activeMask = Avx512F.CompareGreaterThan(outAF, vHalfF);

                if (Vector512.EqualsAll(dstA, vAlphaMask))
                {
                    Vector512<float> invSa = Avx512F.Subtract(vOneF, Avx512F.Multiply(outAF, vInv255));
                    Vector512<float> dr = Avx512F.ConvertToVector512Single(Avx512F.And(dst, vFF));
                    Vector512<float> dg = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dst, 8), vFF));
                    Vector512<float> db = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dst, 16), vFF));

                    Vector512<int> orI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(rSum, vRgbScale, Avx512F.Multiply(dr, invSa)), vZeroF), v255));
                    Vector512<int> ogI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(gSum, vRgbScale, Avx512F.Multiply(dg, invSa)), vZeroF), v255));
                    Vector512<int> obI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(bSum, vRgbScale, Avx512F.Multiply(db, invSa)), vZeroF), v255));

                    Vector512<int> packed = Avx512F.Or(
                        Avx512F.Or(orI, Avx512F.ShiftLeftLogical(ogI, 8)),
                        Avx512F.Or(Avx512F.ShiftLeftLogical(obI, 16), vAlphaMask));
                    Vector512.ConditionalSelect(activeMask.AsInt32(), packed, dst).AsByte().StoreUnsafe(ref dstPtr);
                }
                else
                {
                    Vector512<float> invA = Avx512F.Divide(vOneF, Avx512F.Max(aSum, vEps));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(rSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSr));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(gSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSg));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(bSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSb));
                    Avx512F.ConvertToVector512Int32(outAF).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSa));
                    for (int k = 0; k < 16; k++)
                    {
                        int ak = tmpSa[k];
                        if (ak > 0)
                            BlendPixel(buffer, di + (k << 2), new Color((byte)tmpSr[k], (byte)tmpSg[k], (byte)tmpSb[k], (byte)ak));
                    }
                }
            }
        }

        if (x1 - px >= 8)
        {
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> vMaxFx = Vector256.Create(maxFx16);
            Vector256<int> vMaxSx = Vector256.Create(iw - 1);
            Vector256<int> vOne = Vector256.Create(1);
            Vector256<int> vFF = Vector256.Create(0xFF);
            Vector256<int> vAlphaMask = Vector256.Create(unchecked((int)0xFF000000));
            Vector256<float> vInv256 = Vector256.Create(1f / 256f);
            Vector256<float> vOneF = Vector256.Create(1f);
            Vector256<float> vWy = Vector256.Create(wy);
            Vector256<float> vWy0 = Vector256.Create(wy0);
            Vector256<float> vOpacity = Vector256.Create(opacity);
            Vector256<float> vRgbScale = Vector256.Create(rgbScale);
            Vector256<float> vInv255 = Vector256.Create(1f / 255f);
            Vector256<float> v255 = Vector256.Create(255f);
            Vector256<float> vEps = Vector256.Create(1e-4f);
            Vector256<float> vZeroF = Vector256<float>.Zero;
            Vector256<float> vHalfF = Vector256.Create(0.5f);
            Vector256<int> vStep8 = Vector256.Create(fxStep16 * 8);
            Vector256<int> vFx = Vector256.Create(
                fxCur, fxCur + fxStep16, fxCur + (fxStep16 * 2), fxCur + (fxStep16 * 3),
                fxCur + (fxStep16 * 4), fxCur + (fxStep16 * 5), fxCur + (fxStep16 * 6), fxCur + (fxStep16 * 7));

            int lim8 = x1 - 7;
            for (; px < lim8; px += 8, di += 32, fxCur += fxStep16 * 8, vFx = Avx2.Add(vFx, vStep8))
            {
                Vector256<int> fc = Avx2.Min(Avx2.Max(vFx, vZero), vMaxFx);
                Vector256<int> sx0 = Avx2.ShiftRightLogical(fc, 16);
                Vector256<int> sx1 = Avx2.Min(Avx2.Add(sx0, vOne), vMaxSx);
                Avx2.ShiftLeftLogical(sx0, 2).StoreUnsafe(ref sx0Ref);
                Avx2.ShiftLeftLogical(sx1, 2).StoreUnsafe(ref sx1Ref);

                Vector256<float> wx = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(fc, 8), vFF)), vInv256);
                Vector256<float> wx0 = Avx.Subtract(vOneF, wx);
                Vector256<float> w00 = Avx.Multiply(wx0, vWy0);
                Vector256<float> w10 = Avx.Multiply(wx, vWy0);
                Vector256<float> w01 = Avx.Multiply(wx0, vWy);
                Vector256<float> w11 = Avx.Multiply(wx, vWy);

                Vector256<int> c00 = GatherRow8(ref srcRef, row0, ref sx0Ref);
                Vector256<int> c10 = GatherRow8(ref srcRef, row0, ref sx1Ref);
                Vector256<int> c01 = GatherRow8(ref srcRef, row1, ref sx0Ref);
                Vector256<int> c11 = GatherRow8(ref srcRef, row1, ref sx1Ref);

                Vector256<float> a00w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(c00, 24)), w00);
                Vector256<float> a10w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(c10, 24)), w10);
                Vector256<float> a01w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(c01, 24)), w01);
                Vector256<float> a11w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(c11, 24)), w11);

                Vector256<float> aSum = Avx.Add(Avx.Add(a00w, a10w), Avx.Add(a01w, a11w));
                Vector256<float> outAF = Avx.Min(Avx.Multiply(aSum, vOpacity), v255);
                if (Avx.MoveMask(Avx.CompareLessThanOrEqual(outAF, vHalfF)) == 0xFF)
                    continue;

                Vector256<float> rSum = Avx.Add(
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(c00, vFF)), a00w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(c10, vFF)), a10w)),
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(c01, vFF)), a01w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(c11, vFF)), a11w)));
                Vector256<float> gSum = Avx.Add(
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c00, 8), vFF)), a00w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c10, 8), vFF)), a10w)),
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c01, 8), vFF)), a01w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c11, 8), vFF)), a11w)));
                Vector256<float> bSum = Avx.Add(
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c00, 16), vFF)), a00w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c10, 16), vFF)), a10w)),
                    Avx.Add(Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c01, 16), vFF)), a01w),
                            Avx.Multiply(Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(c11, 16), vFF)), a11w)));

                ref byte dstPtr = ref Unsafe.Add(ref dstRef, di);
                Vector256<int> dst = Vector256.LoadUnsafe(ref dstPtr).AsInt32();
                Vector256<float> activeMask = Avx.CompareGreaterThan(outAF, vHalfF);

                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dst, vAlphaMask), vAlphaMask).AsByte()) == -1)
                {
                    Vector256<float> invSa = Avx.Subtract(vOneF, Avx.Multiply(outAF, vInv255));
                    Vector256<float> dr = Avx.ConvertToVector256Single(Avx2.And(dst, vFF));
                    Vector256<float> dg = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dst, 8), vFF));
                    Vector256<float> db = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dst, 16), vFF));

                    Vector256<float> outR = useFma
                        ? Fma.MultiplyAdd(rSum, vRgbScale, Avx.Multiply(dr, invSa))
                        : Avx.Add(Avx.Multiply(rSum, vRgbScale), Avx.Multiply(dr, invSa));
                    Vector256<float> outG = useFma
                        ? Fma.MultiplyAdd(gSum, vRgbScale, Avx.Multiply(dg, invSa))
                        : Avx.Add(Avx.Multiply(gSum, vRgbScale), Avx.Multiply(dg, invSa));
                    Vector256<float> outB = useFma
                        ? Fma.MultiplyAdd(bSum, vRgbScale, Avx.Multiply(db, invSa))
                        : Avx.Add(Avx.Multiply(bSum, vRgbScale), Avx.Multiply(db, invSa));

                    Vector256<int> orI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outR, vZeroF), v255));
                    Vector256<int> ogI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outG, vZeroF), v255));
                    Vector256<int> obI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outB, vZeroF), v255));

                    Vector256<int> packed = Avx2.Or(
                        Avx2.Or(orI, Avx2.ShiftLeftLogical(ogI, 8)),
                        Avx2.Or(Avx2.ShiftLeftLogical(obI, 16), vAlphaMask));
                    Avx.BlendVariable(dst.AsSingle(), packed.AsSingle(), activeMask).AsByte().StoreUnsafe(ref dstPtr);
                }
                else
                {
                    Vector256<float> invA = Avx.Divide(vOneF, Avx.Max(aSum, vEps));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(rSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSr));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(gSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSg));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(bSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSb));
                    Avx.ConvertToVector256Int32(outAF).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSa));
                    for (int k = 0; k < 8; k++)
                    {
                        int ak = tmpSa[k];
                        if (ak > 0)
                            BlendPixel(buffer, di + (k << 2), new Color((byte)tmpSr[k], (byte)tmpSg[k], (byte)tmpSb[k], (byte)ak));
                    }
                }
            }
        }

        if (px < x1)
        {
            if (x1 - px >= 4)
            {
                TryDrawTranslucentScaledRow128Simd(
                    buffer, dstRow, px, x1, pxData, iw, row0, row1, wy, opacity, fxCur, fxStep16, maxFx16);
            }
            else
            {
                DrawTranslucentScaledRowScalar(
                    buffer, dstRow, px, x1, pxData, iw, row0, row1, wy, opacity, fxCur, fxStep16, maxFx16);
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadPixel(ref byte srcRef, int rowOff, ref int sxByteRef, int lane)
        => Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, rowOff + Unsafe.Add(ref sxByteRef, lane)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> GatherRow16(ref byte srcRef, int rowOff, ref int sxByteRef)
        => Vector512.Create(
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 0), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 1),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 2), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 3),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 4), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 5),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 6), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 7),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 8), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 9),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 10), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 11),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 12), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 13),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 14), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 15)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> GatherRow8(ref byte srcRef, int rowOff, ref int sxByteRef)
        => Vector256.Create(
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 0), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 1),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 2), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 3),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 4), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 5),
            ReadPixel(ref srcRef, rowOff, ref sxByteRef, 6), ReadPixel(ref srcRef, rowOff, ref sxByteRef, 7)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawTranslucentScaledRowScalar(
        byte[] buffer,
        int dstRow,
        int x0,
        int x1,
        byte[] pxData,
        int iw,
        int row0,
        int row1,
        float wy,
        float opacity,
        int fxStart16,
        int fxStep16,
        int maxFx16)
    {
        float wy0 = 1f - wy;
        int fxTail = fxStart16;
        int di = dstRow + (x0 << 2);
        for (int px = x0; px < x1; px++, fxTail += fxStep16, di += 4)
        {
            int fc = fxTail < 0 ? 0 : (fxTail > maxFx16 ? maxFx16 : fxTail);
            int sx0 = fc >> 16, sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
            float wx = ((fc >> 8) & 0xFF) / 256f, wx0 = 1f - wx;

            int i00 = row0 + (sx0 << 2), i10 = row0 + (sx1 << 2);
            int i01 = row1 + (sx0 << 2), i11 = row1 + (sx1 << 2);
            float w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;

            float a00 = pxData[i00 + 3], a10 = pxData[i10 + 3], a01 = pxData[i01 + 3], a11 = pxData[i11 + 3];
            float aSum = (a00 * w00) + (a10 * w10) + (a01 * w01) + (a11 * w11);
            byte outA = (byte)Math.Clamp(MathF.Round(aSum * opacity), 0f, 255f);
            if (outA == 0 || aSum <= 1e-4f) continue;

            byte r = (byte)Math.Clamp(MathF.Round(((pxData[i00] * a00 * w00) + (pxData[i10] * a10 * w10) + (pxData[i01] * a01 * w01) + (pxData[i11] * a11 * w11)) / aSum), 0f, 255f);
            byte g = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 1] * a00 * w00) + (pxData[i10 + 1] * a10 * w10) + (pxData[i01 + 1] * a01 * w01) + (pxData[i11 + 1] * a11 * w11)) / aSum), 0f, 255f);
            byte b = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 2] * a00 * w00) + (pxData[i10 + 2] * a10 * w10) + (pxData[i01 + 2] * a01 * w01) + (pxData[i11 + 2] * a11 * w11)) / aSum), 0f, 255f);
            BlendPixel(buffer, di, new Color(r, g, b, outA));
        }
    }
}
