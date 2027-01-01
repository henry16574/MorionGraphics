using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Imaging;

public static partial class HdrTonemapper
{
    private static void TonemapReinhardCore(
        ReadOnlySpan<float> src, int sStride, int w, int h, int ch,
        Span<float> dstF, int dfStride, Span<byte> dstB, int dbStride, bool isByteDst,
        in HdrTonemapOptions opts, bool isBgr)
    {
        if (!float.IsFinite(opts.Intensity))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.Intensity, "Intensity must be finite.");
        if (!float.IsFinite(opts.LightAdaptation))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.LightAdaptation, "LightAdaptation must be finite.");
        if (!float.IsFinite(opts.ColorAdaptation))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.ColorAdaptation, "ColorAdaptation must be finite.");

        float w0 = isBgr ? 0.0722f : 0.2126f;
        float w2 = isBgr ? 0.2126f : 0.0722f;
        int pixels = checked(w * h);
        double sumL = 0.0, sumLog = 0.0, sumC0 = 0.0, sumC1 = 0.0, sumC2 = 0.0;
        float minLog = float.PositiveInfinity, maxLog = float.NegativeInfinity;

        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
            for (int x = 0; x < w; x++)
            {
                int i = x * ch;
                float c0 = SanitizeHdr(sr[i]), c1 = SanitizeHdr(sr[i + 1]), c2 = SanitizeHdr(sr[i + 2]);
                float lum = (w0 * c0) + (0.7152f * c1) + (w2 * c2);
                float logL = MathF.Log(lum + HdrEps);
                sumL += lum; sumLog += logL; sumC0 += c0; sumC1 += c1; sumC2 += c2;
                if (logL < minLog) minLog = logL;
                if (logL > maxLog) maxLog = logL;
            }
        }

        float invN = 1f / pixels;
        float meanL = (float)(sumL * invN), meanLog = (float)(sumLog * invN);
        float m0 = (float)(sumC0 * invN), m1 = (float)(sumC1 * invN), m2 = (float)(sumC2 * invN);
        float logRange = maxLog - minLog;
        float key = logRange > HdrEps ? (maxLog - meanLog) / logRange : 0.5f;
        float m = 0.3f + (0.7f * MathF.Pow(Math.Clamp(key, 0f, 1f), 1.4f));
        float f = MathF.Exp(-opts.Intensity);
        float invGamma = 1f / opts.Gamma;
        float g0 = (opts.ColorAdaptation * m0) + ((1f - opts.ColorAdaptation) * meanL);
        float g1 = (opts.ColorAdaptation * m1) + ((1f - opts.ColorAdaptation) * meanL);
        float g2 = (opts.ColorAdaptation * m2) + ((1f - opts.ColorAdaptation) * meanL);

        float maxOut = HdrEps;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
            for (int x = 0; x < w; x++)
            {
                int i = x * ch;
                float c0 = SanitizeHdr(sr[i]), c1 = SanitizeHdr(sr[i + 1]), c2 = SanitizeHdr(sr[i + 2]);
                float lum = (w0 * c0) + (0.7152f * c1) + (w2 * c2);
                float o0 = EvalReinhardChannel(c0, lum, g0, opts.LightAdaptation, opts.ColorAdaptation, f, m);
                float o1 = EvalReinhardChannel(c1, lum, g1, opts.LightAdaptation, opts.ColorAdaptation, f, m);
                float o2 = EvalReinhardChannel(c2, lum, g2, opts.LightAdaptation, opts.ColorAdaptation, f, m);
                float mx = MathF.Max(o0, MathF.Max(o1, o2));
                if (mx > maxOut) maxOut = mx;
            }
        }

        float invMax = 1f / maxOut;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
            Span<float> dfRow = isByteDst ? default : dstF.Slice(y * dfStride, w * ch);
            Span<byte> dbRow = isByteDst ? dstB.Slice(y * dbStride, w * ch) : default;
            for (int x = 0; x < w; x++)
            {
                int i = x * ch;
                float c0 = SanitizeHdr(sr[i]), c1 = SanitizeHdr(sr[i + 1]), c2 = SanitizeHdr(sr[i + 2]);
                float a = ch == 4 ? Math.Clamp(float.IsFinite(sr[i + 3]) ? sr[i + 3] : 0f, 0f, 1f) : 1f;
                float lum = (w0 * c0) + (0.7152f * c1) + (w2 * c2);
                float o0 = ApplyGamma(EvalReinhardChannel(c0, lum, g0, opts.LightAdaptation, opts.ColorAdaptation, f, m) * invMax, invGamma);
                float o1 = ApplyGamma(EvalReinhardChannel(c1, lum, g1, opts.LightAdaptation, opts.ColorAdaptation, f, m) * invMax, invGamma);
                float o2 = ApplyGamma(EvalReinhardChannel(c2, lum, g2, opts.LightAdaptation, opts.ColorAdaptation, f, m) * invMax, invGamma);
                WritePixel(dfRow, dbRow, isByteDst, i, ch, o0, o1, o2, a);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvalReinhardChannel(float cVal, float lum, float gAdapt, float lightAdapt, float colorAdapt, float f, float m)
    {
        float local = (colorAdapt * cVal) + ((1f - colorAdapt) * lum);
        float adapt = (lightAdapt * local) + ((1f - lightAdapt) * gAdapt);
        float denom = cVal + MathF.Pow(MathF.Max(f * adapt, HdrEps), m);
        return denom > HdrEps ? cVal / denom : 0f;
    }

    private static void TonemapDragoCore(
        ReadOnlySpan<float> src, int sStride, int w, int h, int ch,
        Span<float> dstF, int dfStride, Span<byte> dstB, int dbStride, bool isByteDst,
        in HdrTonemapOptions opts, bool isBgr)
    {
        if (!float.IsFinite(opts.Saturation) || opts.Saturation < 0f)
            throw new ArgumentOutOfRangeException(nameof(opts), opts.Saturation, "Saturation must be finite and non-negative.");
        if (!float.IsFinite(opts.DragoBias) || !(opts.DragoBias > 0f && opts.DragoBias < 1f))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.DragoBias, "DragoBias must be in (0, 1).");

        float w0 = isBgr ? 0.0722f : 0.2126f;
        float w2 = isBgr ? 0.2126f : 0.0722f;
        double sumLog = 0.0;
        float maxL = HdrEps;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
            for (int x = 0; x < w; x++)
            {
                int i = x * ch;
                float lum = (w0 * SanitizeHdr(sr[i])) + (0.7152f * SanitizeHdr(sr[i + 1])) + (w2 * SanitizeHdr(sr[i + 2]));
                sumLog += MathF.Log(lum + 1e-4f);
                if (lum > maxL) maxL = lum;
            }
        }

        float lwa = MathF.Exp((float)(sumLog / ((long)w * h)));
        float log10Max = MathF.Log10((maxL / MathF.Max(lwa, HdrEps)) + 1f);
        if (log10Max < HdrEps) log10Max = 1f;
        float biasP = MathF.Log(opts.DragoBias) / MathF.Log(0.5f);
        float invMaxL = 1f / maxL, invLwa = 1f / MathF.Max(lwa, HdrEps), invGamma = 1f / opts.Gamma;

        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
            Span<float> dfRow = isByteDst ? default : dstF.Slice(y * dfStride, w * ch);
            Span<byte> dbRow = isByteDst ? dstB.Slice(y * dbStride, w * ch) : default;
            for (int x = 0; x < w; x++)
            {
                int i = x * ch;
                float c0 = SanitizeHdr(sr[i]), c1 = SanitizeHdr(sr[i + 1]), c2 = SanitizeHdr(sr[i + 2]);
                float a = ch == 4 ? Math.Clamp(float.IsFinite(sr[i + 3]) ? sr[i + 3] : 0f, 0f, 1f) : 1f;
                float lum = (w0 * c0) + (0.7152f * c1) + (w2 * c2);
                if (lum <= HdrEps) { WritePixel(dfRow, dbRow, isByteDst, i, ch, 0f, 0f, 0f, a); continue; }
                float denomLog = MathF.Log(2f + (8f * MathF.Pow(lum * invMaxL, biasP)));
                float ld = Math.Clamp((MathF.Log((lum * invLwa) + 1f) / log10Max) / denomLog, 0f, 1f);
                float invLum = 1f / lum;
                WritePixel(dfRow, dbRow, isByteDst, i, ch,
                    ApplyGamma(MathF.Pow(c0 * invLum, opts.Saturation) * ld, invGamma),
                    ApplyGamma(MathF.Pow(c1 * invLum, opts.Saturation) * ld, invGamma),
                    ApplyGamma(MathF.Pow(c2 * invLum, opts.Saturation) * ld, invGamma), a);
            }
        }
    }

    private static void TonemapMantiukCore(
        ReadOnlySpan<float> src, int sStride, int w, int h, int ch,
        Span<float> dstF, int dfStride, Span<byte> dstB, int dbStride, bool isByteDst,
        in HdrTonemapOptions opts, bool isBgr)
    {
        if (!float.IsFinite(opts.MantiukScale) || !(opts.MantiukScale > 0f))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.MantiukScale, "MantiukScale must be finite and positive.");
        if (!float.IsFinite(opts.Saturation) || opts.Saturation < 0f)
            throw new ArgumentOutOfRangeException(nameof(opts), opts.Saturation, "Saturation must be finite and non-negative.");

        float w0 = isBgr ? 0.0722f : 0.2126f;
        float w2 = isBgr ? 0.2126f : 0.0722f;
        int pixels = checked(w * h);

        float[] logLumArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] rhsArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] solArr = ArrayPool<float>.Shared.Rent(pixels);
        try
        {
            Span<float> logLum = logLumArr.AsSpan(0, pixels);
            Span<float> rhs = rhsArr.AsSpan(0, pixels);
            Span<float> sol = solArr.AsSpan(0, pixels);

            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = x * ch;
                    float lum = (w0 * SanitizeHdr(sr[i])) + (0.7152f * SanitizeHdr(sr[i + 1])) + (w2 * SanitizeHdr(sr[i + 2]));
                    logLum[row + x] = MathF.Log10(lum + HdrEps);
                }
            }

            float scale = opts.MantiukScale;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    float v = logLum[idx], div = 0f;
                    if (x > 0) div += MantiukMapContrast(v - logLum[idx - 1], scale);
                    if (x + 1 < w) div += MantiukMapContrast(v - logLum[idx + 1], scale);
                    if (y > 0) div += MantiukMapContrast(v - logLum[idx - w], scale);
                    if (y + 1 < h) div += MantiukMapContrast(v - logLum[idx + w], scale);
                    rhs[idx] = div;
                    sol[idx] = v * scale;
                }
            }

            float omega = Math.Clamp(2f / (1f + MathF.Sin(MathF.PI / (Math.Max(w, h) + 2f))), 1.0f, 1.9f);
            const float anchorEps = 1e-4f;
            for (int iter = 0; iter < 150; iter++)
            {
                float maxDelta = 0f;
                for (int parity = 0; parity < 2; parity++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * w;
                        for (int x = (y + parity) & 1; x < w; x += 2)
                        {
                            int idx = row + x, deg = 0;
                            float sumN = 0f;
                            if (x > 0) { sumN += sol[idx - 1]; deg++; }
                            if (x + 1 < w) { sumN += sol[idx + 1]; deg++; }
                            if (y > 0) { sumN += sol[idx - w]; deg++; }
                            if (y + 1 < h) { sumN += sol[idx + w]; deg++; }
                            if (deg == 0) continue;
                            float gs = (sumN + rhs[idx] + (anchorEps * logLum[idx] * scale)) / (deg + anchorEps);
                            float delta = omega * (gs - sol[idx]);
                            sol[idx] += delta;
                            float absD = MathF.Abs(delta);
                            if (absD > maxDelta) maxDelta = absD;
                        }
                    }
                }
                if (maxDelta < 1e-4f) break;
            }

            float minS = float.PositiveInfinity, maxS = float.NegativeInfinity;
            for (int i = 0; i < pixels; i++)
            {
                if (sol[i] < minS) minS = sol[i];
                if (sol[i] > maxS) maxS = sol[i];
            }
            float invSpan = (maxS - minS) > HdrEps ? 1f / (maxS - minS) : 0f;
            float invGamma = 1f / opts.Gamma;

            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
                Span<float> dfRow = isByteDst ? default : dstF.Slice(y * dfStride, w * ch);
                Span<byte> dbRow = isByteDst ? dstB.Slice(y * dbStride, w * ch) : default;
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = x * ch;
                    float c0 = SanitizeHdr(sr[i]), c1 = SanitizeHdr(sr[i + 1]), c2 = SanitizeHdr(sr[i + 2]);
                    float a = ch == 4 ? Math.Clamp(float.IsFinite(sr[i + 3]) ? sr[i + 3] : 0f, 0f, 1f) : 1f;
                    float lum = (w0 * c0) + (0.7152f * c1) + (w2 * c2);
                    if (lum <= HdrEps) { WritePixel(dfRow, dbRow, isByteDst, i, ch, 0f, 0f, 0f, a); continue; }
                    float ld = invSpan > 0f ? Math.Clamp((sol[row + x] - minS) * invSpan, 0f, 1f) : 0.5f;
                    float invLum = 1f / lum;
                    WritePixel(dfRow, dbRow, isByteDst, i, ch,
                        ApplyGamma(MathF.Pow(c0 * invLum, opts.Saturation) * ld, invGamma),
                        ApplyGamma(MathF.Pow(c1 * invLum, opts.Saturation) * ld, invGamma),
                        ApplyGamma(MathF.Pow(c2 * invLum, opts.Saturation) * ld, invGamma), a);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(solArr, clearArray: false);
            ArrayPool<float>.Shared.Return(rhsArr, clearArray: false);
            ArrayPool<float>.Shared.Return(logLumArr, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TonemapDurandCore(
        ReadOnlySpan<float> src, int sStride, int w, int h, int ch,
        Span<float> dstF, int dfStride, Span<byte> dstB, int dbStride, bool isByteDst,
        in HdrTonemapOptions opts, bool isBgr)
    {
        if (!(opts.DurandContrast > 0f && float.IsFinite(opts.DurandContrast)))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.DurandContrast, "DurandContrast must be finite and positive.");
        if (!(opts.DurandSigmaSpace > 0f && float.IsFinite(opts.DurandSigmaSpace)))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.DurandSigmaSpace, "DurandSigmaSpace must be finite and positive.");
        if (!(opts.DurandSigmaColor > 0f && float.IsFinite(opts.DurandSigmaColor)))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.DurandSigmaColor, "DurandSigmaColor must be finite and positive.");
        if (!(opts.Saturation >= 0f && float.IsFinite(opts.Saturation)))
            throw new ArgumentOutOfRangeException(nameof(opts), opts.Saturation, "Saturation must be finite and non-negative.");

        float w0 = isBgr ? 0.0722f : 0.2126f;
        float w2 = isBgr ? 0.2126f : 0.0722f;
        int n = checked(w * h);
        int radius = Math.Clamp((int)MathF.Ceiling(2.0f * opts.DurandSigmaSpace), 1, MaxDurandRadius);
        int kSize = (radius * 2) + 1;
        float invSpace2 = -0.5f / (opts.DurandSigmaSpace * opts.DurandSigmaSpace);
        float invColor2 = -0.5f / (opts.DurandSigmaColor * opts.DurandSigmaColor);
        float invGamma = 1f / opts.Gamma;

        Span<float> spatial = stackalloc float[kSize];
        for (int i = -radius; i <= radius; i++) spatial[i + radius] = MathF.Exp((i * i) * invSpace2);

        float[] lumArr = ArrayPool<float>.Shared.Rent(n);
        float[] logLArr = ArrayPool<float>.Shared.Rent(n);
        float[] baseArr = ArrayPool<float>.Shared.Rent(n);
        try
        {
            Span<float> lum = lumArr.AsSpan(0, n);
            Span<float> logL = logLArr.AsSpan(0, n);
            Span<float> baseLayer = baseArr.AsSpan(0, n);

            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int px = x * ch;
                    float l = (w0 * SanitizeHdr(sr[px])) + (0.7152f * SanitizeHdr(sr[px + 1])) + (w2 * SanitizeHdr(sr[px + 2]));
                    lum[off + x] = l;
                    logL[off + x] = MathF.Log(l + HdrEps);
                }
            }

            float minBase = float.PositiveInfinity, maxBase = float.NegativeInfinity;
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius), rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    float center = logL[rowOff + x], sumW = 0f, sumV = 0f;
                    for (int sy = y0; sy <= y1; sy++)
                    {
                        float wy = spatial[sy - y + radius];
                        int sRow = sy * w;
                        for (int sx = x0; sx <= x1; sx++)
                        {
                            float val = logL[sRow + sx];
                            float diff = val - center;
                            float wt = wy * spatial[sx - x + radius] * MathF.Exp((diff * diff) * invColor2);
                            sumW += wt; sumV += wt * val;
                        }
                    }
                    float bVal = sumW > 0f ? sumV / sumW : center;
                    baseLayer[rowOff + x] = bVal;
                    if (bVal < minBase) minBase = bVal;
                    if (bVal > maxBase) maxBase = bVal;
                }
            }

            float range = maxBase - minBase;
            float scale = range > HdrEps ? opts.DurandContrast / range : 1.0f;
            float offset = -maxBase * scale;

            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<float> sr = src.Slice(y * sStride, w * ch);
                Span<float> dfRow = isByteDst ? default : dstF.Slice(y * dfStride, w * ch);
                Span<byte> dbRow = isByteDst ? dstB.Slice(y * dbStride, w * ch) : default;
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int px = x * ch, idx = off + x;
                    float l = lum[idx], invL = l > HdrEps ? 1f / l : 0f;
                    float outL = MathF.Exp((baseLayer[idx] * scale) + offset + (logL[idx] - baseLayer[idx]));
                    float a = ch == 4 ? Math.Clamp(float.IsFinite(sr[px + 3]) ? sr[px + 3] : 0f, 0f, 1f) : 1f;
                    WritePixel(dfRow, dbRow, isByteDst, px, ch,
                        MapDurandChannel(SanitizeHdr(sr[px]) * invL, opts.Saturation, outL, invGamma),
                        MapDurandChannel(SanitizeHdr(sr[px + 1]) * invL, opts.Saturation, outL, invGamma),
                        MapDurandChannel(SanitizeHdr(sr[px + 2]) * invL, opts.Saturation, outL, invGamma), a);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(baseArr, clearArray: false);
            ArrayPool<float>.Shared.Return(logLArr, clearArray: false);
            ArrayPool<float>.Shared.Return(lumArr, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float MantiukMapContrast(float g, float scale)
    {
        float ag = MathF.Abs(g);
        if (ag < 1e-6f) return 0f;
        float mapped = MathF.Pow((54.09288f * MathF.Pow(ag, 0.41850f) * scale) / 54.09288f, 1f / 0.41850f);
        if (!float.IsFinite(mapped) || mapped > 1e6f) mapped = 1e6f;
        return g >= 0f ? mapped : -mapped;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float MapDurandChannel(float ratio, float saturation, float outL, float invGamma)
    {
        float chroma = ratio > 0f ? MathF.Pow(ratio, saturation) : 0f;
        float mapped = Math.Clamp(chroma * outL, 0f, 1f);
        return float.IsFinite(mapped) ? Math.Clamp(MathF.Pow(mapped, invGamma), 0f, 1f) : 0f;
    }
}
