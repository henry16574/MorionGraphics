using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>快速 8×8 可分離蝶形 DCT / IDCT 變換核心（精確對標正交 DCT-II / IDCT-III 基底）。</summary>
internal static partial class JpegFastDct
{
    private const float C2 = 1.3065629648763766f; // sqrt(2) * cos(pi / 8)
    private const float S2 = 0.5411961001461970f; // sqrt(2) * sin(pi / 8)
    private const float D1 = 1.3870398453221475f; // sqrt(2) * cos(1 * pi / 16)
    private const float D3 = 1.1758756024193588f; // sqrt(2) * cos(3 * pi / 16)
    private const float D5 = 0.7856949583871022f; // sqrt(2) * cos(5 * pi / 16)
    private const float D7 = 0.2758993792829431f; // sqrt(2) * cos(7 * pi / 16)

    private const int ScaleBits = 13;
    private const int IC2 = 10703; // round(C2 * 8192)
    private const int IS2 = 4433;  // round(S2 * 8192)
    private const int ID1 = 11363; // round(D1 * 8192)
    private const int ID3 = 9633;  // round(D3 * 8192)
    private const int ID5 = 6436;  // round(D5 * 8192)
    private const int ID7 = 2260;  // round(D7 * 8192)

    /// <summary>純整數 13-bit 定點 8×8 IDCT（與標量參考 100% 位元級一致），將反量化後的自然序 16-bit 係數直接寫入目標平面。</summary>
    public static void InverseDct8x8(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        if (Avx2.IsSupported)
        {
            InverseDct8x8Avx2(dequantNatural, dstPlane, dstStride);
            return;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            InverseDct8x8AdvSimd(dequantNatural, dstPlane, dstStride);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            InverseDct8x8Vector128(dequantNatural, dstPlane, dstStride);
            return;
        }
        InverseDct8x8Scalar(dequantNatural, dstPlane, dstStride);
    }

    internal static void InverseDct8x8Scalar(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        Span<int> ws = stackalloc int[64];

        for (int r = 0; r < 8; r++)
        {
            int off = r * 8;
            int x0 = dequantNatural[off];
            int x1 = dequantNatural[off + 1];
            int x2 = dequantNatural[off + 2];
            int x3 = dequantNatural[off + 3];
            int x4 = dequantNatural[off + 4];
            int x5 = dequantNatural[off + 5];
            int x6 = dequantNatural[off + 6];
            int x7 = dequantNatural[off + 7];

            if ((x1 | x2 | x3 | x4 | x5 | x6 | x7) == 0)
            {
                int dc = x0 << 2;
                ws[off] = dc; ws[off + 1] = dc; ws[off + 2] = dc; ws[off + 3] = dc;
                ws[off + 4] = dc; ws[off + 5] = dc; ws[off + 6] = dc; ws[off + 7] = dc;
                continue;
            }

            int x0s = x0 << ScaleBits;
            int x4s = x4 << ScaleBits;
            int z0 = x0s + x4s;
            int z1 = x0s - x4s;
            int z2 = (IC2 * x2) + (IS2 * x6);
            int z3 = (IS2 * x2) - (IC2 * x6);

            int e0 = z0 + z2;
            int e3 = z0 - z2;
            int e1 = z1 + z3;
            int e2 = z1 - z3;

            int o0 = (ID1 * x1) + (ID3 * x3) + (ID5 * x5) + (ID7 * x7);
            int o1 = (ID3 * x1) - (ID7 * x3) - (ID1 * x5) - (ID5 * x7);
            int o2 = (ID5 * x1) - (ID1 * x3) + (ID7 * x5) + (ID3 * x7);
            int o3 = (ID7 * x1) - (ID5 * x3) + (ID3 * x5) - (ID1 * x7);

            ws[off]     = (e0 + o0 + 1024) >> 11;
            ws[off + 1] = (e1 + o1 + 1024) >> 11;
            ws[off + 2] = (e2 + o2 + 1024) >> 11;
            ws[off + 3] = (e3 + o3 + 1024) >> 11;
            ws[off + 4] = (e3 - o3 + 1024) >> 11;
            ws[off + 5] = (e2 - o2 + 1024) >> 11;
            ws[off + 6] = (e1 - o1 + 1024) >> 11;
            ws[off + 7] = (e0 - o0 + 1024) >> 11;
        }

        for (int c = 0; c < 8; c++)
        {
            int x0 = ws[c];
            int x1 = ws[8 + c];
            int x2 = ws[16 + c];
            int x3 = ws[24 + c];
            int x4 = ws[32 + c];
            int x5 = ws[40 + c];
            int x6 = ws[48 + c];
            int x7 = ws[56 + c];

            if ((x1 | x2 | x3 | x4 | x5 | x6 | x7) == 0)
            {
                int val = ((x0 + 16) >> 5) + 128;
                byte b = (byte)(uint)(val < 0 ? 0 : (val > 255 ? 255 : val));
                for (int r = 0; r < 8; r++) dstPlane[(r * dstStride) + c] = b;
                continue;
            }

            int x0s = x0 << ScaleBits;
            int x4s = x4 << ScaleBits;
            int z0 = x0s + x4s;
            int z1 = x0s - x4s;
            int z2 = (IC2 * x2) + (IS2 * x6);
            int z3 = (IS2 * x2) - (IC2 * x6);

            int e0 = z0 + z2;
            int e3 = z0 - z2;
            int e1 = z1 + z3;
            int e2 = z1 - z3;

            int o0 = (ID1 * x1) + (ID3 * x3) + (ID5 * x5) + (ID7 * x7);
            int o1 = (ID3 * x1) - (ID7 * x3) - (ID1 * x5) - (ID5 * x7);
            int o2 = (ID5 * x1) - (ID1 * x3) + (ID7 * x5) + (ID3 * x7);
            int o3 = (ID7 * x1) - (ID5 * x3) + (ID3 * x5) - (ID1 * x7);

            dstPlane[c]                   = ClampFixed(e0 + o0);
            dstPlane[dstStride + c]       = ClampFixed(e1 + o1);
            dstPlane[(2 * dstStride) + c] = ClampFixed(e2 + o2);
            dstPlane[(3 * dstStride) + c] = ClampFixed(e3 + o3);
            dstPlane[(4 * dstStride) + c] = ClampFixed(e3 - o3);
            dstPlane[(5 * dstStride) + c] = ClampFixed(e2 - o2);
            dstPlane[(6 * dstStride) + c] = ClampFixed(e1 - o1);
            dstPlane[(7 * dstStride) + c] = ClampFixed(e0 - o0);
        }
    }

