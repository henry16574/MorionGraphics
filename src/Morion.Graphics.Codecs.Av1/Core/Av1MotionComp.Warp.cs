// Ported from dav1d 1.4.1 src/mc_tmpl.c & src/recon_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC; see THIRD-PARTY-NOTICES.txt).
namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 全域／區域仿射扭曲（Warped Motion）8×8 區塊雙階段濾波核心
/// （移植自 <c>dav1d 1.4.1 src/mc_tmpl.c warp_affine_8x8</c> 與 <c>src/recon_tmpl.c warp_affine</c>）。
/// </summary>
internal static partial class Av1MotionComp
{
    public static void ApplyWarpBlock<TPixel>(
        Av1PlaneBuffer<TPixel>? dstPlane,
        short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<TPixel> refPlane,
        int refW, int refH,
        int bx4, int by4, int bw4, int bh4,
        int ssHor, int ssVer,
        in Av1WarpParams wm,
        int bitDepth)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            ApplyWarpBlockByteSimd(
                System.Runtime.CompilerServices.Unsafe.As<Av1PlaneBuffer<byte>>(dstPlane),
                dstTmp, dstX, dstY, tmpStride,
                System.Runtime.CompilerServices.Unsafe.As<Av1PlaneBuffer<byte>>(refPlane),
                refW, refH, bx4, by4, bw4, bh4, ssHor, ssVer, in wm);
            return;
        }
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            ApplyWarpBlockByteVector128(
                System.Runtime.CompilerServices.Unsafe.As<Av1PlaneBuffer<byte>>(dstPlane),
                dstTmp, dstX, dstY, tmpStride,
                System.Runtime.CompilerServices.Unsafe.As<Av1PlaneBuffer<byte>>(refPlane),
                refW, refH, bx4, by4, bw4, bh4, ssHor, ssVer, in wm);
            return;
        }
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int w = bw4 * hMul;
        int h = bh4 * vMul;
        int rw = (refW + ssHor) >> ssHor;
        int rh = (refH + ssVer) >> ssVer;
        int maxSample = (1 << bitDepth) - 1;
        int interBits = GetIntermediateBits(bitDepth);
        int prepBias = GetPrepBias(bitDepth);
        int hShift = 7 - interBits;
        int hRnd = 1 << (hShift - 1);
        int vShift = 7 + interBits;
        int vRnd = 1 << (vShift - 1);

        Span<int> emu = stackalloc int[15 * 15];
        Span<int> mid = stackalloc int[15 * 8];
        ReadOnlySpan<sbyte> wf = Av1Tables.WarpFilters;
        TPixel[] refArr = refPlane.RawArray;
        int refOrigin = refPlane.OriginOffset;
        int refStride = refPlane.Stride;

        for (int y = 0; y < h; y += 8)
        {
            int srcY = (by4 * 4) + ((y + 4) << ssVer);
            long mat3Y = ((long)wm.M3 * srcY) + wm.M0;
            long mat5Y = ((long)wm.M5 * srcY) + wm.M1;
            for (int x = 0; x < w; x += 8)
            {
                int srcX = (bx4 * 4) + ((x + 4) << ssHor);
                long mvx = (((long)wm.M2 * srcX) + mat3Y) >> ssHor;
                long mvy = (((long)wm.M4 * srcX) + mat5Y) >> ssVer;

                int dx = (int)(mvx >> 16) - 4;
                int mx = (((int)mvx & 0xFFFF) - (wm.Alpha * 4) - (wm.Beta * 7)) & ~0x3F;
                int dy = (int)(mvy >> 16) - 4;
                int my = (((int)mvy & 0xFFFF) - (wm.Gamma * 4) - (wm.Delta * 4)) & ~0x3F;

                bool needEmu = dx < 3 || dx + 12 > rw || dy < 3 || dy + 12 > rh;
                if (needEmu)
                    EmuEdge(15, 15, rw, rh, dx - 3, dy - 3, refArr, refOrigin, refStride, emu, 15);

                int curMx = mx;
                for (int j = 0; j < 15; j++, curMx += wm.Beta)
                {
                    int tmx = curMx;
                    int sy = dy + j - 3;
                    for (int i = 0; i < 8; i++, tmx += wm.Alpha)
                    {
                        int fIdx = Math.Clamp(64 + ((tmx + 512) >> 10), 0, 192) * 8;
                        ReadOnlySpan<sbyte> f = wf.Slice(fIdx, 8);
                        int sum;
                        if (needEmu)
                        {
                            int er = j * 15;
                            sum = Dot8(f, emu[er + i], emu[er + i + 1], emu[er + i + 2], emu[er + i + 3],
                                emu[er + i + 4], emu[er + i + 5], emu[er + i + 6], emu[er + i + 7]);
                        }
                        else
                        {
                            int rr = refOrigin + (sy * refStride) + dx + i;
                            sum = Dot8(f, ReadPixel(refArr, rr - 3), ReadPixel(refArr, rr - 2), ReadPixel(refArr, rr - 1), ReadPixel(refArr, rr),
                                ReadPixel(refArr, rr + 1), ReadPixel(refArr, rr + 2), ReadPixel(refArr, rr + 3), ReadPixel(refArr, rr + 4));
                        }
                        mid[(j * 8) + i] = (sum + hRnd) >> hShift;
                    }
                }

                int curMy = my;
                for (int j = 0; j < 8; j++, curMy += wm.Delta)
                {
                    int tmy = curMy;
                    int mBase = (j + 3) * 8;
                    for (int i = 0; i < 8; i++, tmy += wm.Gamma)
                    {
                        int fIdx = Math.Clamp(64 + ((tmy + 512) >> 10), 0, 192) * 8;
                        ReadOnlySpan<sbyte> f = wf.Slice(fIdx, 8);
                        int sum = Dot8(f,
                            mid[mBase - 24 + i], mid[mBase - 16 + i], mid[mBase - 8 + i], mid[mBase + i],
                            mid[mBase + 8 + i], mid[mBase + 16 + i], mid[mBase + 24 + i], mid[mBase + 32 + i]);
                        if (dstPlane is not null)
                            WritePixel(dstPlane.RawArray, dstPlane.OriginOffset + ((dstY + y + j) * dstPlane.Stride) + dstX + x + i,
                                Math.Clamp((sum + vRnd) >> vShift, 0, maxSample));
                        else
                            dstTmp![((y + j) * tmpStride) + x + i] = (short)(((sum + 64) >> 7) - prepBias);
                    }
                }
            }
        }
    }
}
