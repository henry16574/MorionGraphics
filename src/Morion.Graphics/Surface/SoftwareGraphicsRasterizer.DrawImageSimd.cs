using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    /// <summary>
    /// 使用跨平台 <see cref="Vector128{T}"/> 加速不透明來源點陣圖之 16.16 定點雙線性縮放與不透明度混合（每次處理 4 像素）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawOpaqueScaledRowSimd(
        byte[] buffer,
        int dstRow,
        int x0,
        int x1,
        byte[] pxData,
        int iw,
        int ih,
        int row0,
        int row1,
        int wy,
        int fxStart16,
        int fxStep16,
        int maxFx16,
        int opA,
        bool isOpaqueSprite)
    {
        int count = x1 - x0;
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || count < 4) return false;
        if (ReferenceEquals(buffer, pxData)) return false;
        if (iw <= 0 || x0 < 0 || row0 < 0 || row1 < 0 || dstRow < 0 || wy < 0 || wy > 256 || opA < 0 || opA > 255)
            return false;
        if (maxFx16 < 0 || maxFx16 > ((iw - 1) << 16))
            return false;
        if ((long)fxStep16 == int.MinValue || Math.Abs(fxStep16) > (int.MaxValue >> 3))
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

        int wy0 = 256 - wy;
        int invOpA = 255 - opA;
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(pxData);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(buffer);

        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMaxFx = Vector128.Create(maxFx16);
        Vector128<int> vMaxSx = Vector128.Create(iw - 1);
        Vector128<int> vOne = Vector128.Create(1);
        Vector128<int> vFF = Vector128.Create(0xFF);
        Vector128<int> v256 = Vector128.Create(256);
        Vector128<int> vWy = Vector128.Create(wy);
        Vector128<int> vWy0 = Vector128.Create(wy0);
        Vector128<int> vRound = Vector128.Create(32768);
        Vector128<int> vAlphaByte = Vector128.Create(unchecked((int)0xFF000000));
        Vector128<int> vOpA = Vector128.Create(opA);
        Vector128<int> vInvOpA = Vector128.Create(invOpA);
        Vector128<int> v128 = Vector128.Create(128);
        Vector128<int> vStep4 = Vector128.Create(fxStep16 * 4);
        Vector128<int> vFx = Vector128.Create(
            fxStart16,
            fxStart16 + fxStep16,
            fxStart16 + (fxStep16 * 2),
            fxStart16 + (fxStep16 * 3));

        int px = x0;
        int di = dstRow + (x0 << 2);
        int lim4 = x1 - 3;

        for (; px < lim4; px += 4, di += 16, vFx += vStep4)
        {
            Vector128<int> fc = Vector128.Min(Vector128.Max(vFx, vZero), vMaxFx);
            Vector128<int> sx0 = fc >>> 16;
            Vector128<int> sx1 = Vector128.Min(sx0 + vOne, vMaxSx);
            Vector128<int> wx = (fc >>> 8) & vFF;
            Vector128<int> wx0 = v256 - wx;

            Vector128<int> w00 = wx0 * vWy0;
            Vector128<int> w10 = wx * vWy0;
            Vector128<int> w01 = wx0 * vWy;
            Vector128<int> w11 = wx * vWy;

            Vector128<int> sx0B = sx0 << 2;
            Vector128<int> sx1B = sx1 << 2;

            Vector128<int> c00 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(3)))).AsInt32();
            Vector128<int> c10 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(3)))).AsInt32();
            Vector128<int> c01 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(3)))).AsInt32();
            Vector128<int> c11 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(3)))).AsInt32();

            Vector128<int> r = (((c00 & vFF) * w00) + ((c10 & vFF) * w10) + ((c01 & vFF) * w01) + ((c11 & vFF) * w11) + vRound) >>> 16;
            Vector128<int> g = ((((c00 >>> 8) & vFF) * w00) + (((c10 >>> 8) & vFF) * w10) + (((c01 >>> 8) & vFF) * w01) + (((c11 >>> 8) & vFF) * w11) + vRound) >>> 16;
            Vector128<int> b = ((((c00 >>> 16) & vFF) * w00) + (((c10 >>> 16) & vFF) * w10) + (((c01 >>> 16) & vFF) * w01) + (((c11 >>> 16) & vFF) * w11) + vRound) >>> 16;

            ref byte dstPtr = ref Unsafe.Add(ref dstRef, di);
            if (isOpaqueSprite)
            {
                (r | (g << 8) | (b << 16) | vAlphaByte).AsByte().StoreUnsafe(ref dstPtr);
                continue;
            }

            Vector128<int> dst = Vector128.LoadUnsafe(ref dstPtr).AsInt32();
            if (Vector128.EqualsAll(dst & vAlphaByte, vAlphaByte))
            {
                Vector128<int> dr = dst & vFF;
                Vector128<int> dg = (dst >>> 8) & vFF;
                Vector128<int> db = (dst >>> 16) & vFF;

                Vector128<int> rr = (r * vOpA) + (dr * vInvOpA) + v128;
                Vector128<int> gg = (g * vOpA) + (dg * vInvOpA) + v128;
                Vector128<int> bb = (b * vOpA) + (db * vInvOpA) + v128;

                rr = (rr + (rr >>> 8)) >>> 8;
                gg = (gg + (gg >>> 8)) >>> 8;
                bb = (bb + (bb >>> 8)) >>> 8;

                (rr | (gg << 8) | (bb << 16) | vAlphaByte).AsByte().StoreUnsafe(ref dstPtr);
            }
            else
            {
                for (int k = 0; k < 4; k++)
                {
                    BlendPixel(buffer, di + (k << 2), new Color((byte)r.GetElement(k), (byte)g.GetElement(k), (byte)b.GetElement(k), (byte)opA));
                }
            }
        }

        // Handle remaining 0..3 tail pixels
        int fxTail = (int)((long)fxStart16 + ((long)(px - x0) * fxStep16));
        for (; px < x1; px++, fxTail += fxStep16, di += 4)
        {
            int fc = fxTail < 0 ? 0 : (fxTail > maxFx16 ? maxFx16 : fxTail);
            int sx0 = fc >> 16;
            int sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
            int wx = (fc >> 8) & 0xFF;
            int wx0 = 256 - wx;
            int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
            int o00 = row0 + (sx0 << 2), o10 = row0 + (sx1 << 2), o01 = row1 + (sx0 << 2), o11 = row1 + (sx1 << 2);

            byte r = (byte)(((pxData[o00] * w00) + (pxData[o10] * w10) + (pxData[o01] * w01) + (pxData[o11] * w11) + 32768) >> 16);
            byte g = (byte)(((pxData[o00 + 1] * w00) + (pxData[o10 + 1] * w10) + (pxData[o01 + 1] * w01) + (pxData[o11 + 1] * w11) + 32768) >> 16);
            byte b = (byte)(((pxData[o00 + 2] * w00) + (pxData[o10 + 2] * w10) + (pxData[o01 + 2] * w01) + (pxData[o11 + 2] * w11) + 32768) >> 16);

            if (isOpaqueSprite)
            {
                buffer[di] = r; buffer[di + 1] = g; buffer[di + 2] = b; buffer[di + 3] = 255;
            }
            else if (buffer[di + 3] == 255)
            {
                int rr = (r * opA) + (buffer[di] * invOpA) + 128;
                int gg = (g * opA) + (buffer[di + 1] * invOpA) + 128;
                int bb = (b * opA) + (buffer[di + 2] * invOpA) + 128;
                buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
                buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
                buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
            }
            else
            {
                BlendPixel(buffer, di, new Color(r, g, b, (byte)opA));
            }
        }

        return true;
    }

    /// <summary>
    /// 使用 AVX-512F / AVX2 / 跨平台 <see cref="Vector128{T}"/> 加速半透明來源點陣圖之預乘雙線性縮放與 SrcOver 混合。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawTranslucentScaledRowSimd(
        byte[] buffer,
        int dstRow,
        int x0,
        int x1,
        byte[] pxData,
        int iw,
        int ih,
        int row0,
        int row1,
        float wy,
        float opacity,
        int fxStart16,
        int fxStep16,
        int maxFx16)
    {
        if (!BitConverter.IsLittleEndian || x1 - x0 < 4) return false;
        if (Avx2.IsSupported && x1 - x0 >= 8 && TryDrawTranslucentScaledRowWideSimd(
            buffer, dstRow, x0, x1, pxData, iw, row0, row1, wy, opacity, fxStart16, fxStep16, maxFx16))
        {
            return true;
        }

        return TryDrawTranslucentScaledRow128Simd(
            buffer, dstRow, x0, x1, pxData, iw, row0, row1, wy, opacity, fxStart16, fxStep16, maxFx16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ConvertToInt32Round(Vector128<float> value)
        => Sse2.IsSupported
            ? Sse2.ConvertToVector128Int32(value)
            : Vector128.ConvertToInt32(Vector128.Round(value));

    /// <summary>
    /// 使用跨平台 <see cref="Vector128{T}"/> 加速半透明來源點陣圖之 4 像素預乘雙線性縮放與 SrcOver 混合（小型寬度與後備路徑）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawTranslucentScaledRow128Simd(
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
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || !float.IsFinite(opacity) || opacity > 1f || count < 4)
            return false;
        if (ReferenceEquals(buffer, pxData)) return false;
        if (opacity <= 0f) return true;
        if (iw <= 0 || x0 < 0 || row0 < 0 || row1 < 0 || dstRow < 0 || !float.IsFinite(wy))
            return false;
        if (maxFx16 < 0 || maxFx16 > ((iw - 1) << 16))
            return false;
        if ((long)fxStep16 == int.MinValue || Math.Abs(fxStep16) > (int.MaxValue >> 3))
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
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(pxData);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(buffer);

        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> vMaxFx = Vector128.Create(maxFx16);
        Vector128<int> vMaxSx = Vector128.Create(iw - 1);
        Vector128<int> vOne = Vector128.Create(1);
        Vector128<int> vFF = Vector128.Create(0xFF);
        Vector128<float> vInv256 = Vector128.Create(1f / 256f);
        Vector128<float> vOneF = Vector128.Create(1f);
        Vector128<float> vWy = Vector128.Create(wy);
        Vector128<float> vWy0 = Vector128.Create(wy0);
        Vector128<float> vOpacity = Vector128.Create(opacity);
        Vector128<float> vRgbScale = Vector128.Create(opacity * (1f / 255f));
        Vector128<float> vInv255 = Vector128.Create(1f / 255f);
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vEps = Vector128.Create(1e-4f);
        Vector128<float> vZeroF = Vector128<float>.Zero;
        Vector128<float> vHalfF = Vector128.Create(0.5f);
        Vector128<int> vAlphaMask = Vector128.Create(unchecked((int)0xFF000000));
        Vector128<int> vStep4 = Vector128.Create(fxStep16 * 4);
        Vector128<int> vFx = Vector128.Create(
            fxStart16,
            fxStart16 + fxStep16,
            fxStart16 + (fxStep16 * 2),
            fxStart16 + (fxStep16 * 3));

        int px = x0;
        int di = dstRow + (x0 << 2);
        int lim4 = x1 - 3;

        for (; px < lim4; px += 4, di += 16, vFx += vStep4)
        {
            Vector128<int> fc = Vector128.Min(Vector128.Max(vFx, vZero), vMaxFx);
            Vector128<int> sx0 = fc >>> 16;
            Vector128<int> sx1 = Vector128.Min(sx0 + vOne, vMaxSx);
            Vector128<float> wx = Vector128.ConvertToSingle((fc >>> 8) & vFF) * vInv256;
            Vector128<float> wx0 = vOneF - wx;

            Vector128<float> w00 = wx0 * vWy0;
            Vector128<float> w10 = wx * vWy0;
            Vector128<float> w01 = wx0 * vWy;
            Vector128<float> w11 = wx * vWy;

            Vector128<int> sx0B = sx0 << 2;
            Vector128<int> sx1B = sx1 << 2;

            Vector128<int> c00 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx0B.GetElement(3)))).AsInt32();
            Vector128<int> c10 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row0 + sx1B.GetElement(3)))).AsInt32();
            Vector128<int> c01 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx0B.GetElement(3)))).AsInt32();
            Vector128<int> c11 = Vector128.Create(
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(0))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(1))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(2))),
                Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, row1 + sx1B.GetElement(3)))).AsInt32();

            Vector128<float> a00w = Vector128.ConvertToSingle(c00 >>> 24) * w00;
            Vector128<float> a10w = Vector128.ConvertToSingle(c10 >>> 24) * w10;
            Vector128<float> a01w = Vector128.ConvertToSingle(c01 >>> 24) * w01;
            Vector128<float> a11w = Vector128.ConvertToSingle(c11 >>> 24) * w11;

            Vector128<float> aSum = (a00w + a10w) + (a01w + a11w);
            Vector128<float> outAF = Vector128.MinNative(aSum * vOpacity, v255);
            if (Vector128.LessThanOrEqualAll(outAF, vHalfF))
                continue;

            Vector128<float> rSum = Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle(c11 & vFF), a11w,
                Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle(c01 & vFF), a01w,
                    Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle(c10 & vFF), a10w,
                        Vector128.ConvertToSingle(c00 & vFF) * a00w)));
            Vector128<float> gSum = Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c11 >>> 8) & vFF), a11w,
                Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c01 >>> 8) & vFF), a01w,
                    Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c10 >>> 8) & vFF), a10w,
                        Vector128.ConvertToSingle((c00 >>> 8) & vFF) * a00w)));
            Vector128<float> bSum = Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c11 >>> 16) & vFF), a11w,
                Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c01 >>> 16) & vFF), a01w,
                    Vector128.MultiplyAddEstimate(Vector128.ConvertToSingle((c10 >>> 16) & vFF), a10w,
                        Vector128.ConvertToSingle((c00 >>> 16) & vFF) * a00w)));

            ref byte dstPtr = ref Unsafe.Add(ref dstRef, di);
            Vector128<int> dst = Vector128.LoadUnsafe(ref dstPtr).AsInt32();
            Vector128<int> dstA = dst & vAlphaMask;
            Vector128<int> activeMask = Vector128.GreaterThan(outAF, vHalfF).AsInt32();

            if (Vector128.EqualsAll(dstA, vAlphaMask))
            {
                Vector128<float> invSa = vOneF - (outAF * vInv255);
                Vector128<float> dr = Vector128.ConvertToSingle(dst & vFF);
                Vector128<float> dg = Vector128.ConvertToSingle((dst >>> 8) & vFF);
                Vector128<float> db = Vector128.ConvertToSingle((dst >>> 16) & vFF);

                Vector128<int> orI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(Vector128.MultiplyAddEstimate(rSum, vRgbScale, dr * invSa), vZeroF), v255));
                Vector128<int> ogI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(Vector128.MultiplyAddEstimate(gSum, vRgbScale, dg * invSa), vZeroF), v255));
                Vector128<int> obI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(Vector128.MultiplyAddEstimate(bSum, vRgbScale, db * invSa), vZeroF), v255));

                Vector128<int> packed = orI | (ogI << 8) | (obI << 16) | vAlphaMask;
                Vector128.ConditionalSelect(activeMask, packed, dst).AsByte().StoreUnsafe(ref dstPtr);
            }
            else if (Vector128.EqualsAll(dstA, vZero))
            {
                Vector128<float> rcpA = vOneF / Vector128.MaxNative(aSum, vEps);
                Vector128<int> srI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(rSum * rcpA, vZeroF), v255));
                Vector128<int> sgI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(gSum * rcpA, vZeroF), v255));
                Vector128<int> sbI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(bSum * rcpA, vZeroF), v255));
                Vector128<int> saI = ConvertToInt32Round(outAF);

                Vector128<int> packed = srI | (sgI << 8) | (sbI << 16) | (saI << 24);
                Vector128.ConditionalSelect(activeMask, packed, dst).AsByte().StoreUnsafe(ref dstPtr);
            }
            else
            {
                Vector128<float> rcpA = vOneF / Vector128.MaxNative(aSum, vEps);
                Vector128<int> srI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(rSum * rcpA, vZeroF), v255));
                Vector128<int> sgI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(gSum * rcpA, vZeroF), v255));
                Vector128<int> sbI = ConvertToInt32Round(Vector128.MinNative(Vector128.MaxNative(bSum * rcpA, vZeroF), v255));
                Vector128<int> saI = ConvertToInt32Round(outAF);
                for (int k = 0; k < 4; k++)
                {
                    int ak = saI.GetElement(k);
                    if (ak > 0)
                        BlendPixel(buffer, di + (k << 2), new Color((byte)srI.GetElement(k), (byte)sgI.GetElement(k), (byte)sbI.GetElement(k), (byte)ak));
                }
            }
        }

        // Tail pixels (0..3)
        int fxTail = (int)((long)fxStart16 + ((long)(px - x0) * fxStep16));
        for (; px < x1; px++, fxTail += fxStep16, di += 4)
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

        return true;
    }

    /// <summary>
    /// 分離式 AVX-512BW / AVX2 整圖雙線性縮放與不透明度混合快速路徑：
    /// 水平索引與權重表整張圖僅計算一次於堆疊，每列先做垂直線性混色至 <c>vRow</c>，再以零跨通道停頓的 <c>ulong</c> 相鄰像素讀取完成水平濾波與 SrcOver 合成。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawOpaqueScaledImageSimd(
        byte[] buffer,
        int bufW,
        int x0,
        int x1,
        int y0,
        int y1,
        byte[] pxData,
        int iw,
        int ih,
        RectF dest,
        RectF src,
        bool flipV,
        int fxStart16,
        int fxStep16,
        int maxFx16,
        int opA,
        bool isOpaqueSprite)
    {
        if (!Avx2.IsSupported) return false;

        int count = x1 - x0;
        if (count < 8 || count > 1024) return false;

        int fxEnd16 = fxStart16 + ((count - 1) * fxStep16);
        int fc0 = Math.Clamp(fxStart16, 0, maxFx16);
        int fc1 = Math.Clamp(fxEnd16, 0, maxFx16);
        int srcMinX = Math.Min(fc0 >> 16, fc1 >> 16);
        int srcMaxX = Math.Max(fc0 >> 16, fc1 >> 16);
        int validEnd = Math.Min(iw - 1, srcMaxX + 1);
        int srcCopyPixels = validEnd - srcMinX + 1;
        bool padRight = srcMaxX == iw - 1;
        int vRowPixels = srcCopyPixels + (padRight ? 1 : 0);
        if (vRowPixels > 1025 || srcCopyPixels > count * 3) return false;

        Span<int> sxByte = stackalloc int[count];
        Span<ulong> wxRep = stackalloc ulong[count];
        Span<byte> vRow = stackalloc byte[vRowPixels << 2];
        Span<byte> tmp8 = stackalloc byte[32];

        int fx = fxStart16;
        for (int i = 0; i < count; i++, fx += fxStep16)
        {
            int fc = fx < 0 ? 0 : (fx > maxFx16 ? maxFx16 : fx);
            sxByte[i] = ((fc >> 16) - srcMinX) << 2;
            uint wx = (uint)((fc >> 8) & 0xFF);
            wxRep[i] = 0x0001_0001_0001_0001UL * wx;
        }

        int invOpA = 255 - opA;
        int copyBytes = srcCopyPixels << 2;
        int srcMinByte = srcMinX << 2;
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(pxData);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref byte vRowRef = ref MemoryMarshal.GetReference(vRow);
        ref int sxRef = ref MemoryMarshal.GetReference(sxByte);
        ref ulong wxRef = ref MemoryMarshal.GetReference(wxRep);

        bool useAvx512 = Avx512BW.IsSupported;
        Vector512<byte> vZeroB512 = Vector512<byte>.Zero;
        Vector512<ushort> v128_512 = Vector512.Create((ushort)128);
        Vector512<ushort> v256_512 = Vector512.Create((ushort)256);
        Vector512<ushort> vOpA512 = Vector512.Create((ushort)opA);
        Vector512<ushort> vInvOpA512 = Vector512.Create((ushort)invOpA);

        Vector256<byte> vZeroB256 = Vector256<byte>.Zero;
        Vector256<ushort> v128_256 = Vector256.Create((ushort)128);
        Vector256<ushort> v256_256 = Vector256.Create((ushort)256);
        Vector256<ushort> vOpA256 = Vector256.Create((ushort)opA);
        Vector256<ushort> vInvOpA256 = Vector256.Create((ushort)invOpA);
        Vector256<int> vAlphaMask256 = Vector256.Create(unchecked((int)0xFF000000));
        Vector128<int> vAlphaMask128 = Vector128.Create(unchecked((int)0xFF000000));

        float invDestH = 1f / dest.Height;
        int dstStride = bufW << 2;
        int srcStride = iw << 2;

        for (int py = y0; py < y1; py++)
        {
            float v = (py + 0.5f - dest.Y) * invDestH;
            if (flipV) v = 1f - v;
            float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
            int sy0 = (int)fy;
            int sy1 = sy0 + 1 < ih ? sy0 + 1 : sy0;
            int wy = (int)(((fy - sy0) * 256f) + 0.5f);
            int wy0 = 256 - wy;
            int row0Off = (sy0 * srcStride) + srcMinByte;

            if (wy == 0 || sy0 == sy1)
            {
                pxData.AsSpan(row0Off, copyBytes).CopyTo(vRow);
            }
            else
            {
                int row1Off = (sy1 * srcStride) + srcMinByte;
                BlendVerticalRowSimd(
                    ref Unsafe.Add(ref srcBase, row0Off),
                    ref Unsafe.Add(ref srcBase, row1Off),
                    ref vRowRef,
                    copyBytes,
                    wy0,
                    wy,
                    useAvx512,
                    vZeroB512,
                    v128_512,
                    vZeroB256,
                    v128_256);
            }

            if (padRight)
            {
                uint lastPx = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref vRowRef, copyBytes - 4));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref vRowRef, copyBytes), lastPx);
            }

            int di = (py * dstStride) + (x0 << 2);
            int i = 0;

            if (useAvx512)
            {
                int lim8 = count - 7;
                for (; i < lim8; i += 8, di += 32)
                {
                    ulong q0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i)));
                    ulong q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 1)));
                    ulong q2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 2)));
                    ulong q3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 3)));
                    ulong q4 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 4)));
                    ulong q5 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 5)));
                    ulong q6 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 6)));
                    ulong q7 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 7)));

                    Vector256<float> lo = Vector256.Create(q0, q1, q2, q3).AsSingle();
                    Vector256<float> hi = Vector256.Create(q4, q5, q6, q7).AsSingle();
                    Vector256<byte> p0B = Avx2.Permute4x64(Avx.Shuffle(lo, hi, 0b10_00_10_00).AsUInt64(), 0b11_01_10_00).AsByte();
                    Vector256<byte> p1B = Avx2.Permute4x64(Avx.Shuffle(lo, hi, 0b11_01_11_01).AsUInt64(), 0b11_01_10_00).AsByte();

                    Vector512<ushort> p0W = Avx512BW.ConvertToVector512Int16(p0B).AsUInt16();
                    Vector512<ushort> p1W = Avx512BW.ConvertToVector512Int16(p1B).AsUInt16();
                    Vector512<ushort> vWx = Vector512.LoadUnsafe(ref Unsafe.As<ulong, ushort>(ref Unsafe.Add(ref wxRef, i)));
                    Vector512<ushort> vWx0 = Avx512BW.Subtract(v256_512, vWx);

                    Vector512<ushort> srcW = Avx512BW.ShiftRightLogical(
                        Avx512BW.Add(
                            Avx512BW.Add(Avx512BW.MultiplyLow(p0W, vWx0), Avx512BW.MultiplyLow(p1W, vWx)),
                            v128_512),
                        8);

                    ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
                    if (isOpaqueSprite)
                    {
                        Vector256<byte> packed = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(srcW.GetLower().AsInt16(), srcW.GetUpper().AsInt16()).AsUInt64(),
                            0b11_01_10_00).AsByte();
                        Avx2.Or(packed.AsInt32(), vAlphaMask256).AsByte().StoreUnsafe(ref dstPtr);
                        continue;
                    }

                    Vector256<byte> dstB = Vector256.LoadUnsafe(ref dstPtr);
                    if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dstB.AsInt32(), vAlphaMask256), vAlphaMask256).AsByte()) == -1)
                    {
                        Vector512<ushort> dstW = Avx512BW.ConvertToVector512Int16(dstB).AsUInt16();
                        Vector512<ushort> sum = Avx512BW.Add(
                            Avx512BW.Add(Avx512BW.MultiplyLow(srcW, vOpA512), Avx512BW.MultiplyLow(dstW, vInvOpA512)),
                            v128_512);
                        Vector512<ushort> outW = Avx512BW.ShiftRightLogical(
                            Avx512BW.Add(sum, Avx512BW.ShiftRightLogical(sum, 8)), 8);
                        Vector256<byte> packed = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(outW.GetLower().AsInt16(), outW.GetUpper().AsInt16()).AsUInt64(),
                            0b11_01_10_00).AsByte();
                        Avx2.Or(packed.AsInt32(), vAlphaMask256).AsByte().StoreUnsafe(ref dstPtr);
                    }
                    else
                    {
                        Vector256<byte> srcPacked = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(srcW.GetLower().AsInt16(), srcW.GetUpper().AsInt16()).AsUInt64(),
                            0b11_01_10_00).AsByte();
                        srcPacked.StoreUnsafe(ref MemoryMarshal.GetReference(tmp8));
                        for (int k = 0; k < 8; k++)
                        {
                            int tk = k << 2;
                            BlendPixel(buffer, di + tk, new Color(tmp8[tk], tmp8[tk + 1], tmp8[tk + 2], (byte)opA));
                        }
                    }
                }
            }

            int lim4 = count - 3;
            for (; i < lim4; i += 4, di += 16)
            {
                ulong q0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i)));
                ulong q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 1)));
                ulong q2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 2)));
                ulong q3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref vRowRef, Unsafe.Add(ref sxRef, i + 3)));

                Vector128<float> lo = Vector128.Create(q0, q1).AsSingle();
                Vector128<float> hi = Vector128.Create(q2, q3).AsSingle();
                Vector128<byte> p0B = Sse.Shuffle(lo, hi, 0b10_00_10_00).AsByte();
                Vector128<byte> p1B = Sse.Shuffle(lo, hi, 0b11_01_11_01).AsByte();

                Vector256<ushort> p0W = Avx2.ConvertToVector256Int16(p0B).AsUInt16();
                Vector256<ushort> p1W = Avx2.ConvertToVector256Int16(p1B).AsUInt16();
                Vector256<ushort> vWx = Vector256.LoadUnsafe(ref Unsafe.As<ulong, ushort>(ref Unsafe.Add(ref wxRef, i)));
                Vector256<ushort> vWx0 = Avx2.Subtract(v256_256, vWx);

                Vector256<ushort> srcW = Avx2.ShiftRightLogical(
                    Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(p0W, vWx0), Avx2.MultiplyLow(p1W, vWx)),
                        v128_256),
                    8);

                ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
                if (isOpaqueSprite)
                {
                    Vector128<byte> packed = Avx2.Permute4x64(
                        Avx2.PackUnsignedSaturate(srcW.AsInt16(), srcW.AsInt16()).AsUInt64(),
                        0b11_01_10_00).GetLower().AsByte();
                    Sse2.Or(packed.AsInt32(), vAlphaMask128).AsByte().StoreUnsafe(ref dstPtr);
                    continue;
                }

                Vector128<byte> dstB = Vector128.LoadUnsafe(ref dstPtr);
                if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(dstB.AsInt32(), vAlphaMask128), vAlphaMask128).AsByte()) == 0xFFFF)
                {
                    Vector256<ushort> dstW = Avx2.ConvertToVector256Int16(dstB).AsUInt16();
                    Vector256<ushort> sum = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(srcW, vOpA256), Avx2.MultiplyLow(dstW, vInvOpA256)),
                        v128_256);
                    Vector256<ushort> outW = Avx2.ShiftRightLogical(
                        Avx2.Add(sum, Avx2.ShiftRightLogical(sum, 8)), 8);
                    Vector128<byte> packed = Avx2.Permute4x64(
                        Avx2.PackUnsignedSaturate(outW.AsInt16(), outW.AsInt16()).AsUInt64(),
                        0b11_01_10_00).GetLower().AsByte();
                    Sse2.Or(packed.AsInt32(), vAlphaMask128).AsByte().StoreUnsafe(ref dstPtr);
                }
                else
                {
                    Vector128<byte> srcPacked = Avx2.Permute4x64(
                        Avx2.PackUnsignedSaturate(srcW.AsInt16(), srcW.AsInt16()).AsUInt64(),
                        0b11_01_10_00).GetLower().AsByte();
                    srcPacked.StoreUnsafe(ref MemoryMarshal.GetReference(tmp8));
                    for (int k = 0; k < 4; k++)
                    {
                        int tk = k << 2;
                        BlendPixel(buffer, di + tk, new Color(tmp8[tk], tmp8[tk + 1], tmp8[tk + 2], (byte)opA));
                    }
                }
            }

            for (; i < count; i++, di += 4)
            {
                int o = Unsafe.Add(ref sxRef, i);
                int wx = (int)(Unsafe.Add(ref wxRef, i) & 0xFFUL);
                int wx0 = 256 - wx;
                byte r = (byte)(((Unsafe.Add(ref vRowRef, o) * wx0) + (Unsafe.Add(ref vRowRef, o + 4) * wx) + 128) >> 8);
                byte g = (byte)(((Unsafe.Add(ref vRowRef, o + 1) * wx0) + (Unsafe.Add(ref vRowRef, o + 5) * wx) + 128) >> 8);
                byte b = (byte)(((Unsafe.Add(ref vRowRef, o + 2) * wx0) + (Unsafe.Add(ref vRowRef, o + 6) * wx) + 128) >> 8);
                if (isOpaqueSprite)
                {
                    buffer[di] = r; buffer[di + 1] = g; buffer[di + 2] = b; buffer[di + 3] = 255;
                }
                else if (buffer[di + 3] == 255)
                {
                    int rr = (r * opA) + (buffer[di] * invOpA) + 128;
                    int gg = (g * opA) + (buffer[di + 1] * invOpA) + 128;
                    int bb = (b * opA) + (buffer[di + 2] * invOpA) + 128;
                    buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
                    buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
                    buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
                }
                else
                {
                    BlendPixel(buffer, di, new Color(r, g, b, (byte)opA));
                }
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendVerticalRowSimd(
        ref byte r0Ref,
        ref byte r1Ref,
        ref byte dstRef,
        int bytes,
        int wy0,
        int wy,
        bool useAvx512,
        Vector512<byte> vZero512,
        Vector512<ushort> v128_512,
        Vector256<byte> vZero256,
        Vector256<ushort> v128_256)
    {
        int b = 0;
        if (useAvx512 && bytes >= 64)
        {
            Vector512<ushort> vWy0 = Vector512.Create((ushort)wy0);
            Vector512<ushort> vWy = Vector512.Create((ushort)wy);
            int lim64 = bytes - 63;
            for (; b < lim64; b += 64)
            {
                Vector512<byte> s0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref r0Ref, b));
                Vector512<byte> s1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref r1Ref, b));
                Vector512<ushort> lo = Avx512BW.ShiftRightLogical(
                    Avx512BW.Add(
                        Avx512BW.Add(
                            Avx512BW.MultiplyLow(Avx512BW.UnpackLow(s0, vZero512).AsUInt16(), vWy0),
                            Avx512BW.MultiplyLow(Avx512BW.UnpackLow(s1, vZero512).AsUInt16(), vWy)),
                        v128_512),
                    8);
                Vector512<ushort> hi = Avx512BW.ShiftRightLogical(
                    Avx512BW.Add(
                        Avx512BW.Add(
                            Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(s0, vZero512).AsUInt16(), vWy0),
                            Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(s1, vZero512).AsUInt16(), vWy)),
                        v128_512),
                    8);
                Avx512BW.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).StoreUnsafe(ref Unsafe.Add(ref dstRef, b));
            }
        }

        if (bytes - b >= 32)
        {
            Vector256<ushort> vWy0 = Vector256.Create((ushort)wy0);
            Vector256<ushort> vWy = Vector256.Create((ushort)wy);
            int lim32 = bytes - 31;
            for (; b < lim32; b += 32)
            {
                Vector256<byte> s0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r0Ref, b));
                Vector256<byte> s1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r1Ref, b));
                Vector256<ushort> lo = Avx2.ShiftRightLogical(
                    Avx2.Add(
                        Avx2.Add(
                            Avx2.MultiplyLow(Avx2.UnpackLow(s0, vZero256).AsUInt16(), vWy0),
                            Avx2.MultiplyLow(Avx2.UnpackLow(s1, vZero256).AsUInt16(), vWy)),
                        v128_256),
                    8);
                Vector256<ushort> hi = Avx2.ShiftRightLogical(
                    Avx2.Add(
                        Avx2.Add(
                            Avx2.MultiplyLow(Avx2.UnpackHigh(s0, vZero256).AsUInt16(), vWy0),
                            Avx2.MultiplyLow(Avx2.UnpackHigh(s1, vZero256).AsUInt16(), vWy)),
                        v128_256),
                    8);
                Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).StoreUnsafe(ref Unsafe.Add(ref dstRef, b));
            }
        }

        for (; b < bytes; b++)
        {
            Unsafe.Add(ref dstRef, b) = (byte)(((Unsafe.Add(ref r0Ref, b) * wy0) + (Unsafe.Add(ref r1Ref, b) * wy) + 128) >> 8);
        }
    }
}