    private static byte ClampFixed(int sum)
    {
        int v = ((sum + 131072) >> 18) + 128;
        return v <= 0 ? (byte)0 : (v >= 255 ? (byte)255 : (byte)v);
    }

    public static void InverseDct8x8(ReadOnlySpan<int> dequantNatural, Span<byte> output)
    {
        Span<float> tmp = stackalloc float[64];

        for (int r = 0; r < 8; r++)
        {
            int ro = r * 8;
            float x0 = dequantNatural[ro];
            int x1i = dequantNatural[ro + 1], x2i = dequantNatural[ro + 2], x3i = dequantNatural[ro + 3];
            int x4i = dequantNatural[ro + 4], x5i = dequantNatural[ro + 5], x6i = dequantNatural[ro + 6], x7i = dequantNatural[ro + 7];

            if ((x1i | x2i | x3i | x4i | x5i | x6i | x7i) == 0)
            {
                tmp[ro] = x0; tmp[ro + 1] = x0; tmp[ro + 2] = x0; tmp[ro + 3] = x0;
                tmp[ro + 4] = x0; tmp[ro + 5] = x0; tmp[ro + 6] = x0; tmp[ro + 7] = x0;
                continue;
            }

            Idct1D(x0, x1i, x2i, x3i, x4i, x5i, x6i, x7i, tmp.Slice(ro, 8));
        }

        Span<float> colOut = stackalloc float[8];
        for (int c = 0; c < 8; c++)
        {
            float x0 = tmp[c];
            float x1 = tmp[8 + c], x2 = tmp[16 + c], x3 = tmp[24 + c];
            float x4 = tmp[32 + c], x5 = tmp[40 + c], x6 = tmp[48 + c], x7 = tmp[56 + c];

            if (x1 == 0f && x2 == 0f && x3 == 0f && x4 == 0f && x5 == 0f && x6 == 0f && x7 == 0f)
            {
                int val = (int)MathF.Round((x0 * 0.125f) + 128f);
                byte b = (byte)(val < 0 ? 0 : (val > 255 ? 255 : val));
                output[c] = b; output[8 + c] = b; output[16 + c] = b; output[24 + c] = b;
                output[32 + c] = b; output[40 + c] = b; output[48 + c] = b; output[56 + c] = b;
                continue;
            }

            Idct1D(x0, x1, x2, x3, x4, x5, x6, x7, colOut);
            for (int y = 0; y < 8; y++)
            {
                int val = (int)MathF.Round((colOut[y] * 0.125f) + 128f);
                output[(y * 8) + c] = (byte)(val < 0 ? 0 : (val > 255 ? 255 : val));
            }
        }
    }

