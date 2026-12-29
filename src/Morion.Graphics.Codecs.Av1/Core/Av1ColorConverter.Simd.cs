using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 平行化與 AVX-512F / AVX2 全向量化色彩轉換核心（8-bit 4:2:0 centered chroma，100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1ColorConverter
{
    private struct Color420Dispatch
    {
        public byte* Y, U, V, Rgba;
        public int CropX, CropY, W, H, YStride, YOrigin, UvStride, UvOrigin, MaxX, MaxY, Band;
        public int IYScale, ICrToR, ICbToB, ICbToG, ICrToG, IYBias, IUvBias;
    }

    private static void Convert420CenteredByteSimd(
        Av1FrameBuffer<byte> frame,
        int cropX, int cropY, int w, int h,
        int iYScale, int iCrToR, int iCbToB, int iCbToG, int iCrToG,
        int iYBias, int iUvBias, Span<byte> rgba)
    {
        byte[] yArr = frame.PlaneY.RawArray;
        byte[] uArr = frame.PlaneU!.RawArray;
        byte[] vArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride;
        int yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride;
        int uvOrigin = frame.PlaneU.OriginOffset;
        int maxX = ((frame.UpscaledWidth + 1) >> 1) - 1;
        int maxY = ((frame.Height + 1) >> 1) - 1;
        const int band = 16;

        fixed (byte* pY = yArr, pU = uArr, pV = vArr, pRgba = rgba)
        {
            var disp = new Color420Dispatch
            {
                Y = pY, U = pU, V = pV, Rgba = pRgba,
                CropX = cropX, CropY = cropY, W = w, H = h,
                YStride = yStride, YOrigin = yOrigin,
                UvStride = uvStride, UvOrigin = uvOrigin,
                MaxX = maxX, MaxY = maxY, Band = band,
                IYScale = iYScale, ICrToR = iCrToR, ICbToB = iCbToB,
                ICbToG = iCbToG, ICrToG = iCrToG,
                IYBias = iYBias, IUvBias = iUvBias
            };

            if (w * h >= 262144)
            {
                int nBands = (h + band - 1) / band;
                Av1WorkerPool.Shared.ParallelFor(nBands, &RunColor420Band, null, (nint)(&disp));
            }
            else
            {
                for (int y = 0; y < h; y++)
                    Process420Row(&disp, y);
            }
        }
    }

    private static void RunColor420Band(int bi, object? _, nint statePtr)
    {
        Color420Dispatch* d = (Color420Dispatch*)statePtr;
        int yStart = bi * d->Band;
        int yStop = Math.Min(d->H, yStart + d->Band);
        for (int y = yStart; y < yStop; y++)
            Process420Row(d, y);
    }

    private static void Process420Row(Color420Dispatch* d, int y)
    {
        byte* yPtr = d->Y;
        byte* uPtr = d->U;
        byte* vPtr = d->V;
        byte* dPtr = d->Rgba;

        int cropX = d->CropX, cropY = d->CropY, w = d->W;
        int yStride = d->YStride, yOrigin = d->YOrigin;
        int uvStride = d->UvStride, uvOrigin = d->UvOrigin;
        int maxX = d->MaxX, maxY = d->MaxY;
        int iYBias = d->IYBias, iYScale = d->IYScale, iUvBias = d->IUvBias;
        int iCrToR = d->ICrToR, iCbToB = d->ICbToB, iCbToG = d->ICbToG, iCrToG = d->ICrToG;

        int sy = cropY + y;
        int yPos = (sy * 2) - 1;
        int uy0 = Math.Clamp(yPos >> 2, 0, maxY);
        int uy1 = Math.Clamp(uy0 + 1, 0, maxY);
        int wy = Math.Clamp(yPos - (uy0 << 2), 0, 4);
        int iwy = 4 - wy;

        byte* yRow = yPtr + yOrigin + (sy * yStride) + cropX;
        byte* uRow0 = uPtr + uvOrigin + (uy0 * uvStride);
        byte* uRow1 = uPtr + uvOrigin + (uy1 * uvStride);
        byte* vRow0 = vPtr + uvOrigin + (uy0 * uvStride);
        byte* vRow1 = vPtr + uvOrigin + (uy1 * uvStride);
        byte* dstRow = dPtr + (y * w * 4);

        int x = 0;
        if (cropX == 0 && w > 0)
        {
            Write420Scalar(0, cropX, maxX, iwy, wy, yRow, uRow0, uRow1, vRow0, vRow1, dstRow, iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
            x = 1;
        }
        while (x < w && (((cropX + x) & 1) != 0 || ((cropX + x) >> 1) >= maxX))
        {
            if (((cropX + x) >> 1) >= maxX) break;
            Write420Scalar(x++, cropX, maxX, iwy, wy, yRow, uRow0, uRow1, vRow0, vRow1, dstRow, iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
        }

        short intW0 = (short)(1 * iwy);
        short intW1 = (short)(3 * iwy);
        short intW2 = (short)(1 * wy);
        short intW3 = (short)(3 * wy);

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && Sse41.IsSupported && x + 32 <= w && (cropX + x) >= 2 && (((cropX + x + 31) >> 1) < maxX))
        {
            Vector256<short> vw0 = Vector256.Create(intW0);
            Vector256<short> vw1 = Vector256.Create(intW1);
            Vector256<short> vw2 = Vector256.Create(intW2);
            Vector256<short> vw3 = Vector256.Create(intW3);
            Vector256<short> v8 = Vector256.Create((short)8);
            Vector512<int> vYBias = Vector512.Create(iYBias);
            Vector512<int> vYScale = Vector512.Create(iYScale);
            Vector512<int> vUvBias = Vector512.Create(iUvBias);
            Vector512<int> vCrR = Vector512.Create(iCrToR);
            Vector512<int> vCbB = Vector512.Create(iCbToB);
            Vector512<int> vCbG = Vector512.Create(iCbToG);
            Vector512<int> vCrG = Vector512.Create(iCrToG);
            Vector512<int> vHalf = Vector512.Create(32768);
            Vector512<int> v255 = Vector512.Create(255);
            Vector512<int> vZero = Vector512<int>.Zero;
            Vector512<int> vAlpha = Vector512.Create(unchecked((int)0xFF000000));

            for (; x + 32 <= w && (((cropX + x + 31) >> 1) < maxX); x += 32)
            {
                int k = (cropX + x) >> 1;
                Upsample32Chroma(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector512<int> uLo, out Vector512<int> uHi);
                Upsample32Chroma(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector512<int> vLo, out Vector512<int> vHi);

                Write16Avx512(dstRow + (x * 4), yRow + x, uLo, vLo, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                Write16Avx512(dstRow + ((x + 16) * 4), yRow + x + 16, uHi, vHi, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            }
        }
        if (BitConverter.IsLittleEndian && Avx512F.IsSupported && Sse41.IsSupported && x + 16 <= w && (cropX + x) >= 2 && (((cropX + x + 15) >> 1) < maxX))
        {
            Vector128<short> vw0 = Vector128.Create(intW0);
            Vector128<short> vw1 = Vector128.Create(intW1);
            Vector128<short> vw2 = Vector128.Create(intW2);
            Vector128<short> vw3 = Vector128.Create(intW3);
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector512<int> vYBias = Vector512.Create(iYBias);
            Vector512<int> vYScale = Vector512.Create(iYScale);
            Vector512<int> vUvBias = Vector512.Create(iUvBias);
            Vector512<int> vCrR = Vector512.Create(iCrToR);
            Vector512<int> vCbB = Vector512.Create(iCbToB);
            Vector512<int> vCbG = Vector512.Create(iCbToG);
            Vector512<int> vCrG = Vector512.Create(iCrToG);
            Vector512<int> vHalf = Vector512.Create(32768);
            Vector512<int> v255 = Vector512.Create(255);
            Vector512<int> vZero = Vector512<int>.Zero;
            Vector512<int> vAlpha = Vector512.Create(unchecked((int)0xFF000000));

            for (; x + 16 <= w && (((cropX + x + 15) >> 1) < maxX); x += 16)
            {
                int k = (cropX + x) >> 1;
                Vector512<int> uVec = Upsample16Chroma(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8);
                Vector512<int> vVec = Upsample16Chroma(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8);
                Write16Avx512(dstRow + (x * 4), yRow + x, uVec, vVec, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            }
        }
        else if (BitConverter.IsLittleEndian && Avx2.IsSupported && Sse41.IsSupported && x + 16 <= w && (cropX + x) >= 2 && (((cropX + x + 15) >> 1) < maxX))
        {
            Vector128<short> vw0 = Vector128.Create(intW0);
            Vector128<short> vw1 = Vector128.Create(intW1);
            Vector128<short> vw2 = Vector128.Create(intW2);
            Vector128<short> vw3 = Vector128.Create(intW3);
            Vector128<short> v8 = Vector128.Create((short)8);
            Vector256<int> vYBias = Vector256.Create(iYBias);
            Vector256<int> vYScale = Vector256.Create(iYScale);
            Vector256<int> vUvBias = Vector256.Create(iUvBias);
            Vector256<int> vCrR = Vector256.Create(iCrToR);
            Vector256<int> vCbB = Vector256.Create(iCbToB);
            Vector256<int> vCbG = Vector256.Create(iCbToG);
            Vector256<int> vCrG = Vector256.Create(iCrToG);
            Vector256<int> vHalf = Vector256.Create(32768);
            Vector256<int> v255 = Vector256.Create(255);
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));

            for (; x + 16 <= w && (((cropX + x + 15) >> 1) < maxX); x += 16)
            {
                int k = (cropX + x) >> 1;
                Upsample16ChromaPair(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector256<int> uLo, out Vector256<int> uHi);
                Upsample16ChromaPair(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector256<int> vLo, out Vector256<int> vHi);

                Write8Avx2(dstRow + (x * 4), yRow + x, uLo, vLo, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                Write8Avx2(dstRow + ((x + 8) * 4), yRow + x + 8, uHi, vHi, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
            }
        }
        else if (BitConverter.IsLittleEndian && System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported)
        {
            x = Process420RowAdvSimd(x, w, cropX, maxX, intW0, intW1, intW2, intW3,
                yRow, uRow0, uRow1, vRow0, vRow1, dstRow,
                iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
        }
        else if (BitConverter.IsLittleEndian && !Avx512F.IsSupported && !Avx2.IsSupported && Vector128.IsHardwareAccelerated)
        {
            x = Process420RowVector128(x, w, cropX, maxX, intW0, intW1, intW2, intW3,
                yRow, uRow0, uRow1, vRow0, vRow1, dstRow,
                iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
        }

        for (; x < w; x++)
            Write420Scalar(x, cropX, maxX, iwy, wy, yRow, uRow0, uRow1, vRow0, vRow1, dstRow, iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample16ChromaPair(
        byte* r0, byte* r1,
        Vector128<short> vw0, Vector128<short> vw1, Vector128<short> vw2, Vector128<short> vw3, Vector128<short> v8,
        out Vector256<int> lo, out Vector256<int> hi)
    {
        Vector128<short> c0m = Sse41.ConvertToVector128Int16(r0 - 1);
        Vector128<short> c00 = Sse41.ConvertToVector128Int16(r0);
        Vector128<short> c0p = Sse41.ConvertToVector128Int16(r0 + 1);
        Vector128<short> c1m = Sse41.ConvertToVector128Int16(r1 - 1);
        Vector128<short> c10 = Sse41.ConvertToVector128Int16(r1);
        Vector128<short> c1p = Sse41.ConvertToVector128Int16(r1 + 1);

        Vector128<short> even8 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vw0, c0m), Sse2.MultiplyLow(vw1, c00)),
                              Sse2.Add(Sse2.MultiplyLow(vw2, c1m), Sse2.MultiplyLow(vw3, c10))), v8), 4);
        Vector128<short> odd8 = Sse2.ShiftRightArithmetic(
            Sse2.Add(Sse2.Add(Sse2.Add(Sse2.MultiplyLow(vw1, c00), Sse2.MultiplyLow(vw0, c0p)),
                              Sse2.Add(Sse2.MultiplyLow(vw3, c10), Sse2.MultiplyLow(vw2, c1p))), v8), 4);

        lo = Avx2.ConvertToVector256Int32(Sse2.UnpackLow(even8, odd8));
        hi = Avx2.ConvertToVector256Int32(Sse2.UnpackHigh(even8, odd8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample32Chroma(
        byte* r0, byte* r1,
        Vector256<short> vw0, Vector256<short> vw1, Vector256<short> vw2, Vector256<short> vw3, Vector256<short> v8,
        out Vector512<int> lo, out Vector512<int> hi)
    {
        Vector256<short> c0m = Avx2.ConvertToVector256Int16(r0 - 1);
        Vector256<short> c00 = Avx2.ConvertToVector256Int16(r0);
        Vector256<short> c0p = Avx2.ConvertToVector256Int16(r0 + 1);
        Vector256<short> c1m = Avx2.ConvertToVector256Int16(r1 - 1);
        Vector256<short> c10 = Avx2.ConvertToVector256Int16(r1);
        Vector256<short> c1p = Avx2.ConvertToVector256Int16(r1 + 1);

        Vector256<short> even16 = Avx2.ShiftRightArithmetic(
            Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vw0, c0m), Avx2.MultiplyLow(vw1, c00)),
                              Avx2.Add(Avx2.MultiplyLow(vw2, c1m), Avx2.MultiplyLow(vw3, c10))), v8), 4);
        Vector256<short> odd16 = Avx2.ShiftRightArithmetic(
            Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vw1, c00), Avx2.MultiplyLow(vw0, c0p)),
                              Avx2.Add(Avx2.MultiplyLow(vw3, c10), Avx2.MultiplyLow(vw2, c1p))), v8), 4);

        Vector128<short> e0 = even16.GetLower(), o0 = odd16.GetLower();
        Vector128<short> e1 = even16.GetUpper(), o1 = odd16.GetUpper();
        lo = Vector512.Create(Avx2.ConvertToVector256Int32(Sse2.UnpackLow(e0, o0)),
                              Avx2.ConvertToVector256Int32(Sse2.UnpackHigh(e0, o0)));
        hi = Vector512.Create(Avx2.ConvertToVector256Int32(Sse2.UnpackLow(e1, o1)),
                              Avx2.ConvertToVector256Int32(Sse2.UnpackHigh(e1, o1)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write16Avx512(
        byte* dst, byte* ySrc, Vector512<int> uVec, Vector512<int> vVec,
        Vector512<int> vYBias, Vector512<int> vYScale, Vector512<int> vUvBias,
        Vector512<int> vCrR, Vector512<int> vCbG, Vector512<int> vCrG, Vector512<int> vCbB,
        Vector512<int> vHalf, Vector512<int> vZero, Vector512<int> v255, Vector512<int> vAlpha)
    {
        Vector512<int> cb = Avx512F.Subtract(uVec, vUvBias);
        Vector512<int> cr = Avx512F.Subtract(vVec, vUvBias);
        Vector512<int> yVec = Avx512F.ConvertToVector512Int32(Sse2.LoadVector128(ySrc));
        Vector512<int> yVal = Avx512F.MultiplyLow(Avx512F.Subtract(yVec, vYBias), vYScale);
        Vector512<int> r = Avx512F.Min(v255, Avx512F.Max(vZero, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.Add(Avx512F.MultiplyLow(vCrR, cr), vHalf)), 16)));
        Vector512<int> g = Avx512F.Min(v255, Avx512F.Max(vZero, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.Add(Avx512F.Add(Avx512F.MultiplyLow(vCbG, cb), Avx512F.MultiplyLow(vCrG, cr)), vHalf)), 16)));
        Vector512<int> b = Avx512F.Min(v255, Avx512F.Max(vZero, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.Add(Avx512F.MultiplyLow(vCbB, cb), vHalf)), 16)));
        Vector512<int> packed = Avx512F.Or(Avx512F.Or(r, Avx512F.ShiftLeftLogical(g, 8)), Avx512F.Or(Avx512F.ShiftLeftLogical(b, 16), vAlpha));
        Avx512F.Store((int*)dst, packed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> Upsample16Chroma(
        byte* r0, byte* r1,
        Vector128<short> vw0, Vector128<short> vw1, Vector128<short> vw2, Vector128<short> vw3, Vector128<short> v8)
    {
        Upsample16ChromaPair(r0, r1, vw0, vw1, vw2, vw3, v8, out Vector256<int> lo, out Vector256<int> hi);
        return Vector512.Create(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write8Avx2(
        byte* dst, byte* ySrc, Vector256<int> uVec, Vector256<int> vVec,
        Vector256<int> vYBias, Vector256<int> vYScale, Vector256<int> vUvBias,
        Vector256<int> vCrR, Vector256<int> vCbG, Vector256<int> vCrG, Vector256<int> vCbB,
        Vector256<int> vHalf, Vector256<int> vZero, Vector256<int> v255, Vector256<int> vAlpha)
    {
        Vector256<int> yVal = Avx2.MultiplyLow(Avx2.Subtract(Avx2.ConvertToVector256Int32(ySrc), vYBias), vYScale);
        Vector256<int> cb = Avx2.Subtract(uVec, vUvBias);
        Vector256<int> cr = Avx2.Subtract(vVec, vUvBias);
        Vector256<int> r = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.Add(Avx2.MultiplyLow(vCrR, cr), vHalf)), 16)));
        Vector256<int> g = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vCbG, cb), Avx2.MultiplyLow(vCrG, cr)), vHalf)), 16)));
        Vector256<int> b = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.Add(Avx2.MultiplyLow(vCbB, cb), vHalf)), 16)));
        Vector256<int> packed = Avx2.Or(Avx2.Or(r, Avx2.ShiftLeftLogical(g, 8)), Avx2.Or(Avx2.ShiftLeftLogical(b, 16), vAlpha));
        Avx.Store((int*)dst, packed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write420Scalar(
        int x, int cropX, int maxX, int iwy, int wy,
        byte* yRow, byte* uRow0, byte* uRow1, byte* vRow0, byte* vRow1, byte* dstRow,
        int iYBias, int iYScale, int iUvBias, int iCrToR, int iCbToG, int iCrToG, int iCbToB)
    {
        int sx = cropX + x;
        int xPos = (sx * 2) - 1;
        int ux0 = Math.Clamp(xPos >> 2, 0, maxX);
        int ux1 = Math.Clamp(ux0 + 1, 0, maxX);
        int wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
        int iwx = 4 - wx;
        int w00 = iwx * iwy, w01 = wx * iwy, w10 = iwx * wy, w11 = wx * wy;
        int uRaw = ((w00 * uRow0[ux0]) + (w01 * uRow0[ux1]) + (w10 * uRow1[ux0]) + (w11 * uRow1[ux1]) + 8) >> 4;
        int vRaw = ((w00 * vRow0[ux0]) + (w01 * vRow0[ux1]) + (w10 * vRow1[ux0]) + (w11 * vRow1[ux1]) + 8) >> 4;
        int yVal = (yRow[x] - iYBias) * iYScale;
        int cb = uRaw - iUvBias;
        int cr = vRaw - iUvBias;
        byte* dOff = dstRow + (x * 4);
        dOff[0] = (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255);
        dOff[1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255);
        dOff[2] = (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255);
        dOff[3] = 255;
    }
}
