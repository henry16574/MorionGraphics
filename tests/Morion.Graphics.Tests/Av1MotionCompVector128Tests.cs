using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 AV1 運動補償、仿射扭曲、複合混合、InterIntra 與 OBMC 之跨平台 <c>Vector128&lt;T&gt;</c> 路徑
/// 與純量基準 100% 位元等價且暖機後零配置。
/// </summary>
[TestClass]
public sealed class Av1MotionCompVector128Tests
{
    private static readonly int[] TailWidths = [4, 7, 8, 9, 15, 16, 17, 32, 64];

    private static uint NextRand(ref uint s) => s = (s * 1664525u) + 1013904223u;

    private static Av1PlaneBuffer<byte> CreatePlane(int w, int h, int pad, uint seed)
    {
        var plane = new Av1PlaneBuffer<byte>(w, h, w, h, pad, clear: true);
        uint rng = seed;
        byte[] arr = plane.RawArray;
        for (int i = 0; i < arr.Length; i++)
            arr[i] = (byte)(NextRand(ref rng) >> 24);
        return plane;
    }

    private static Av1PlaneBuffer<byte> ClonePlane(Av1PlaneBuffer<byte> src)
    {
        var dst = new Av1PlaneBuffer<byte>(src.Width, src.Height, src.Width, src.Height, 16, clear: true);
        src.RawArray.AsSpan(0, Math.Min(src.RawArray.Length, dst.RawArray.Length)).CopyTo(dst.RawArray);
        return dst;
    }

    private static Av1WarpParams CreateWarp(int m0, int m1, int m2, int m3, int m4, int m5)
    {
        var wm = new Av1WarpParams { Type = Av1WarpType.Affine, M0 = m0, M1 = m1, M2 = m2, M3 = m3, M4 = m4, M5 = m5 };
        Av1WarpMotion.TryGetShearParams(ref wm);
        return wm;
    }

    private static short[] CreateTmp(int len, uint seed, int min = -400, int max = 4400)
    {
        var arr = new short[len];
        uint rng = seed;
        int range = max - min + 1;
        for (int i = 0; i < len; i++)
            arr[i] = (short)(min + (int)(NextRand(ref rng) % (uint)range));
        return arr;
    }

