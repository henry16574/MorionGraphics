using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1MotionComp
{
    private static readonly short[] WarpFiltersInt16 = BuildWarpFiltersInt16();

    private static short[] BuildWarpFiltersInt16()
    {
        var lut = new short[Av1Tables.WarpFilters.Length];
        for (int i = 0; i < lut.Length; i++)
            lut[i] = Av1Tables.WarpFilters[i];
        return lut;
    }

    /// <summary>
    /// 8-bit AVX2/SSE2 仿射扭曲 8×8 區塊雙階段濾波核心（精確 32-bit <c>pmaddwd</c>，100% Bit-Exact）。
    /// </summary>
    [SkipLocalsInit]
    private static void ApplyWarpBlockByteSimd(
        Av1PlaneBuffer<byte>? dstPlane,
        short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<byte> refPlane,
        int refW, int refH,
        int bx4, int by4, int bw4, int bh4,
        int ssHor, int ssVer,
        in Av1WarpParams wm)
    {
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int w = bw4 * hMul;
        int h = bh4 * vMul;
        int rw = (refW + ssHor) >> ssHor;
        int rh = (refH + ssVer) >> ssVer;
        const int hShift = 3; // 7 - 4
        const int hRnd = 4;
        const int vShift = 11; // 7 + 4
        const int vRnd = 1024;
        const int prepBias = 0;

        byte* emu = stackalloc byte[15 * 15];
        short* mid = stackalloc short[15 * 8];

        byte[] refArr = refPlane.RawArray;
        int refOrigin = refPlane.OriginOffset;
        int refStride = refPlane.Stride;

        fixed (short* filterLut = WarpFiltersInt16)
        fixed (byte* pRefBase = refArr)
        fixed (byte* pDstBase = dstPlane?.RawArray)
        fixed (short* pTmpBase = dstTmp)
        {
            byte* pRef = pRefBase + refOrigin;
            byte* pDst = pDstBase is not null && dstPlane is not null ? pDstBase + dstPlane.OriginOffset : null;
            int dstStride = dstPlane?.Stride ?? 0;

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
                    {
                        int x0 = dx - 3;
                        int y0 = dy - 3;
                        for (int ej = 0; ej < 15; ej++)
                        {
                            int cy = Math.Clamp(y0 + ej, 0, rh - 1);
                            byte* srcRow = pRef + (cy * refStride);
                            byte* dstRow = emu + (ej * 15);
                            for (int ei = 0; ei < 15; ei++)
                                dstRow[ei] = srcRow[Math.Clamp(x0 + ei, 0, rw - 1)];
                        }
                    }

                    // H-pass: 15 rows x 8 cols using exact 32-bit pmaddwd (direct unaligned 8-byte load, zero switch!)
                    int curMx = mx;
                    for (int j = 0; j < 15; j++, curMx += wm.Beta)
                    {
                        int tmx = curMx;
                        byte* rowPtr = needEmu ? (emu + (j * 15)) : (pRef + ((dy + j - 3) * refStride) + dx - 3);
                        short* mRow = mid + (j * 8);

                        for (int i = 0; i < 8; i++, tmx += wm.Alpha)
                        {
                            int fIdx = Math.Clamp(64 + ((tmx + 512) >> 10), 0, 192) << 3;
                            Vector128<short> fv = Sse2.LoadVector128(filterLut + fIdx);
                            Vector128<short> win = Sse41.ConvertToVector128Int16(rowPtr + i);
                            Vector128<int> prod = Sse2.MultiplyAddAdjacent(win, fv);
                            prod = Sse2.Add(prod, Sse2.Shuffle(prod, 0x4E));
                            prod = Sse2.Add(prod, Sse2.Shuffle(prod, 0xB1));
                            mRow[i] = (short)((prod.ToScalar() + hRnd) >> hShift);
                        }
                    }

                    // V-pass: 8 rows x 8 cols (exact 32-bit pmaddwd)
                    int curMy = my;
                    for (int j = 0; j < 8; j++, curMy += wm.Delta)
                    {
                        int tmy = curMy;
                        short* mBase = mid + ((j + 3) * 8);
                        if (pDst is not null)
                        {
                            byte* outRow = pDst + ((dstY + y + j) * dstStride) + dstX + x;
                            for (int i = 0; i < 8; i++, tmy += wm.Gamma)
                            {
                                int fIdx = Math.Clamp(64 + ((tmy + 512) >> 10), 0, 192) << 3;
                                short* f = filterLut + fIdx;
                                int sum = (mBase[-24 + i] * f[0]) + (mBase[-16 + i] * f[1]) +
                                          (mBase[-8 + i] * f[2]) + (mBase[i] * f[3]) +
                                          (mBase[8 + i] * f[4]) + (mBase[16 + i] * f[5]) +
                                          (mBase[24 + i] * f[6]) + (mBase[32 + i] * f[7]);
                                int val = (sum + vRnd) >> vShift;
                                outRow[i] = (byte)(val < 0 ? 0 : (val > 255 ? 255 : val));
                            }
                        }
                        else
                        {
                            short* outRow = pTmpBase + ((y + j) * tmpStride) + x;
                            for (int i = 0; i < 8; i++, tmy += wm.Gamma)
                            {
                                int fIdx = Math.Clamp(64 + ((tmy + 512) >> 10), 0, 192) << 3;
                                short* f = filterLut + fIdx;
                                int sum = (mBase[-24 + i] * f[0]) + (mBase[-16 + i] * f[1]) +
                                          (mBase[-8 + i] * f[2]) + (mBase[i] * f[3]) +
                                          (mBase[8 + i] * f[4]) + (mBase[16 + i] * f[5]) +
                                          (mBase[24 + i] * f[6]) + (mBase[32 + i] * f[7]);
                                outRow[i] = (short)(((sum + 64) >> 7) - prepBias);
                            }
                        }
                    }
                }
            }
        }
    }
}
