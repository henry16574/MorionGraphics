// Ported from dav1d 1.4.1 src/mc_tmpl.c & src/recon_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC; see THIRD-PARTY-NOTICES.txt).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 零 Unsafe 運動補償核心（移植自 <c>dav1d 1.4.1 src/mc_tmpl.c</c> 與 <c>src/recon_tmpl.c</c>）：
/// 支援 8-tap / 4-tap / Bilinear、1D-H/1D-V/2D-HV、縮放參考幀、8/10/12-bit 與任意越界夾取。
/// </summary>
internal static partial class Av1MotionComp
{
    private const int Filter2dBilinear = 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIntermediateBits(int bitDepth) => bitDepth == 12 ? 2 : 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPrepBias(int bitDepth) => bitDepth == 8 ? 0 : 8192;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPixel<TPixel>(TPixel[] arr, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref arr[idx])
            : Unsafe.As<TPixel, ushort>(ref arr[idx]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePixel<TPixel>(TPixel[] arr, int idx, int val) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref arr[idx]) = (byte)val;
        else
            Unsafe.As<TPixel, ushort>(ref arr[idx]) = (ushort)val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<sbyte> GetFilter(int filterDir, int size, int frac)
    {
        int tableIdx = size > 4 ? (filterDir & 3) : (3 + (filterDir & 1));
        return Av1Tables.SubpelFilters.Slice(((tableIdx * 15) + (frac - 1)) * 8, 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dot8(ReadOnlySpan<sbyte> f, int s0, int s1, int s2, int s3, int s4, int s5, int s6, int s7) =>
        (f[0] * s0) + (f[1] * s1) + (f[2] * s2) + (f[3] * s3) +
        (f[4] * s4) + (f[5] * s5) + (f[6] * s6) + (f[7] * s7);

    /// <summary>將參考平面內可能越界的區域複製並邊緣延伸至 <paramref name="emuBuf"/>（<c>dav1d emu_edge_c</c>）。</summary>
    private static void EmuEdge<TPixel>(
        int bw, int bh, int iw, int ih, int x0, int y0,
        TPixel[] refArr, int refOrigin, int refStride,
        Span<int> emuBuf, int emuStride)
        where TPixel : unmanaged
    {
        for (int y = 0; y < bh; y++)
        {
            int sy = Math.Clamp(y0 + y, 0, ih - 1);
            int refRow = refOrigin + (sy * refStride);
            int dstRow = y * emuStride;
            for (int x = 0; x < bw; x++)
            {
                int sx = Math.Clamp(x0 + x, 0, iw - 1);
                emuBuf[dstRow + x] = ReadPixel(refArr, refRow + sx);
            }
        }
    }

    private static bool PrepareUnscaled<TPixel>(
        Av1PlaneBuffer<TPixel> refPlane,
        int refW, int refH, int bx, int by, int bw, int bh,
        int ssHor, int ssVer, int mvx, int mvy,
        out int mx, out int my, out int dx, out int dy, out bool needEmu)
        where TPixel : unmanaged
    {
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        mx = (mvx & (15 >> (1 - ssHor))) << (1 - ssHor);
        my = (mvy & (15 >> (1 - ssVer))) << (1 - ssVer);
        dx = (bx * hMul) + (mvx >> (3 + ssHor));
        dy = (by * vMul) + (mvy >> (3 + ssVer));
        int mxPad = mx != 0 ? 1 : 0;
        int myPad = my != 0 ? 1 : 0;
        needEmu = dx < mxPad * 3 || dy < myPad * 3 ||
                  dx + bw + (mxPad * 4) > refW ||
                  dy + bh + (myPad * 4) > refH;
        return refPlane.Width > 0;
    }

    /// <summary>執行單參考運動補償並寫入目標平面（<c>dst != null</c>）或 16-bit 複合緩衝區（<c>tmp != null</c>）。</summary>
    public static void Predict<TPixel>(
        Av1PlaneBuffer<TPixel>? dstPlane,
        short[]? dstTmp,
        int dstX, int dstY,
        Av1PlaneBuffer<TPixel> refPlane,
        int refW, int refH,
        int bx4, int by4, int bw4, int bh4,
        int ssHor, int ssVer,
        Av1Mv mv, in Av1RefScale scale,
        int filter2d, int bitDepth, bool isIntraBc = false, short[]? mcMid = null)
        where TPixel : unmanaged
    {
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int w = bw4 * hMul;
        int h = bh4 * vMul;
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int rw = (refW + ssHor) >> ssHor;
        int rh = (refH + ssVer) >> ssVer;

        if (scale.IsScaled && !isIntraBc)
        {
            PredictScaled(dstPlane, dstTmp, dstX, dstY, refPlane, rw, rh, bx4, by4, w, h, ssHor, ssVer, mv, scale, filter2d, bitDepth, maxSample, interBits, prepBias);
            return;
        }

        PrepareUnscaled(refPlane, rw, rh, bx4, by4, w, h, ssHor, ssVer, mv.X, mv.Y,
            out int mx, out int my, out int dx, out int dy, out bool needEmu);

        TPixel[] refArr = refPlane.RawArray;
        int refOrigin = refPlane.OriginOffset;
        int refStride = refPlane.Stride;

        int mxPad = mx != 0 ? 3 : 0;
        int myPad = my != 0 ? 3 : 0;
        int vDir = Av1Tables.FilterDir[(filter2d * 2) + 0];
        int hDir = Av1Tables.FilterDir[(filter2d * 2) + 1];
        bool isBilin = filter2d == Filter2dBilinear;

        // Fast integer copy when mx == 0 && my == 0 && !needEmu
        if (mx == 0 && my == 0 && !needEmu)
        {
            if (typeof(TPixel) == typeof(byte) && bitDepth == 8)
            {
                unsafe
                {
                    byte[] refB = Unsafe.As<TPixel[], byte[]>(ref refArr);
                    fixed (byte* pRef = refB)
                    {
                        byte* srcPtr = pRef + refOrigin + (dy * refStride) + dx;
                        if (dstPlane is not null)
                        {
                            TPixel[] dstArr = dstPlane.RawArray;
                            byte[] dstB = Unsafe.As<TPixel[], byte[]>(ref dstArr);
                            fixed (byte* pDst = dstB)
                            {
                                byte* dstPtr = pDst + dstPlane.OriginOffset + (dstY * dstPlane.Stride) + dstX;
                                int dStr = dstPlane.Stride;
                                for (int y = 0; y < h; y++)
                                    Buffer.MemoryCopy(srcPtr + (y * refStride), dstPtr + (y * dStr), w, w);
                            }
                        }
                        else
                        {
                            fixed (short* pTmp = dstTmp!)
                            {
                                for (int y = 0; y < h; y++)
                                {
                                    byte* sr = srcPtr + (y * refStride);
                                    short* dr = pTmp + (y * w);
                                    int x = 0;
                                    if (Avx2.IsSupported)
                                    {
                                        for (; x + 16 <= w; x += 16)
                                            Avx.Store(dr + x, Avx2.ShiftLeftLogical(Avx2.ConvertToVector256Int16(sr + x), 4));
                                    }
                                    else if (Vector128.IsHardwareAccelerated)
                                    {
                                        CopyByteToTmpVector128(sr, dr, w);
                                        continue;
                                    }
                                    for (; x < w; x++)
                                        dr[x] = (short)(sr[x] << 4);
                                }
                            }
                        }
                    }
                }
                return;
            }
            if (dstPlane is not null)
            {
                TPixel[] dstArr = dstPlane.RawArray;
                int dstOrigin = dstPlane.OriginOffset;
                int dstStride = dstPlane.Stride;
                for (int y = 0; y < h; y++)
                    refArr.AsSpan(refOrigin + ((dy + y) * refStride) + dx, w)
                        .CopyTo(dstArr.AsSpan(dstOrigin + ((dstY + y) * dstStride) + dstX, w));
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int srcRow = refOrigin + ((dy + y) * refStride) + dx;
                    int dstRow = y * w;
                    for (int x = 0; x < w; x++)
                        dstTmp![dstRow + x] = (short)((ReadPixel(refArr, srcRow + x) << interBits) - prepBias);
                }
            }
            return;
        }

        // Fast SIMD 8-bit 8-tap unscaled path (no border emulation needed)
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && !isBilin && !needEmu && !(mx == 0 && my == 0))
        {
            Av1PlaneBuffer<byte>? dstB = dstPlane is not null ? Unsafe.As<Av1PlaneBuffer<TPixel>, Av1PlaneBuffer<byte>>(ref dstPlane) : null;
            byte[] refB = Unsafe.As<TPixel[], byte[]>(ref refArr);
            Run8TapByteFast(dstB, dstTmp, dstX, dstY, refB, refOrigin, refStride, dx, dy, w, h, mx, my, hDir, vDir, mcMid);
            return;
        }

        int emuStride = w + 8;
        int emuLen = needEmu ? emuStride * (h + 8) : 0;
        int[]? emuRented = needEmu && emuLen > 1024 ? ArrayPool<int>.Shared.Rent(emuLen) : null;
        Span<int> emu = needEmu
            ? (emuRented is not null ? emuRented.AsSpan(0, emuLen) : stackalloc int[emuLen])
            : [];
        try
        {
            if (needEmu)
                EmuEdge(w + (mx != 0 ? 7 : 0), h + (my != 0 ? 7 : 0), rw, rh,
                    dx - mxPad, dy - myPad, refArr, refOrigin, refStride, emu, emuStride);

            if (mx == 0 && my == 0)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int s = needEmu
                            ? emu[(y * emuStride) + x]
                            : ReadPixel(refArr, refOrigin + ((dy + y) * refStride) + dx + x);
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, s);
                        else
                            dstTmp![(y * w) + x] = (short)((s << interBits) - prepBias);
                    }
                }
                return;
            }

            if (isBilin)
            {
                RunBilinear(dstPlane, dstTmp, dstX, dstY, refArr, refOrigin, refStride, dx, dy, emu, emuStride, mxPad, myPad, w, h, mx, my, maxSample, interBits, prepBias);
                return;
            }

            Run8Tap(dstPlane, dstTmp, dstX, dstY, refArr, refOrigin, refStride, dx, dy, emu, emuStride, mxPad, myPad, w, h, mx, my, hDir, vDir, maxSample, interBits, prepBias);
        }
        finally
        {
            if (emuRented is not null) ArrayPool<int>.Shared.Return(emuRented);
        }
    }

    private static void Run8Tap<TPixel>(
        Av1PlaneBuffer<TPixel>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        TPixel[] refArr, int refOrigin, int refStride, int dx, int dy,
        ReadOnlySpan<int> emu, int emuStride, int mxPad, int myPad,
        int w, int h, int mx, int my, int hDir, int vDir,
        int maxSample, int interBits, int prepBias)
        where TPixel : unmanaged
    {
        ReadOnlySpan<sbyte> fh = mx != 0 ? GetFilter(hDir, w, mx) : default;
        ReadOnlySpan<sbyte> fv = my != 0 ? GetFilter(vDir, h, my) : default;
        int hShift = 6 - interBits;
        int hRnd = 1 << (hShift - 1);
        int vShift = 6 + interBits;
        int vRnd = 1 << (vShift - 1);
        int interRnd1dH = 32 + hRnd;
        bool hasEmu = !emu.IsEmpty;

        int S(int x, int y, ReadOnlySpan<int> e) => hasEmu
            ? e[((y + myPad) * emuStride) + x + mxPad]
            : ReadPixel(refArr, refOrigin + ((dy + y) * refStride) + dx + x);

        if (mx != 0 && my != 0)
        {
            int midLen = (h + 7) * w;
            int[]? midRented = midLen > 1024 ? ArrayPool<int>.Shared.Rent(midLen) : null;
            Span<int> mid = midRented is not null ? midRented.AsSpan(0, midLen) : stackalloc int[midLen];
            try
            {
                for (int y = 0; y < h + 7; y++)
                {
                    int sy = y - 3;
                    int mRow = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int sum = Dot8(fh, S(x - 3, sy, emu), S(x - 2, sy, emu), S(x - 1, sy, emu), S(x, sy, emu), S(x + 1, sy, emu), S(x + 2, sy, emu), S(x + 3, sy, emu), S(x + 4, sy, emu));
                        mid[mRow + x] = (sum + hRnd) >> hShift;
                    }
                }
                for (int y = 0; y < h; y++)
                {
                    int mRow = (y + 3) * w;
                    for (int x = 0; x < w; x++)
                    {
                        int sum = Dot8(fv, mid[mRow - (3 * w) + x], mid[mRow - (2 * w) + x], mid[mRow - w + x], mid[mRow + x],
                            mid[mRow + w + x], mid[mRow + (2 * w) + x], mid[mRow + (3 * w) + x], mid[mRow + (4 * w) + x]);
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((sum + vRnd) >> vShift, 0, maxSample));
                        else
                            dstTmp![(y * w) + x] = (short)(((sum + 32) >> 6) - prepBias);
                    }
                }
            }
            finally
            {
                if (midRented is not null) ArrayPool<int>.Shared.Return(midRented);
            }
        }
        else if (mx != 0)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int sum = Dot8(fh, S(x - 3, y, emu), S(x - 2, y, emu), S(x - 1, y, emu), S(x, y, emu), S(x + 1, y, emu), S(x + 2, y, emu), S(x + 3, y, emu), S(x + 4, y, emu));
                    if (dstPlane is not null)
                        WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((sum + interRnd1dH) >> 6, 0, maxSample));
                    else
                        dstTmp![(y * w) + x] = (short)(((sum + hRnd) >> hShift) - prepBias);
                }
            }
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int sum = Dot8(fv, S(x, y - 3, emu), S(x, y - 2, emu), S(x, y - 1, emu), S(x, y, emu), S(x, y + 1, emu), S(x, y + 2, emu), S(x, y + 3, emu), S(x, y + 4, emu));
                    if (dstPlane is not null)
                        WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((sum + 32) >> 6, 0, maxSample));
                    else
                        dstTmp![(y * w) + x] = (short)(((sum + hRnd) >> hShift) - prepBias);
                }
            }
        }
    }

    private static void RunBilinear<TPixel>(
        Av1PlaneBuffer<TPixel>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        TPixel[] refArr, int refOrigin, int refStride, int dx, int dy,
        ReadOnlySpan<int> emu, int emuStride, int mxPad, int myPad,
        int w, int h, int mx, int my,
        int maxSample, int interBits, int prepBias)
        where TPixel : unmanaged
    {
        int hShift = 4 - interBits;
        int hRnd = hShift > 0 ? (1 << (hShift - 1)) : 0;
        int vShift = 4 + interBits;
        int vRnd = 1 << (vShift - 1);
        int iRnd = 1 << (interBits - 1);
        bool hasEmu = !emu.IsEmpty;

        int S(int x, int y, ReadOnlySpan<int> e) => hasEmu
            ? e[((y + myPad) * emuStride) + x + mxPad]
            : ReadPixel(refArr, refOrigin + ((dy + y) * refStride) + dx + x);

        if (mx != 0 && my != 0)
        {
            int midLen = (h + 1) * w;
            int[]? midRented = midLen > 1024 ? ArrayPool<int>.Shared.Rent(midLen) : null;
            Span<int> mid = midRented is not null ? midRented.AsSpan(0, midLen) : stackalloc int[midLen];
            try
            {
                for (int y = 0; y <= h; y++)
                    for (int x = 0; x < w; x++)
                        mid[(y * w) + x] = ((16 * S(x, y, emu)) + (mx * (S(x + 1, y, emu) - S(x, y, emu))) + hRnd) >> hShift;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int a = mid[(y * w) + x], b = mid[((y + 1) * w) + x];
                        int val = (16 * a) + (my * (b - a));
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((val + vRnd) >> vShift, 0, maxSample));
                        else
                            dstTmp![(y * w) + x] = (short)(((val + 8) >> 4) - prepBias);
                    }
            }
            finally
            {
                if (midRented is not null) ArrayPool<int>.Shared.Return(midRented);
            }
        }
        else if (mx != 0)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int px = ((16 * S(x, y, emu)) + (mx * (S(x + 1, y, emu) - S(x, y, emu))) + hRnd) >> hShift;
                    if (dstPlane is not null)
                        WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((px + iRnd) >> interBits, 0, maxSample));
                    else
                        dstTmp![(y * w) + x] = (short)(px - prepBias);
                }
        }
        else
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int a = S(x, y, emu), b = S(x, y + 1, emu);
                    int val = (16 * a) + (my * (b - a));
                    if (dstPlane is not null)
                        WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((val + 8) >> 4, 0, maxSample));
                    else
                        dstTmp![(y * w) + x] = (short)(((val + hRnd) >> hShift) - prepBias);
                }
        }
    }

    private static void PredictScaled<TPixel>(
        Av1PlaneBuffer<TPixel>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        Av1PlaneBuffer<TPixel> refPlane, int rw, int rh,
        int bx4, int by4, int w, int h, int ssHor, int ssVer,
        Av1Mv mv, in Av1RefScale scale, int filter2d,
        int bitDepth, int maxSample, int interBits, int prepBias)
        where TPixel : unmanaged
    {
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int origX = ((bx4 * hMul) << 4) + (mv.X << (1 - ssHor));
        int origY = ((by4 * vMul) << 4) + (mv.Y << (1 - ssVer));

        static int ScaleMv(int val, int s)
        {
            long tmp = ((long)val * s) + ((s - 0x4000) * 8);
            int mag = (int)((Math.Abs(tmp) + 128) >> 8);
            return (tmp < 0 ? -mag : mag) + 32;
        }

        int posX = ScaleMv(origX, scale.ScaleX);
        int posY = ScaleMv(origY, scale.ScaleY);
        int left = posX >> 10;
        int top = posY >> 10;
        int right = ((posX + ((w - 1) * scale.StepX)) >> 10) + 1;
        int bottom = ((posY + ((h - 1) * scale.StepY)) >> 10) + 1;
        int mx0 = posX & 0x3FF;
        int my0 = posY & 0x3FF;
        int stepX = scale.StepX;
        int stepY = scale.StepY;

        int emuW = right - left + 7;
        int emuH = bottom - top + 7;
        int emuLen = emuW * emuH;
        int[] emu = ArrayPool<int>.Shared.Rent(emuLen);
        int tmpH = (((h - 1) * stepY + my0) >> 10) + (filter2d == Filter2dBilinear ? 2 : 8);
        int midLen = tmpH * w;
        int[] mid = ArrayPool<int>.Shared.Rent(midLen);
        try
        {
            EmuEdge(emuW, emuH, rw, rh, left - 3, top - 3, refPlane.RawArray, refPlane.OriginOffset, refPlane.Stride, emu.AsSpan(0, emuLen), emuW);

            bool isBilin = filter2d == Filter2dBilinear;
            int vDir = Av1Tables.FilterDir[(filter2d * 2) + 0];
            int hDir = Av1Tables.FilterDir[(filter2d * 2) + 1];
            int hShift = isBilin ? (4 - interBits) : (6 - interBits);
            int hRnd = hShift > 0 ? (1 << (hShift - 1)) : 0;
            int vShift = isBilin ? (4 + interBits) : (6 + interBits);
            int vRnd = 1 << (vShift - 1);
            int iRnd = 1 << (interBits - 1);

            int yStartPad = isBilin ? 3 : 0;
            for (int y = 0; y < tmpH; y++)
            {
                int row = (y + yStartPad) * emuW;
                int imx = mx0, ioff = 3;
                for (int x = 0; x < w; x++)
                {
                    int fx = imx >> 6;
                    if (isBilin)
                    {
                        int a = emu[row + ioff], b = emu[row + ioff + 1];
                        mid[(y * w) + x] = ((16 * a) + (fx * (b - a)) + hRnd) >> hShift;
                    }
                    else if (fx != 0)
                    {
                        ReadOnlySpan<sbyte> fh = GetFilter(hDir, w, fx);
                        int sum = Dot8(fh, emu[row + ioff - 3], emu[row + ioff - 2], emu[row + ioff - 1], emu[row + ioff],
                            emu[row + ioff + 1], emu[row + ioff + 2], emu[row + ioff + 3], emu[row + ioff + 4]);
                        mid[(y * w) + x] = (sum + hRnd) >> hShift;
                    }
                    else
                    {
                        mid[(y * w) + x] = emu[row + ioff] << interBits;
                    }
                    imx += stepX;
                    ioff += imx >> 10;
                    imx &= 0x3FF;
                }
            }

            int my = my0;
            int mRowIdx = isBilin ? 0 : 3;
            for (int y = 0; y < h; y++)
            {
                int fy = my >> 6;
                ReadOnlySpan<sbyte> fv = (!isBilin && fy != 0) ? GetFilter(vDir, h, fy) : default;
                for (int x = 0; x < w; x++)
                {
                    int mBase = (mRowIdx * w) + x;
                    if (isBilin)
                    {
                        int a = mid[mBase], b = mid[mBase + w];
                        int val = (16 * a) + (fy * (b - a));
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((val + vRnd) >> vShift, 0, maxSample));
                        else
                            dstTmp![(y * w) + x] = (short)(((val + 8) >> 4) - prepBias);
                    }
                    else if (fy != 0)
                    {
                        int sum = Dot8(fv, mid[mBase - (3 * w)], mid[mBase - (2 * w)], mid[mBase - w], mid[mBase],
                            mid[mBase + w], mid[mBase + (2 * w)], mid[mBase + (3 * w)], mid[mBase + (4 * w)]);
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((sum + vRnd) >> vShift, 0, maxSample));
                        else
                            dstTmp![(y * w) + x] = (short)(((sum + 32) >> 6) - prepBias);
                    }
                    else
                    {
                        int mvVal = mid[mBase];
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x, Math.Clamp((mvVal + iRnd) >> interBits, 0, maxSample));
                        else
                            dstTmp![(y * w) + x] = (short)(mvVal - prepBias);
                    }
                }
                my += stepY;
                mRowIdx += my >> 10;
                my &= 0x3FF;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(emu);
            ArrayPool<int>.Shared.Return(mid);
        }
    }
}