    private static void ScalarWarp8Bit(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<byte> refPlane, int refW, int refH,
        int bx4, int by4, int bw4, int bh4, int ssHor, int ssVer, in Av1WarpParams wm)
    {
        int w = bw4 * (4 >> ssHor), h = bh4 * (4 >> ssVer);
        int rw = (refW + ssHor) >> ssHor, rh = (refH + ssVer) >> ssVer;
        Span<int> emu = stackalloc int[15 * 15];
        Span<int> mid = stackalloc int[15 * 8];
        ReadOnlySpan<sbyte> wf = Av1Tables.WarpFilters;
        byte[] rArr = refPlane.RawArray;
        int rOrig = refPlane.OriginOffset, rStr = refPlane.Stride;

        for (int y = 0; y < h; y += 8)
        {
            int srcY = (by4 * 4) + ((y + 4) << ssVer);
            long mat3Y = ((long)wm.M3 * srcY) + wm.M0, mat5Y = ((long)wm.M5 * srcY) + wm.M1;
            for (int x = 0; x < w; x += 8)
            {
                int srcX = (bx4 * 4) + ((x + 4) << ssHor);
                long mvx = (((long)wm.M2 * srcX) + mat3Y) >> ssHor;
                long mvy = (((long)wm.M4 * srcX) + mat5Y) >> ssVer;
                int dx = (int)(mvx >> 16) - 4, dy = (int)(mvy >> 16) - 4;
                int mx = (((int)mvx & 0xFFFF) - (wm.Alpha * 4) - (wm.Beta * 7)) & ~0x3F;
                int my = (((int)mvy & 0xFFFF) - (wm.Gamma * 4) - (wm.Delta * 4)) & ~0x3F;
                bool needEmu = dx < 3 || dx + 12 > rw || dy < 3 || dy + 12 > rh;
                if (needEmu)
                {
                    for (int ej = 0; ej < 15; ej++)
                    {
                        int sy = Math.Clamp(dy - 3 + ej, 0, rh - 1);
                        for (int ei = 0; ei < 15; ei++)
                            emu[(ej * 15) + ei] = rArr[rOrig + (sy * rStr) + Math.Clamp(dx - 3 + ei, 0, rw - 1)];
                    }
                }
                int curMx = mx;
                for (int j = 0; j < 15; j++, curMx += wm.Beta)
                {
                    int tmx = curMx;
                    for (int i = 0; i < 8; i++, tmx += wm.Alpha)
                    {
                        ReadOnlySpan<sbyte> f = wf.Slice(Math.Clamp(64 + ((tmx + 512) >> 10), 0, 192) * 8, 8);
                        int sum = 0;
                        if (needEmu)
                            for (int t = 0; t < 8; t++) sum += f[t] * emu[(j * 15) + i + t];
                        else
                        {
                            int rr = rOrig + ((dy + j - 3) * rStr) + dx + i - 3;
                            for (int t = 0; t < 8; t++) sum += f[t] * rArr[rr + t];
                        }
                        mid[(j * 8) + i] = (sum + 4) >> 3;
                    }
                }
                int curMy = my;
                for (int j = 0; j < 8; j++, curMy += wm.Delta)
                {
                    int tmy = curMy;
                    for (int i = 0; i < 8; i++, tmy += wm.Gamma)
                    {
                        ReadOnlySpan<sbyte> f = wf.Slice(Math.Clamp(64 + ((tmy + 512) >> 10), 0, 192) * 8, 8);
                        int sum = 0;
                        for (int t = 0; t < 8; t++) sum += f[t] * mid[((j + t) * 8) + i];
                        if (dstPlane is not null)
                            dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y + j) * dstPlane.Stride) + dstX + x + i] = (byte)Math.Clamp((sum + 1024) >> 11, 0, 255);
                        else
                            dstTmp![((y + j) * tmpStride) + x + i] = (short)((sum + 64) >> 7);
                    }
                }
            }
        }
    }

    private static void Scalar8TapByte(
        Av1PlaneBuffer<byte>? dstPlane, short[]? dstTmp, int dstX, int dstY,
        Av1PlaneBuffer<byte> refPlane, int dx, int dy, int w, int h, int mx, int my, int filter2d)
    {
        int vDir = Av1Tables.FilterDir[(filter2d * 2) + 0];
        int hDir = Av1Tables.FilterDir[(filter2d * 2) + 1];
        ReadOnlySpan<sbyte> fh = mx != 0 ? Av1Tables.SubpelFilters.Slice((((w > 4 ? (hDir & 3) : (3 + (hDir & 1))) * 15) + (mx - 1)) * 8, 8) : default;
        ReadOnlySpan<sbyte> fv = my != 0 ? Av1Tables.SubpelFilters.Slice((((h > 4 ? (vDir & 3) : (3 + (vDir & 1))) * 15) + (my - 1)) * 8, 8) : default;
        byte[] rArr = refPlane.RawArray;
        int rOrig = refPlane.OriginOffset, rStr = refPlane.Stride;

        if (mx != 0 && my != 0)
        {
            int[] mid = new int[(h + 7) * w];
            for (int y = 0; y < h + 7; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0, rr = rOrig + ((dy + y - 3) * rStr) + dx + x - 3;
                    for (int t = 0; t < 8; t++) s += fh[t] * rArr[rr + t];
                    mid[(y * w) + x] = (s + 2) >> 2;
                }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0;
                    for (int t = 0; t < 8; t++) s += fv[t] * mid[((y + t) * w) + x];
                    if (dstPlane is not null)
                        dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 512) >> 10, 0, 255);
                    else
                        dstTmp![(y * w) + x] = (short)((s + 32) >> 6);
                }
        }
        else if (mx != 0)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0, rr = rOrig + ((dy + y) * rStr) + dx + x - 3;
                    for (int t = 0; t < 8; t++) s += fh[t] * rArr[rr + t];
                    if (dstPlane is not null)
                        dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 34) >> 6, 0, 255);
                    else
                        dstTmp![(y * w) + x] = (short)((s + 2) >> 2);
                }
        }
        else
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0, rr = rOrig + ((dy + y - 3) * rStr) + dx + x;
                    for (int t = 0; t < 8; t++) s += fv[t] * rArr[rr + (t * rStr)];
                    if (dstPlane is not null)
                        dstPlane.RawArray[dstPlane.OriginOffset + ((dstY + y) * dstPlane.Stride) + dstX + x] = (byte)Math.Clamp((s + 32) >> 6, 0, 255);
                    else
                        dstTmp![(y * w) + x] = (short)((s + 2) >> 2);
                }
        }
    }

    /// <summary>驗證 Predict 整數位移寫入 16-bit 複合緩衝與 1D-H / 1D-V / 2D-HV 8-tap 預測位元等價且零配置。</summary>
    [TestMethod]
    public void Given_IntegerAndSubpelMvs_When_PredictByte_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        var refPlane = CreatePlane(128, 128, 16, 0x10203040u);
        var dstSimd = new Av1PlaneBuffer<byte>(128, 128, 128, 128, 16, clear: true);
        var dstRef = new Av1PlaneBuffer<byte>(128, 128, 128, 128, 16, clear: true);
        var tmpSimd = new short[64 * 64];
        var tmpRef = new short[64 * 64];
        var mcMid = new short[71 * 64];
        Av1RefScale noScale = default;
        (int bw4, int bh4)[] sizes = [(1, 1), (1, 2), (2, 1), (2, 2), (4, 4), (8, 8), (16, 16)];
        (short mvx, short mvy)[] mvs = [(0, 0), (5, 0), (0, 7), (3, 5), (4, 7)];
        // Warm-up all block sizes & 1D-H / 1D-V / 2D-HV / integer paths
        foreach (var (bw4, bh4) in sizes)
        {
            foreach (var (mvx, mvy) in mvs)
            {
                var mv = new Av1Mv { X = mvx, Y = mvy };
                Av1MotionComp.Predict<byte>(dstSimd, null, 16, 16, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
                Av1MotionComp.Predict<byte>(null, tmpSimd, 0, 0, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
            }
        }

        // Act
        bool allExact = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var (bw4, bh4) in sizes)
        {
            foreach (var (mvx, mvy) in mvs)
            {
                var mv = new Av1Mv { X = mvx, Y = mvy };
                Av1MotionComp.Predict<byte>(dstSimd, null, 16, 16, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
                Av1MotionComp.Predict<byte>(null, tmpSimd, 0, 0, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
            }
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        foreach (var (bw4, bh4) in sizes)
        {
            int w = bw4 * 4, h = bh4 * 4;
            foreach (var (mvx, mvy) in mvs)
            {
                var mv = new Av1Mv { X = mvx, Y = mvy };
                int rmx = (mv.X & 15) << 1, rmy = (mv.Y & 15) << 1;
                Av1MotionComp.Predict<byte>(dstSimd, null, 16, 16, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
                Av1MotionComp.Predict<byte>(null, tmpSimd, 0, 0, refPlane, 128, 128, 4, 4, bw4, bh4, 0, 0, mv, in noScale, 0, 8, false, mcMid);
                if (rmx == 0 && rmy == 0)
                {
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                        {
                            byte exp = refPlane.RawArray[refPlane.OriginOffset + ((16 + y) * refPlane.Stride) + 16 + x];
                            if (dstSimd.RawArray[dstSimd.OriginOffset + ((16 + y) * dstSimd.Stride) + 16 + x] != exp) allExact = false;
                            if (tmpSimd[(y * w) + x] != (short)(exp << 4)) allExact = false;
                        }
                }
                else
                {
                    Scalar8TapByte(dstRef, null, 16, 16, refPlane, 16, 16, w, h, rmx, rmy, 0);
                    Scalar8TapByte(null, tmpRef, 0, 0, refPlane, 16, 16, w, h, rmx, rmy, 0);
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                        {
                            if (dstSimd.RawArray[dstSimd.OriginOffset + ((16 + y) * dstSimd.Stride) + 16 + x] !=
                                dstRef.RawArray[dstRef.OriginOffset + ((16 + y) * dstRef.Stride) + 16 + x]) allExact = false;
                            if (tmpSimd[(y * w) + x] != tmpRef[(y * w) + x]) allExact = false;
                        }
                }
            }
        }

        // Assert
        Assert.IsTrue(allExact, "Av1MotionComp.Predict 8-bit 輸出與純量基準不一致。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 ApplyWarpBlock 在平移、正負旋轉／切變、內部與邊界夾取（4:4:4/4:2:0）下位元等價且零配置。</summary>
    [TestMethod]
    public void Given_WarpMatricesAndEdges_When_ApplyWarpBlockByte_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        var refPlane = CreatePlane(96, 96, 16, 0x55667788u);
        var dstSimd = new Av1PlaneBuffer<byte>(96, 96, 96, 96, 16, clear: true);
        var dstRef = new Av1PlaneBuffer<byte>(96, 96, 96, 96, 16, clear: true);
        var tmpSimd = new short[64 * 64];
        var tmpRef = new short[64 * 64];
        Av1WarpParams[] warps =
        [
            CreateWarp(0x10000, 0x10000, 0x10000, 0, 0, 0x10000),
            CreateWarp(0x28000, 0x14000, 0x10800, -0x0600, 0x0500, 0x0F800),
            CreateWarp(-0x30000, -0x20000, 0x0F000, 0x0700, -0x0400, 0x11000),
        ];
        Av1MotionComp.ApplyWarpBlock<byte>(dstSimd, null, 8, 8, 64, refPlane, 96, 96, 4, 4, 4, 4, 0, 0, in warps[1], 8);
        Av1MotionComp.ApplyWarpBlock<byte>(null, tmpSimd, 0, 0, 64, refPlane, 96, 96, 4, 4, 4, 4, 0, 0, in warps[1], 8);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (ref readonly var wm in warps.AsSpan())
        {
            Av1MotionComp.ApplyWarpBlock<byte>(dstSimd, null, 8, 8, 64, refPlane, 96, 96, 4, 4, 4, 4, 0, 0, in wm, 8);
            Av1MotionComp.ApplyWarpBlock<byte>(null, tmpSimd, 0, 0, 64, refPlane, 96, 96, 4, 4, 4, 4, 0, 0, in wm, 8);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool allExact = true;
        foreach (ref readonly var wm in warps.AsSpan())
        {
            foreach (var (bx4, by4, bw4, bh4, ss) in new[] { (0, 0, 2, 2, 0), (4, 4, 4, 4, 0), (4, 4, 8, 8, 1), (18, 18, 4, 4, 0) })
            {
                int w = bw4 * (4 >> ss), h = bh4 * (4 >> ss);
                Av1MotionComp.ApplyWarpBlock<byte>(dstSimd, null, 4, 4, w, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm, 8);
                ScalarWarp8Bit(dstRef, null, 4, 4, w, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm);
                Av1MotionComp.ApplyWarpBlock<byte>(null, tmpSimd, 0, 0, 64, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm, 8);
                ScalarWarp8Bit(null, tmpRef, 0, 0, 64, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        if (dstSimd.RawArray[dstSimd.OriginOffset + ((4 + y) * dstSimd.Stride) + 4 + x] !=
                            dstRef.RawArray[dstRef.OriginOffset + ((4 + y) * dstRef.Stride) + 4 + x]) allExact = false;
                        if (tmpSimd[(y * 64) + x] != tmpRef[(y * 64) + x]) allExact = false;
                    }
            }
        }

        // Assert
        Assert.IsTrue(allExact, "ApplyWarpBlock 8-bit 輸出與純量基準不一致。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 Avg / WAvg / MaskBlend 在全尾端寬度與各種權重下位元等價且零配置。</summary>
    [TestMethod]
    public void Given_TailWidthsAndWeights_When_AvgWAvgMaskBlend_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        var dstSimd = new Av1PlaneBuffer<byte>(64, 16, 64, 16, 16, clear: true);
        short[] t1 = CreateTmp(64 * 16, 0x1111u), t2 = CreateTmp(64 * 16, 0x2222u);
        byte[] mask = new byte[64 * 16];
        uint rng = 0x3333u;
        for (int i = 0; i < mask.Length; i++) mask[i] = (byte)(NextRand(ref rng) % 65u);
        Av1MotionComp.Avg(dstSimd, 0, 0, t1, t2, 64, 16, 8);
        Av1MotionComp.WAvg(dstSimd, 0, 0, t1, t2, 64, 16, 9, 8);
        Av1MotionComp.MaskBlend(dstSimd, 0, 0, t1, t2, 64, 16, mask, 8);

        // Act
        long allocAvg = 0, allocWAvg = 0, allocMask = 0;
        foreach (int w in TailWidths)
        {
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            Av1MotionComp.Avg(dstSimd, 0, 0, t1, t2, w, 8, 8);
            long b1 = GC.GetAllocatedBytesForCurrentThread();
            Av1MotionComp.WAvg(dstSimd, 0, 0, t1, t2, w, 8, 5, 8);
            long b2 = GC.GetAllocatedBytesForCurrentThread();
            Av1MotionComp.MaskBlend(dstSimd, 0, 0, t1, t2, w, 8, mask.AsSpan(0, w * 8), 8);
            long b3 = GC.GetAllocatedBytesForCurrentThread();
            allocAvg += b1 - b0;
            allocWAvg += b2 - b1;
            allocMask += b3 - b2;
        }
        long alloc = allocAvg + allocWAvg + allocMask;
        bool allExact = true;
        foreach (int w in TailWidths)
        {
            Av1MotionComp.Avg(dstSimd, 0, 0, t1, t2, w, 8, 8);
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < w; x++)
                    if (dstSimd.RawArray[dstSimd.OriginOffset + (y * dstSimd.Stride) + x] != (byte)Math.Clamp((t1[(y * w) + x] + t2[(y * w) + x] + 16) >> 5, 0, 255))
                        allExact = false;

            Av1MotionComp.WAvg(dstSimd, 0, 0, t1, t2, w, 8, 11, 8);
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < w; x++)
                    if (dstSimd.RawArray[dstSimd.OriginOffset + (y * dstSimd.Stride) + x] != (byte)Math.Clamp(((t1[(y * w) + x] * 11) + (t2[(y * w) + x] * 5) + 128) >> 8, 0, 255))
                        allExact = false;

            Av1MotionComp.MaskBlend(dstSimd, 0, 0, t1, t2, w, 8, mask.AsSpan(0, w * 8), 8);
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < w; x++)
                {
                    int m = mask[(y * w) + x];
                    if (dstSimd.RawArray[dstSimd.OriginOffset + (y * dstSimd.Stride) + x] != (byte)Math.Clamp(((t1[(y * w) + x] * m) + (t2[(y * w) + x] * (64 - m)) + 512) >> 10, 0, 255))
                        allExact = false;
                }
        }

        // Assert
        Assert.IsTrue(allExact, "Avg / WAvg / MaskBlend 輸出與純量基準不一致。");
        Assert.AreEqual(0L, alloc, $"avg={allocAvg} wavg={allocWAvg} mask={allocMask}");
    }

    /// <summary>驗證 DiffWtdMask 在 4:4:4 / 4:2:2 / 4:2:0 與正負 sign 下對影像與遮罩皆位元等價且零配置。</summary>
    [TestMethod]
    public void Given_SubsamplingAndSigns_When_DiffWtdMask_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        var dstSimd = new Av1PlaneBuffer<byte>(64, 16, 64, 16, 16, clear: true);
        short[] t1 = CreateTmp(64 * 16, 0x4444u), t2 = CreateTmp(64 * 16, 0x5555u);
        byte[] maskSimd = new byte[64 * 16], maskRef = new byte[64 * 16];
        int[] evenWidths = [4, 8, 10, 16, 18, 32, 64];
        Av1MotionComp.DiffWtdMask(dstSimd, 0, 0, t1, t2, 64, 8, maskSimd, 0, 0, 0, 8);
        Av1MotionComp.DiffWtdMask(dstSimd, 0, 0, t1, t2, 64, 8, maskSimd, 1, 1, 1, 8);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (int w in evenWidths)
            Av1MotionComp.DiffWtdMask(dstSimd, 0, 0, t1, t2, w, 8, maskSimd, 1, 1, 1, 8);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool allExact = true;
        foreach (var (ssH, ssV) in new[] { (0, 0), (1, 0), (1, 1) })
            foreach (int sign in new[] { 0, 1 })
                foreach (int w in evenWidths)
                {
                    Array.Clear(maskSimd); Array.Clear(maskRef);
                    Av1MotionComp.DiffWtdMask(dstSimd, 0, 0, t1, t2, w, 8, maskSimd, sign, ssH, ssV, 8);
                    int mw = w >> ssH, mOff = 0;
                    for (int y = 0, hRem = 8; y < 8; y++, hRem--)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int m = Math.Min(38 + ((Math.Abs(t1[(y * w) + x] - t2[(y * w) + x]) + 8) >> 8), 64);
                            byte exp = (byte)Math.Clamp(((t1[(y * w) + x] * m) + (t2[(y * w) + x] * (64 - m)) + 512) >> 10, 0, 255);
                            if (dstSimd.RawArray[dstSimd.OriginOffset + (y * dstSimd.Stride) + x] != exp) allExact = false;
                            if (ssH != 0)
                            {
                                x++;
                                int n = Math.Min(38 + ((Math.Abs(t1[(y * w) + x] - t2[(y * w) + x]) + 8) >> 8), 64);
                                byte exp2 = (byte)Math.Clamp(((t1[(y * w) + x] * n) + (t2[(y * w) + x] * (64 - n)) + 512) >> 10, 0, 255);
                                if (dstSimd.RawArray[dstSimd.OriginOffset + (y * dstSimd.Stride) + x] != exp2) allExact = false;
                                int mx = x >> 1;
                                if ((hRem & ssV) != 0) maskRef[mOff + mx] = (byte)((m + n + maskRef[mOff + mx] + 2 - sign) >> 2);
                                else if (ssV != 0) maskRef[mOff + mx] = (byte)(m + n);
                                else maskRef[mOff + mx] = (byte)((m + n + 1 - sign) >> 1);
                            }
                            else maskRef[mOff + x] = (byte)m;
                        }
                        if (ssV == 0 || (hRem & 1) != 0) mOff += mw;
                    }
                    if (!maskSimd.AsSpan(0, mOff).SequenceEqual(maskRef.AsSpan(0, mOff))) allExact = false;
                }

        // Assert
        Assert.IsTrue(allExact, "DiffWtdMask 影像或遮罩輸出與純量基準不一致。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 InterIntraBlend、ObmcBlendH 與 ObmcBlendV 在多種區塊尺寸與步幅下位元等價且零配置。</summary>
    [TestMethod]
    public void Given_BlockSizesAndStrides_When_InterIntraAndObmc_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        var baseDst = CreatePlane(64, 64, 16, 0x66778899u);
        var dstSimd = ClonePlane(baseDst);
        byte[] intra = new byte[64 * 64], mask = new byte[64 * 64];
        (int w, int h)[] blockSizes = [(8, 8), (8, 16), (16, 8), (16, 16), (32, 32)];
        uint rng = 0x99887766u;
        for (int i = 0; i < intra.Length; i++) { intra[i] = (byte)(NextRand(ref rng) >> 24); mask[i] = (byte)(NextRand(ref rng) % 65u); }
        Av1MotionComp.InterIntraBlend(dstSimd, 0, 0, intra, 32, 32, mask, 40);
        Av1MotionComp.ObmcBlendH(dstSimd, 0, 0, intra, 32, 32, 40);
        Av1MotionComp.ObmcBlendV(dstSimd, 0, 0, intra, 32, 32, 40);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var (w, h) in blockSizes)
        {
            Av1MotionComp.InterIntraBlend(dstSimd, 4, 4, intra, w, h, mask.AsSpan(0, w * h), 40);
            Av1MotionComp.ObmcBlendH(dstSimd, 4, 4, intra, w, h, 40);
            Av1MotionComp.ObmcBlendV(dstSimd, 4, 4, intra, w, h, 40);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool allExact = true;
        foreach (var (w, h) in new[] { (8, 8), (8, 16), (16, 8), (16, 16), (32, 32) })
        {
            var d1 = ClonePlane(baseDst); var d2 = ClonePlane(baseDst);
            Av1MotionComp.InterIntraBlend(d1, 4, 4, intra, w, h, mask.AsSpan(0, w * h), 40);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = d2.OriginOffset + ((4 + y) * d2.Stride) + 4 + x;
                    int m = mask[(y * w) + x];
                    if (d1.RawArray[o] != (byte)(((d2.RawArray[o] * (64 - m)) + (intra[(y * 40) + x] * m) + 32) >> 6)) allExact = false;
                }

            d1 = ClonePlane(baseDst); d2 = ClonePlane(baseDst);
            Av1MotionComp.ObmcBlendH(d1, 4, 4, intra, w, h, 40);
            for (int y = 0; y < (h * 3) >> 2; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = d2.OriginOffset + ((4 + y) * d2.Stride) + 4 + x;
                    int m = Av1Tables.ObmcMasks[h + y];
                    if (d1.RawArray[o] != (byte)(((d2.RawArray[o] * (64 - m)) + (intra[(y * 40) + x] * m) + 32) >> 6)) allExact = false;
                }

            d1 = ClonePlane(baseDst); d2 = ClonePlane(baseDst);
            Av1MotionComp.ObmcBlendV(d1, 4, 4, intra, w, h, 40);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < (w * 3) >> 2; x++)
                {
                    int o = d2.OriginOffset + ((4 + y) * d2.Stride) + 4 + x;
                    int m = Av1Tables.ObmcMasks[w + x];
                    if (d1.RawArray[o] != (byte)(((d2.RawArray[o] * (64 - m)) + (intra[(y * 40) + x] * m) + 32) >> 6)) allExact = false;
                }
        }

        // Assert
        Assert.IsTrue(allExact, "InterIntra / OBMC 輸出與純量基準不一致。");
        Assert.AreEqual(0L, alloc);
    }
}
