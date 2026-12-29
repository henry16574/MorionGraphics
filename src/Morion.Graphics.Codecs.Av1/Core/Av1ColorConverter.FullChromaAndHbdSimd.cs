using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 Identity RGB (4:4:4)、8-bit 4:4:4 YCbCr 以及 10/12-bit 4:2:0 / 4:4:4 全向量化色彩轉換核心（100% Bit-Exact）。
/// </summary>
internal static unsafe partial class Av1ColorConverter
{
    internal static void ConvertIdentityRgbSimd<TPixel>(
        Av1FrameBuffer<TPixel> frame, int cropX, int cropY, int w, int h, int shift, int half, Span<byte> rgba)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
        {
            Av1FrameBuffer<byte> fb8 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<byte>>(ref frame);
            ConvertIdentityRgb8Simd(fb8, cropX, cropY, w, h, rgba);
        }
        else
        {
            Av1FrameBuffer<ushort> fb16 = Unsafe.As<Av1FrameBuffer<TPixel>, Av1FrameBuffer<ushort>>(ref frame);
            ConvertIdentityRgb16Simd(fb16, cropX, cropY, w, h, shift, half, rgba);
        }
    }

    private static void ConvertIdentityRgb8Simd(Av1FrameBuffer<byte> frame, int cropX, int cropY, int w, int h, Span<byte> rgba)
    {
        byte[] gArr = frame.PlaneY.RawArray;
        byte[] bArr = frame.PlaneU!.RawArray;
        byte[] rArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride, uvOrigin = frame.PlaneU.OriginOffset;
        Vector128<byte> vAlpha = Vector128.Create((byte)255);

        fixed (byte* pG = gArr, pB = bArr, pR = rArr, pDst = rgba)
        {
            for (int y = 0; y < h; y++)
            {
                byte* gRow = pG + yOrigin + ((cropY + y) * yStride) + cropX;
                byte* bRow = pB + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* rRow = pR + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* dstRow = pDst + (y * w * 4);
                int x = 0;

                if (BitConverter.IsLittleEndian && Sse2.IsSupported)
                {
                    for (; x + 16 <= w; x += 16)
                    {
                        Store16InterleavedRgba(dstRow + (x * 4),
                            Sse2.LoadVector128(rRow + x),
                            Sse2.LoadVector128(gRow + x),
                            Sse2.LoadVector128(bRow + x),
                            vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && !Sse2.IsSupported && Vector128.IsHardwareAccelerated)
                {
                    for (; x + 16 <= w; x += 16)
                    {
                        Av1ColorStore16InterleavedRgbaPortable(dstRow + (x * 4),
                            Vector128.Load(rRow + x),
                            Vector128.Load(gRow + x),
                            Vector128.Load(bRow + x),
                            vAlpha);
                    }
                }
                for (; x < w; x++)
                {
                    int d = x * 4;
                    dstRow[d] = rRow[x];
                    dstRow[d + 1] = gRow[x];
                    dstRow[d + 2] = bRow[x];
                    dstRow[d + 3] = 255;
                }
            }
        }
    }

    private static void ConvertIdentityRgb16Simd(Av1FrameBuffer<ushort> frame, int cropX, int cropY, int w, int h, int shift, int half, Span<byte> rgba)
    {
        ushort[] gArr = frame.PlaneY.RawArray;
        ushort[] bArr = frame.PlaneU!.RawArray;
        ushort[] rArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride, uvOrigin = frame.PlaneU.OriginOffset;
        Vector128<byte> vAlpha = Vector128.Create((byte)255);
        Vector256<ushort> vHalf = Vector256.Create((ushort)half);

        fixed (ushort* pG = gArr, pB = bArr, pR = rArr)
        fixed (byte* pDst = rgba)
        {
            for (int y = 0; y < h; y++)
            {
                ushort* gRow = pG + yOrigin + ((cropY + y) * yStride) + cropX;
                ushort* bRow = pB + uvOrigin + ((cropY + y) * uvStride) + cropX;
                ushort* rRow = pR + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* dstRow = pDst + (y * w * 4);
                int x = 0;

                if (BitConverter.IsLittleEndian && Avx2.IsSupported && (shift == 2 || shift == 4))
                {
                    if (shift == 2)
                    {
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<ushort> rV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(rRow + x), vHalf), 2);
                            Vector256<ushort> gV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(gRow + x), vHalf), 2);
                            Vector256<ushort> bV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(bRow + x), vHalf), 2);
                            Vector128<byte> r8 = Sse2.PackUnsignedSaturate(rV.GetLower().AsInt16(), rV.GetUpper().AsInt16());
                            Vector128<byte> g8 = Sse2.PackUnsignedSaturate(gV.GetLower().AsInt16(), gV.GetUpper().AsInt16());
                            Vector128<byte> b8 = Sse2.PackUnsignedSaturate(bV.GetLower().AsInt16(), bV.GetUpper().AsInt16());
                            Store16InterleavedRgba(dstRow + (x * 4), r8, g8, b8, vAlpha);
                        }
                    }
                    else
                    {
                        for (; x + 16 <= w; x += 16)
                        {
                            Vector256<ushort> rV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(rRow + x), vHalf), 4);
                            Vector256<ushort> gV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(gRow + x), vHalf), 4);
                            Vector256<ushort> bV = Avx2.ShiftRightLogical(Avx2.AddSaturate(Avx.LoadVector256(bRow + x), vHalf), 4);
                            Vector128<byte> r8 = Sse2.PackUnsignedSaturate(rV.GetLower().AsInt16(), rV.GetUpper().AsInt16());
                            Vector128<byte> g8 = Sse2.PackUnsignedSaturate(gV.GetLower().AsInt16(), gV.GetUpper().AsInt16());
                            Vector128<byte> b8 = Sse2.PackUnsignedSaturate(bV.GetLower().AsInt16(), bV.GetUpper().AsInt16());
                            Store16InterleavedRgba(dstRow + (x * 4), r8, g8, b8, vAlpha);
                        }
                    }
                }
                else if (BitConverter.IsLittleEndian && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && (shift == 2 || shift == 4))
                {
                    Vector128<ushort> vHalf128 = Vector128.Create((ushort)half);
                    Vector128<ushort> v255U16 = Vector128.Create((ushort)255);
                    for (; x + 16 <= w; x += 16)
                    {
                        Vector128<ushort> rLo, rHi, gLo, gHi, bLo, bHi;
                        if (Sse2.IsSupported)
                        {
                            rLo = Sse2.AddSaturate(Sse2.LoadVector128(rRow + x), vHalf128);
                            rHi = Sse2.AddSaturate(Sse2.LoadVector128(rRow + x + 8), vHalf128);
                            gLo = Sse2.AddSaturate(Sse2.LoadVector128(gRow + x), vHalf128);
                            gHi = Sse2.AddSaturate(Sse2.LoadVector128(gRow + x + 8), vHalf128);
                            bLo = Sse2.AddSaturate(Sse2.LoadVector128(bRow + x), vHalf128);
                            bHi = Sse2.AddSaturate(Sse2.LoadVector128(bRow + x + 8), vHalf128);
                            if (shift == 2)
                            {
                                rLo = Sse2.ShiftRightLogical(rLo, 2); rHi = Sse2.ShiftRightLogical(rHi, 2);
                                gLo = Sse2.ShiftRightLogical(gLo, 2); gHi = Sse2.ShiftRightLogical(gHi, 2);
                                bLo = Sse2.ShiftRightLogical(bLo, 2); bHi = Sse2.ShiftRightLogical(bHi, 2);
                            }
                            else
                            {
                                rLo = Sse2.ShiftRightLogical(rLo, 4); rHi = Sse2.ShiftRightLogical(rHi, 4);
                                gLo = Sse2.ShiftRightLogical(gLo, 4); gHi = Sse2.ShiftRightLogical(gHi, 4);
                                bLo = Sse2.ShiftRightLogical(bLo, 4); bHi = Sse2.ShiftRightLogical(bHi, 4);
                            }
                            Store16InterleavedRgba(dstRow + (x * 4),
                                Sse2.PackUnsignedSaturate(rLo.AsInt16(), rHi.AsInt16()),
                                Sse2.PackUnsignedSaturate(gLo.AsInt16(), gHi.AsInt16()),
                                Sse2.PackUnsignedSaturate(bLo.AsInt16(), bHi.AsInt16()),
                                vAlpha);
                        }
                        else
                        {
                            Vector128<ushort> vMaxPre = Vector128.Create((ushort)(ushort.MaxValue - half));
                            rLo = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(rRow + x), vMaxPre) + vHalf128) >>> shift);
                            rHi = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(rRow + x + 8), vMaxPre) + vHalf128) >>> shift);
                            gLo = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(gRow + x), vMaxPre) + vHalf128) >>> shift);
                            gHi = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(gRow + x + 8), vMaxPre) + vHalf128) >>> shift);
                            bLo = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(bRow + x), vMaxPre) + vHalf128) >>> shift);
                            bHi = Vector128.Min(v255U16, (Vector128.Min(Vector128.Load(bRow + x + 8), vMaxPre) + vHalf128) >>> shift);
                            Av1ColorStore16InterleavedRgbaPortable(dstRow + (x * 4),
                                Vector128.Narrow(rLo, rHi),
                                Vector128.Narrow(gLo, gHi),
                                Vector128.Narrow(bLo, bHi),
                                vAlpha);
                        }
                    }
                }
                for (; x < w; x++)
                {
                    int d = x * 4;
                    dstRow[d] = (byte)Math.Clamp((rRow[x] + half) >> shift, 0, 255);
                    dstRow[d + 1] = (byte)Math.Clamp((gRow[x] + half) >> shift, 0, 255);
                    dstRow[d + 2] = (byte)Math.Clamp((bRow[x] + half) >> shift, 0, 255);
                    dstRow[d + 3] = 255;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16InterleavedRgba(byte* dst, Vector128<byte> r8, Vector128<byte> g8, Vector128<byte> b8, Vector128<byte> a8)
    {
        Vector128<byte> rgLo = Sse2.UnpackLow(r8, g8);
        Vector128<byte> baLo = Sse2.UnpackLow(b8, a8);
        Vector128<byte> rgHi = Sse2.UnpackHigh(r8, g8);
        Vector128<byte> baHi = Sse2.UnpackHigh(b8, a8);
        Sse2.Store(dst, Sse2.UnpackLow(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte());
        Sse2.Store(dst + 16, Sse2.UnpackHigh(rgLo.AsUInt16(), baLo.AsUInt16()).AsByte());
        Sse2.Store(dst + 32, Sse2.UnpackLow(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte());
        Sse2.Store(dst + 48, Sse2.UnpackHigh(rgHi.AsUInt16(), baHi.AsUInt16()).AsByte());
    }

    internal static void Convert444YCbCrByteSimd(
        Av1FrameBuffer<byte> frame, int cropX, int cropY, int w, int h,
        int iYScale, int iCrToR, int iCbToB, int iCbToG, int iCrToG,
        int iYBias, int iUvBias, Span<byte> rgba)
    {
        byte[] yArr = frame.PlaneY.RawArray;
        byte[] uArr = frame.PlaneU!.RawArray;
        byte[] vArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride, uvOrigin = frame.PlaneU.OriginOffset;

        fixed (byte* pY = yArr, pU = uArr, pV = vArr, pDst = rgba)
        {
            for (int y = 0; y < h; y++)
            {
                byte* yRow = pY + yOrigin + ((cropY + y) * yStride) + cropX;
                byte* uRow = pU + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* vRow = pV + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* dstRow = pDst + (y * w * 4);
                int x = 0;

                if (BitConverter.IsLittleEndian && Avx512F.IsSupported && x + 16 <= w)
                {
                    Vector512<int> vYBias = Vector512.Create(iYBias), vYScale = Vector512.Create(iYScale), vUvBias = Vector512.Create(iUvBias);
                    Vector512<int> vCrR = Vector512.Create(iCrToR), vCbB = Vector512.Create(iCbToB), vCbG = Vector512.Create(iCbToG), vCrG = Vector512.Create(iCrToG);
                    Vector512<int> vHalf = Vector512.Create(32768), vZero = Vector512<int>.Zero, v255 = Vector512.Create(255);
                    Vector512<int> vAlpha = Vector512.Create(unchecked((int)0xFF000000));
                    for (; x + 16 <= w; x += 16)
                    {
                        Vector512<int> uV = Avx512F.ConvertToVector512Int32(Sse2.LoadVector128(uRow + x));
                        Vector512<int> vV = Avx512F.ConvertToVector512Int32(Sse2.LoadVector128(vRow + x));
                        Write16Avx512(dstRow + (x * 4), yRow + x, uV, vV, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && Avx2.IsSupported && Sse41.IsSupported && x + 8 <= w)
                {
                    Vector256<int> vYBias = Vector256.Create(iYBias), vYScale = Vector256.Create(iYScale), vUvBias = Vector256.Create(iUvBias);
                    Vector256<int> vCrR = Vector256.Create(iCrToR), vCbB = Vector256.Create(iCbToB), vCbG = Vector256.Create(iCbToG), vCrG = Vector256.Create(iCrToG);
                    Vector256<int> vHalf = Vector256.Create(32768), vZero = Vector256<int>.Zero, v255 = Vector256.Create(255);
                    Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));
                    for (; x + 8 <= w; x += 8)
                    {
                        Vector256<int> uV = Avx2.ConvertToVector256Int32(uRow + x);
                        Vector256<int> vV = Avx2.ConvertToVector256Int32(vRow + x);
                        Write8Avx2(dstRow + (x * 4), yRow + x, uV, vV, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && !Avx512F.IsSupported && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && x + 4 <= w)
                {
                    Vector128<int> vYBias = Vector128.Create(iYBias), vYScale = Vector128.Create(iYScale), vUvBias = Vector128.Create(iUvBias);
                    Vector128<int> vCrR = Vector128.Create(iCrToR), vCbB = Vector128.Create(iCbToB), vCbG = Vector128.Create(iCbToG), vCrG = Vector128.Create(iCrToG);
                    Vector128<int> vHalf = Vector128.Create(32768), vZero = Vector128<int>.Zero, v255 = Vector128.Create(255);
                    Vector128<int> vAlpha = Vector128.Create(unchecked((int)0xFF000000));
                    for (; x + 4 <= w; x += 4)
                    {
                        Av1ColorWrite4Int(dstRow + (x * 4),
                            Av1ColorLoad4BytesToInt32(yRow + x),
                            Av1ColorLoad4BytesToInt32(uRow + x),
                            Av1ColorLoad4BytesToInt32(vRow + x),
                            vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                for (; x < w; x++)
                {
                    int yVal = (yRow[x] - iYBias) * iYScale;
                    int cb = uRow[x] - iUvBias;
                    int cr = vRow[x] - iUvBias;
                    int d = x * 4;
                    dstRow[d] = (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255);
                    dstRow[d + 1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255);
                    dstRow[d + 2] = (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255);
                    dstRow[d + 3] = 255;
                }
            }
        }
    }

    internal static void ConvertHighBitDepth444Simd(
        Av1FrameBuffer<ushort> frame, int cropX, int cropY, int w, int h,
        int iYScale, int iCrToR, int iCbToB, int iCbToG, int iCrToG,
        int iYBias, int iUvBias, Span<byte> rgba)
    {
        ushort[] yArr = frame.PlaneY.RawArray;
        ushort[] uArr = frame.PlaneU!.RawArray;
        ushort[] vArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride, uvOrigin = frame.PlaneU.OriginOffset;

        fixed (ushort* pY = yArr, pU = uArr, pV = vArr)
        fixed (byte* pDst = rgba)
        {
            for (int y = 0; y < h; y++)
            {
                ushort* yRow = pY + yOrigin + ((cropY + y) * yStride) + cropX;
                ushort* uRow = pU + uvOrigin + ((cropY + y) * uvStride) + cropX;
                ushort* vRow = pV + uvOrigin + ((cropY + y) * uvStride) + cropX;
                byte* dstRow = pDst + (y * w * 4);
                int x = 0;

                if (BitConverter.IsLittleEndian && Avx512F.IsSupported && x + 16 <= w)
                {
                    Vector512<int> vYBias = Vector512.Create(iYBias), vYScale = Vector512.Create(iYScale), vUvBias = Vector512.Create(iUvBias);
                    Vector512<int> vCrR = Vector512.Create(iCrToR), vCbB = Vector512.Create(iCbToB), vCbG = Vector512.Create(iCbToG), vCrG = Vector512.Create(iCrToG);
                    Vector512<int> vHalf = Vector512.Create(32768), vZero = Vector512<int>.Zero, v255 = Vector512.Create(255);
                    Vector512<int> vAlpha = Vector512.Create(unchecked((int)0xFF000000));
                    for (; x + 16 <= w; x += 16)
                    {
                        Vector512<int> yV = Avx512F.ConvertToVector512Int32(Avx.LoadVector256(yRow + x));
                        Vector512<int> uV = Avx512F.ConvertToVector512Int32(Avx.LoadVector256(uRow + x));
                        Vector512<int> vV = Avx512F.ConvertToVector512Int32(Avx.LoadVector256(vRow + x));
                        Write16IntAvx512(dstRow + (x * 4), yV, uV, vV, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && Avx2.IsSupported && Sse41.IsSupported && x + 8 <= w)
                {
                    Vector256<int> vYBias = Vector256.Create(iYBias), vYScale = Vector256.Create(iYScale), vUvBias = Vector256.Create(iUvBias);
                    Vector256<int> vCrR = Vector256.Create(iCrToR), vCbB = Vector256.Create(iCbToB), vCbG = Vector256.Create(iCbToG), vCrG = Vector256.Create(iCrToG);
                    Vector256<int> vHalf = Vector256.Create(32768), vZero = Vector256<int>.Zero, v255 = Vector256.Create(255);
                    Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));
                    for (; x + 8 <= w; x += 8)
                    {
                        Vector256<int> yV = Avx2.ConvertToVector256Int32(yRow + x);
                        Vector256<int> uV = Avx2.ConvertToVector256Int32(uRow + x);
                        Vector256<int> vV = Avx2.ConvertToVector256Int32(vRow + x);
                        Write8IntAvx2(dstRow + (x * 4), yV, uV, vV, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && !Avx512F.IsSupported && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && x + 4 <= w)
                {
                    Vector128<int> vYBias = Vector128.Create(iYBias), vYScale = Vector128.Create(iYScale), vUvBias = Vector128.Create(iUvBias);
                    Vector128<int> vCrR = Vector128.Create(iCrToR), vCbB = Vector128.Create(iCbToB), vCbG = Vector128.Create(iCbToG), vCrG = Vector128.Create(iCrToG);
                    Vector128<int> vHalf = Vector128.Create(32768), vZero = Vector128<int>.Zero, v255 = Vector128.Create(255);
                    Vector128<int> vAlpha = Vector128.Create(unchecked((int)0xFF000000));
                    for (; x + 4 <= w; x += 4)
                    {
                        Av1ColorWrite4Int(dstRow + (x * 4),
                            Av1ColorLoad4UShortsToInt32(yRow + x),
                            Av1ColorLoad4UShortsToInt32(uRow + x),
                            Av1ColorLoad4UShortsToInt32(vRow + x),
                            vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                for (; x < w; x++)
                {
                    int yVal = (yRow[x] - iYBias) * iYScale;
                    int cb = uRow[x] - iUvBias;
                    int cr = vRow[x] - iUvBias;
                    int d = x * 4;
                    dstRow[d] = (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255);
                    dstRow[d + 1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255);
                    dstRow[d + 2] = (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255);
                    dstRow[d + 3] = 255;
                }
            }
        }
    }

    internal static void ConvertHighBitDepth420CenteredSimd(
        Av1FrameBuffer<ushort> frame, int cropX, int cropY, int w, int h,
        int iYScale, int iCrToR, int iCbToB, int iCbToG, int iCrToG,
        int iYBias, int iUvBias, Span<byte> rgba)
    {
        ushort[] yArr = frame.PlaneY.RawArray;
        ushort[] uArr = frame.PlaneU!.RawArray;
        ushort[] vArr = frame.PlaneV!.RawArray;
        int yStride = frame.PlaneY.Stride, yOrigin = frame.PlaneY.OriginOffset;
        int uvStride = frame.PlaneU.Stride, uvOrigin = frame.PlaneU.OriginOffset;
        int maxX = ((frame.UpscaledWidth + 1) >> 1) - 1;
        int maxY = ((frame.Height + 1) >> 1) - 1;

        fixed (ushort* pY = yArr, pU = uArr, pV = vArr)
        fixed (byte* pDst = rgba)
        {
            for (int y = 0; y < h; y++)
            {
                int sy = cropY + y;
                int yPos = (sy * 2) - 1;
                int uy0 = Math.Clamp(yPos >> 2, 0, maxY);
                int uy1 = Math.Clamp(uy0 + 1, 0, maxY);
                int wy = Math.Clamp(yPos - (uy0 << 2), 0, 4);
                int iwy = 4 - wy;

                ushort* yRow = pY + yOrigin + (sy * yStride) + cropX;
                ushort* uRow0 = pU + uvOrigin + (uy0 * uvStride);
                ushort* uRow1 = pU + uvOrigin + (uy1 * uvStride);
                ushort* vRow0 = pV + uvOrigin + (uy0 * uvStride);
                ushort* vRow1 = pV + uvOrigin + (uy1 * uvStride);
                byte* dstRow = pDst + (y * w * 4);

                int x = 0;
                while (x < w && (((cropX + x) < 2) || (((cropX + x) & 1) != 0)))
                {
                    if (((cropX + x) >> 1) >= maxX) break;
                    Write420U16Scalar(x++, cropX, maxX, iwy, wy, yRow, uRow0, uRow1, vRow0, vRow1, dstRow, iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
                }

                int w0 = 1 * iwy, w1 = 3 * iwy, w2 = 1 * wy, w3 = 3 * wy;
                if (BitConverter.IsLittleEndian && Avx2.IsSupported && Sse41.IsSupported && x + 16 <= w && (((cropX + x + 15) >> 1) < maxX))
                {
                    Vector256<int> vw0 = Vector256.Create(w0), vw1 = Vector256.Create(w1), vw2 = Vector256.Create(w2), vw3 = Vector256.Create(w3);
                    Vector256<int> v8 = Vector256.Create(8);
                    Vector256<int> vYBias = Vector256.Create(iYBias), vYScale = Vector256.Create(iYScale), vUvBias = Vector256.Create(iUvBias);
                    Vector256<int> vCrR = Vector256.Create(iCrToR), vCbB = Vector256.Create(iCbToB), vCbG = Vector256.Create(iCbToG), vCrG = Vector256.Create(iCrToG);
                    Vector256<int> vHalf = Vector256.Create(32768), vZero = Vector256<int>.Zero, v255 = Vector256.Create(255);
                    Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));

                    for (; x + 16 <= w && (((cropX + x + 15) >> 1) < maxX); x += 16)
                    {
                        int k = (cropX + x) >> 1;
                        Upsample16ChromaU16Avx2(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector256<int> uLo, out Vector256<int> uHi);
                        Upsample16ChromaU16Avx2(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector256<int> vLo, out Vector256<int> vHi);
                        Write8IntAvx2(dstRow + (x * 4), Avx2.ConvertToVector256Int32(yRow + x), uLo, vLo, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                        Write8IntAvx2(dstRow + ((x + 8) * 4), Avx2.ConvertToVector256Int32(yRow + x + 8), uHi, vHi, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }
                else if (BitConverter.IsLittleEndian && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && x + 8 <= w && (((cropX + x + 7) >> 1) < maxX))
                {
                    Vector128<int> vw0 = Vector128.Create(w0), vw1 = Vector128.Create(w1), vw2 = Vector128.Create(w2), vw3 = Vector128.Create(w3);
                    Vector128<int> v8 = Vector128.Create(8);
                    Vector128<int> vYBias = Vector128.Create(iYBias), vYScale = Vector128.Create(iYScale), vUvBias = Vector128.Create(iUvBias);
                    Vector128<int> vCrR = Vector128.Create(iCrToR), vCbB = Vector128.Create(iCbToB), vCbG = Vector128.Create(iCbToG), vCrG = Vector128.Create(iCrToG);
                    Vector128<int> vHalf = Vector128.Create(32768), vZero = Vector128<int>.Zero, v255 = Vector128.Create(255);
                    Vector128<int> vAlpha = Vector128.Create(unchecked((int)0xFF000000));

                    for (; x + 8 <= w && (((cropX + x + 7) >> 1) < maxX); x += 8)
                    {
                        int k = (cropX + x) >> 1;
                        Av1ColorUpsample8ChromaU16(uRow0 + k, uRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector128<int> uLo, out Vector128<int> uHi);
                        Av1ColorUpsample8ChromaU16(vRow0 + k, vRow1 + k, vw0, vw1, vw2, vw3, v8, out Vector128<int> vLo, out Vector128<int> vHi);
                        Av1ColorWrite4Int(dstRow + (x * 4), Av1ColorLoad4UShortsToInt32(yRow + x), uLo, vLo, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                        Av1ColorWrite4Int(dstRow + ((x + 4) * 4), Av1ColorLoad4UShortsToInt32(yRow + x + 4), uHi, vHi, vYBias, vYScale, vUvBias, vCrR, vCbG, vCrG, vCbB, vHalf, vZero, v255, vAlpha);
                    }
                }

                for (; x < w; x++)
                    Write420U16Scalar(x, cropX, maxX, iwy, wy, yRow, uRow0, uRow1, vRow0, vRow1, dstRow, iYBias, iYScale, iUvBias, iCrToR, iCbToG, iCrToG, iCbToB);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upsample16ChromaU16Avx2(
        ushort* r0, ushort* r1,
        Vector256<int> vw0, Vector256<int> vw1, Vector256<int> vw2, Vector256<int> vw3, Vector256<int> v8,
        out Vector256<int> lo, out Vector256<int> hi)
    {
        Vector256<int> c0m = Avx2.ConvertToVector256Int32(r0 - 1);
        Vector256<int> c00 = Avx2.ConvertToVector256Int32(r0);
        Vector256<int> c0p = Avx2.ConvertToVector256Int32(r0 + 1);
        Vector256<int> c1m = Avx2.ConvertToVector256Int32(r1 - 1);
        Vector256<int> c10 = Avx2.ConvertToVector256Int32(r1);
        Vector256<int> c1p = Avx2.ConvertToVector256Int32(r1 + 1);

        Vector256<int> even8 = Avx2.ShiftRightArithmetic(
            Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vw0, c0m), Avx2.MultiplyLow(vw1, c00)),
                              Avx2.Add(Avx2.MultiplyLow(vw2, c1m), Avx2.MultiplyLow(vw3, c10))), v8), 4);
        Vector256<int> odd8 = Avx2.ShiftRightArithmetic(
            Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vw1, c00), Avx2.MultiplyLow(vw0, c0p)),
                              Avx2.Add(Avx2.MultiplyLow(vw3, c10), Avx2.MultiplyLow(vw2, c1p))), v8), 4);

        Vector256<int> iLo = Avx2.UnpackLow(even8, odd8);
        Vector256<int> iHi = Avx2.UnpackHigh(even8, odd8);
        lo = Avx2.Permute2x128(iLo, iHi, 0x20);
        hi = Avx2.Permute2x128(iLo, iHi, 0x31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write16IntAvx512(
        byte* dst, Vector512<int> yVec, Vector512<int> uVec, Vector512<int> vVec,
        Vector512<int> vYBias, Vector512<int> vYScale, Vector512<int> vUvBias,
        Vector512<int> vCrR, Vector512<int> vCbG, Vector512<int> vCrG, Vector512<int> vCbB,
        Vector512<int> vHalf, Vector512<int> vZero, Vector512<int> v255, Vector512<int> vAlpha)
    {
        Vector512<int> yVal = Avx512F.Add(Avx512F.MultiplyLow(Avx512F.Subtract(yVec, vYBias), vYScale), vHalf);
        Vector512<int> cb = Avx512F.Subtract(uVec, vUvBias);
        Vector512<int> cr = Avx512F.Subtract(vVec, vUvBias);
        Vector512<int> r = Avx512F.Max(vZero, Avx512F.Min(v255, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.MultiplyLow(cr, vCrR)), 16)));
        Vector512<int> g = Avx512F.Max(vZero, Avx512F.Min(v255, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.Add(Avx512F.MultiplyLow(cb, vCbG), Avx512F.MultiplyLow(cr, vCrG))), 16)));
        Vector512<int> b = Avx512F.Max(vZero, Avx512F.Min(v255, Avx512F.ShiftRightArithmetic(Avx512F.Add(yVal, Avx512F.MultiplyLow(cb, vCbB)), 16)));
        Vector512<int> rgba = Avx512F.Or(Avx512F.Or(r, Avx512F.ShiftLeftLogical(g, 8)), Avx512F.Or(Avx512F.ShiftLeftLogical(b, 16), vAlpha));
        Avx512F.Store(dst, rgba.AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write8IntAvx2(
        byte* dst, Vector256<int> yVec, Vector256<int> uVec, Vector256<int> vVec,
        Vector256<int> vYBias, Vector256<int> vYScale, Vector256<int> vUvBias,
        Vector256<int> vCrR, Vector256<int> vCbG, Vector256<int> vCrG, Vector256<int> vCbB,
        Vector256<int> vHalf, Vector256<int> vZero, Vector256<int> v255, Vector256<int> vAlpha)
    {
        Vector256<int> yVal = Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(yVec, vYBias), vYScale), vHalf);
        Vector256<int> cb = Avx2.Subtract(uVec, vUvBias);
        Vector256<int> cr = Avx2.Subtract(vVec, vUvBias);
        Vector256<int> r = Avx2.Max(vZero, Avx2.Min(v255, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.MultiplyLow(cr, vCrR)), 16)));
        Vector256<int> g = Avx2.Max(vZero, Avx2.Min(v255, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.Add(Avx2.MultiplyLow(cb, vCbG), Avx2.MultiplyLow(cr, vCrG))), 16)));
        Vector256<int> b = Avx2.Max(vZero, Avx2.Min(v255, Avx2.ShiftRightArithmetic(Avx2.Add(yVal, Avx2.MultiplyLow(cb, vCbB)), 16)));
        Vector256<int> rgba = Avx2.Or(Avx2.Or(r, Avx2.ShiftLeftLogical(g, 8)), Avx2.Or(Avx2.ShiftLeftLogical(b, 16), vAlpha));
        Avx.Store(dst, rgba.AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write420U16Scalar(
        int x, int cropX, int maxX, int iwy, int wy,
        ushort* yRow, ushort* uRow0, ushort* uRow1, ushort* vRow0, ushort* vRow1, byte* dstRow,
        int iYBias, int iYScale, int iUvBias, int iCrToR, int iCbToG, int iCrToG, int iCbToB)
    {
        int sx = cropX + x;
        int xPos = (sx * 2) - 1;
        int ux0 = Math.Clamp(xPos >> 2, 0, maxX);
        int ux1 = Math.Clamp(ux0 + 1, 0, maxX);
        int wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
        int w00 = (4 - wx) * iwy, w01 = wx * iwy, w10 = (4 - wx) * wy, w11 = wx * wy;
        int cb = ((w00 * uRow0[ux0] + w01 * uRow0[ux1] + w10 * uRow1[ux0] + w11 * uRow1[ux1] + 8) >> 4) - iUvBias;
        int cr = ((w00 * vRow0[ux0] + w01 * vRow0[ux1] + w10 * vRow1[ux0] + w11 * vRow1[ux1] + 8) >> 4) - iUvBias;
        int yVal = (yRow[x] - iYBias) * iYScale + 32768;
        int d = x * 4;
        dstRow[d] = (byte)Math.Clamp((yVal + (iCrToR * cr)) >> 16, 0, 255);
        dstRow[d + 1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr)) >> 16, 0, 255);
        dstRow[d + 2] = (byte)Math.Clamp((yVal + (iCbToB * cb)) >> 16, 0, 255);
        dstRow[d + 3] = 255;
    }
}
