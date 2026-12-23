// Sub-block VarDCT basis & transforms adapted from libjxl v0.7.0 dec_transforms-inl.h (BSD-3-Clause, the JPEG XL Project Authors; see THIRD-PARTY-NOTICES.txt).
namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// ISO/IEC 18181-1 §G.4 non-rectangular/sub-block inverse VarDCT transforms
/// (<c>IDENTITY</c>/Hornuss, <c>DCT2X2</c>, <c>DCT4X4</c>, <c>DCT4X8</c>, <c>DCT8X4</c>, and <c>AFV0..3</c>),
/// matching libjxl v0.7.0 <c>dec_transforms-inl.h</c> verbatim.
/// </summary>
internal static class JxlVarDctSubTransforms
{
    private static readonly float[][] AfvBasis4x4 =
    [
        [
            0.25f, 0.25f, 0.25f, 0.25f,
            0.25f, 0.25f, 0.25f, 0.25f,
            0.25f, 0.25f, 0.25f, 0.25f,
            0.25f, 0.25f, 0.25f, 0.25f
        ],
        [
            0.876902929799142f, 0.2206518106944235f, -0.10140050393753763f, -0.1014005039375375f,
            0.2206518106944236f, -0.10140050393753777f, -0.10140050393753772f, -0.10140050393753763f,
            -0.10140050393753758f, -0.10140050393753769f, -0.1014005039375375f, -0.10140050393753768f,
            -0.10140050393753768f, -0.10140050393753759f, -0.10140050393753763f, -0.10140050393753741f
        ],
        [
            0.0f, 0.0f, 0.40670075830260755f, 0.44444816619734445f,
            0.0f, 0.0f, 0.19574399372042936f, 0.2929100136981264f,
            -0.40670075830260716f, -0.19574399372042872f, 0.0f, 0.11379074460448091f,
            -0.44444816619734384f, -0.29291001369812636f, -0.1137907446044814f, 0.0f
        ],
        [
            0.0f, 0.0f, -0.21255748058288748f, 0.3085497062849767f,
            0.0f, 0.4706702258572536f, -0.1621205195722993f, 0.0f,
            -0.21255748058287047f, -0.16212051957228327f, -0.47067022585725277f, -0.1464291867126764f,
            0.3085497062849487f, 0.0f, -0.14642918671266536f, 0.4251149611657548f
        ],
        [
            0.0f, -0.7071067811865474f, 0.0f, 0.0f,
            0.7071067811865476f, 0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f, 0.0f
        ],
        [
            -0.4105377591765233f, 0.6235485373547691f, -0.06435071657946274f, -0.06435071657946266f,
            0.6235485373547694f, -0.06435071657946284f, -0.0643507165794628f, -0.06435071657946274f,
            -0.06435071657946272f, -0.06435071657946279f, -0.06435071657946266f, -0.06435071657946277f,
            -0.06435071657946277f, -0.06435071657946273f, -0.06435071657946274f, -0.0643507165794626f
        ],
        [
            0.0f, 0.0f, -0.4517556589999482f, 0.15854503551840063f,
            0.0f, -0.04038515160822202f, 0.0074182263792423875f, 0.39351034269210167f,
            -0.45175565899994635f, 0.007418226379244351f, 0.1107416575309343f, 0.08298163094882051f,
            0.15854503551839705f, 0.3935103426921022f, 0.0829816309488214f, -0.45175565899994796f
        ],
        [
            0.0f, 0.0f, -0.304684750724869f, 0.5112616136591823f,
            0.0f, 0.0f, -0.290480129728998f, -0.06578701549142804f,
            0.304684750724884f, 0.2904801297290076f, 0.0f, -0.23889773523344604f,
            -0.5112616136592012f, 0.06578701549142545f, 0.23889773523345467f, 0.0f
        ],
        [
            0.0f, 0.0f, 0.3017929516615495f, 0.25792362796341184f,
            0.0f, 0.16272340142866204f, 0.09520022653475037f, 0.0f,
            0.3017929516615503f, 0.09520022653475055f, -0.16272340142866173f, -0.35312385449816297f,
            0.25792362796341295f, 0.0f, -0.3531238544981624f, -0.6035859033230976f
        ],
        [
            0.0f, 0.0f, 0.40824829046386274f, 0.0f,
            0.0f, 0.0f, 0.0f, -0.4082482904638628f,
            -0.4082482904638635f, 0.0f, 0.0f, -0.40824829046386296f,
            0.0f, 0.4082482904638634f, 0.408248290463863f, 0.0f
        ],
        [
            0.0f, 0.0f, 0.1747866975480809f, 0.0812611176717539f,
            0.0f, 0.0f, -0.3675398009862027f, -0.307882213957909f,
            -0.17478669754808135f, 0.3675398009862011f, 0.0f, 0.4826689115059883f,
            -0.08126111767175039f, 0.30788221395790305f, -0.48266891150598584f, 0.0f
        ],
        [
            0.0f, 0.0f, -0.21105601049335784f, 0.18567180916109802f,
            0.0f, 0.0f, 0.49215859013738733f, -0.38525013709251915f,
            0.21105601049335806f, -0.49215859013738905f, 0.0f, 0.17419412659916217f,
            -0.18567180916109904f, 0.3852501370925211f, -0.1741941265991621f, 0.0f
        ],
        [
            0.0f, 0.0f, -0.14266084808807264f, -0.3416446842253372f,
            0.0f, 0.7367497537172237f, 0.24627107722075148f, -0.08574019035519306f,
            -0.14266084808807344f, 0.24627107722075137f, 0.14883399227113567f, -0.04768680350229251f,
            -0.3416446842253373f, -0.08574019035519267f, -0.047686803502292804f, -0.14266084808807242f
        ],
        [
            0.0f, 0.0f, -0.13813540350758585f, 0.3302282550303788f,
            0.0f, 0.08755115000587084f, -0.07946706605909573f, -0.4613374887461511f,
            -0.13813540350758294f, -0.07946706605910261f, 0.49724647109535086f, 0.12538059448563663f,
            0.3302282550303805f, -0.4613374887461554f, 0.12538059448564315f, -0.13813540350758452f
        ],
        [
            0.0f, 0.0f, -0.17437602599651067f, 0.0702790691196284f,
            0.0f, -0.2921026642334881f, 0.3623817333531167f, 0.0f,
            -0.1743760259965108f, 0.36238173335311646f, 0.29210266423348785f, -0.4326608024727445f,
            0.07027906911962818f, 0.0f, -0.4326608024727457f, 0.34875205199302267f
        ],
        [
            0.0f, 0.0f, 0.11354987314994337f, -0.07417504595810355f,
            0.0f, 0.19402893032594343f, -0.435190496523228f, 0.21918684838857466f,
            0.11354987314994257f, -0.4351904965232251f, 0.5550443808910661f, -0.25468277124066463f,
            -0.07417504595810233f, 0.2191868483885728f, -0.25468277124066413f, 0.1135498731499429f
        ]
    ];

