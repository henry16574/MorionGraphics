// Ported from dav1d 1.4.1 src/warpmv.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC; see THIRD-PARTY-NOTICES.txt).
using System.Numerics;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 全域／區域仿射扭曲參數計算與 shear 分解（移植自 <c>dav1d 1.4.1 src/warpmv.c</c> 與 <c>derive_warpmv</c>）。
/// </summary>
internal static class Av1WarpMotion
{
    public static Av1WarpParams CreateIdentity() => new()
    {
        Type = Av1WarpType.Identity,
        M0 = 0,
        M1 = 0,
        M2 = 1 << 16,
        M3 = 0,
        M4 = 0,
        M5 = 1 << 16
    };

    private static short ClipWarpParam(int v)
    {
        int cv = Math.Clamp(v, short.MinValue, short.MaxValue);
        int mag = (Math.Abs(cv) + 32) >> 6;
        return (short)((cv < 0 ? -mag : mag) << 6);
    }

    private static int ApplySign(int mag, int signSource) => signSource < 0 ? -mag : mag;

    private static int ApplySign64(int mag, long signSource) => signSource < 0 ? -mag : mag;

    private static int ResolveDivisor32(uint d, out int shift)
    {
        shift = 31 - BitOperations.LeadingZeroCount(d);
        int e = (int)(d - (1u << shift));
        int f = shift > 8
            ? (e + (1 << (shift - 9))) >> (shift - 8)
            : e << (8 - shift);
        shift += 14;
        return Av1Tables.WarpDivLut[f];
    }

    private static int ResolveDivisor64(ulong d, out int shift)
    {
        shift = 63 - BitOperations.LeadingZeroCount(d);
        long e = (long)(d - (1UL << shift));
        long f = shift > 8
            ? (e + (1L << (shift - 9))) >> (shift - 8)
            : e << (8 - shift);
        shift += 14;
        return Av1Tables.WarpDivLut[(int)f];
    }

    /// <summary>將 3×2 仿射矩陣分解為 <c>alpha/beta/gamma/delta</c> 並回傳是否有效（<c>true</c> 表示有效，對齊 <c>!dav1d_get_shear_params</c>）。</summary>
    public static bool TryGetShearParams(ref Av1WarpParams wm)
    {
        if (wm.M2 <= 0)
        {
            wm.Invalid = true;
            return false;
        }

        wm.Alpha = ClipWarpParam(wm.M2 - 0x10000);
        wm.Beta = ClipWarpParam(wm.M3);

        int y = ApplySign(ResolveDivisor32((uint)Math.Abs(wm.M2), out int shift), wm.M2);
        int rnd = (1 << shift) >> 1;

        long v1 = ((long)wm.M4 * 0x10000) * y;
        int gMag = (int)((Math.Abs(v1) + rnd) >> shift);
        wm.Gamma = ClipWarpParam(ApplySign64(gMag, v1));

        long v2 = ((long)wm.M3 * wm.M4) * y;
        int dMag = (int)((Math.Abs(v2) + rnd) >> shift);
        wm.Delta = ClipWarpParam(wm.M5 - ApplySign64(dMag, v2) - 0x10000);

        bool invalid =
            (4 * Math.Abs(wm.Alpha) + 7 * Math.Abs(wm.Beta) >= 0x10000) ||
            (4 * Math.Abs(wm.Gamma) + 4 * Math.Abs(wm.Delta) >= 0x10000);
        wm.Invalid = invalid;
        return !invalid;
    }

    private static int GetMultShiftNonDiag(long px, int idet, int shift)
    {
        long v1 = px * idet;
        int v2 = ApplySign64((int)((Math.Abs(v1) + ((1L << shift) >> 1)) >> shift), v1);
        return Math.Clamp(v2, -0x1FFF, 0x1FFF);
    }

    private static int GetMultShiftDiag(long px, int idet, int shift)
    {
        long v1 = px * idet;
        int v2 = ApplySign64((int)((Math.Abs(v1) + ((1L << shift) >> 1)) >> shift), v1);
        return Math.Clamp(v2, 0xE001, 0x11FFF);
    }

    /// <summary>將全域扭曲模型平移分量投影至指定區塊中心（<c>dav1d_set_affine_mv2d</c>）。</summary>
    public static void SetAffineMv2d(int bw4, int bh4, Av1Mv mv, ref Av1WarpParams wm, int bx4, int by4)
    {
        int rsuy = (2 * bh4) - 1;
        int rsux = (2 * bw4) - 1;
        int isuy = (by4 * 4) + rsuy;
        int isux = (bx4 * 4) + rsux;

        wm.M0 = Math.Clamp((mv.X * 0x2000) - (isux * (wm.M2 - 0x10000) + isuy * wm.M3), -0x800000, 0x7FFFFF);
        wm.M1 = Math.Clamp((mv.Y * 0x2000) - (isux * wm.M4 + isuy * (wm.M5 - 0x10000)), -0x800000, 0x7FFFFF);
    }