    public static void InverseDct8x8(ReadOnlySpan<float> dequantNatural, Span<byte> output)
    {
        Span<float> tmp = stackalloc float[64];

        for (int r = 0; r < 8; r++)
        {
            int ro = r * 8;
            Idct1D(
                dequantNatural[ro], dequantNatural[ro + 1], dequantNatural[ro + 2], dequantNatural[ro + 3],
                dequantNatural[ro + 4], dequantNatural[ro + 5], dequantNatural[ro + 6], dequantNatural[ro + 7],
                tmp.Slice(ro, 8));
        }

        Span<float> colOut = stackalloc float[8];
        for (int c = 0; c < 8; c++)
        {
            Idct1D(
                tmp[c], tmp[8 + c], tmp[16 + c], tmp[24 + c],
                tmp[32 + c], tmp[40 + c], tmp[48 + c], tmp[56 + c],
                colOut);
            for (int y = 0; y < 8; y++)
            {
                int val = (int)MathF.Round((colOut[y] * 0.125f) + 128f);
                output[(y * 8) + c] = (byte)(val < 0 ? 0 : (val > 255 ? 255 : val));
            }
        }
    }

    public static void ForwardDct8x8(ReadOnlySpan<float> spatial, Span<float> dct)
    {
        if (Avx2.IsSupported && Fma.IsSupported)
        {
            ForwardDct8x8Avx2(spatial, dct);
            return;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            ForwardDct8x8AdvSimd(spatial, dct);
            return;
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            ForwardDct8x8Vector128(spatial, dct);
            return;
        }
        ForwardDct8x8Scalar(spatial, dct);
    }

    internal static void ForwardDct8x8Scalar(ReadOnlySpan<float> spatial, Span<float> dct)
    {
        Span<float> tmp = stackalloc float[64];
        for (int y = 0; y < 8; y++)
        {
            int ro = y * 8;
            Fdct1D(
                spatial[ro], spatial[ro + 1], spatial[ro + 2], spatial[ro + 3],
                spatial[ro + 4], spatial[ro + 5], spatial[ro + 6], spatial[ro + 7],
                tmp.Slice(ro, 8));
        }

        Span<float> colOut = stackalloc float[8];
        for (int u = 0; u < 8; u++)
        {
            Fdct1D(
                tmp[u], tmp[8 + u], tmp[16 + u], tmp[24 + u],
                tmp[32 + u], tmp[40 + u], tmp[48 + u], tmp[56 + u],
                colOut);
            for (int v = 0; v < 8; v++)
            {
                dct[(v * 8) + u] = colOut[v] * 0.125f;
            }
        }
    }

    private static void Idct1D(
        float x0, float x1, float x2, float x3, float x4, float x5, float x6, float x7, Span<float> dst)
    {
        float t0 = x0 + x4;
        float t1 = x0 - x4;
        float e0 = (x2 * C2) + (x6 * S2);
        float e1 = (x2 * S2) - (x6 * C2);

        float ev0 = t0 + e0;
        float ev3 = t0 - e0;
        float ev1 = t1 + e1;
        float ev2 = t1 - e1;

        float o0 = (x1 * D1) + (x3 * D3) + (x5 * D5) + (x7 * D7);
        float o1 = (x1 * D3) - (x3 * D7) - (x5 * D1) - (x7 * D5);
        float o2 = (x1 * D5) - (x3 * D1) + (x5 * D7) + (x7 * D3);
        float o3 = (x1 * D7) - (x3 * D5) + (x5 * D3) - (x7 * D1);

        dst[0] = ev0 + o0;
        dst[7] = ev0 - o0;
        dst[1] = ev1 + o1;
        dst[6] = ev1 - o1;
        dst[2] = ev2 + o2;
        dst[5] = ev2 - o2;
        dst[3] = ev3 + o3;
        dst[4] = ev3 - o3;
    }

    private static void Fdct1D(
        float x0, float x1, float x2, float x3, float x4, float x5, float x6, float x7, Span<float> dst)
    {
        float s0 = x0 + x7, a0 = x0 - x7;
        float s1 = x1 + x6, a1 = x1 - x6;
        float s2 = x2 + x5, a2 = x2 - x5;
        float s3 = x3 + x4, a3 = x3 - x4;

        float q0 = s0 + s3;
        float q1 = s1 + s2;
        float p0 = s0 - s3;
        float p1 = s1 - s2;

        dst[0] = q0 + q1;
        dst[4] = q0 - q1;
        dst[2] = (p0 * C2) + (p1 * S2);
        dst[6] = (p0 * S2) - (p1 * C2);

        dst[1] = (a0 * D1) + (a1 * D3) + (a2 * D5) + (a3 * D7);
        dst[3] = (a0 * D3) - (a1 * D7) - (a2 * D1) - (a3 * D5);
        dst[5] = (a0 * D5) - (a1 * D1) + (a2 * D7) + (a3 * D3);
        dst[7] = (a0 * D7) - (a1 * D5) + (a2 * D3) - (a3 * D1);
    }
}