    /// <summary>Exact <c>IDENTITY</c> (Hornuss) 8×8 inverse transform.</summary>
    public static void InverseIdentity(ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        float b00 = c[0], b01 = c[1], b10 = c[8], b11 = c[9];
        Span<float> dcs =
        [
            b00 + b01 + b10 + b11,
            b00 + b01 - b10 - b11,
            b00 - b01 + b10 - b11,
            b00 - b01 - b10 + b11
        ];

        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 2; x++)
            {
                float blockDc = dcs[(y * 2) + x];
                float residualSum = 0f;
                for (int iy = 0; iy < 4; iy++)
                {
                    for (int ix = 0; ix < 4; ix++)
                    {
                        if (ix == 0 && iy == 0) continue;
                        residualSum += c[((y + (iy * 2)) * 8) + x + (ix * 2)];
                    }
                }
                float center = blockDc - (residualSum * (1f / 16f));
                pixels[(((4 * y) + 1) * stride) + (4 * x) + 1] = center;

                for (int iy = 0; iy < 4; iy++)
                {
                    for (int ix = 0; ix < 4; ix++)
                    {
                        if (ix == 1 && iy == 1) continue;
                        pixels[(((y * 4) + iy) * stride) + (x * 4) + ix] =
                            c[((y + (iy * 2)) * 8) + x + (ix * 2)] + center;
                    }
                }
                pixels[(y * 4 * stride) + (x * 4)] = c[((y + 2) * 8) + x + 2] + center;
            }
        }
    }

    /// <summary>Exact <c>DCT8X4</c> (two 8×4 sub-blocks side by side, matching libjxl <c>ComputeScaledIDCT&lt;8,4&gt;</c>).</summary>
    public static void InverseDct8x4(ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        float b0 = c[0], b1 = c[8];
        Span<float> dcs = [b0 + b1, b0 - b1];
        Span<float> block = stackalloc float[32];

        for (int x = 0; x < 2; x++)
        {
            block[0] = dcs[x];
            for (int iy = 0; iy < 4; iy++)
            {
                for (int ix = 0; ix < 8; ix++)
                {
                    if (ix == 0 && iy == 0) continue;
                    block[(iy * 8) + ix] = c[((x + (iy * 2)) * 8) + ix];
                }
            }
            JxlVarDctDct.ComputeScaledIdct(8, 4, block, pixels[(x * 4)..], stride);
        }
    }

    /// <summary>Exact <c>DCT4X8</c> (two 4×8 sub-blocks stacked vertically, matching libjxl <c>ComputeScaledIDCT&lt;4,8&gt;</c>).</summary>
    public static void InverseDct4x8(ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        float b0 = c[0], b1 = c[8];
        Span<float> dcs = [b0 + b1, b0 - b1];
        Span<float> block = stackalloc float[32];

        for (int y = 0; y < 2; y++)
        {
            block[0] = dcs[y];
            for (int iy = 0; iy < 4; iy++)
            {
                for (int ix = 0; ix < 8; ix++)
                {
                    if (ix == 0 && iy == 0) continue;
                    block[(iy * 8) + ix] = c[((y + (iy * 2)) * 8) + ix];
                }
            }
            JxlVarDctDct.ComputeScaledIdct(4, 8, block, pixels[(y * 4 * stride)..], stride);
        }
    }

    /// <summary>Exact <c>DCT4X4</c> (four 4×4 sub-blocks with 2×2 Hadamard DC split).</summary>
    public static void InverseDct4x4(ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        float b00 = c[0], b01 = c[1], b10 = c[8], b11 = c[9];
        Span<float> dcs =
        [
            b00 + b01 + b10 + b11,
            b00 + b01 - b10 - b11,
            b00 - b01 + b10 - b11,
            b00 - b01 - b10 + b11
        ];
        Span<float> block = stackalloc float[16];

        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 2; x++)
            {
                block[0] = dcs[(y * 2) + x];
                for (int iy = 0; iy < 4; iy++)
                {
                    for (int ix = 0; ix < 4; ix++)
                    {
                        if (ix == 0 && iy == 0) continue;
                        block[(iy * 4) + ix] = c[((y + (iy * 2)) * 8) + x + (ix * 2)];
                    }
                }
                JxlVarDctDct.ComputeScaledIdct(4, 4, block, pixels[((y * 4 * stride) + (x * 4))..], stride);
            }
        }
    }

    /// <summary>Exact <c>DCT2X2</c> hierarchical Hadamard passes (<c>IDCT2TopBlock&lt;2&gt;, &lt;4&gt;, &lt;8&gt;</c>).</summary>
    public static void InverseDct2x2(ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        Span<float> coeffs = stackalloc float[64];
        c[..64].CopyTo(coeffs);
        Idct2TopBlock(coeffs, 2);
        Idct2TopBlock(coeffs, 4);
        Idct2TopBlock(coeffs, 8);
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                pixels[(y * stride) + x] = coeffs[(y * 8) + x];
    }

    private static void Idct2TopBlock(Span<float> block, int s)
    {
        Span<float> temp = stackalloc float[64];
        int half = s >> 1;
        for (int y = 0; y < half; y++)
        {
            for (int x = 0; x < half; x++)
            {
                float c00 = block[(y * 8) + x];
                float c01 = block[(y * 8) + half + x];
                float c10 = block[((y + half) * 8) + x];
                float c11 = block[((y + half) * 8) + half + x];
                temp[(y * 16) + (x * 2)] = c00 + c01 + c10 + c11;
                temp[(y * 16) + (x * 2) + 1] = c00 + c01 - c10 - c11;
                temp[(((y * 2) + 1) * 8) + (x * 2)] = c00 - c01 + c10 - c11;
                temp[(((y * 2) + 1) * 8) + (x * 2) + 1] = c00 - c01 - c10 + c11;
            }
        }
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
                block[(y * 8) + x] = temp[(y * 8) + x];
    }

    /// <summary>Exact <c>AFV0..3</c> diagonal corner transform matching libjxl <c>AFVTransformToPixels</c>.</summary>
    public static void InverseAfv(int afvKind, ReadOnlySpan<float> c, Span<float> pixels, int stride)
    {
        int afvX = afvKind & 1;
        int afvY = afvKind >> 1;
        float b00 = c[0], b01 = c[1], b10 = c[8];
        float dc0 = (b00 + b10 + b01) * 4f;
        float dc1 = b00 + b10 - b01;
        float dc2 = b00 - b10;

        // 1) IAFV 4x4 at (even, even) positions
        Span<float> coeff4 = stackalloc float[16];
        coeff4[0] = dc0;
        for (int iy = 0; iy < 4; iy++)
        {
            for (int ix = 0; ix < 4; ix++)
            {
                if (ix == 0 && iy == 0) continue;
                coeff4[(iy * 4) + ix] = c[(iy * 16) + (ix * 2)];
            }
        }
        Span<float> afvOut = stackalloc float[16];
        for (int i = 0; i < 16; i++)
        {
            float sum = 0f;
            for (int j = 0; j < 16; j++)
                sum += coeff4[j] * AfvBasis4x4[j][i];
            afvOut[i] = sum;
        }
        for (int iy = 0; iy < 4; iy++)
        {
            int sy = afvY == 1 ? 3 - iy : iy;
            for (int ix = 0; ix < 4; ix++)
            {
                int sx = afvX == 1 ? 3 - ix : ix;
                pixels[((iy + (afvY * 4)) * stride) + (afvX * 4) + ix] = afvOut[(sy * 4) + sx];
            }
        }

        // 2) IDCT 4x4 at (odd, even) positions
        Span<float> block = stackalloc float[32];
        block[0] = dc1;
        for (int iy = 0; iy < 4; iy++)
        {
            for (int ix = 0; ix < 4; ix++)
            {
                if (ix == 0 && iy == 0) continue;
                block[(iy * 4) + ix] = c[(iy * 16) + (ix * 2) + 1];
            }
        }
        int off4x4 = (afvY * 4 * stride) + (afvX == 1 ? 0 : 4);
        JxlVarDctDct.ComputeScaledIdct(4, 4, block[..16], pixels[off4x4..], stride);

        // 3) IDCT 4x8 across the other half
        block[0] = dc2;
        for (int iy = 0; iy < 4; iy++)
        {
            for (int ix = 0; ix < 8; ix++)
            {
                if (ix == 0 && iy == 0) continue;
                block[(iy * 8) + ix] = c[((1 + (iy * 2)) * 8) + ix];
            }
        }
        int off4x8 = (afvY == 1 ? 0 : 4) * stride;
        JxlVarDctDct.ComputeScaledIdct(4, 8, block, pixels[off4x8..], stride);
    }
}