    /// <summary>使用整數最小二乘法從鄰近運動向量點對擬合局部仿射模型（<c>dav1d_find_affine_int</c>）。</summary>
    public static bool TryFindAffineInt(
        ReadOnlySpan<int> pts,
        int np,
        int bw4,
        int bh4,
        Av1Mv mv,
        out Av1WarpParams wm,
        int bx4,
        int by4)
    {
        wm = CreateIdentity();
        int a00 = 0, a01 = 0, a11 = 0;
        int bx0 = 0, bx1 = 0, by0 = 0, by1 = 0;
        int rsuy = (2 * bh4) - 1;
        int rsux = (2 * bw4) - 1;
        int suy = rsuy * 8;
        int sux = rsux * 8;
        int duy = suy + mv.Y;
        int dux = sux + mv.X;
        int isuy = (by4 * 4) + rsuy;
        int isux = (bx4 * 4) + rsux;

        for (int i = 0; i < np; i++)
        {
            int b = i * 4;
            int sx = pts[b + 0] - sux;
            int sy = pts[b + 1] - suy;
            int dx = pts[b + 2] - dux;
            int dy = pts[b + 3] - duy;
            if (Math.Abs(sx - dx) < 256 && Math.Abs(sy - dy) < 256)
            {
                a00 += ((sx * sx) >> 2) + (sx * 2) + 8;
                a01 += ((sx * sy) >> 2) + sx + sy + 4;
                a11 += ((sy * sy) >> 2) + (sy * 2) + 8;
                bx0 += ((sx * dx) >> 2) + sx + dx + 8;
                bx1 += ((sy * dx) >> 2) + sy + dx + 4;
                by0 += ((sx * dy) >> 2) + sx + dy + 4;
                by1 += ((sy * dy) >> 2) + sy + dy + 8;
            }
        }

        long det = ((long)a00 * a11) - ((long)a01 * a01);
        if (det == 0) return false;

        int idet = ApplySign64(ResolveDivisor64((ulong)Math.Abs(det), out int shift), det);
        shift -= 16;
        if (shift < 0)
        {
            idet <<= -shift;
            shift = 0;
        }

        wm.M2 = GetMultShiftDiag(((long)a11 * bx0) - ((long)a01 * bx1), idet, shift);
        wm.M3 = GetMultShiftNonDiag(((long)a00 * bx1) - ((long)a01 * bx0), idet, shift);
        wm.M4 = GetMultShiftNonDiag(((long)a11 * by0) - ((long)a01 * by1), idet, shift);
        wm.M5 = GetMultShiftDiag(((long)a00 * by1) - ((long)a01 * by0), idet, shift);

        wm.M0 = Math.Clamp((mv.X * 0x2000) - (isux * (wm.M2 - 0x10000) + isuy * wm.M3), -0x800000, 0x7FFFFF);
        wm.M1 = Math.Clamp((mv.Y * 0x2000) - (isux * wm.M4 + isuy * (wm.M5 - 0x10000)), -0x800000, 0x7FFFFF);
        return true;
    }

    /// <summary>依門檻篩選採樣點並推導區塊局部 Affine 模型（對標 <c>dav1d derive_warpmv</c>）。</summary>
    public static Av1WarpParams DeriveWarpFromSamples(
        Span<int> pts,
        int np,
        int bw4,
        int bh4,
        Av1Mv mv,
        int bx4,
        int by4)
    {
        if (np <= 0) return CreateIdentity();

        Span<int> mvd = stackalloc int[8];
        int thresh = 4 * Math.Clamp(Math.Max(bw4, bh4), 4, 28);
        int keep = 0;
        for (int i = 0; i < np; i++)
        {
            int b = i * 4;
            int d = Math.Abs(pts[b + 2] - pts[b + 0] - mv.X) +
                    Math.Abs(pts[b + 3] - pts[b + 1] - mv.Y);
            if (d > thresh) mvd[i] = -1;
            else { mvd[i] = d; keep++; }
        }

        if (keep == 0)
        {
            keep = 1;
        }
        else
        {
            for (int i = 0, j = np - 1, k = 0; k < np - keep; k++, i++, j--)
            {
                while (mvd[i] != -1) i++;
                while (mvd[j] == -1) j--;
                if (i > j) break;
                mvd[i] = mvd[j];
                int bi = i * 4, bj = j * 4;
                pts[bi + 0] = pts[bj + 0];
                pts[bi + 1] = pts[bj + 1];
                pts[bi + 2] = pts[bj + 2];
                pts[bi + 3] = pts[bj + 3];
            }
        }

        if (TryFindAffineInt(pts, keep, bw4, bh4, mv, out Av1WarpParams wm, bx4, by4) &&
            TryGetShearParams(ref wm))
        {
            wm.Type = Av1WarpType.Affine;
            return wm;
        }

        return CreateIdentity();
    }
}
